using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;

namespace Wayu.Tests;

public partial class VoiceTests
{
    static void AssertAdmission(Translator tx, int jobs, int waiters)
    {
        var fields = tx.SchedulerSummary.Split(' ');
        Assert.Contains($"jobs={jobs}", fields);
        Assert.Contains($"waiters={waiters}", fields);
        Assert.Contains($"pending={jobs + waiters}", tx.Summary.Split(' '));
    }

    [Fact]
    public async Task PauseFreesFollowersButResumedCallsWaitForActualTransportExit()
    {
        var scheduler = new ModelScheduler();
        var memory = new TranslationMemory();
        var oldExit = Enumerable.Range(0, 4).Select(_ =>
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var nextStarted = oldExit.Select(_ =>
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0, active = 0, excessive = 0;
        using var http = new HttpClient(new Fake(async (_, data, ct) =>
        {
            var prompt = data.GetProperty("messages")[0].GetProperty("content").GetString()!;
            if (prompt.EndsWith("move now")) return Translated("走");
            if (Interlocked.Increment(ref active) > 4) Interlocked.Increment(ref excessive);
            try
            {
                int i = Interlocked.Increment(ref calls) - 1;
                if (i < 4)
                {
                    await oldExit[i].Task; // Deliberately ignore cancellation until the transport exits.
                    return Translated("旧结果");
                }
                nextStarted[i - 4].TrySetResult();
                await finish.Task.WaitAsync(ct);
                return Translated("新结果");
            }
            finally { Interlocked.Decrement(ref active); }
        }));
        Translator Start(ConcurrentQueue<Message> shown, CancellationToken token)
        {
            var tx = new Translator(new("test", client: http), shown.Enqueue, Assert.Fail, token);
            tx.UseMemory(memory, scheduler);
            return tx;
        }
        Task[] Batch(Translator tx) => Enumerable.Range(0, 4).Select(i =>
            tx.ChatAsync(new("队伍", "Peer", $"hold site {i}"), i)).ToArray();

        using var stop = new CancellationTokenSource();
        ConcurrentQueue<Message> previous = new(), current = new();
        var old = Start(previous, stop.Token);
        await old.ChatAsync(new("队伍", "Peer", "move now"), 0);
        Assert.Equal("走", Assert.Single(previous).Translation);
        previous.Clear();
        var owners = Batch(old);
        var followers = Batch(old);
        Translator next;
        Task[] resumed;
        try
        {
            AssertAdmission(old, 4, 4);
            stop.Cancel();
            await Task.WhenAll(followers).WaitAsync(TimeSpan.FromSeconds(3));
            AssertAdmission(old, 4, 0);
            Assert.Equal(4, scheduler.Active);
            Assert.Empty(previous);

            next = Start(current, default);
            resumed = Batch(next);
            await next.ChatAsync(new("全体", "Peer", "MOVE NOW"), 5).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("走", Assert.Single(current).Translation);
            Assert.Equal(0, next.Stats.Calls);
            AssertAdmission(next, 4, 0);
            Assert.Contains("otherModelPeak=4", next.SchedulerSummary);
            for (int i = 0; i < 4; i++)
            {
                Assert.Equal(4 + i, calls);
                oldExit[i].TrySetResult();
                await nextStarted[i].Task.WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(4, active);
            }
            await Task.WhenAll(owners).WaitAsync(TimeSpan.FromSeconds(3));
            AssertAdmission(old, 0, 0);
            Assert.Empty(previous);
            Assert.Equal(0, old.Memory.Incoming.Count);
            Assert.Equal(1, next.Memory.Incoming.Count); // Only the warm entry, never a late response.
        }
        finally
        {
            foreach (var gate in oldExit) gate.TrySetResult();
            finish.TrySetResult();
        }
        await Task.WhenAll(resumed).WaitAsync(TimeSpan.FromSeconds(3));
        AssertAdmission(next, 0, 0);
        Assert.Equal(0, scheduler.Active);
        Assert.Equal(0, excessive);
        Assert.Equal(8, calls);
        Assert.Equal(5, current.Count);
        Assert.All(current.Skip(1), m => Assert.Equal("新结果", m.Translation));
        Assert.Contains("allModelPeak=4", next.SchedulerSummary);
    }

    [Fact]
    public async Task TeamTranscriptJoinsSixteenChatsAndMakesItsJobAvailableToFreshText()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Fake(async (_, data, ct) =>
        {
            if (data.TryGetProperty("data_len", out var _)) return Transcript("HOLD HERE");
            await release.Task.WaitAsync(ct);
            return Translated("守这里");
        }));
        ConcurrentQueue<Message> shown = new();
        ConcurrentQueue<string> errors = new();
        var tx = new Translator(new("test", client: http), shown.Enqueue, errors.Enqueue, default);
        var work = Enumerable.Range(0, 16).Select(i =>
            tx.ChatAsync(new("队伍", $"Peer{i}", "hold here"), i)).ToList();
        try
        {
            AssertAdmission(tx, 1, 15);
            work.Add(tx.VoiceAsync(Spoken()));
            AssertAdmission(tx, 1, 16);
            Assert.Equal(2, tx.Stats.Calls); // One incoming MT and the team's ASR.
            await tx.ChatAsync(new("全体", "Excess", "hold here"), 17).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Single(errors);

            for (int i = 0; i < 15; i++)
                work.Add(tx.ChatAsync(new("队伍", "Fresh", $"watch site {i}"), 18 + i));
            AssertAdmission(tx, 16, 16);
            Assert.Equal(5, tx.Stats.Calls); // ASR finished. Four translations in flight.
            Assert.Contains("waitersDropped=1", tx.SchedulerSummary);
            Assert.Contains("jobsDropped=0", tx.SchedulerSummary);
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(5));
        AssertAdmission(tx, 0, 0);
        Assert.Equal(17, tx.Stats.Calls);
        Assert.Equal(1, tx.Stats.Dropped);
        Assert.Equal(32, shown.Select(m => m.Id).Distinct().Count());
        Assert.Single(shown, m => m.Source == Source.Voice);
        Assert.DoesNotContain(shown, m => m.Speaker == "Excess");
    }

    [Fact]
    public async Task FullOrdinaryJobsStillAllowActiveAndQueuedJoinsHitsAndOneReply()
    {
        var speech = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var text = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var team = Spoken(192);
        var reply = Spoken(256);
        int active = 0, excessive = 0;
        using var http = new HttpClient(new Fake(async (_, data, ct) =>
        {
            if (Interlocked.Increment(ref active) > 4) Interlocked.Increment(ref excessive);
            try
            {
                if (data.TryGetProperty("data_len", out var size))
                {
                    if (size.GetInt32() == reply.Wav.Length) return Transcript("等我一下");
                    await speech.Task.WaitAsync(ct);
                    return Transcript("rotate now");
                }
                var prompt = data.GetProperty("messages")[0].GetProperty("content").GetString()!;
                if (prompt.EndsWith("等我一下")) return Translated("Wait here.");
                await text.Task.WaitAsync(ct);
                return Translated("守这里");
            }
            finally { Interlocked.Decrement(ref active); }
        }));
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        ConcurrentQueue<Message> shown = new();
        ConcurrentQueue<string> errors = new();
        var tx = new Translator(new("test", client: http), shown.Enqueue, errors.Enqueue, default);
        tx.Memory.Incoming.Put("move", new("走", 1, 0, Source.Chat));
        var work = new List<Task> { tx.VoiceAsync(team) };
        Task Send(string body, int i) => tx.ChatAsync(new("队伍", $"Peer{i}", body), i);
        try
        {
            for (int i = 0; i < 15; i++) work.Add(Send($"hold site {i}", i));
            AssertAdmission(tx, 16, 0);
            for (int i = 0; i < 16; i++) work.Add(Send(i % 2 == 0 ? "HOLD SITE 0" : "hold site 14", 15 + i));
            AssertAdmission(tx, 16, 16);
            Assert.Equal(4, active);
            await Send("MOVE", 31).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("走", Assert.Single(shown).Translation);
            await Send("go left", 32).WaitAsync(TimeSpan.FromSeconds(2));
            await tx.VoiceAsync(team).WaitAsync(TimeSpan.FromSeconds(2));
            await Send("HOLD SITE 14", 33).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(3, errors.Count);
            Assert.Equal(4, tx.Stats.Calls);
            Assert.Contains("jobsDropped=2", tx.SchedulerSummary);
            Assert.Contains("waitersDropped=1", tx.SchedulerSummary);

            var own = tx.DictateAsync(reply, presses.Begin());
            Assert.Contains("pending=33", tx.Summary);
            speech.TrySetResult();
            await own.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("Wait here", Assert.Single(clipboard.Writes));
            // The team translation must inherit the ASR job even with both limits reached.
            AssertAdmission(tx, 16, 16);
        }
        finally
        {
            speech.TrySetResult();
            text.TrySetResult();
        }
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(5));
        AssertAdmission(tx, 0, 0);
        Assert.Equal(0, excessive);
        Assert.Equal(0, active);
        Assert.Equal(19, tx.Stats.Calls); // 16 incoming MT, two ASR and one outgoing MT.
        Assert.Equal(3, tx.Stats.Dropped);
        Assert.Equal("rotate now", Assert.Single(shown, m => m.Source == Source.Voice).Original);
        Assert.Equal(34, shown.Select(m => m.Id).Distinct().Count());
        foreach (string field in new[] { "jobsPeak=16", "waitersPeak=16", "modelPeak=4", "replyDropped=0" })
            Assert.Contains(field, tx.SchedulerSummary.Split(' '));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QueuedSharedFailureOrPauseReturnsBothBudgets(bool pause)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0;
        using var http = new HttpClient(new Fake(async (_, data, ct) =>
        {
            await release.Task.WaitAsync(ct);
            var prompt = data.GetProperty("messages")[0].GetProperty("content").GetString()!;
            if (prompt.EndsWith("watch left") && Interlocked.Increment(ref attempts) == 1)
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            return Translated("看左边");
        }));
        using var stop = new CancellationTokenSource();
        ConcurrentQueue<Message> shown = new();
        ConcurrentQueue<string> errors = new();
        var tx = new Translator(new("test", client: http), shown.Enqueue, errors.Enqueue, stop.Token);
        var work = Enumerable.Range(0, 4).Select(i =>
            tx.ChatAsync(new("队伍", "Peer", $"hold site {i}"), i)).ToList();
        try
        {
            for (int i = 0; i < 17; i++) work.Add(tx.ChatAsync(new("队伍", $"Peer{i}", "watch left"), 4 + i));
            AssertAdmission(tx, 5, 16);
            if (pause) stop.Cancel();
            else release.TrySetResult();
            await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { release.TrySetResult(); }
        AssertAdmission(tx, 0, 0);
        Assert.Contains("overflow=0", tx.Summary);
        if (pause)
        {
            Assert.Empty(shown);
            Assert.Empty(errors);
            Assert.Equal(4, tx.Stats.Calls);
            Assert.Contains("canceled=21", tx.Summary);
            return;
        }
        Assert.Equal(1, attempts);
        Assert.Equal(4, shown.Count);
        Assert.Equal(17, tx.Stats.Dropped);
        await tx.ChatAsync(new("队伍", "Retry", "watch left"), 21).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, attempts);
        Assert.Single(shown, m => m.Speaker == "Retry");
        AssertAdmission(tx, 0, 0);
    }

    [Fact]
    public async Task CorrectedQueuedFollowerCanGiveItsPlaceToAnotherMessage()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Fake(async (_, _, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return Translated("守这里");
        }));
        ConcurrentQueue<Message> shown = new();
        var tx = new Translator(new("test", client: http), shown.Enqueue, Assert.Fail, default);
        tx.Memory.Incoming.Put("move", new("走", 1, 0, Source.Chat));
        var work = Enumerable.Range(0, 4).Select(i =>
            tx.ChatAsync(new("队伍", "Peer", $"hold site {i}"), i)).ToList();
        try
        {
            for (int i = 0; i < 16; i++) work.Add(tx.ChatAsync(new("队伍", $"Peer{i}", "hold here"), 4 + i));
            var follower = new ChatAuthor("Corrected");
            var corrected = tx.ChatAsync(new("队伍", follower.Name, "HOLD HERE") { Author = follower }, 20);
            AssertAdmission(tx, 5, 16);
            await tx.CorrectChatAsync(follower, new("队伍", follower.Name, "MOVE"), 1, null);
            await corrected.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("走", Assert.Single(shown).Translation);
            AssertAdmission(tx, 5, 15);
            work.Add(tx.ChatAsync(new("全体", "Next", "hold here"), 21));
            AssertAdmission(tx, 5, 16);
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(5));
        AssertAdmission(tx, 0, 0);
        Assert.Equal(5, tx.Stats.Calls);
        Assert.Equal(22, shown.Count);
        Assert.Equal(17, shown.Count(m => m.Original == "hold here"));
    }

    [Fact]
    public async Task FullQueueKeepsOldReadingForFollowersWhenOwnerNeedsANewJob()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Fake(async (_, _, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return Translated("守这里");
        }));
        ConcurrentQueue<Message> shown = new();
        ConcurrentQueue<string> errors = new();
        var tx = new Translator(new("test", client: http), shown.Enqueue, errors.Enqueue, default);
        var work = Enumerable.Range(0, 15).Select(i =>
            tx.ChatAsync(new("队伍", "Peer", $"hold site {i}"), i)).ToList();
        var author = new ChatAuthor("Leader");
        var leader = tx.ChatAsync(new("队伍", author.Name, "go left") { Author = author }, 15);
        try
        {
            for (int i = 0; i < 16; i++)
                work.Add(tx.ChatAsync(new("队伍", "Follower", "GO LEFT"), i + 16));
            AssertAdmission(tx, 16, 16);
            await tx.CorrectChatAsync(author, new("队伍", author.Name, "go right"), 1, null);
            await leader.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Single(errors);
            Assert.Contains("jobsDropped=1", tx.SchedulerSummary);
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(16, shown.Count(m => m.Original == "GO LEFT"));
        Assert.Equal(31, shown.Count);
        Assert.Equal(16, tx.Stats.Calls);
        AssertAdmission(tx, 0, 0);
    }

    [Fact]
    public async Task RejectedFollowerCannotStartASupplementalTranslationOnReread()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Fake(async (_, _, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return Translated("守这里");
        }));
        ConcurrentQueue<string> errors = new();
        var tx = new Translator(new("test", client: http), _ => { }, errors.Enqueue, default);
        var work = Enumerable.Range(0, 17).Select(i =>
            tx.ChatAsync(new("队伍", "Peer", "hold here"), i)).ToArray();
        try
        {
            var author = new ChatAuthor("Rejected");
            await tx.ChatAsync(new("队伍", author.Name, "hold here") { Author = author }, 17);
            Assert.Single(errors);
            Assert.False(author.Started);
            await tx.CorrectChatAsync(author, new("队伍", author.Name, "move now"), 2, null)
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, tx.Stats.Calls);
            Assert.Contains("correctionCloud=0", tx.Summary);
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(3));
        AssertAdmission(tx, 0, 0);
    }

    [Fact]
    public async Task NewestPressSurvivesRapidReplacementBehindFourRetiringCalls()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var http = new HttpClient(new Fake(async (_, data, ct) =>
        {
            if (!data.TryGetProperty("data_len", out var _)) return Translated("Wait here.");
            if (Interlocked.Increment(ref calls) <= 4) await release.Task;
            return Transcript("等一下");
        }));
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        ConcurrentQueue<Message> shown = new();
        var tx = new Translator(new("test", client: http), shown.Enqueue, Assert.Fail, default);
        var work = new List<Task>();
        try
        {
            for (int i = 0; i < 24; i++) work.Add(tx.DictateAsync(Spoken(), presses.Begin()));
            Assert.Equal(4, calls);
            Assert.Empty(clipboard.Writes);
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(5, calls);
        Assert.Equal("Wait here", Assert.Single(clipboard.Writes));
        Assert.Single(shown);
        Assert.Contains("canceled=23 pending=0", tx.Summary);
        Assert.Contains("replyDropped=0", tx.SchedulerSummary);
    }
}
