using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Runtime.CompilerServices;
using Xunit.Abstractions;

namespace Wayu.Tests;

public class TranslationPipelineTests(ITestOutputHelper output)
{
    [Fact]
    public async Task SixteenConfirmedMessagesLeaveRoomForTeamRecognitionAndNewText()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new BlockTranslations(release.Task);
        using var http = new HttpClient(handler);
        ConcurrentQueue<Message> shown = new();
        var live = new LiveSession(new(), new("test", client: http), m =>
        {
            shown.Enqueue(m);
            if (shown.Count == 18) done.TrySetResult();
        }, _ => { }, Assert.Fail, default);
        var tracker = new ChatTracker();
        LiveSession.PendingChat? candidate = null;
        var rows = new List<OcrRow>();
        Task? voice = null, fresh = null;
        try
        {
            for (int i = 0; i < 16; i++)
            {
                var channel = i < 4 || i >= 12 ? "队伍" : "全体";
                int peer = i < 4 ? i : i < 12 ? i - 4 : i - 12;
                var words = i < 12 ? "hold here" : "go mid";
                rows.Add(new($"({channel}) Peer{peer}: {words}"));
                var frame = rows.TakeLast(8).ToArray();
                for (int j = 0; j < 2; j++)
                    live.ProcessChatScan(tracker, ref candidate, new(frame, frame.Length, 0, frame.Length, 0, 0),
                        ChatParser.Parse(frame), 440 * i + 220 * j, changed: true);
            }
            Assert.Equal(16, live.ChatRows);
            Assert.Contains("jobs=2 waiters=14", live.Translator.SchedulerSummary);
            voice = live.Translator.VoiceAsync(new(0, 192, Clip.EncodeWave(new short[3072])));
            fresh = live.Translator.ChatAsync(new("全体", "Another", "rotate left"), 7000);
            Assert.Equal(1, handler.Recognitions);
            Assert.Contains("jobs=4 waiters=14", live.Translator.SchedulerSummary);
            Assert.Equal(5, live.Translator.Stats.Calls);
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(voice, fresh, done.Task).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(18, shown.Select(m => m.Id).Distinct().Count());
        Assert.Single(shown, m => m.Source == Source.Voice);
        Assert.Equal(0, live.Translator.Stats.Dropped);
    }

    sealed class BlockTranslations(Task release) : HttpMessageHandler
    {
        internal int Recognitions;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var data = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            if (data.RootElement.TryGetProperty("data_len", out _))
            {
                Interlocked.Increment(ref Recognitions);
                return new() { Content = System.Net.Http.Json.JsonContent.Create(new { output = new { text = "push now" }, status = "completed" }) };
            }
            await release.WaitAsync(token);
            return new() { Content = System.Net.Http.Json.JsonContent.Create(new { choices = new[]
                { new { message = new { content = OfflineChatStub.Translation } } } }) };
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static (WeakReference Audio, Task Work) SubmitAudio(LiveSession live)
    {
        var clip = new Clip(0, 6000, Clip.EncodeWave(new short[6000 * 16]));
        return (new WeakReference(clip.Wav), live.SubmitSegment(clip, null, default));
    }

    [Fact]
    public async Task SharingTextAfterRecognitionDoesNotKeepTheAudioAlive()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new BlockTranslations(release.Task);
        using var http = new HttpClient(handler);
        ConcurrentQueue<Message> shown = new();
        var live = new LiveSession(new(), new("test", client: http), shown.Enqueue, _ => { }, Assert.Fail, default);
        var text = live.Translator.ChatAsync(new("队伍", "Peer", "push now"), 1);
        var (audio, voice) = SubmitAudio(live);
        try
        {
            // Wait for both the transport and the dispatch worker to unwind
            // their synchronous frames. Keep the translation itself blocked.
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!live.Translator.Summary.Contains("joined=1")) await Task.Delay(5, stop.Token);
            for (int attempt = 0; audio.IsAlive && attempt < 3; attempt++)
            {
                await Task.Delay(10, stop.Token);
                GC.Collect();
            }
            Assert.False(audio.IsAlive);
            Assert.False(voice.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(text, voice).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(6000, Assert.Single(shown, m => m.Source == Source.Voice).SoundEnd);
        Assert.Equal(2, live.Translator.Stats.Calls);
    }

    [Fact]
    public void WarmMessagesStaySynchronousAndNeverEnterTheScheduler()
    {
        using var stub = new OfflineChatStub();
        int shown = 0;
        var tx = new Translator(stub.Services, _ => shown++, Assert.Fail, default);
        tx.Memory.Incoming.Put("hold here", new("守这里", 1, 0, Source.Chat));
        var line = new ChatLine("队伍", "Test", "HOLD HERE");
        const int count = 2048, warmup = 100, rounds = 5;
        for (int i = 0; i < warmup; i++) Assert.True(tx.ChatAsync(line, i).IsCompletedSuccessfully);
        for (int n = 0; n < rounds; n++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < count; i++)
                if (!tx.ChatAsync(line, i).IsCompletedSuccessfully) Assert.Fail("Expected an inline cache hit");
            var elapsed = Stopwatch.GetElapsedTime(start);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            output.WriteLine($"hot hits={count} bytes/hit={bytes / count} us/hit={elapsed.TotalMicroseconds / count:F2}");
        }
        Assert.Equal(warmup + count * rounds, shown);
        Assert.Contains("jobsPeak=0 waitersPeak=0 modelPeak=0", tx.SchedulerSummary);
        Assert.Empty(stub.Prompts);
    }
}
