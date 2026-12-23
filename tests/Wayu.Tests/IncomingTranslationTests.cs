using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;

namespace Wayu.Tests;

public class IncomingTranslationTests : IDisposable
{
    readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("WayuIncomingTests-");
    public void Dispose()
    {
        foreach (var file in folder.GetFiles()) file.Delete();
        folder.Delete();
    }

    sealed class DeferredFirst(HttpStatusCode status = HttpStatusCode.OK, int hold = 1) : HttpMessageHandler
    {
        int calls;
        internal int Calls => Volatile.Read(ref calls);
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Interlocked.Increment(ref calls) <= hold)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(token);
                if (status != HttpStatusCode.OK) return new(status);
            }
            return new() { Content = JsonContent.Create(new { choices = new[]
                { new { message = new { content = OfflineChatStub.Translation } } } }) };
        }
    }

    [Fact]
    public async Task SharedWaitersLeaveSlotsForFreshWorkAndEvenAFullQueueServesHits()
    {
        using var writer = new LogWriter(folder.FullName);
        using var handler = new DeferredFirst();
        using var http = new HttpClient(handler);
        ConcurrentQueue<Message> shown = new();
        var live = new LiveSession(new(), new("test", client: http), shown.Enqueue, _ => { }, Assert.Fail, default)
            { Log = writer.NewSession() };
        var tx = live.Translator;
        Task Send(string body, int i) => tx.ChatAsync(new("队伍", $"Peer{i}", body), i);
        var work = new List<Task>();
        try
        {
            work.Add(Send("wait here", 0));
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Send("go B", 1);
            for (int i = 1; i < 4; i++) work.Add(Send("WAIT HERE", i + 1));
            await Send("GO B", 5).WaitAsync(TimeSpan.FromSeconds(2));
            await Send("rotate now", 6).WaitAsync(TimeSpan.FromSeconds(2));
            for (int i = 4; i < 16; i++) work.Add(Send("wait here", i + 3));
            await Send("go B", 19).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(4, shown.Count);
            Assert.Equal(3, handler.Calls);
            Assert.Contains("pending=16", tx.Summary);
            Assert.Equal(0, tx.Stats.Dropped);
        }
        finally { handler.Release.TrySetResult(); }
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(3));
        live.LogStop();
        Assert.Equal(20, shown.Select(m => m.Id).Distinct().Count());
        var entries = writer.Recent();
        Assert.Single(entries, e => e.Code == "session.source" && e.Matches("source=Chat") &&
            e.Matches("mt=3") && e.Matches("joined=15") && e.Matches("joinOk=15") &&
            e.Matches("cached=2") && e.Matches("hitPermille=100"));
        foreach (var (stage, count) in new[] { ("join", 15), ("queue_join", 15), ("queue_cache", 2), ("queue_cloud", 3) })
            Assert.Single(entries, e => e.Code == "session.timing" && e.Matches($"stage={stage}") &&
                e.Matches($"count={count}") && e.Fields.Contains("p95Ms="));
        Assert.DoesNotContain(entries, e => e.Code is "log.invalid" or "message.dropped");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedSameKeyWaitersKeepTheirOwnReadingWhenTheLeaderChanges(bool replace)
    {
        using var handler = new DeferredFirst(hold: 4);
        using var http = new HttpClient(handler);
        ConcurrentQueue<Message> shown = new();
        var tx = new Translator(new("test", client: http), shown.Enqueue, Assert.Fail, default);
        var active = Enumerable.Range(1, 4).Select(i =>
            tx.ChatAsync(new("队伍", "peer", $"watch site {i}"), i)).ToList();
        var leader = new ChatAuthor("First");
        active.Add(tx.ChatAsync(new("队伍", leader.Name, "hold B") { Author = leader }, 5));
        active.Add(tx.ChatAsync(new("全体", "Second", "HOLD B"), 6));
        try
        {
            Assert.Equal(4, handler.Calls);
            if (replace) await tx.CorrectChatAsync(leader, new("队伍", leader.Name, "go A"), 6, null);
            Assert.Equal(4, handler.Calls);
        }
        finally { handler.Release.TrySetResult(); }
        await Task.WhenAll(active).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(6, shown.Count);
        Assert.Equal(replace ? "go A" : "hold B", shown.Single(m => m.At == 5).Original);
        Assert.Equal("HOLD B", shown.Single(m => m.At == 6).Original);
        Assert.Equal(replace ? 6 : 5, handler.Calls);
        Assert.Contains("correctionCloud=0", tx.Summary);
    }

    [Fact]
    public async Task CachedRereadsWakeQueuedOwnersAndFollowersWithoutWaitingForASlot()
    {
        using var handler = new DeferredFirst(hold: 4);
        using var http = new HttpClient(handler);
        ConcurrentQueue<Message> shown = new();
        var tx = new Translator(new("test", client: http), shown.Enqueue, Assert.Fail, default);
        tx.Memory.Incoming.Put("rotate", new("转点", 1, 0, Source.Chat));
        var slow = Enumerable.Range(0, 4).Select(i =>
            tx.ChatAsync(new("队伍", "Peer", $"hold {i}"), i)).ToArray();
        var owner = new ChatAuthor("First");
        var follower = new ChatAuthor("Second");
        var first = tx.ChatAsync(new("队伍", owner.Name, "r0tate") { Author = owner }, 5);
        var second = tx.ChatAsync(new("队伍", follower.Name, "R0TATE") { Author = follower }, 6);
        try
        {
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            await tx.CorrectChatAsync(follower, new("队伍", follower.Name, "rotate"), 7, null);
            await second.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(first.IsCompleted);
            await tx.CorrectChatAsync(owner, new("队伍", owner.Name, "ROTATE"), 8, null);
            await first.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(2, shown.Count);
            Assert.All(shown, m => Assert.Equal("转点", m.Translation));
            Assert.Contains("correctionCloud=0", tx.Summary);
        }
        finally { handler.Release.TrySetResult(); }
        await Task.WhenAll(slow).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(4, handler.Calls);
        Assert.Equal(6, shown.Count);
    }

    [Fact]
    public async Task SaturatedNetworkStillServesFreeRepairsAndCancelsQueuedFollowers()
    {
        using var handler = new DeferredFirst(hold: 4);
        using var http = new HttpClient(handler);
        using var stop = new CancellationTokenSource();
        ConcurrentQueue<Message> shown = new();
        var tx = new Translator(new("test", client: http), shown.Enqueue, Assert.Fail, stop.Token);
        tx.Memory.Incoming.Put("move", new("走", 9, 1, Source.Voice));
        var authors = Enumerable.Range(1, 4).Select(i => new ChatAuthor($"Peer{i}")).ToArray();
        var work = authors.Select((a, i) => tx.ChatAsync(new("队伍", a.Name, $"hold site {i}")
            { Author = a }, i)).ToList();
        try
        {
            work.Add(tx.ChatAsync(new("队伍", "First", "look left"), 5));
            work.Add(tx.ChatAsync(new("队伍", "Second", "LOOK LEFT"), 6));
            await tx.CorrectChatAsync(authors[0], new("队伍", authors[0].Name, "MOVE"), 7, null)
                .WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("走", Assert.Single(shown).Translation);
            Assert.Equal(4, handler.Calls);
            Assert.Contains("correctionCloud=0", tx.Summary);
        }
        finally { stop.Cancel(); }
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Contains("canceled=6 pending=0", tx.Summary);
        Assert.Equal(4, handler.Calls);
    }

    [Fact]
    public async Task HotPhrasesSurviveMultipleCapacityBoundariesWithoutGrowingTheTable()
    {
        using var api = new OfflineChatStub();
        var tx = new Translator(api.Services, _ => { }, Assert.Fail, default);
        for (int i = 0; i < 400; i++)
        {
            await tx.ChatAsync(new("队伍", "Peer", $"rotate alpha {i}"), i);
            await tx.ChatAsync(new("队伍", "Peer", $"wait beta {i % 10}"), i);
        }
        Assert.Equal(410, tx.Stats.Calls);
        Assert.Equal(200, tx.Memory.Incoming.Count);
        Assert.Contains("cached=390 inPeak=200 inEvicted=210", tx.Summary);
        Assert.Contains("outPeak=0 outEvicted=0", tx.Summary);
    }

    [Fact]
    public async Task PendingChatKeepsBothChannelsAndSharesWithVoiceAndCorrection()
    {
        using var writer = new LogWriter(folder.FullName) { Detailed = true };
        using var handler = new DeferredFirst();
        using var http = new HttpClient(handler);
        ConcurrentQueue<Message> shown = new();
        var live = new LiveSession(new(), new("test", client: http), shown.Enqueue, _ => { }, Assert.Fail, default)
            { Log = writer.NewSession() };
        var tx = live.Translator;
        var team = tx.ChatAsync(new("队伍", "我", "wait here"), 10);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var all = tx.ChatAsync(new("全体", "我", "WAIT HERE"), 20);
        var voice = tx.IncomingAsync("wait here", Source.Voice, "msg=3", 0, false);
        var repair = tx.IncomingAsync("wait here", Source.Chat, "msg=4", 0, true);
        try
        {
            Assert.Empty(shown);
            Assert.Equal(1, handler.Calls);
            Assert.Equal(3, writer.Recent().Count(e => e.Code == "translation.join" && e.Matches("request=1")));
        }
        finally { handler.Release.TrySetResult(); }
        await Task.WhenAll(team, all, voice, repair).WaitAsync(TimeSpan.FromSeconds(3));
        var rows = shown.OrderBy(m => m.At).ToArray();
        Assert.Equal(new[] { "队伍", "全体" }, rows.Select(m => m.Channel));
        Assert.Equal(new[] { "wait here", "WAIT HERE" }, rows.Select(m => m.Original));
        Assert.Equal(new long[] { 10, 20 }, rows.Select(m => m.At));
        Assert.NotEqual(rows[0].Id, rows[1].Id);
        Assert.All(rows, m => Assert.Equal(OfflineChatStub.Translation, m.Translation));
        Assert.Equal("cache", (await voice).Route);
        Assert.Equal("cache", (await repair).Route);
        Assert.Equal(1, tx.Stats.Calls);
        Assert.Equal("cloud", (await tx.IncomingAsync("come here", Source.Chat, "msg=5", 0, true)).Route);
        Assert.Equal("cache", (await tx.IncomingAsync("wait here", Source.Chat, "msg=6", 0, false)).Route);
        Assert.Equal(2, handler.Calls);
        live.LogStop();
        var entries = writer.Recent();
        Assert.Single(entries, e => e.Code == "translation.cache" && e.Level == "DEBUG" &&
            e.Matches("msg=6") && e.Matches("request=1"));
        Assert.Single(entries, e => e.Code == "http.start" && e.Matches("msg=1") && e.Matches("request=1"));
        Assert.Single(entries, e => e.Code == "http.start" && e.Matches("msg=5") && e.Matches("request=2"));
        Assert.Equal(2, entries.Count(e => e.Code == "message.ready" && e.Matches("request=1")));
        Assert.Single(entries, e => e.Code == "session.stop" && e.Matches("joined=3") && e.Matches("cached=1")
            && e.Matches("chatCloud=1") && e.Matches("correctionCloud=1") && e.Matches("correctionLimit=1")
            && e.Matches("httpSent=2") && e.Matches("httpResponses=2"));
        Assert.DoesNotContain(entries, e => e.Code == "log.invalid" ||
            (e.Code is "translation.cache" or "translation.join") && e.ToString().Contains("here", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task FailedCorrectionUsesItsBudgetButLeavesTheKeyAvailableForNormalRetry()
    {
        using var writer = new LogWriter(folder.FullName);
        using var handler = new DeferredFirst(HttpStatusCode.TooManyRequests);
        using var http = new HttpClient(handler);
        var tx = new Translator(new("test", client: http), _ => Assert.Fail(), Assert.Fail, default) { Log = writer.NewSession() };
        var correction = tx.IncomingAsync("wait here", Source.Chat, "msg=1", 0, true);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var normal = tx.IncomingAsync("WAIT HERE", Source.Chat, "msg=2", 0, false);
        try
        {
            Assert.Null((await tx.IncomingAsync("different", Source.Chat, "msg=3", 0, true)).Text);
            Assert.Equal(1, handler.Calls);
        }
        finally { handler.Release.TrySetResult(); }
        Assert.Equal(429, (await Assert.ThrowsAsync<HubException>(() => correction)).Status);
        Assert.Equal(429, (await Assert.ThrowsAsync<HubException>(() => normal)).Status);
        Assert.Equal(1, tx.Diagnostics![Source.Chat].JoinFailed);
        Assert.Null((await tx.IncomingAsync("wait here", Source.Chat, "msg=1", 0, true)).Text);
        var retry = await tx.IncomingAsync("wait here", Source.Chat, "msg=4", 0, false);
        Assert.Equal("cloud", retry.Route);
        Assert.Equal(OfflineChatStub.Translation, retry.Text);
        var cached = await tx.IncomingAsync("WAIT HERE", Source.Chat, "msg=1", 0, true);
        Assert.Equal("cache", cached.Route);
        Assert.Equal(retry.Text, cached.Text);
        Assert.Equal(2, handler.Calls);
        Assert.Equal(2, tx.Stats.Calls);
        var entries = writer.Recent();
        Assert.Single(entries, e => e.Code == "translation.join" && e.Matches("msg=2") && e.Matches("request=1"));
        Assert.Single(entries, e => e.Code == "http.response" && e.Matches("http=429") && e.Matches("request=1"));
        Assert.Single(entries, e => e.Code == "http.response" && e.Matches("http=200") && e.Matches("request=2"));
        Assert.DoesNotContain(entries, e => e.Code == "log.invalid" || e.Matches("request=3"));
    }

    [Fact]
    public async Task FirstCorrectionIsPartOfTheFirstFiftyOrdinaryChatCloudCalls()
    {
        using var writer = new LogWriter(folder.FullName);
        using var api = new OfflineChatStub();
        var tx = new Translator(api.Services, _ => Assert.Fail(), Assert.Fail, default) { Log = writer.NewSession() };
        async Task<string?> Repair(int i) =>
            (await tx.IncomingAsync($"repair {i}", Source.Chat, "msg=1 revision=1", 0, true)).Text;
        void CheckDenial(int count) => Assert.Single(writer.Recent(), e => e.Code == "correction.deferred" &&
            e.Matches("reason=budget") && e.Matches($"chatCloud={count}") &&
            e.Matches("correctionCloud=1") && e.Matches("correctionLimit=1"));

        Assert.NotNull(await Repair(0));
        Assert.Null(await Repair(1));
        CheckDenial(0);
        await tx.IncomingAsync("voice", Source.Voice, "msg=2", 0, false);
        for (int i = 1; i <= 100; i++)
        {
            string body = $"ordinary {i}";
            Assert.Equal("cloud", (await tx.IncomingAsync(body, Source.Chat, "msg=3", 0, false)).Route);
            Assert.Equal("cache", (await tx.IncomingAsync(body, Source.Chat, "msg=4", 0, false)).Route);
            if (i % 50 == 49) Assert.Null(await Repair(i + 1));
            if (i == 50) Assert.Null(await Repair(i));
            if (i is 49 or 50 or 99) CheckDenial(i);
            if (i == 100)
            {
                Assert.NotNull(await Repair(i));
                Assert.Null(await Repair(i + 1));
            }
        }
        Assert.Equal(103, api.Prompts.Count);
        Assert.Equal(103, tx.Stats.Calls);
        var entries = writer.Recent();
        Assert.Single(entries, e => e.Code == "translation.start" && e.Matches("revision=1")
            && e.Matches("chatCloud=100") && e.Matches("correctionCloud=2") && e.Matches("correctionLimit=2"));
        Assert.DoesNotContain(entries, e => e.Code is "log.invalid" or "translation.cache" || e.ToString().Contains("repair "));
    }

    [Fact]
    public async Task QueueLogsDistinguishSkippedRetranslationFromReplacementBeforeSubmission()
    {
        using var writer = new LogWriter(folder.FullName);
        using var handler = new DeferredFirst(hold: 4);
        using var http = new HttpClient(handler);
        var tx = new Translator(new("test", client: http), _ => { }, Assert.Fail, default) { Log = writer.NewSession() };
        var authors = Enumerable.Range(1, 5).Select(i => new ChatAuthor("PrivateName" + i)).ToArray();
        var tasks = authors.Select((a, i) => tx.ChatAsync(new("队伍", a.Name, i == 0 ? "wait" : i < 4 ? $"watch mid {i}" : "hidden candidate")
            { Author = a }, i, i + 1)).ToArray();
        try
        {
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await tx.CorrectChatAsync(authors[0], new("队伍", "PrivateName1", "hidden repair"), 6, null)
                .WaitAsync(TimeSpan.FromSeconds(3));
            await tx.CorrectChatAsync(authors[4], new("队伍", "PrivateName5", "wait"), 7, null)
                .WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally { handler.Release.TrySetResult(); }
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(3));
        var entries = writer.Recent();
        Assert.Single(entries, e => e.Code == "correction.deferred" && e.Matches("reason=queue_full")
            && e.Matches("msg=1") && e.Matches("pending=5"));
        Assert.Single(entries, e => e.Code == "correction.applied" && e.Matches("msg=5")
            && e.Matches("stage=queue") && e.Fields.Contains("queueMs="));
        Assert.Equal(4, handler.Calls);
        Assert.DoesNotContain(entries, e => e.Code == "log.invalid" || e.ToString().Contains("hidden") ||
            e.ToString().Contains("PrivateName"));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task SupersededOriginalLogsOutcomeWithoutASecondDelivery(HttpStatusCode status)
    {
        using var writer = new LogWriter(folder.FullName);
        using var handler = new DeferredFirst(status);
        using var http = new HttpClient(handler);
        var tx = new Translator(new("test", client: http), _ => { }, Assert.Fail, default) { Log = writer.NewSession() };
        var author = new ChatAuthor("PrivateName");
        var original = tx.ChatAsync(new("队伍", author.Name, "hell0") { Author = author }, 10);
        try
        {
            await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await tx.CorrectChatAsync(author, new("队伍", author.Name, "hello"), 2, null);
        }
        finally { handler.Release.TrySetResult(); }
        await original.WaitAsync(TimeSpan.FromSeconds(3));
        var entries = writer.Recent();
        Assert.Single(entries, e => e.Code == "message.ready" && e.Matches("revision=1"));
        var late = Assert.Single(entries, e => e.Code == "translation.superseded");
        Assert.True(late.Matches("msg=1") && late.Fields.Contains("totalMs="));
        if (status == HttpStatusCode.OK) Assert.True(late.Level == "INFO" && late.Matches("stage=dispatch"));
        else Assert.True(late.Level == "ERROR" && late.Matches("http=429") && late.Matches("stage=translation"));
        Assert.DoesNotContain(entries, e => e.Code is "message.failed" or "log.invalid" || e.ToString().Contains("PrivateName"));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task RepairAfterDisplayLogsTimingAndKeepsFailureOutOfDroppedMessages(HttpStatusCode status)
    {
        using var writer = new LogWriter(folder.FullName);
        using var handler = new DeferredFirst(status);
        handler.Release.SetResult();
        using var http = new HttpClient(handler);
        var tx = new Translator(new("test", client: http), _ => { }, Assert.Fail, default)
            { Log = writer.NewSession(), Plan = new(new Options { ChatChineseFilter = false }) };
        var author = new ChatAuthor("PrivateName");
        await tx.ChatAsync(new("队伍", author.Name, "收到") { Author = author }, 10);
        await tx.CorrectChatAsync(author, new("队伍", author.Name, "wait here"), 2, null);
        var entries = writer.Recent();
        var outcome = Assert.Single(entries, e => e.Code is "caption.corrected" or "correction.failed");
        Assert.True(outcome.Matches("msg=1") && outcome.Matches("revision=1") && outcome.Fields.Contains("totalMs="));
        if (status == HttpStatusCode.OK)
            Assert.True(outcome.Code == "caption.corrected" && outcome.Fields.Contains("ageMs=") && outcome.Fields.Contains("queueMs="));
        else Assert.True(outcome.Code == "correction.failed" && outcome.Matches("http=429") && outcome.Matches("stage=translation"));
        Assert.Single(entries, e => e.Code == "message.ready");
        Assert.Equal(0, tx.Stats.Dropped);
        Assert.Contains("correctionCloud=1", tx.Summary);
        Assert.DoesNotContain(entries, e => e.Code == "log.invalid" || e.ToString().Contains("PrivateName"));
    }
}
