using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using SkiaSharp;
using Vortice.DXGI;
using Xunit.Abstractions;

namespace Wayu.Tests;

public class CaptureChatTests(ITestOutputHelper output)
{
    [Fact]
    public void DxgiDuplicationPrefersExtendedFormatsAndFallsBackToLegacy()
    {
        int legacyCalls = 0;
        var extended = DxgiCapture.CreateDuplicationWithFallback(
            () => "ext",
            () => { legacyCalls++; return "legacy"; });
        Assert.Equal("ext", extended);
        Assert.Equal(0, legacyCalls);

        var fromNull = DxgiCapture.CreateDuplicationWithFallback(
            () => (string?)null,
            () => { legacyCalls++; return "legacy-null"; });
        Assert.Equal("legacy-null", fromNull);
        Assert.Equal(1, legacyCalls);

        var fromError = DxgiCapture.CreateDuplicationWithFallback<string>(
            () => throw new NotSupportedException("DuplicateOutput1 unavailable"),
            () => { legacyCalls++; return "legacy-err"; });
        Assert.Equal("legacy-err", fromError);
        Assert.Equal(2, legacyCalls);

        Assert.Throws<InvalidOperationException>(() =>
            DxgiCapture.CreateDuplicationWithFallback<string>(
                () => throw new NotSupportedException("ext failed"),
                () => throw new InvalidOperationException("legacy failed")));
    }

    [Fact]
    public void DxgiFrameClassificationSkipsPointerOnlyUpdatesAndMapsErrors()
    {
        Assert.False(DxgiCapture.HasDesktopImageUpdate(default));
        Assert.True(DxgiCapture.HasDesktopImageUpdate(new OutduplFrameInfo { LastPresentTime = 1 }));
        Assert.True(DxgiCapture.HasDesktopImageUpdate(new OutduplFrameInfo { AccumulatedFrames = 2 }));

        Assert.Null(DxgiCapture.ClassifyAcquireResult(SharpGen.Runtime.Result.Ok));
        Assert.Equal("timeout", DxgiCapture.ClassifyAcquireResult(ResultCode.WaitTimeout));
        Assert.Equal("access_lost", DxgiCapture.ClassifyAcquireResult(ResultCode.AccessLost));
        Assert.Equal("access_lost", DxgiCapture.ClassifyAcquireResult(ResultCode.SessionDisconnected));
        Assert.Equal("device_lost", DxgiCapture.ClassifyAcquireResult(ResultCode.DeviceRemoved));
        Assert.Equal("device_lost", DxgiCapture.ClassifyAcquireResult(ResultCode.DeviceReset));
        Assert.Equal("device_lost", DxgiCapture.ClassifyAcquireResult(ResultCode.DeviceHung));
        Assert.Equal("frame_failed", DxgiCapture.ClassifyAcquireResult(ResultCode.InvalidCall));
    }

    [Fact]
    public async Task DisablingTextAvoidsScreenCaptureAndLocalOcr()
    {
        using var stop = new CancellationTokenSource();
        var audioStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int screen = 0, capture = 0, ocr = 0;
        var session = new LiveSession(new() { TextEnabled = false, TeamVoiceEnabled = true },
            new(""), _ => Assert.Fail(), _ => { }, Assert.Fail, stop.Token)
        {
            FindScreen = _ => { screen++; return null; },
            OpenCapture = (_, _) => { capture++; throw new InvalidOperationException(); },
            CreateOcr = () => { ocr++; throw new InvalidOperationException(); },
            RunAudio = (_, token) =>
            {
                audioStarted.SetResult();
                return Task.Delay(Timeout.Infinite, token);
            }
        };
        var running = session.RunAsync();
        try { await audioStarted.Task.WaitAsync(TimeSpan.FromSeconds(8)); }
        finally
        {
            stop.Cancel();
            try { await running; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        Assert.Equal((0, 0, 0, 0), (screen, capture, ocr, session.Scans));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void VoicePreparationSkipsDisabledChatAndDoesNotRecord(bool japan, bool text)
    {
        var options = new Options { JapanMode = japan, TextEnabled = text, DictationEnabled = true };
        var session = new LiveSession(options, new(""), _ => Assert.Fail(), Assert.Fail, Assert.Fail, default)
        {
            CreateOcr = () => throw new InvalidOperationException(),
            FindScreen = _ => throw new InvalidOperationException(),
            OpenCapture = (_, _) => throw new InvalidOperationException(),
            RunAudio = (_, _) => throw new InvalidOperationException()
        };
        using var prepared = session.PrepareInputs();
        Assert.NotNull(prepared.Voice);
        Assert.Null(prepared.Ocr);
        Assert.Null(prepared.Feed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparationOnlyOpensInputsAndRunRechecksGeometryBeforeFirstRead(bool moved)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var screen = new CaptureScreen("fixture", 0, 0, 1920, 1080);
        List<CaptureScreen> opened = [], read = [], closed = [];
        List<string> states = [];
        int vad = 0, ocr = 0, lanes = 0;
        var session = new LiveSession(new() { TeamVoiceEnabled = true }, new(""), _ => Assert.Fail(),
            states.Add, Assert.Fail, stop.Token)
        {
            CreateVoice = () => { vad++; return new(); },
            CreateOcr = () => { ocr++; return new((_, _) => throw new InvalidOperationException()); },
            FindScreen = _ => screen,
            OpenCapture = (selected, area) =>
            {
                Assert.Equal(Options.ChatPreset(selected.Width, selected.Height), area);
                opened.Add(selected);
                return new SyntheticCaptureFeed(() => { read.Add(selected); stop.Cancel(); return null; },
                    () => closed.Add(selected));
            },
            RunAudio = (_, token) => { lanes++; return Task.Delay(Timeout.Infinite, token); }
        };
        using (var prepared = session.PrepareInputs())
        {
            Assert.Equal((1, 1, 0), (vad, ocr, lanes));
            Assert.Equal(screen, Assert.Single(opened));
            Assert.Empty(read);
            Assert.Empty(states);
            if (moved) screen = screen with { X = -1920 };
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.RunAsync(prepared));
        }
        Assert.Equal((1, 1, 1), (vad, ocr, lanes));
        Assert.Equal(moved ? 2 : 1, opened.Count);
        Assert.Equal(screen, Assert.Single(read));
        Assert.Equal(opened, closed);
        Assert.Contains("文字与语音翻译中", states);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AbandonedPreparationReleasesFeedWithoutReading(bool cancelDuringOpen)
    {
        using var stop = new CancellationTokenSource();
        int reads = 0, closes = 0;
        var session = new LiveSession(new(), new(""), _ => Assert.Fail(), Assert.Fail, Assert.Fail, stop.Token)
        {
            CreateVoice = () => throw new InvalidOperationException(),
            CreateOcr = () => new((_, _) => throw new InvalidOperationException()),
            FindScreen = _ => new("fixture", 0, 0, 1920, 1080),
            OpenCapture = (_, _) =>
            {
                if (cancelDuringOpen) stop.Cancel();
                return new SyntheticCaptureFeed(() => { reads++; return null; }, () => closes++);
            }
        };
        if (cancelDuringOpen) Assert.Throws<OperationCanceledException>(() => session.PrepareInputs());
        else session.PrepareInputs().Dispose();
        Assert.Equal((0, 1), (reads, closes));
    }

    [Theory]
    [InlineData("vad", "语音模型", "vad.load_failed")]
    [InlineData("ocr", "文字模型", "ocr.load_failed")]
    [InlineData("missing", "显示器", "capture.failed")]
    [InlineData("size", "恢复预设", "capture.mismatch")]
    [InlineData("dxgi", "屏幕采集", "capture.failed")]
    public void BrokenSelectedInputsBlockPreparationWithoutLeakingDetails(string failure, string hint, string code)
    {
        var folder = Directory.CreateTempSubdirectory("WayuPrepare-");
        try
        {
            using var log = new LogWriter(folder.FullName);
            var options = new Options { TeamVoiceEnabled = failure is "vad" or "ocr" };
            options.Apply(new(10, 10, 400, 200), 1920, 1080, "private-device");
            var session = new LiveSession(options, new(""), _ => Assert.Fail(), Assert.Fail, Assert.Fail, default)
            {
                Log = log.NewSession(),
                CreateVoice = () => failure == "vad" ? throw new FileNotFoundException("private-vad") : new(),
                CreateOcr = () => failure == "ocr" ? throw new FileNotFoundException("private-ocr") :
                    new((_, _) => throw new InvalidOperationException()),
                FindScreen = device => failure == "missing" ? null : new(device, 0, 0, failure == "size" ? 1280 : 1920, 1080),
                OpenCapture = (_, _) => throw new CaptureUnavailableException("initialize_failed", new Exception("private-device")),
                RunAudio = (_, _) => throw new InvalidOperationException()
            };
            var problem = Assert.Throws<LiveSession.InputException>(() => session.PrepareInputs());
            Assert.Equal(failure != "vad", problem.Chat);
            Assert.Contains(hint, problem.Message);
            Assert.DoesNotContain("private", problem.Message);
            Assert.Contains(log.Recent(), entry => entry.Code == code);
            Assert.DoesNotContain(log.Recent(), entry => entry.Code == "log.invalid" || entry.ToString().Contains("private"));
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }

    sealed class Responses : HttpMessageHandler
    {
        public ConcurrentQueue<string> Prompts { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var data = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token));
            Prompts.Enqueue(data.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!);
            return new() { Content = JsonContent.Create(new { choices = new[] { new { message = new { content = "模拟译文" } } } }) };
        }
    }

    static SKBitmap ChatFrame(bool draft, bool sent, bool expanded = false)
    {
        var frame = new SKBitmap(500, 220, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(frame);
        canvas.Clear(SKColor.Parse("#172b39"));
        using var face = SKTypeface.FromFamilyName("Microsoft YaHei UI");
        using var font = new SKFont(face, 22);
        using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        void Text(string text, float x, float y, string color)
        {
            paint.Color = SKColor.Parse(color);
            canvas.DrawText(text, x, y, SKTextAlign.Left, font, paint);
        }
        if (expanded) Text("（隊伍）蘇法: 222", 14, 30, "#FFFFFF");
        Text("（隊伍）蘇法: 111", 14, 65, "#FFFFFF");
        if (draft)
        {
            Text("隊伍：", 14, 105, "#9AC6DA");
            // Human-written draft contains a colon and white continuation-like text.
            Text("wait: draft", 94, 105, "#FFFFFF");
            Text("draft continuation", 14, 135, "#FFFFFF");
        }
        if (sent) Text("（隊伍）我: wait", 14, 105, "#FFFFFF");
        return frame;
    }

    [Fact]
    public async Task ContinuousSamplesKeepVoiceAndRejectDraftsEvenAcrossNoFrameAndReopen()
    {
        var screen = new CaptureScreen("fixture", -1920, -800, 1920, 1080);
        var box = new Region(200, 100, 500, 220);
        var options = new Options { TextEnabled = true, TeamVoiceEnabled = true, ChatChineseFilter = false };
        options.Apply(box, screen.Width, screen.Height, screen.Device);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var handler = new Responses();
        using var http = new HttpClient(handler);
        ConcurrentQueue<Message> subtitles = new();
        ConcurrentQueue<string> warnings = new();
        var folder = Directory.CreateTempSubdirectory("WayuCaptureFixture-");
        int visits = 0, audioPolls = 0, opens = 0, closes = 0;
        try
        {
            using var log = new LogWriter(folder.FullName) { Detailed = true };
            var session = new LiveSession(options, new("test-key", client: http), subtitles.Enqueue,
                _ => { }, warnings.Enqueue, stop.Token)
            {
                Log = log.NewSession(),
                FindScreen = _ => screen,
                OpenCapture = (actual, region) =>
                {
                    Assert.Equal((screen, box), (actual, region));
                    opens++;
                    return new SyntheticCaptureFeed(() => ++visits switch
                    {
                        1 => ChatFrame(false, false),
                        2 => ChatFrame(true, false),
                        3 or 4 => null,
                        5 => ChatFrame(false, true),
                        6 => ChatFrame(false, true, expanded: true),
                        _ => Finish()
                    }, () => closes++);
                },
                RunAudio = async (_, token) =>
                {
                    while (!token.IsCancellationRequested)
                    {
                        Interlocked.Increment(ref audioPolls);
                        await Task.Delay(40, token);
                    }
                }
            };
            SKBitmap? Finish() { stop.Cancel(); return null; }
            try { await session.RunAsync(); } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            await WaitForSubtitle(subtitles, 2);
            session.LogStop();
            var scans = log.Recent().Where(e => e.Code == "ocr.scan").ToArray();
            var summary = Assert.Single(log.Recent(), e => e.Code == "session.stop");
            Assert.Equal(scans.Sum(e => Value(e, "reused")), Value(summary, "ocrReused"));
            Assert.Equal(scans.Sum(e => Value(e, "inferred")), Value(summary, "ocrInferred"));
            Assert.Equal(scans.Sum(e => Value(e, "colored")), Value(summary, "ocrColored"));
            Assert.Equal(0, Value(summary, "ocrRetries"));
            int registrations = log.Recent().Where(e => e.Code == "ocr.scan" ||
                e.Code == "ocr.confirm" && !e.Matches("confirm=repeat")).Sum(e => Value(e, "registered"));
            output.WriteLine($"sample polls={visits} delivered frames=4 readback bytes={4 * box.Width * box.Height * 4}; " +
                $"OCR scans={session.Scans}; registrations={registrations}; " +
                $"mock MT={handler.Prompts.Count}; subtitles={subtitles.Count}; audio ticks={audioPolls}");
            Assert.Equal((7, 1, 1), (visits, opens, closes));
            Assert.Equal(4, session.Scans);
            Assert.Equal(session.Scans, scans.Length);
            Assert.Equal(2, registrations);
            Assert.Equal(2, session.ChatRows);
            Assert.True(audioPolls > 8);
            Assert.Empty(warnings);
            Assert.Equal(new[] { "111", "WAIT" }, subtitles.Select(m => Language.Fingerprint(m.Original)));
            Assert.True(subtitles.Last().FromSelf);
            Assert.Contains("wait", Assert.Single(handler.Prompts), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(handler.Prompts, text => text.Contains("draft", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }

    static SKBitmap SimpleChatFrame(string line)
    {
        var frame = new SKBitmap(500, 120, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(frame);
        canvas.Clear(SKColor.Parse("#172b39"));
        using var face = SKTypeface.FromFamilyName("Microsoft YaHei UI");
        using var font = new SKFont(face, 22);
        using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        canvas.DrawText(line, 14, 48, SKTextAlign.Left, font, paint);
        return frame;
    }

    [Fact]
    public async Task SingleFrameOcrTransientIsSuppressedWithoutPollutingHistory()
    {
        var screen = new CaptureScreen("fixture", -1920, -800, 1920, 1080);
        var box = new Region(200, 100, 500, 120);
        var options = new Options { TextEnabled = true, TeamVoiceEnabled = false };
        options.Apply(box, screen.Width, screen.Height, screen.Device);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var handler = new Responses();
        using var http = new HttpClient(handler);
        ConcurrentQueue<Message> subtitles = new();
        ConcurrentQueue<string> warnings = new();
        var folder = Directory.CreateTempSubdirectory("WayuTransientFixture-");
        int visits = 0;
        try
        {
            using var log = new LogWriter(folder.FullName) { Detailed = true };
            var session = new LiveSession(options, new("test-key", client: http), subtitles.Enqueue,
                _ => { }, warnings.Enqueue, stop.Token)
            {
                Log = log.NewSession(),
                FindScreen = _ => screen,
                OpenCapture = (_, _) => new SyntheticCaptureFeed(() => ++visits switch
                {
                    1 => SimpleChatFrame("（隊伍）蘇法: glitch"),
                    2 => SimpleChatFrame("（隊伍）蘇法: ready"),
                    3 => SimpleChatFrame("（隊伍）蘇法: ready"),
                    4 => SimpleChatFrame("（隊伍）蘇法: flash noise"),
                    5 => SimpleChatFrame("（隊伍）蘇法: ready"),
                    _ => Finish()
                }, () => { })
            };
            SKBitmap? Finish() { stop.Cancel(); return null; }
            try { await session.RunAsync(); } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            await WaitForSubtitle(subtitles, 1);
            var scans = log.Recent().Where(e => e.Code == "ocr.scan").ToArray();
            Assert.Equal(4, session.Scans);
            Assert.Contains(scans, e => e.Matches("align=pending"));
            Assert.Equal(session.Scans, scans.Length);
            Assert.Single(log.Recent(), e => e.Code == "ocr.confirm" && e.Matches("confirm=idle") && e.Matches("scan=2"));
            Assert.Contains(log.Recent(), e => e.Code == "ocr.discard" && e.Matches("reason=replaced") && e.Matches("scan=1"));
            Assert.Contains(log.Recent(), e => e.Code == "ocr.discard" && e.Matches("reason=unconfirmed") && e.Matches("scan=3"));
            Assert.DoesNotContain(log.Recent(), e => e.Code == "log.invalid");
            Assert.Equal(1, session.ChatRows);
            Assert.Equal("ready", Language.Fingerprint(Assert.Single(subtitles).Original).ToLowerInvariant());
            Assert.Single(handler.Prompts);
            Assert.Empty(warnings);
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }

    [Fact]
    public async Task QuietDisplayConfirmsPendingTailWithZeroExtraOcr()
    {
        var screen = new CaptureScreen("fixture", -1920, -800, 1920, 1080);
        var box = new Region(200, 100, 500, 120);
        var options = new Options { TextEnabled = true, TeamVoiceEnabled = false };
        options.Apply(box, screen.Width, screen.Height, screen.Device);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var handler = new Responses();
        using var http = new HttpClient(handler);
        ConcurrentQueue<Message> subtitles = new();
        ConcurrentQueue<string> warnings = new();
        var folder = Directory.CreateTempSubdirectory("WayuQuietFixture-");
        int visits = 0;
        try
        {
            using var log = new LogWriter(folder.FullName) { Detailed = true };
            var session = new LiveSession(options, new("test-key", client: http), subtitles.Enqueue,
                _ => { }, warnings.Enqueue, stop.Token)
            {
                Log = log.NewSession(),
                FindScreen = _ => screen,
                OpenCapture = (_, _) => new SyntheticCaptureFeed(() => ++visits switch
                {
                    1 => SimpleChatFrame("（隊伍）蘇法: go mid"),
                    2 or 3 or 4 => null,
                    _ => Finish()
                }, () => { })
            };
            SKBitmap? Finish() { stop.Cancel(); return null; }
            try { await session.RunAsync(); } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            await WaitForSubtitle(subtitles, 1);
            var scans = log.Recent().Where(e => e.Code == "ocr.scan").ToArray();
            Assert.Equal(1, session.Scans);
            Assert.True(Assert.Single(scans).Matches("align=pending"));
            var confirmation = Assert.Single(log.Recent(), e => e.Code == "ocr.confirm");
            Assert.True(confirmation.Matches("confirm=idle") && confirmation.Matches("scan=1"));
            Assert.True(confirmation.Matches("new=1") && confirmation.Matches("registered=1"));
            Assert.True(Value(confirmation, "ageMs") >= 180);
            Assert.DoesNotContain("inferred=", confirmation.Fields);
            Assert.DoesNotContain("trigger=", confirmation.Fields);
            Assert.Equal(1, session.ChatRows);
            Assert.Equal("GOMID", Language.Fingerprint(Assert.Single(subtitles).Original));
            Assert.Single(handler.Prompts);
            Assert.Empty(warnings);
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }

    [Fact]
    public void SessionTotalsIncludeQuietScansAndExtraReviewPasses()
    {
        var folder = Directory.CreateTempSubdirectory("WayuOcrCounters-");
        try
        {
            using var log = new LogWriter(folder.FullName) { Detailed = false };
            var session = new LiveSession(new(), new(""), _ => Assert.Fail(), _ => { }, Assert.Fail, default)
                { Log = log.NewSession() };
            var tracker = new ChatTracker();
            LiveSession.PendingChat? pending = null;
            OcrRow[] rows = [new("", Ink: new(ChatHeader.Broadcast)), new("")];
            var parsed = ChatParser.Parse(rows);
            session.ProcessChatScan(tracker, ref pending, new(rows, 2, 0, 2, 1, 1, OcrReview.Failed), parsed, 100, true);
            session.ProcessChatScan(tracker, ref pending, new(rows, 2, 1, 0, 1, 1), parsed, 320, true);
            session.LogStop();
            var entries = log.Recent();
            Assert.Single(entries, e => e.Code == "ocr.scan");
            var summary = Assert.Single(entries, e => e.Code == "session.stop");
            Assert.Equal(1, Value(summary, "ocrReused"));
            Assert.Equal(2, Value(summary, "ocrInferred"));
            Assert.Equal(2, Value(summary, "ocrColored"));
            Assert.Equal(0, Value(summary, "ocrRetries"));
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }

    [Theory]
    [InlineData("idle", "", 0)]
    [InlineData("same", "222", 1)]
    [InlineData("late", "222", 1)]
    [InlineData("append", "111,222", 1)]
    [InlineData("twice", "", 1)]
    [InlineData("reconnect", "222", 0)]
    [InlineData("cancel", "", 0)]
    public async Task FailedChangedFrameCannotConfirmOldTailAndRetriesOnlyOnRealFrames(
        string scenario, string expected, int retries)
    {
        var screen = new CaptureScreen("fixture", 0, 0, 1920, 1080);
        var options = new Options { TextEnabled = true, TeamVoiceEnabled = false, ChatChineseFilter = false };
        options.Apply(new(200, 100, 500, scenario == "append" ? 220 : 120), screen.Width, screen.Height, screen.Device);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var handler = new Responses();
        using var http = new HttpClient(handler);
        ConcurrentQueue<Message> subtitles = new();
        int polls = 0, calls = 0, opens = 0;
        bool disconnected = false;
        var folder = Directory.CreateTempSubdirectory("WayuOcrRetry-");
        try
        {
            using var log = new LogWriter(folder.FullName) { Detailed = true };
            var session = new LiveSession(options, new("test-key", client: http), subtitles.Enqueue,
                _ => { }, _ => { }, stop.Token)
            {
                Log = log.NewSession(),
                FindScreen = _ =>
                {
                    if (scenario != "reconnect" || polls != 2 || disconnected) return screen;
                    disconnected = true;
                    return null;
                },
                OpenCapture = (_, _) =>
                {
                    opens++;
                    return new SyntheticCaptureFeed(NextFrame, () => { });
                },
                CreateOcr = () => new((_, _) => ++calls switch
                {
                    1 => new("（隊伍）蘇法: 111"),
                    2 => throw new InvalidOperationException(),
                    3 when scenario == "twice" => throw new InvalidOperationException(),
                    _ => new("（隊伍）蘇法: 222")
                })
            };

            SKBitmap? NextFrame()
            {
                polls++;
                if (polls == 3 && scenario == "cancel") stop.Cancel();
                if (polls == 6) { stop.Cancel(); return null; }
                if (polls > 2 && (scenario == "idle" || scenario == "late" && polls == 3)) return null;
                if (scenario == "append") return ChatFrame(false, polls > 1);
                return SimpleChatFrame(polls == 1 ? "（隊伍）蘇法: 111" : "（隊伍）蘇法: 222");
            }

            try { await session.RunAsync(); } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            session.LogStop();
            var entries = log.Recent();
            var summary = Assert.Single(entries, e => e.Code == "session.stop");
            Assert.Equal(scenario == "reconnect" ? 2 : 1, opens);
            Assert.Equal(scenario is "idle" or "cancel" ? 2 : 3, calls);
            Assert.Equal(scenario == "twice" ? 2 : 1, Value(summary, "ocrErrors"));
            Assert.Equal(retries, Value(summary, "ocrRetries"));
            Assert.Equal(scenario == "twice" ? 0 : retries,
                entries.Count(e => e.Code == "ocr.scan" && e.Matches("trigger=retry")));
            Assert.Equal(expected, string.Join(",", subtitles.Select(m => m.Original)));
            Assert.Equal(scenario == "append" ? 1 : 0, Value(summary, "ocrReused"));
            Assert.Equal(session.Scans, Value(summary, "ocrInferred"));
            Assert.Empty(handler.Prompts);
            Assert.DoesNotContain(entries, e => e.Code == "log.invalid");
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }

    static int Value(LogEntry e, string key) => int.Parse(e.Fields.Split(' ').Single(token =>
        token.StartsWith(key + "=", StringComparison.Ordinal))[(key.Length + 1)..]);

    static async Task WaitForSubtitle(ConcurrentQueue<Message> subtitles, int count)
    {
        for (int i = 0; i < 100 && subtitles.Count < count; i++) await Task.Delay(15);
    }
}

internal sealed class SyntheticCaptureFeed(Func<SKBitmap?> next, Action close) : ICaptureFeed
{
    public SKBitmap? Read() => next();
    public void Dispose() => close();
}
