using System.IO;
using System.Net.Http;

namespace Wayu.Tests;

public partial class WindowsTests
{
    [Fact]
    public Task TranslationMemorySurvivesPauseInOneWindowButNotARoundTripBetweenModes() => ui.RunAsync(_ =>
    {
        var vault = new MemoryVault();
        vault.Values[ModelStore.LegacyTarget] = "mock";
        LiveSession? active = null;
        var window = new MainWindow(new Options { TextEnabled = true }, _ => { }, vault,
            () => [], supportFiles: new SupportFiles("empty", _ => { }))
        {
            CaptionKeyHeld = _ => false,
            PrepareSession = _ => new(),
            RunSession = (live, _, token) =>
            {
                Volatile.Write(ref active, live);
                return Task.Delay(Timeout.Infinite, token);
            }
        };
        UseOfflineProbes(window);
        TranslationMemory.Lru Start()
        {
            Volatile.Write(ref active, null);
            window.ToggleTranslation();
            WaitFor(() => Volatile.Read(ref active) != null);
            return active!.Translator.Memory.Incoming;
        }
        try
        {
            var lane = Start();
            lane.Put("hold", new("架住", 1, 1, Source.Chat));
            StopSession(window);
            Assert.Equal("架住", Start().Get("HOLD")?.Text);
            StopSession(window);
            ClickUi(window.JapanMode);
            ClickUi(window.HongKongMode);
            Assert.Equal(0, Start().Count);
        }
        finally
        {
            if (Equals(window.StartButton.Content, "暂停翻译")) StopSession(window);
            window.Close();
        }
    }, 30);
}

public class TranslationMemoryTests
{
    static readonly ModelEndpoint Endpoint = ModelEndpoint.Resolve(
        Providers.Tencent.Preset(false) with { Credential = Guid.NewGuid() }, false);

    static TranslationMemory.Store Open(TranslationMemory memory, ModelEndpoint? endpoint = null,
        string key = "demo", bool japan = false, string prompt = "Translate", string term = "中路")
    {
        // Recreate the data every time, as when reloading a local language pack.
        var pack = new LanguagePack(new(1, 1, 1, ["a", "b", "c"], [prompt, "b", "c", "d"],
            [["测试", term, "", "mid", "", "ミッド", ""]]));
        var store = new TranslationMemory.Store();
        memory.Attach(store, new ModelClient(endpoint ?? Endpoint, key), new(new Options { JapanMode = japan }, pack));
        return store;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EachDirectionEvictsOneLeastRecentlyUsedEntryAndKeepsRecencyAcrossPause(bool outgoing)
    {
        var memory = new TranslationMemory();
        var first = Open(memory);
        var lane = outgoing ? first.Outgoing : first.Incoming;
        var other = outgoing ? first.Incoming : first.Outgoing;
        var entry = new TranslationMemory.Entry("result", 1, 1, outgoing ? Source.Dictation : Source.Voice);
        for (int i = 0; i < 199; i++) Assert.False(lane.Put($"test {i}", entry));
        Assert.Equal(199, lane.Count);
        Assert.False(lane.Put("test 199", entry));
        Assert.Equal(200, lane.Count);
        Assert.Equal(0, other.Count);
        Assert.Same(entry, lane.Get("test 0"));
        var updated = entry with { Text = "updated" };
        Assert.False(lane.Put(outgoing ? "test 1" : "TEST 1", updated));
        Assert.Equal(200, lane.Count);

        var next = Open(memory);
        var resumed = outgoing ? next.Outgoing : next.Incoming;
        Assert.True(resumed.Put("test 200", entry));
        Assert.Equal(200, resumed.Count);
        Assert.Null(resumed.Get("test 2"));
        Assert.Same(entry, resumed.Get("test 0"));
        Assert.Same(updated, resumed.Get("test 1"));
        Assert.Equal(!outgoing, resumed.Get("TEST 0") != null);
        Assert.Null(resumed.Get("test 0?"));
        Assert.Null(resumed.Get("test  0"));
        // A worker that still references the old lane cannot overwrite or evict new results.
        lane.Put("test 0", updated);
        Assert.Same(entry, resumed.Get("test 0"));
    }

    [Theory]
    [InlineData("model")]
    [InlineData("credential")]
    [InlineData("endpoint")]
    [InlineData("protocol")]
    [InlineData("mode")]
    [InlineData("missing")]
    [InlineData("prompt")]
    [InlineData("term")]
    [InlineData("saved")]
    [InlineData("clear")]
    public void SwitchingScopeDropsBothDirectionsEvenWhenSwitchingBack(string change)
    {
        var memory = new TranslationMemory();
        var initial = Open(memory);
        initial.Incoming.Put("wait", new("等等", 1, 1, Source.Chat));
        initial.Outgoing.Put("等等", new("wait", 2, 1, Source.Dictation));
        var alternate = Endpoint.Profile with { Model = "hy4-flash" };
        if (change == "saved") memory.CheckModel(alternate);
        if (change == "clear") memory.Clear();
        var next = change switch
        {
            "model" => Open(memory, ModelEndpoint.Resolve(alternate, false)),
            "credential" => Open(memory, Endpoint with { Profile = Endpoint.Profile with { Credential = Guid.NewGuid() } }),
            "endpoint" => Open(memory, Endpoint with { Request = new Uri("https://other.invalid/v1/chat/completions") }),
            "protocol" => Open(memory, Endpoint with { Profile = Endpoint.Profile with { Protocol = "other" } }),
            "mode" => Open(memory, japan: true),
            "missing" => Open(memory, key: ""),
            "prompt" => Open(memory, prompt: "Different instruction"),
            "term" => Open(memory, term: "中间"),
            _ => Open(memory)
        };
        Assert.Equal(0, next.Incoming.Count);
        Assert.Equal(0, next.Outgoing.Count);
        var restored = Open(memory);
        Assert.Equal(0, restored.Incoming.Count);
        Assert.Equal(0, restored.Outgoing.Count);
    }

    [Fact]
    public async Task StandaloneTranslatorsAndOtherWindowsStartCold()
    {
        using var api = new OfflineChatStub();
        var memory = new TranslationMemory();
        async Task Query(TranslationMemory? owner)
        {
            var translator = new Translator(api.Services, _ => { }, Assert.Fail, default);
            if (owner != null) translator.UseMemory(owner);
            await translator.ChatAsync(new("队伍", "队友", "wait"), 1);
        }
        await Query(memory);
        await Query(null);
        await Query(new TranslationMemory());
        await Query(memory);
        Assert.Equal(3, api.Prompts.Count);
    }
}

public partial class VoiceTests
{
    [Fact]
    public async Task TranslationMemoryJoinsLeaveRoomForDictationAndAllModelsShareFourPermits()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0, excessive = 0, asr = 0;
        using var http = new HttpClient(new Fake(async (request, data, ct) =>
        {
            if (Interlocked.Increment(ref active) > 4) Interlocked.Increment(ref excessive);
            try
            {
                if (data.TryGetProperty("data_len", out _))
                {
                    int segment = Interlocked.Increment(ref asr);
                    return Transcript(segment == 1 ? "等一下" : "hold here");
                }
                string prompt = data.GetProperty("messages")[0].GetProperty("content").GetString()!;
                if (prompt.EndsWith("等一下")) return Translated("Wait here.");
                await release.Task.WaitAsync(ct);
                return Translated("守这里");
            }
            finally { Interlocked.Decrement(ref active); }
        }));
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        var shown = new System.Collections.Concurrent.ConcurrentQueue<Message>();
        var tx = new Translator(new("test", client: http), shown.Enqueue, Assert.Fail, default);
        var work = Enumerable.Range(0, 4).Select(i =>
            tx.ChatAsync(new("队伍", $"Peer{i}", "hold here"), i)).ToList();
        try
        {
            await tx.DictateAsync(Spoken(), presses.Begin()).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("Wait here", Assert.Single(clipboard.Writes));
            Assert.Equal(1, active);
            for (int i = 0; i < 3; i++)
                work.Add(tx.ChatAsync(new("队伍", "Team", $"new call {i}"), i + 5));
            work.Add(tx.VoiceAsync(Spoken()));
            Assert.Equal(4, active);
            Assert.Equal(1, asr);
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, asr);
        Assert.Equal(0, excessive);
        Assert.Equal(0, active);
        Assert.Equal(7, tx.Stats.Calls); // Two ASR, four incoming MT and one outgoing MT.
        Assert.Equal(9, shown.Count);
    }

    [Fact]
    public async Task TranslationMemoryNeverTransfersPendingTasksOrAcceptsTheirLateResults()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var http = new HttpClient(new Fake(async (_, _, ct) =>
        {
            if (Interlocked.Increment(ref calls) != 1) return Translated("新译文");
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Translated("旧译文");
        }));
        var memory = new TranslationMemory();
        Translator Start()
        {
            var tx = new Translator(new("demo", client: http), _ => { }, Assert.Fail, default);
            tx.UseMemory(memory);
            return tx;
        }

        // Leave the earlier request alive on purpose to exercise ownership even
        // when a late completion races the handoff without help from cancellation.
        var old = Start().IncomingAsync("go mid", Source.Chat, "msg=1", 0, false);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var current = await Start().IncomingAsync("GO MID", Source.Chat, "msg=1", 0, false)
                .WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("新译文", current.Text);
        }
        finally { release.TrySetResult(); }
        Assert.Equal("旧译文", (await old).Text);
        var hit = await Start().IncomingAsync("go mid", Source.Chat, "msg=1", 0, false);
        Assert.Equal("cache", hit.Route);
        Assert.Equal("新译文", hit.Text);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task TranslationMemoryRetainsOnlyFinishedTranslationsAndTheirRequestOrigins()
    {
        var folder = Directory.CreateTempSubdirectory("WayuMemoryLogs-");
        try
        {
            using var writer = new LogWriter(folder.FullName) { Detailed = true };
            var clipboard = new MemoryClipboard();
            var memory = new TranslationMemory();
            int speech = 0, translations = 0;
            using var http = new HttpClient(new Fake((_, data, _) => Task.FromResult(
                data.TryGetProperty("data_len", out _) ? Transcript(++speech == 1 ? "wait here" : "等一下") :
                    Translated(++translations == 1 ? "在这里等" : "Wait a second."))));
            var messages = new List<Message>();
            LiveSession Start(CancellationToken token)
            {
                var live = new LiveSession(new(), new("demo", client: http), messages.Add, _ => { }, Assert.Fail, token)
                    { Log = writer.NewSession() };
                live.Translator.UseMemory(memory);
                return live;
            }

            using var stop = new CancellationTokenSource();
            using var firstPress = new DictationPresses(clipboard, stop.Token);
            var first = Start(stop.Token);
            await first.Translator.VoiceAsync(Spoken());
            await first.Translator.DictateAsync(Spoken(), firstPress.Begin());
            stop.Cancel();
            first.LogStop();

            using var nextPress = new DictationPresses(clipboard, default);
            var next = Start(default);
            await next.Translator.ChatAsync(new("全体", "队友", "WAIT HERE"), 10);
            await next.Translator.DictateAsync(Spoken(), nextPress.Begin());
            next.LogStop();
            Assert.Equal(3, speech);
            Assert.Equal(2, translations);
            Assert.Equal(1, next.Translator.Stats.Calls);
            Assert.Equal(new[] { "Wait a second", "Wait a second" }, clipboard.Writes);
            Assert.Equal(new[] { Source.Voice, Source.Dictation, Source.Chat, Source.Dictation }, messages.Select(m => m.Source));
            Assert.Equal("在这里等", messages[2].Translation);
            var entries = writer.Recent().Where(e => e.Session == next.Log.Session).ToArray();
            Assert.DoesNotContain(entries, e => e.Code is "log.invalid" or "translation.start");
            Assert.Single(entries, e => e.Code == "session.complete" && e.Matches("inPeak=1") &&
                e.Matches("outPeak=1") && e.Matches("inEvicted=0") && e.Matches("outEvicted=0"));
            foreach (var (source, request) in new[] { (Source.Chat, 2), (Source.Dictation, 4) })
            {
                Assert.Single(entries, e => e.Code == "message.ready" && e.Matches($"source={source}") &&
                    e.Matches("route=cache") && e.Matches($"request={request}") && e.Matches($"requestSession={first.Log.Session}"));
                Assert.Single(entries, e => e.Code == "session.source" && e.Matches($"source={source}") &&
                    e.Matches("mt=0") && e.Matches("cached=1") && e.Matches("crossSession=1") &&
                    e.Matches(source == Source.Chat ? "crossSource=1" : "crossSource=0"));
            }
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }
}
