using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using SkiaSharp;

namespace Wayu.Tests;

public sealed class DiagnosticTests : IDisposable
{
    readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("WayuTests-");
    string Latest => Path.Combine(folder.FullName, "wayu.log");

    public void Dispose()
    {
        foreach (var item in folder.GetFiles()) item.Delete();
        folder.Delete();
    }

    [Fact]
    public void RotatesOnlyOwnFilesAndResumesAfterRestart()
    {
        string other = Path.Combine(folder.FullName, "unrelated.log");
        File.WriteAllText(other, "leave this alone");
        using (var writer = new LogWriter(folder.FullName, 360))
        {
            var log = writer.NewSession();
            for (int i = 0; i < 80; ++i) log.Info("test.count", $"number={i}");
        }
        Assert.Equal("leave this alone", File.ReadAllText(other));
        var files = folder.GetFiles("wayu*.log");
        Assert.Equal(5, files.Length);
        Assert.All(files, f => Assert.InRange(f.Length, 1, 360));
        Assert.Contains("number=79", File.ReadAllText(Latest));
        Assert.DoesNotContain(files, f => File.ReadAllText(f.FullName).Contains("number=0\n"));
        using (var writer = new LogWriter(folder.FullName)) writer.NewSession().Info("test.restart");
        Assert.Contains("number=79", File.ReadAllText(Latest));
        Assert.Contains("event=test.restart", File.ReadAllText(Latest));
    }

    [Fact]
    public async Task CanReadCurrentFileWithoutStoppingWriter()
    {
        using var writer = new LogWriter(folder.FullName);
        var log = writer.NewSession();
        log.Info("test.running");
        for (int i = 0; i < 80; i++)
        {
            await Task.Delay(25);
            try
            {
                if (File.ReadAllText(Latest).Contains("event=test.running")) return;
            }
            catch (IOException) { /* First batch not finished yet. */ }
        }
        Assert.Fail("The log did not become readable while the app was running.");
    }

    [Fact]
    public async Task ConcurrentSessionsFlushCompleteLines()
    {
        using (var writer = new LogWriter(folder.FullName))
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(() =>
            {
                var log = writer.NewSession();
                for (int j = 0; j < 80; j++) log.Info("test.message", $"id={i}-{j}");
            })));
        }
        var lines = File.ReadAllLines(Latest);
        Assert.Equal(320, lines.Length);
        Assert.Equal(320, lines.Select(l => l.Split(" id=").Last()).Distinct().Count());
        for (int i = 1; i <= 4; i++)
            Assert.Equal(80, lines.Count(l => l.Contains($" session={i} event=test.message ")));
    }

    [Fact]
    public async Task DiskFailureDoesNotPreventTranslation()
    {
        var notDirectory = Path.Combine(folder.FullName, "file");
        File.WriteAllText(notDirectory, "untouched");
        var result = new List<Message>();
        using (var writer = new LogWriter(notDirectory))
        {
            var log = writer.NewSession();
            var translator = new Translator(new ModelServices(""), result.Add, Assert.Fail, default) { Log = log };
            for (int i = 0; i < 1500; ++i) log.Info("test.write");
            await translator.ChatAsync(new("TEAM", "A", "go B"), 1);
        }
        Assert.Equal("去 B 点", Assert.Single(result).Chinese);
        Assert.Equal("untouched", File.ReadAllText(notDirectory));
    }

    [Fact]
    public void RecentEventsAreBoundedAndMarkersBelongToThisRun()
    {
        using (var writer = new LogWriter(folder.FullName))
        {
            var log = writer.NewSession();
            for (int i = 0; i < LogWriter.HistoryLimit; i++) log.Info("test.count", $"number={i}");
            Assert.Equal(1, writer.Mark());
            writer.NewSession();
            Assert.Equal(2, writer.Mark());
            var entries = writer.Recent();
            Assert.Equal(LogWriter.HistoryLimit, entries.Length);
            Assert.Equal("number=2", entries[0].Fields);
            Assert.All(entries, entry => Assert.Equal(writer.Run, entry.Run));
            Assert.Equal(new[] { 1, 2 }, entries.Where(e => e.Code == "log.marker").Select(e => e.Session));
            Assert.True(entries[^1].Matches("NUMBER=2"));
            Assert.False(entries[18].Matches("number=2"));
            writer.Detailed = true;
        }
        using var next = new LogWriter(folder.FullName);
        Assert.Empty(next.Recent());
        Assert.False(next.Detailed);
        Assert.Equal(1, next.Mark());
        Assert.Equal(0, Assert.Single(next.Recent()).Session);
    }

    [Fact]
    public void InvalidFieldsCannotForgeEventsOrEnterThePreview()
    {
        using (var writer = new LogWriter(folder.FullName))
        {
            var log = writer.NewSession();
            log.Info("test.write", "msg=3\r\nprivate event=session.stop");
            log.Info("private\nlabel");
            log.Warn("test.write", "private chat");
            log.Info("test.write", "key=private");
            log.Info("test.write", "text=private");
            log.Info("test.write", "reason=private");
            log.Info("test.write", "self=private");
            log.Error("test.error", new HttpRequestException("private response"));
            var entries = writer.Recent();
            Assert.Equal(7, entries.Count(e => e.Code == "log.invalid"));
            Assert.DoesNotContain(entries, e => e.ToString().Contains("private"));
        }
        Assert.Equal(8, File.ReadAllLines(Latest).Length);
        Assert.DoesNotContain("private", File.ReadAllText(Latest));
    }

    [Fact]
    public async Task FailedWriteIsVisibleAndLossIsReportedOnRecovery()
    {
        // An exclusive handle prevents appending even as administrator.
        using (var writer = new LogWriter(folder.FullName))
        {
            var log = writer.NewSession();
            using (var busy = new FileStream(Latest, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                log.Info("test.busy");
                for (int i = 0; i < 100 && !writer.Blocked; i++) await Task.Delay(20);
                Assert.True(writer.Blocked);
                Assert.Equal(1, writer.Skipped);
                Assert.Contains(writer.Recent(), e => e.Code == "log.write_failed" && e.Level == "ERROR");
            }
            log.Info("test.recovered");
        }
        var text = File.ReadAllText(Latest);
        Assert.Contains("event=log.skipped count=1", text);
        Assert.Contains("event=test.recovered", text);
        Assert.DoesNotContain("test.busy", text);
    }

    [Fact]
    public async Task MissingTextModelIsIdentifiableWithoutSavingThePath()
    {
        using var writer = new LogWriter(folder.FullName);
        var session = new LiveSession(new(), new(""), _ => Assert.Fail(), _ => { }, Assert.Fail, default)
        {
            Log = writer.NewSession(),
            CreateOcr = () => throw new FileNotFoundException("private model path")
        };
        await Assert.ThrowsAsync<FileNotFoundException>(session.RunAsync);
        var entries = writer.Recent();
        Assert.Contains(entries, e => e.Code == "ocr.load_failed" && e.Matches("type=FileNotFoundException"));
        Assert.DoesNotContain(entries, e => e.ToString().Contains("private") || e.Code == "log.invalid");
    }

    [Fact]
    public void OperationalMetadataIsAcceptedWithoutErrorTextOrSettings()
    {
        using var writer = new LogWriter(folder.FullName) { Detailed = true };
        var log = writer.NewSession();
        log.Info("app.start", $"version={App.DisplayVersion} osBuild=26100");
        log.Info("session.loaded", "ocr=True vad=False ms=92");
        log.Info("capture.geometry", "screen=2560x1440 calibrated=0x0 chat=16,1104,633,324");
        log.Info("calibration.applied", "screen=1280x720 box=8,552,316,162");
        log.Debug("audio.stats", $"input=cable {new VoiceStats(12, 135, 40, 2, 1, 0, 0, null).Fields}");
        log.Debug("caption.history", "expanded=True");
        log.Warn("clipboard.skipped", "msg=3 source=Dictation input=microphone copy=Changed");
        log.Info("message.canceled", "msg=4 source=Dictation input=microphone stage=clipboard");
        log.Error("capture.failed", new System.ComponentModel.Win32Exception(5, "private path"));
        log.Error("connection.failed", new TaskCanceledException("private address"));
        var entries = writer.Recent();
        Assert.Contains(entries, e => e.Matches("native=5") && e.Matches("event=capture.failed"));
        Assert.Contains(entries, e => e.Matches("reason=timeout") && e.Matches("ERROR"));
        Assert.Contains(entries, e => e.Matches("input=cable") && e.Matches("DEBUG"));
        Assert.DoesNotContain(entries, e => e.ToString().Contains("private") || e.Code == "log.invalid");
    }

    [Fact]
    public void ShortTalkPressIsIdentifiableBeforeOrAfterTheRecorderStarts()
    {
        using var writer = new LogWriter(folder.FullName) { Detailed = true };
        var log = writer.NewSession();
        var reason = AudioLane.EndReason(Permit.TooShort);
        log.Info("audio.skipped", $"input=microphone source=Voice reason={reason}");
        log.Info("audio.close", $"input=microphone source=Voice reason={reason} segments=0");
        var entries = writer.Recent();
        Assert.Single(entries, e => e.Code == "audio.skipped" &&
            e.Fields == "input=microphone source=Voice reason=too_short");
        Assert.Single(entries, e => e.Code == "audio.close" &&
            e.Fields == "input=microphone source=Voice reason=too_short segments=0");
        Assert.DoesNotContain(entries, e => e.Code == "log.invalid");
    }

    [Fact]
    public void DictationHotkeysExplainMissedPressesWithoutRecordingKeyCodes()
    {
        using var writer = new LogWriter(folder.FullName) { Detailed = true };
        var log = writer.NewSession();
        bool talk = false;
        var side = new SideButtonState(TalkKey.Mouse4);
        var options = new Options { DictationEnabled = true, SelfVoiceEnabled = true, PushToTalk = 'V' };
        var keys = new MicrophoneKeys(options, k => k == 'V' && talk, side, log);
        side.Update(0x40, Environment.TickCount);
        Assert.Null(keys.Next());
        Assert.Null(keys.Next());
        side.Update(0x80, Environment.TickCount);
        Assert.Null(keys.Next());
        talk = true;
        side.Update(0x40, Environment.TickCount);
        Assert.Null(keys.Next());
        talk = false;
        Assert.Null(keys.Next());
        side.Update(0x80, Environment.TickCount);
        Assert.Null(keys.Next());
        side.Update(0x40, Environment.TickCount);
        Assert.Equal(Source.Dictation, keys.Next());
        var events = writer.Recent().Where(e => e.Session == log.Session).ToArray();
        Assert.Equal(new[] { "hotkey.blocked", "hotkey.blocked", "hotkey.down" }, events.Select(e => e.Code));
        Assert.Equal(new[] { "source=Dictation reason=held", "source=Dictation reason=conflict",
            "source=Dictation raw=True" }, events.Select(e => e.Fields));
    }

    [Fact]
    public void DetailedScansDistinguishReopenedHistoryAndChangedTails()
    {
        using var writer = new LogWriter(folder.FullName);
        var session = new LiveSession(new(), new(""), _ => { }, _ => { }, _ => { }, default)
            { Log = writer.NewSession() };
        var tracker = new ChatTracker();
        var a = new ChatLine("TEAM", "private", "go B");
        var b = a with { Body = "wait" };
        var c = a with { Body = "private content" };
        session.AcceptScan(tracker, 2, [a, b], 1000);
        session.AcceptScan(tracker, 2, [a, b], 1500);
        writer.Detailed = true;
        session.AcceptScan(tracker, 2, [a, b], 2000, 18, false, reused: 12);
        session.AcceptScan(tracker, 2, [a, c], 2500);
        session.AcceptScan(tracker, 2, [a, b], 3000);
        writer.Detailed = false;
        session.AcceptScan(tracker, 2, [a, b], 3500);
        var scans = writer.Recent().Where(e => e.Code == "ocr.scan").ToArray();
        Assert.Equal(4, scans.Length);
        Assert.Equal("DEBUG", scans[1].Level);
        Assert.Contains("trigger=timer boxes=18 rejected=14 reused=12", scans[1].Fields);
        Assert.Contains("align=prefix view=1 skip=1", scans[2].Fields);
        Assert.Contains("align=overlap view=2 skip=2", scans[3].Fields);
        Assert.Equal(3, session.ChatRows);
        Assert.DoesNotContain(scans, e => e.ToString().Contains("private"));
    }

    [Fact]
    public void TranslationModeReportsBlackFramesAndCaptionOutcomes()
    {
        using var writer = new LogWriter(folder.FullName) { Detailed = true };
        var displayed = new List<Message>();
        var session = new LiveSession(new() { ChatNickname = "private" }, new(""), displayed.Add, _ => { }, Assert.Fail, default)
            { Log = writer.NewSession() };
        using var frame = new SKBitmap(64, 48, SKColorType.Bgra8888, SKAlphaType.Opaque);
        frame.Erase(SKColors.Black);
        session.TrackFrame(frame, 500);
        session.TrackFrame(frame, 1000);
        frame.Erase(SKColors.LightBlue);
        session.TrackFrame(frame, 1500);
        session.AcceptScan(new(), 3, ChatParser.Parse(["(TEAM) private: wait", "(TEAM) private: go B", "(TEAM) private: 你好"]), 1500, 4);
        Assert.All(displayed, m => Assert.Equal("我", m.Speaker));
        session.CaptionRendered(displayed[0], 0, true);
        session.CaptionRendered(displayed[1], -1, false);
        session.LogStop();
        var entries = writer.Recent();
        Assert.Single(entries, e => e.Code == "capture.black");
        Assert.Single(entries, e => e.Code == "capture.recovered" && e.Matches("frame=3"));
        Assert.Equal(3, entries.Count(e => e.Code == "message.queued" && e.Matches("scan=1")));
        Assert.Contains(entries, e => e.Code == "caption.render" && e.Matches("slot=-1") && e.Matches("overlay=False") && e.Matches("self=True"));
        var summary = Assert.Single(entries, e => e.Code == "session.stop");
        Assert.Contains("frames=3 stale=0 rendered=1 outside=1", summary.Fields);
        Assert.Contains("asr=0 mt=0 ready=2 ignored=1 failed=0 overflow=0 canceled=0 pending=0", summary.Fields);
        Assert.DoesNotContain(entries, e => e.ToString().Contains("private") || e.Code == "log.invalid");
    }

    sealed class Slow : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task SessionSummarySeparatesQueueOverflowFromCancellation()
    {
        using var writer = new LogWriter(folder.FullName);
        using var stop = new CancellationTokenSource();
        using var http = new HttpClient(new Slow());
        var session = new LiveSession(new(), new("private", client: http), _ => Assert.Fail(), _ => { }, _ => { }, stop.Token)
            { Log = writer.NewSession() };
        var tasks = Enumerable.Range(1, 17).Select(i =>
            session.Translator.ChatAsync(new("Team", "private", "please wait a minute"), i)).ToArray();
        Assert.Contains("overflow=1 canceled=0 pending=16", session.Translator.Summary);
        stop.Cancel();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(3));
        session.LogStop();
        var entries = writer.Recent();
        Assert.Single(entries, e => e.Code == "message.dropped" && e.Matches("pending=16"));
        Assert.Equal(16, entries.Count(e => e.Code == "message.canceled"));
        Assert.DoesNotContain(entries, e => e.Level == "ERROR" || e.ToString().Contains("private"));
        Assert.Contains("asr=0 mt=4 ready=0 ignored=0 failed=0 overflow=1 canceled=16 pending=0", entries[^1].Fields);
    }

    sealed class Stub : HttpMessageHandler
    {
        int request;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token) =>
            Task.FromResult(++request switch
            {
                1 => new HttpResponseMessage { Content = JsonContent.Create(new { choices = new[] { new { message = new { content = "私有译文" } } } }) },
                2 => new HttpResponseMessage { Content = JsonContent.Create(new { output = new { text = "声音原文" } }) },
                3 => new HttpResponseMessage { Content = JsonContent.Create(new { output = new { text = "Tumid." } }) },
                4 => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("private-response") },
                _ => throw new HttpRequestException("private-exception")
            });
    }

    [Fact]
    public async Task TracesRoutesAndHttpFailuresWithoutLoggingIdentitiesOrContent()
    {
        var messages = new List<Message>();
        var warnings = new List<string>();
        byte[] wav = Enumerable.Repeat((byte)75, 3244).ToArray();
        using var http = new HttpClient(new Stub());
        using (var writer = new LogWriter(folder.FullName))
        {
            var t = new Translator(new ModelServices("private-key", client: http), messages.Add, warnings.Add, default)
                { Log = writer.NewSession() };
            foreach (string body in new[] { "go B", "這裡", "秘密 abc", "private chat", "private chat" })
                await t.ChatAsync(new("TEAM", "PrivateSpeaker", body), 1);
            await t.VoiceAsync(new(1, 100, wav));
            await t.VoiceAsync(new(101, 200, wav), own: true);
            await t.ChatAsync(new("TEAM", "PrivateSpeaker", "rate limit"), 2);
            await t.ChatAsync(new("TEAM", "PrivateSpeaker", "network error"), 3);
            Assert.Equal(4, messages.Count);
            Assert.Equal(2, warnings.Count);
            Assert.Contains("asr=2 mt=3 ready=4 ignored=3 failed=2", t.Summary);
            Assert.Contains(writer.Recent(), e => e.Code == "message.ignored" &&
                e.Matches("source=Chat") && e.Matches("reason=chinese"));
            Assert.DoesNotContain(writer.Recent(), e => e.Level == "DEBUG" || e.Code == "log.invalid");
        }
        string text = File.ReadAllText(Latest);
        foreach (string code in new[] { "route=lexicon", "reason=mixed", "route=cloud",
            "route=cache", "route=callout", "event=asr.ok", "input=cable", "input=microphone", "reason=chinese", "stage=translation", "http=429", "type=HttpRequestException" })
            Assert.Contains(code, text);
        foreach (string secret in new[] { "go B", "這裡", "秘密", "private", "私有译文", "声音原文", "rate limit",
            "Tumid", "Two mid", "中路两个", "network error", "Bearer", Convert.ToBase64String(wav)[..20] })
            Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
    }
}
