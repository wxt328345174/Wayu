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
            var scans = log.Recent().Where(e => e.Code == "ocr.scan").ToArray();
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
