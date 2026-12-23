using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;

namespace Wayu.Tests;

public partial class VoiceTests
{
    [Fact]
    public async Task FullQueueGivesNextSlotsToReplyThenTeamThenWaitingText()
    {
        var started = Enumerable.Range(0, 9).Select(_ =>
            new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var release = started.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var team = Spoken(192);
        var second = Spoken(224);
        var reply = Spoken(256);
        int calls = 0, active = 0, excessive = 0;
        using var http = new HttpClient(new Fake(async (_, root, ct) =>
        {
            if (Interlocked.Increment(ref active) > 4) Interlocked.Increment(ref excessive);
            try
            {
                int i = Interlocked.Increment(ref calls) - 1;
                bool asr = root.TryGetProperty("data_len", out var size);
                string kind = asr
                    ? size.GetInt32() == reply.Wav.Length ? "reply" : size.GetInt32() == team.Wav.Length ? "team" : "second"
                    : root.GetProperty("messages")[0].GetProperty("content").GetString()!.EndsWith("等我一下") ? "out" : "text";
                if (i < started.Length)
                {
                    started[i].TrySetResult(kind);
                    await release[i].Task.WaitAsync(ct);
                }
                if (asr) return Transcript(kind == "reply" ? "等我一下" : "hold site 0");
                return Translated(kind == "out" ? "Wait here." : "守这里");
            }
            finally { Interlocked.Decrement(ref active); }
        }));
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        ConcurrentQueue<Message> shown = new();
        var tx = new Translator(new("test", client: http), shown.Enqueue, Assert.Fail, default);
        var work = Enumerable.Range(0, 14).Select(i =>
            tx.ChatAsync(new("队伍", "Peer", $"hold site {i}"), i)).ToList();
        async Task Expect(int index, string kind) =>
            Assert.Equal(kind, await started[index].Task.WaitAsync(TimeSpan.FromSeconds(3)));
        try
        {
            await Expect(3, "text");
            work.Add(tx.VoiceAsync(team));
            work.Add(tx.VoiceAsync(second));
            work.Add(tx.DictateAsync(reply, presses.Begin()));
            Assert.Contains("pending=17", tx.Summary);
            Assert.Equal(4, calls);
            release[0].SetResult();
            await Expect(4, "reply");
            release[4].SetResult();
            await Expect(5, "out"); // No second queue wait for this press.
            release[1].SetResult();
            await Expect(6, "team");
            release[2].SetResult();
            await Expect(7, "text"); // A second team clip is still waiting.
            release[3].SetResult();
            await Expect(8, "second");
        }
        finally { foreach (var gate in release) gate.TrySetResult(); }
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, excessive);
        Assert.Equal(0, active);
        Assert.Equal(18, calls); // 14 text, 3 ASR, 1 reply. Team MT reuses text.
        Assert.Equal(17, shown.Count);
        Assert.Equal("Wait here", Assert.Single(clipboard.Writes));
        Assert.Contains("overflow=0 canceled=0 pending=0", tx.Summary);
    }

    [Fact]
    public async Task OnlyTimeWaitingForTeamAsrExpiresAndNoRequestIsBilled()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int speech = 0;
        using var http = new HttpClient(new Fake(async (_, root, ct) =>
        {
            if (root.TryGetProperty("data_len", out var _))
            {
                Interlocked.Increment(ref speech);
                return Transcript("hold site 0");
            }
            await release.Task.WaitAsync(ct);
            return Translated("守这里");
        }));
        var folder = Directory.CreateTempSubdirectory("WayuScheduling-");
        try
        {
            using var writer = new LogWriter(folder.FullName) { Detailed = true };
            ConcurrentQueue<string> warnings = new();
            var live = new LiveSession(new(), new("test", client: http), _ => { }, _ => { }, warnings.Enqueue, default)
                { Log = writer.NewSession() };
            var tx = live.Translator;
            var slow = Enumerable.Range(0, 4).Select(i =>
                tx.ChatAsync(new("队伍", "Peer", $"hold site {i}"), i)).ToArray();
            var clip = Spoken() with { Start = 1, LastSound = 193, Segment = 7 };
            try
            {
                var queued = tx.VoiceAsync(clip);
                Assert.False(queued.IsCompleted);
                await queued.WaitAsync(TimeSpan.FromSeconds(6));
                Assert.Equal(0, speech);
                Assert.Equal(4, tx.Stats.Calls);
                Assert.Equal(0, tx.Stats.AudioMs);
                Assert.Equal(1, tx.Stats.Dropped);
                Assert.Single(warnings);
            }
            finally { release.TrySetResult(); }
            await Task.WhenAll(slow).WaitAsync(TimeSpan.FromSeconds(3));
            // The exact same synthetic timestamps must work when a slot is free.
            await tx.VoiceAsync(clip with { Segment = 8 });
            Assert.Equal(1, speech);
            Assert.Equal(clip.DurationMs, tx.Stats.AudioMs);
            live.LogStop();
            var entries = writer.Recent();
            Assert.Single(entries, e => e.Code == "message.dropped" && e.Matches("source=Voice")
                && e.Matches("segment=7") && e.Matches("stage=queue") && e.Matches("reason=timeout"));
            Assert.Single(entries, e => e.Code == "asr.start" && e.Matches("segment=8"));
            Assert.Single(entries, e => e.Code == "session.source" && e.Matches("source=Voice")
                && e.Matches("messages=2") && e.Matches("asr=1") && e.Matches("overflow=1") && e.Matches("cached=1"));
            Assert.DoesNotContain(entries, e => e.Code == "log.invalid");
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }

    [Fact]
    public async Task NewPressReplacesQueuedPressWithoutUploadingTheOldAudio()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<int> sent = new();
        using var http = new HttpClient(new Fake(async (_, root, ct) =>
        {
            if (root.TryGetProperty("data_len", out var size))
            {
                sent.Enqueue(size.GetInt32());
                return Transcript("等一下");
            }
            await release.Task.WaitAsync(ct);
            return Translated("Wait here.");
        }));
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        var tx = new Translator(new("test", client: http), _ => { }, Assert.Fail, default);
        var work = Enumerable.Range(0, 4).Select(i =>
            tx.ChatAsync(new("队伍", "Peer", $"watch site {i}"), i)).ToList();
        var latest = Spoken(256);
        try
        {
            var old = tx.DictateAsync(Spoken(192), presses.Begin());
            work.Add(tx.DictateAsync(latest, presses.Begin()));
            await old.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Empty(sent);
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(latest.Wav.Length, Assert.Single(sent));
        Assert.Equal("Wait here", Assert.Single(clipboard.Writes));
        Assert.Contains("overflow=0 canceled=1 pending=0", tx.Summary);
    }
}
