using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;

namespace Wayu.Tests;

public sealed class SessionDiagnosticsTests : IDisposable
{
    readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("WayuSessionDiagnostics-");
    public void Dispose()
    {
        foreach (var file in folder.GetFiles()) file.Delete();
        folder.Delete();
    }

    [Fact]
    public void TimingIsBoundedAndUsesNearestRankWithoutAllocatingOnSteadyInput()
    {
        using var writer = new LogWriter(folder.FullName);
        var timing = new SessionDiagnostics.Timing();
        for (int i = 0; i < SessionDiagnostics.Timing.Limit; i++) timing.Add(4100);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i <= SessionDiagnostics.Timing.Limit; i++) timing.Add(i);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        timing.Report(writer.NewSession(), Source.Chat, "queue");
        var entry = Assert.Single(writer.Recent());
        Assert.Equal("session.timing", entry.Code);
        Assert.True(entry.Matches("samples=2048") && entry.Matches("count=4096"));
        Assert.True(entry.Matches("p50Ms=1024") && entry.Matches("p95Ms=1946"));
        Assert.True(entry.Matches("maxMs=4100") && entry.Matches("avgMs=2562"));
    }

    [Fact]
    public async Task StoppedCaptureDoesNotWaitForHttpButFinalReportWaitsForCancellation()
    {
        using var writer = new LogWriter(folder.FullName);
        using var stop = new CancellationTokenSource();
        using var slow = new Held();
        using var http = new HttpClient(slow);
        var live = new LiveSession(new(), new("test", client: http), _ => Assert.Fail(), _ => {}, Assert.Fail, stop.Token)
            { Log = writer.NewSession() };
        var sent = live.Translator.ChatAsync(new("队伍", "Player", "wait here"), Environment.TickCount64);
        await slow.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        stop.Cancel();
        live.LogStop();
        var snapshot = Assert.Single(writer.Recent(), e => e.Code == "session.stop");
        Assert.True(snapshot.Matches("pending=1"));
        Assert.DoesNotContain(writer.Recent(), e => e.Code is "session.scheduler" or "session.complete");
        slow.Release.SetResult();
        await sent.WaitAsync(TimeSpan.FromSeconds(3));
        live.LogStop();
        var events = writer.Recent();
        var scheduler = Assert.Single(events, e => e.Code == "session.scheduler");
        Assert.Equal(scheduler, events[^2]);
        Assert.True(scheduler.Matches("jobs=0") && scheduler.Matches("waiters=0"));
        Assert.True(scheduler.Matches("jobsPeak=1") && scheduler.Matches("waitersPeak=0"));
        Assert.True(scheduler.Matches("modelPeak=1") && scheduler.Matches("allModelPeak=1") &&
            scheduler.Matches("otherModelPeak=0"));
        Assert.Single(events, e => e.Code == "session.timing" && e.Matches("source=Chat") &&
            e.Matches("stage=cancel_exit") && e.Matches("count=1") && e.Matches("samples=1"));
        Assert.DoesNotContain(events, e => e.Matches("stage=queue_worker") || e.Matches("stage=queue_asr"));
        Assert.Single(events, e => e.Code == "session.complete");
        Assert.Equal("session.complete", events[^1].Code);
        Assert.True(events[^1].Matches("pending=0") && events[^1].Matches("canceled=1"));
        Assert.Single(events, e => e.Code == "message.canceled" && e.Matches("reason=pause") && e.Matches("request=1"));
        Assert.DoesNotContain(events, e => e.Code == "log.invalid");
    }

    sealed class Held : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Started.SetResult();
            await Release.Task;
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public void CaptionsDifferentiateHistoryEvictionAndReplySuppression()
    {
        using var writer = new LogWriter(folder.FullName);
        var live = new LiveSession(new(), new(""), _ => {}, _ => {}, Assert.Fail, default) { Log = writer.NewSession() };
        var msg = new Message(1, 1, Source.Chat, "PrivateSpeaker", "test", "测试") { Channel = "全体" };
        live.CaptionRendered(msg, -1, true, inHistory: true);
        live.CaptionRendered(msg with { Id = 2 }, -1, false);
        live.CaptionRendered(msg with { Id = 3, Source = Source.Dictation }, -1, true);
        live.CaptionRendered(msg with { Id = 4, Channel = "ALL" }, 0, false, previewVisible: true);
        var entries = writer.Recent();
        Assert.True(entries[0].Matches("reason=history") && entries[0].Matches("allLabel=True"));
        Assert.True(entries[1].Matches("reason=evicted"));
        Assert.True(entries[2].Matches("reason=history_open"));
        Assert.True(entries[3].Matches("allLabel=False") && entries[3].Matches("previewVisible=True"));
        Assert.DoesNotContain(entries, e => e.Code == "log.invalid" || e.ToString().Contains("PrivateSpeaker"));
    }

    [Theory]
    [InlineData("request=-1")]
    [InlineData("segment=bad")]
    [InlineData("via=deviceName")]
    [InlineData("audioStage=secret")]
    [InlineData("provider=private")]
    [InlineData("reason=raw_error")]
    [InlineData("protocol=https://private")]
    [InlineData("peak=NaN")]
    [InlineData("inputTokens=1.0")]
    [InlineData("previewVisible=1")]
    [InlineData("stage=queue_worker_extra")]
    [InlineData("limit=provider")]
    [InlineData("jobs=-1")]
    [InlineData("waiters=1.5")]
    [InlineData("jobsPeak=NaN")]
    [InlineData("waitersPeak=unknown")]
    [InlineData("modelPeak=-1")]
    [InlineData("allModelPeak=-1")]
    [InlineData("otherModelPeak=-1")]
    [InlineData("overlapPeak=-1")]
    [InlineData("overlapMs=private")]
    [InlineData("jobsDropped=-1")]
    [InlineData("waitersDropped=-1")]
    [InlineData("replyDropped=-1")]
    [InlineData("freeSlots=-1")]
    public void NewFieldsRejectFreeFormValues(string fields)
    {
        var entry = LogEntry.Create("test", 1, "INFO", "session.source", fields, "private");
        Assert.Equal("log.invalid", entry.Code);
        Assert.Equal("", entry.Content);
    }

    [Theory]
    [InlineData("message.dropped", "limit=jobs freeSlots=2")]
    [InlineData("message.dropped", "limit=waiters freeSlots=3")]
    [InlineData("message.dropped", "limit=replies freeSlots=0")]
    [InlineData("correction.deferred", "limit=waiters freeSlots=4")]
    [InlineData("correction.deferred", "limit=models freeSlots=0")]
    public void QueueLimitsAcceptOnlyKnownLabelsAndSlotCounts(string code, string fields)
    {
        var entry = LogEntry.Create("test", 1, "INFO", code, $"reason=queue_full {fields}");
        Assert.Equal(code, entry.Code);
    }
}

public partial class VoiceTests
{
    [Fact]
    public async Task WaitingForReplyRecognitionCountsOnceEvenWhenTheTranslationUsesTheSameSlot()
    {
        var folder = Directory.CreateTempSubdirectory("WayuReplyQueue-");
        try
        {
            using var writer = new LogWriter(folder.FullName);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var http = new HttpClient(new Fake(async (request, payload, ct) =>
            {
                if (payload.TryGetProperty("data_len", out _)) return Transcript("等一下");
                if (payload.GetProperty("messages")[0].GetProperty("content").GetString()!.EndsWith("等一下"))
                    return Translated("Wait here.");
                await release.Task.WaitAsync(ct);
                return Translated("守这里");
            }));
            var live = new LiveSession(new(), new("test", client: http), _ => { }, _ => { }, Assert.Fail, default)
                { Log = writer.NewSession() };
            using var presses = new DictationPresses(new MemoryClipboard(), default);
            var tx = live.Translator;
            var work = Enumerable.Range(0, 4).Select(i =>
                tx.ChatAsync(new("队伍", "Player", $"hold here {i}"), i)).ToList();
            try
            {
                var reply = tx.DictateAsync(Spoken(), presses.Begin());
                work.Add(reply);
                Assert.False(reply.IsCompleted);
                // Force a measurable wait without relying on an exact clock resolution.
                await Task.Delay(20);
            }
            finally { release.TrySetResult(); }
            await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(3));
            live.LogStop();
            var timings = writer.Recent().Where(e => e.Code == "session.timing" && e.Matches("source=Dictation")).ToArray();
            string Maximum(string stage) => Assert.Single(timings, e => e.Matches($"stage={stage}"))
                .Fields.Split(' ').Single(field => field.StartsWith("maxMs="));
            string wait = Maximum("queue_asr");
            Assert.NotEqual("maxMs=0", wait);
            Assert.Equal(wait, Maximum("queue"));
            Assert.Equal(wait, Maximum("queue_cloud"));
            Assert.Equal("maxMs=0", Maximum("queue_translation"));
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionDiagnosticsFollowBothInputsThroughActualGatingAndMockServices(bool detailed)
    {
        var folder = Directory.CreateTempSubdirectory("WayuVoicePipeline-");
        try
        {
            using var writer = new LogWriter(folder.FullName) { Detailed = detailed };
            using var http = new HttpClient(new Fake((_, payload, _) =>
            {
                if (payload.TryGetProperty("data_len", out var size))
                    return Task.FromResult(Transcript(size.GetInt32() > 240 * 32 ? "go mid" : "等我一下"));
                return Task.FromResult(Translated("Wait for me."));
            }));
            var clipboard = new MemoryClipboard { Busy = 1 };
            using var presses = new DictationPresses(clipboard, default);
            var request = presses.Begin(7);
            var shown = new System.Collections.Concurrent.ConcurrentQueue<Message>();
            var live = new LiveSession(new(), new("offline", client: http), shown.Enqueue, _ => {}, Assert.Fail, default)
                { Log = writer.NewSession() };
            List<Task> work = [];
            var voice = new VoiceGate(new Marker(), clip => work.Add(live.SubmitSegment(clip, null, default)),
                () => Permit.Capture, counter: new(), detailed: detailed);
            var state = Permit.Capture;
            var mic = new VoiceGate(new Marker(), clip => work.Add(live.SubmitSegment(clip, request, default)),
                () => state, onRelease: true, counter: new(), press: request.Press, detailed: detailed);
            voice.Samples(MemoryMarshal.AsBytes(Sound(320).AsSpan()), 0, 0, 0);
            voice.Samples(new byte[416 * 32], 0, 0, 0);
            mic.Samples(MemoryMarshal.AsBytes(Sound(192).AsSpan()), 0, 0, 0);
            state = Permit.Released;
            mic.Poll();
            Assert.Equal(2, work.Count);
            await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, shown.Count);
            foreach (var msg in shown) live.CaptionRendered(msg, 0, true);
            live.LogStop();
            var events = writer.Recent();
            Assert.DoesNotContain(events, e => e.Code == "log.invalid" || e.Level == "ERROR" || e.ToString().Contains("offline"));
            Assert.Equal(4, events.Count(e => e.Code == "http.start"));
            Assert.Single(events, e => e.Code == "session.stop" && e.Matches("cableSegments=1") && e.Matches("micSegments=1"));
            Assert.Single(events, e => e.Code == "clipboard.copied" && e.Matches("press=7") && e.Matches("attempts=2"));
            Assert.Single(events, e => e.Code == "session.complete" && e.Matches("httpSent=4") && e.Matches("pending=0"));
            foreach (string source in new[] { "Voice", "Dictation" })
            {
                var lane = events.Where(e => e.Matches($"source={source}")).ToArray();
                var start = Assert.Single(lane, e => e.Code == "audio.segment");
                Assert.True(start.Matches("segment=1") && start.Matches(source == "Voice" ? "reason=silence" : "reason=released"));
                if (source == "Voice") Assert.True(start.Matches("trimMs=356") && start.Matches("audioMs=380"));
                Assert.Single(lane, e => e.Code == "asr.start" && e.Matches("segment=1"));
                var message = Assert.Single(shown, m => m.Source.ToString() == source);
                Assert.Single(lane, e => e.Code == "message.ready" && e.Matches($"msg={message.Id}") &&
                    e.Matches("segment=1") && (source == "Voice" || e.Matches("press=7")));
                Assert.Single(lane, e => e.Code == "caption.render" && e.Matches("segment=1") &&
                    e.Matches(source == "Voice" ? "input=cable" : "press=7"));
                foreach (string stage in new[] { "queue_worker", "queue_asr", "queue_translation", "language", "end_to_end" })
                {
                    var timing = Assert.Single(lane, e => e.Code == "session.timing" && e.Matches($"stage={stage}"));
                    Assert.True(timing.Matches("count=1") && timing.Matches("samples=1"));
                    if (source == "Dictation" && stage == "queue_translation") Assert.True(timing.Matches("maxMs=0"));
                }
                Assert.DoesNotContain(lane, e => e.Matches("stage=cancel_exit"));
                Assert.Single(lane, e => e.Code == "session.source" && e.Matches("asr=1") && e.Matches("mt=1") && e.Matches("rendered=1"));
            }
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }

    [Fact]
    public async Task SessionDiagnosticsKeepSegmentsCanceledBeforeMessageAssignment()
    {
        var folder = Directory.CreateTempSubdirectory("WayuEarlyCancel-");
        try
        {
            using var writer = new LogWriter(folder.FullName);
            using var stop = new CancellationTokenSource();
            using var presses = new DictationPresses(new MemoryClipboard(), stop.Token);
            var first = presses.Begin();
            var second = presses.Begin();
            var live = new LiveSession(new(), new(""), _ => Assert.Fail(), _ => {}, Assert.Fail, stop.Token)
                { Log = writer.NewSession() };
            await live.SubmitSegment(Spoken() with { Press = 1, Segment = 1 }, first, stop.Token);
            stop.Cancel();
            var pending = live.SubmitSegment(Spoken() with { Press = 2, Segment = 2 }, second, stop.Token);
            live.LogStop();
            await pending;
            var entries = writer.Recent();
            Assert.Equal(2, entries.Count(e => e.Code == "audio.segment"));
            Assert.Single(entries, e => e.Code == "segment.canceled" && e.Matches("press=1") && e.Matches("reason=new_press"));
            Assert.Single(entries, e => e.Code == "segment.canceled" && e.Matches("press=2") && e.Matches("reason=pause"));
            Assert.Single(entries, e => e.Code == "session.source" && e.Matches("source=Dictation") && e.Matches("canceled=2"));
            var timing = Assert.Single(entries, e => e.Code == "session.timing");
            Assert.True(timing.Matches("source=Dictation") && timing.Matches("stage=queue_worker") &&
                timing.Matches("count=2") && timing.Matches("samples=2"));
            Assert.Equal("session.complete", entries[^1].Code);
            Assert.DoesNotContain(entries, e => e.Code is "asr.start" or "log.invalid");
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }
}
