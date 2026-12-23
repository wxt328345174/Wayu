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
    public async Task ChineseFilterRecordsTheDecisionAndSkipWithoutPublishingChatText()
    {
        using var writer = new LogWriter(folder.FullName);
        var tx = new Translator(new(""), _ => Assert.Fail(), Assert.Fail, default) { Log = writer.NewSession() };
        await tx.ChatAsync(new("队伍", "测试队员", "先别 peek"), 10);
        var entries = writer.Recent();
        Assert.Contains(entries, e => e.Code == "language.decision" && e.Matches("reason=minority"));
        Assert.Contains(entries, e => e.Code == "message.ignored" && e.Matches("reason=filtered"));
        Assert.DoesNotContain(entries, e => e.Code is "log.invalid" or "message.ready" || e.ToString().Contains("先别"));
        Assert.Equal(0, tx.Stats.Calls);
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
        Assert.Equal(6, files.Length);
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
            using var api = new OfflineChatStub();
            var translator = new Translator(api.Services, result.Add, Assert.Fail, default) { Log = log };
            for (int i = 0; i < 1500; ++i) log.Info("test.write");
            await translator.ChatAsync(new("队伍", "A", "go B"), 1);
        }
        Assert.Equal(OfflineChatStub.Translation, Assert.Single(result).Chinese);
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
        log.Info("app.start", $"version={App.DisplayVersion} osBuild=26100 build={App.BuildId}");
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
    public void ReleasedDictationIsIdentifiableBeforeOrAfterTheRecorderStarts()
    {
        using var writer = new LogWriter(folder.FullName) { Detailed = true };
        var log = writer.NewSession();
        var reason = AudioLane.EndReason(Permit.Released);
        log.Info("audio.skipped", $"input=microphone source=Dictation reason={reason}");
        log.Info("audio.close", $"input=microphone source=Dictation reason={reason} segments=0");
        var entries = writer.Recent();
        Assert.Single(entries, e => e.Code == "audio.skipped" &&
            e.Fields == "input=microphone source=Dictation reason=released");
        Assert.Single(entries, e => e.Code == "audio.close" &&
            e.Fields == "input=microphone source=Dictation reason=released segments=0");
        Assert.DoesNotContain(entries, e => e.Code == "log.invalid");
    }

    [Fact]
    public void DictationHotkeysExplainMissedPressesWithoutRecordingKeyCodes()
    {
        using var writer = new LogWriter(folder.FullName) { Detailed = true };
        var log = writer.NewSession();
        var side = new SideButtonState(TalkKey.Mouse4);
        var options = new Options { DictationEnabled = true, DirectSendEnabled = true };
        var direct = new SideButtonState(TalkKey.Mouse5);
        var keys = new MicrophoneKeys(options, _ => false, side, log, direct);
        side.Update(0x40, Environment.TickCount);
        Assert.Null(keys.Next());
        Assert.Null(keys.Next());
        side.Update(0x80, Environment.TickCount);
        Assert.Null(keys.Next());
        side.Update(0x40, Environment.TickCount);
        Assert.Equal(Source.Dictation, keys.Next());
        side.Update(0x80, Environment.TickCount);
        Assert.Equal(Permit.Released, keys.Check());
        Assert.Null(keys.Next());
        direct.Update(0x100, Environment.TickCount);
        Assert.Equal(Source.Dictation, keys.Next());
        var events = writer.Recent().Where(e => e.Session == log.Session).ToArray();
        Assert.Equal(new[] { "hotkey.blocked", "hotkey.down", "hotkey.down" }, events.Select(e => e.Code));
        Assert.Equal(new[] { "source=Dictation reason=held",
            "source=Dictation raw=True press=1 direct=False",
            "source=Dictation raw=True press=2 direct=True" }, events.Select(e => e.Fields));
    }

    [Fact]
    public void SameTextOnTwoChannelsHasTwoConfirmationsAndOneTranslation()
    {
        using var writer = new LogWriter(folder.FullName) { Detailed = true };
        using var api = new OfflineChatStub();
        var session = new LiveSession(new() { ChatNickname = "PrivatePlayer" }, api.Services, _ => {}, _ => {}, Assert.Fail, default)
            { Log = writer.NewSession() };
        var tracker = new ChatTracker();
        LiveSession.PendingChat? pending = null;
        var team = new ChatLine("隊伍", "我", "wait");
        var all = new ChatLine("全體玩家", "PrivatePlayer", "wait");
        void Frame(OcrReview review, params ChatLine[] rows) =>
            session.ProcessChatScan(tracker, ref pending,
                new([], rows.Length, 0, rows.Length + (review == OcrReview.None ? 0 : 1), 0, 0, review),
                rows, session.Scans * 220L, true);
        Frame(OcrReview.Body, team);
        Frame(OcrReview.Kept, team, all);
        Frame(OcrReview.None, team, all);
        Frame(OcrReview.Failed, team, all);
        Frame(OcrReview.Author, team, all);
        session.LogStop();
        var events = writer.Recent();
        Assert.Equal(5, events.Count(e => e.Code == "ocr.scan"));
        foreach (string review in new[] { "Body", "Author", "Kept", "Failed" })
            Assert.Single(events, e => e.Code == "ocr.scan" && e.Matches($"review={review}"));
        var confirmations = events.Where(e => e.Code == "ocr.confirm").ToArray();
        Assert.Equal(2, confirmations.Length);
        Assert.True(confirmations[0].Matches("confirm=append") && confirmations[0].Matches("scan=1") &&
            confirmations[0].Matches("confirmedBy=2") && confirmations[0].Matches("ageMs=220"));
        Assert.True(confirmations[1].Matches("confirm=repeat") && confirmations[1].Matches("pendingScan=2") &&
            confirmations[1].Matches("scan=3") && !confirmations[1].Fields.Contains("registered="));
        var chats = events.Where(e => e.Code == "chat.accepted").ToArray();
        Assert.Equal(2, chats.Length);
        Assert.True(chats[0].Matches("channel=team") && chats[0].Matches("identity=Label") && chats[0].Matches("msg=1"));
        Assert.True(chats[1].Matches("channel=all") && chats[1].Matches("identity=Nickname") && chats[1].Matches("msg=2"));
        Assert.All(chats, e => Assert.True(e.Matches("self=True")));
        Assert.Single(events, e => e.Code == "translation.start");
        Assert.Single(events, e => e.Code == "translation.cache" && e.Matches("msg=2"));
        Assert.Single(api.Prompts);
        Assert.DoesNotContain(events, e => e.Code == "log.invalid" || e.ToString().Contains("PrivatePlayer"));
    }

    [Fact]
    public void CommittedCorrectionsTraceOneMessageWithoutCandidateOrNicknameMetadata()
    {
        using var writer = new LogWriter(folder.FullName);
        using var api = new OfflineChatStub();
        var session = new LiveSession(new(), api.Services, _ => {}, _ => {}, Assert.Fail, default)
            { Log = writer.NewSession() };
        var tracker = new ChatTracker();
        var anchor = new ChatLine("队伍", "AnchorPlayer", "hidden history");
        var weak = new ChatLine("队伍", "PrivatePlayer", "hell0")
            { Evidence = new([.99f, .99f, .99f, .99f, .45f], [], false) { SpeakerSample = 1 } };
        var all = weak with { Channel = "全体", Evidence = weak.Evidence! with { ExplicitChannel = true } };
        var mine = all with { ColorSelf = true };
        var clear = mine with { Body = "hello", Evidence = new([.99f, .99f, .99f, .99f, .99f], []) { SpeakerSample = 2 } };
        foreach (var line in new[] { weak, all, mine, clear, clear })
            session.AcceptScan(tracker, 2, [anchor, line], session.Scans * 220L);
        session.AcceptScan(tracker, 1, [new("UnknownPrivateChannel", "PrivatePlayer", "收到")], 1200);
        var events = writer.Recent();
        Assert.Contains(events, e => e.Code == "chat.accepted" && e.Matches("explicit=False") && e.Matches("channel=team"));
        Assert.Contains(events, e => e.Code == "chat.accepted" && e.Matches("channel=other"));
        var changes = events.Where(e => e.Code == "chat.corrected").ToArray();
        Assert.Equal(3, changes.Length);
        Assert.All(changes, e => Assert.True(e.Matches("msg=1") && e.Content.Length == 0));
        Assert.True(changes[0].Matches("change=channel") && changes[0].Matches("oldChannel=team") && changes[0].Matches("channel=all"));
        Assert.True(changes[1].Matches("change=identity") && changes[1].Matches("oldSelf=False") &&
            changes[1].Matches("self=True") && changes[1].Matches("identity=Color"));
        Assert.True(changes[2].Matches("change=body") && changes[2].Matches("scan=4"));
        Assert.Single(events, e => e.Code == "caption.corrected" && e.Matches("msg=1"));
        Assert.DoesNotContain(events, e => e.Code == "log.invalid" || e.ToString().Contains("Private") ||
            e.ToString().Contains("hidden history") || e.ToString().Contains("AnchorPlayer"));
    }

    [Fact]
    public void DiagnosticLabelsRejectRawOrMalformedValues()
    {
        foreach (string fields in new[] { "identity=PrivatePlayer", "channel=PrivatePlayer", "oldChannel=PrivatePlayer",
            "review=secret", "change=candidate", "confirm=unknown", "tail=secret", "build=bad", "oldSelf=yes",
            "chatCloud=-1", "correctionLimit=private", "cached=1.2", "joined=-5", "pendingScan=-7",
            "ocrRetries=-1", "ocrInferred=private", "requestSession=-1", "crossSession=foo", "inPeak=1.2",
            "joinOk=-1", "joinFailed=secret", "joinCanceled=0.1", "hitPermille=foo", "outEvicted=bad" })
        {
            var entry = LogEntry.Create("test", 1, "INFO", "chat.corrected", fields);
            Assert.Equal("log.invalid", entry.Code);
            Assert.Equal("reason=metadata", entry.Fields);
        }
    }

    [Fact]
    public void DetailedScansDistinguishReopenedHistoryAndChangedTails()
    {
        using var writer = new LogWriter(folder.FullName);
        var session = new LiveSession(new(), new(""), _ => { }, _ => { }, _ => { }, default)
            { Log = writer.NewSession() };
        var tracker = new ChatTracker();
        var a = new ChatLine("队伍", "private", "go B");
        var b = a with { Body = "wait" };
        var c = a with { Body = "private content" };
        session.AcceptScan(tracker, 2, [a, b], 1000);
        session.AcceptScan(tracker, 2, [a, b], 1500);
        writer.Detailed = true;
        session.AcceptScan(tracker, 2, [a, b], 2000, 18, false, reused: 12);
        session.AcceptScan(tracker, 2, [b, c], 2500);
        session.AcceptScan(tracker, 2, [a, b], 3000);
        session.AcceptScan(tracker, 1, [c], 3200);
        writer.Detailed = false;
        session.AcceptScan(tracker, 1, [c], 3500);
        var scans = writer.Recent().Where(e => e.Code == "ocr.scan").ToArray();
        Assert.Equal(5, scans.Length);
        Assert.Equal("DEBUG", scans[1].Level);
        Assert.Contains("trigger=timer boxes=18 rejected=14 reused=12", scans[1].Fields);
        Assert.Contains("align=latest", scans[2].Fields);
        Assert.Contains("align=history", scans[3].Fields);
        Assert.True(scans[2].Matches("retained=3"));
        Assert.True(scans[3].Matches("retained=3"));
        Assert.True(scans[3].Matches("matched=2"));
        Assert.True(scans[3].Matches("suppressed=2"));
        Assert.True(scans[3].Matches("history=2"));
        Assert.True(scans[4].Matches("align=recent"));
        Assert.True(scans[4].Matches("recent=1"));
        Assert.True(scans[4].Matches("registered=0"));
        Assert.Equal(2, session.ChatRows);
        Assert.DoesNotContain(scans, e => e.ToString().Contains("private"));
    }

    [Fact]
    public void ColorOcrCountersAllowOnlyOperationalMetadata()
    {
        using var writer = new LogWriter(folder.FullName);
        var log = writer.NewSession();
        using var api = new OfflineChatStub();
        List<Message> messages = [];
        var session = new LiveSession(new() { ChatChineseFilter = false }, api.Services, messages.Add, _ => {}, Assert.Fail, default)
            { Log = log };
        var parsed = ChatParser.Parse(new OcrRow[] {
            new("", Ink: new(ChatHeader.Broadcast)),
            new("", Ink: new(ChatHeader.System)),
            new("(隊伍) PrivatePlayer: 等一下") });
        session.AcceptScan(new ChatTracker(), 4, parsed, 100, candidates: 7,
            reused: 2, colored: 2, inferred: 3, rejected: 1);
        log.Info("ocr.scan", "colored=PrivatePlayer inferred=hidden-cue");
        var entries = writer.Recent().Where(entry => entry.Code is "ocr.scan" or "log.invalid").ToArray();
        Assert.Equal(2, entries.Length);
        Assert.Equal("ocr.scan", entries[0].Code);
        Assert.True(entries[0].Matches("colored=2"));
        Assert.True(entries[0].Matches("inferred=3"));
        Assert.True(entries[0].Matches("rejected=1"));
        Assert.True(entries[0].Matches("reused=2"));
        Assert.Equal("log.invalid", entries[1].Code);
        Assert.Single(messages);
        Assert.Empty(api.Prompts);
        Assert.DoesNotContain(entries, entry => entry.ToString().Contains("PrivatePlayer") ||
            entry.ToString().Contains("hidden-cue"));
    }

    [Fact]
    public void ExcludedChannelsDoNotAffectHistoryOrLeakToLog()
    {
        using var writer = new LogWriter(folder.FullName) { Detailed = true };
        using var api = new OfflineChatStub();
        var displayed = new List<Message>();
        var session = new LiveSession(new(), api.Services, displayed.Add, _ => {}, Assert.Fail, default)
            {Log = writer.NewSession()};
        var tracker = new ChatTracker();
        var excluded = ChatParser.Parse(["(系統) 我: hidden system", "(廣播) PrivatePlayer: hidden broadcast", "(群組) PrivatePlayer: hidden party"]);
        session.AcceptScan(tracker,3,excluded,0);
        session.AcceptScan(tracker,1,ChatParser.Parse(["(隊伍) PrivatePlayer: go B"]),220);
        session.AcceptScan(tracker,3,excluded,440);
        var entries = writer.Recent().Where(e => e.Code == "ocr.scan").ToArray();
        Assert.Equal(3, entries.Length);
        Assert.All(new[]{entries[0],entries[2]}, entry =>
        {
            Assert.True(entry.Matches("align=empty"));
            Assert.True(entry.Matches("broadcast=1"));
            Assert.True(entry.Matches("system=1"));
            Assert.True(entry.Matches("party=1"));
            Assert.True(entry.Matches("eligible=0"));
            Assert.True(entry.Matches("new=0"));
        });
        Assert.True(entries[0].Matches("retained=0"));
        Assert.True(entries[2].Matches("retained=1"));
        Assert.Single(displayed);
        Assert.Single(api.Prompts);
        Assert.DoesNotContain(writer.Recent(), e => e.ToString().Contains("PrivatePlayer") ||
            e.ToString().Contains("hidden"));
    }

    [Fact]
    public void ValidNonEnglishChatUsesOriginalRouteOnceWithEnglishInterleaved()
    {
        using var writer = new LogWriter(folder.FullName);
        using var api = new OfflineChatStub();
        List<Message> messages=[];
        var session=new LiveSession(new() { ChatChineseFilter = false },api.Services,messages.Add,_=>{},Assert.Fail,default)
            {Log=writer.NewSession()};
        var tracker=new ChatTracker();
        string[] raw=["(队伍) P: wait", "(队伍) P: 111", "(队伍) P: 好的",
            "(队伍) P: 對面在繞後", "(队伍) P: 等我 peek", "(队伍) P: ???", "(队伍) P: 안녕",
            "(队伍) P: go B", "(广播) P: not a message", "(队伍) P:", "screen noise"];
        var parsed=ChatParser.Parse(raw);
        foreach (var row in parsed) session.AcceptScan(tracker,1,[row],0);
        session.AcceptScan(tracker,0,[],440);
        session.AcceptScan(tracker,raw.Length,parsed,41000);
        var newTail=ChatParser.Parse(["(队伍) P: go B","(队伍) P: 666"]);
        session.AcceptScan(tracker,2,newTail,41220);
        session.AcceptScan(tracker,3,[..newTail,newTail[^1]],41440);
        Assert.Equal(new[] {"wait","111","好的","对面在绕后","等我 peek","???","안녕","go B","666"},
            messages.Select(m=>m.Original));
        Assert.Equal(messages.Count,messages.Select(m=>m.Id).Distinct().Count());
        Assert.All(messages.Where(m=>m.Original is not ("wait" or "go B")), m=>
        {
            Assert.True(m.OriginalOnly);
            Assert.Null(new Caption(m,true).Secondary);
        });
        Assert.Equal(7,writer.Recent().Count(e=>e.Code=="message.ready" && e.Matches("route=original")));
        Assert.Contains(writer.Recent(), e => e.Code == "message.ready" && e.Matches("對面在繞後"));
        Assert.Equal(2,writer.Recent().Count(e=>e.Code=="message.ready" && e.Matches("route=cloud")));
        Assert.Equal(2,session.Translator.Stats.Calls);
        var plan = new TranslationPlan();
        Assert.Equal(new[]
        {
            plan.Compose("wait", Source.Chat).Prompt,
            plan.Compose("go B", Source.Chat).Prompt
        }, api.Prompts);
    }

    [Fact]
    public async Task LogsLanguageSharesAndTermCountsWithoutPromptOrDictionaryContents()
    {
        using var writer = new LogWriter(folder.FullName) { Detailed = true };
        using var api = new OfflineChatStub();
        List<Message> displayed = [];
        var translator = new Translator(api.Services, displayed.Add, Assert.Fail, default)
            { Log = writer.NewSession() };

        await translator.ChatAsync(new("Team", "PrivatePlayer", "等 Jett"), 1);
        await translator.ChatAsync(new("Team", "PrivatePlayer", "等 Jett now!"), 2);

        Assert.Equal(new[] { "等 Jett", "等 Jett now!" }, displayed.Select(m => m.Original));
        Assert.All(displayed, m =>
        {
            Assert.False(m.OriginalOnly);
            Assert.Equal(OfflineChatStub.Translation, m.Translation);
        });
        Assert.Equal(2, api.Prompts.Count);
        var entries = writer.Recent();
        Assert.Contains(entries, e => e.Code == "language.decision" && e.Matches("reason=half")
            && e.Matches("foreign=1") && e.Matches("total=2") && e.Matches("decision=Translate"));
        Assert.Contains(entries, e => e.Code == "language.decision" && e.Matches("reason=majority")
            && e.Matches("foreign=2") && e.Matches("total=3") && e.Matches("decision=Translate"));
        var requests = entries.Where(e => e.Code == "translation.request").ToArray();
        Assert.Equal(2, requests.Length);
        for (int i = 0; i < requests.Length; i++)
        {
            Assert.True(requests[i].Matches($"msg={i + 1}") && requests[i].Matches("hits=1"));
            Assert.True(requests[i].Matches($"promptChars={api.Prompts[i].Length}"));
        }
        Assert.Contains(entries, e => e.Code == "message.format" && e.Matches("cleaned=False") && e.Matches("msg=2"));
        Assert.Contains(entries, e => e.Code == "message.ready" && e.Matches("等 Jett now!"));
        string instruction = new TranslationPlan().Instruction(Source.Chat);
        Assert.DoesNotContain(entries, e => e.Code == "log.invalid" || e.ToString().Contains(instruction)
            || e.ToString().Contains("捷风") || e.ToString().Contains("PrivatePlayer"));
    }

    [Fact]
    public void TranslationModeReportsBlackFramesAndCaptionOutcomes()
    {
        using var writer = new LogWriter(folder.FullName) { Detailed = true };
        using var api = new OfflineChatStub();
        var displayed = new List<Message>();
        var session = new LiveSession(new() { ChatNickname = "private", ChatChineseFilter = false }, api.Services, displayed.Add, _ => { }, Assert.Fail, default)
            { Log = writer.NewSession() };
        using var frame = new SKBitmap(64, 48, SKColorType.Bgra8888, SKAlphaType.Opaque);
        frame.Erase(SKColors.Black);
        session.TrackFrame(frame, 500);
        session.TrackFrame(frame, 1000);
        frame.Erase(SKColors.LightBlue);
        session.TrackFrame(frame, 1500);
        var rows = ChatParser.Parse(["(队伍) private: wait", "(队伍) private: go B", "(队伍) private: 你好"]);
        var tracker = new ChatTracker();
        session.AcceptScan(tracker, 1, [rows[0]], 1400);
        session.AcceptScan(tracker, 2, rows.Take(2).ToArray(), 1450);
        session.AcceptScan(tracker, 3, rows, 1500, 4);
        Assert.All(displayed, m => Assert.Equal("我", m.Speaker));
        session.CaptionRendered(displayed[0], 0, true);
        session.CaptionRendered(displayed[1], -1, false);
        session.LogStop();
        var entries = writer.Recent();
        Assert.Single(entries, e => e.Code == "capture.black");
        Assert.Single(entries, e => e.Code == "capture.recovered" && e.Matches("frame=3"));
        Assert.Single(entries, e => e.Code == "message.queued" && e.Matches("scan=1"));
        Assert.Single(entries, e => e.Code == "message.queued" && e.Matches("scan=2"));
        Assert.Single(entries, e => e.Code == "message.queued" && e.Matches("scan=3"));
        Assert.Contains(entries, e => e.Code == "caption.render" && e.Matches("slot=-1") && e.Matches("overlay=False") && e.Matches("self=True"));
        var summary = Assert.Single(entries, e => e.Code == "session.stop");
        Assert.Contains("frames=3 stale=0 rendered=1 outside=1", summary.Fields);
        Assert.Contains("asr=0 mt=2 ready=3 ignored=0 failed=0 overflow=0 canceled=0 pending=0", summary.Fields);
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
    public void ChatRepairHasOneMessageIdAndNeverLogsDraftsOrNicknames()
    {
        using var writer = new LogWriter(folder.FullName) { Detailed = true };
        using var api = new OfflineChatStub();
        var shown = new List<Message>();
        var session = new LiveSession(new(), api.Services, shown.Add, _ => { }, Assert.Fail, default)
            { Log = writer.NewSession() };
        var tracker = new ChatTracker();
        void Scan(string text, long sample)
        {
            string row = "(队伍) PrivateSpeaker: " + text;
            var scores = Enumerable.Repeat(.99f, row.Length).ToArray();
            if (text.EndsWith('0')) scores[^1] = .45f;
            var parsed = ChatParser.Parse(new OcrRow[] { new("队伍：hidden draft"),
                new("(广播) hidden broadcast"), new(row, Scores: scores, Sample: sample) });
            session.AcceptScan(tracker, 3, parsed, sample * 220);
        }
        Scan("hell0", 1);
        Scan("hello", 2);
        Scan("hello", 3);
        var entries = writer.Recent();
        Assert.Single(shown);
        Assert.Single(entries, e => e.Code == "message.ready");
        Assert.Single(entries, e => e.Code == "caption.corrected" && e.Matches("msg=1") &&
            e.Matches("revision=1") && e.Matches("route=cloud") && e.Content.Contains("original=\"hello\""));
        Assert.Contains(entries, e => e.Code == "ocr.scan" && e.Matches("bodyMin=450") && e.Matches("speakerMin=990"));
        Assert.Contains(entries, e => e.Code == "chat.corrected" && e.Matches("bodyMin=990"));
        Assert.DoesNotContain(entries, e => e.Code == "log.invalid" || e.ToString().Contains("PrivateSpeaker") ||
            e.ToString().Contains("hidden"));
        Assert.Equal(2, api.Prompts.Count);
        Assert.All(api.Prompts, p => { Assert.DoesNotContain("PrivateSpeaker", p); Assert.DoesNotContain("hidden draft", p); });
    }

    [Fact]
    public async Task SharedRequestLogsOneSubmissionAndCancelsBothMessages()
    {
        using var writer = new LogWriter(folder.FullName);
        using var stop = new CancellationTokenSource();
        using var http = new HttpClient(new Slow());
        var tx = new Translator(new("private", client: http), _ => Assert.Fail(), Assert.Fail, stop.Token)
            { Log = writer.NewSession() };
        var team = tx.ChatAsync(new("队伍", "我", "wait here"), 10);
        var all = tx.ChatAsync(new("全体", "我", "WAIT HERE"), 20);
        stop.Cancel();
        await Task.WhenAll(team, all).WaitAsync(TimeSpan.FromSeconds(3));
        var entries = writer.Recent();
        Assert.Single(entries, e => e.Code == "translation.start");
        Assert.Single(entries, e => e.Code == "translation.request");
        Assert.Equal(2, entries.Count(e => e.Code == "message.canceled"));
        Assert.DoesNotContain(entries, e => e.Level == "ERROR" || e.Code == "log.invalid");
        Assert.Equal(1, tx.Stats.Calls);
        Assert.Contains("canceled=2 pending=0", tx.Summary);
        Assert.Equal(1, tx.Diagnostics![Source.Chat].JoinCanceled);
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
            session.Translator.ChatAsync(new("Team", "private", $"please wait a minute {i}"), i)).ToArray();
        Assert.Contains("overflow=1 canceled=0 pending=16", session.Translator.Summary);
        stop.Cancel();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(3));
        session.LogStop();
        var entries = writer.Recent();
        Assert.Single(entries, e => e.Code == "message.dropped" && e.Matches("pending=16"));
        Assert.Equal(16, entries.Count(e => e.Code == "message.canceled"));
        Assert.DoesNotContain(entries, e => e.Level == "ERROR" || e.ToString().Contains("private"));
        // On cancellation, released workers may enter translation before observing the
        // canceled token. All sixteen outcomes are still cancellations, not failures.
        Assert.InRange(session.Translator.Stats.Calls, 4, 16);
        Assert.Contains("ready=0 ignored=0 failed=0 overflow=1 canceled=16 pending=0", entries[^1].Fields);
    }

    sealed class Stub : HttpMessageHandler
    {
        int request;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token) =>
            Task.FromResult(++request switch
            {
                1 or 2 or 5 => new HttpResponseMessage { Content = JsonContent.Create(new { choices = new[] { new { message = new { content = "私有译文" } } } }) },
                3 => new HttpResponseMessage { Content = JsonContent.Create(new { output = new { text = "声音原文" } }) },
                4 => new HttpResponseMessage { Content = JsonContent.Create(new { output = new { text = "Tumid." } }) },
                6 => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("private-response") },
                _ => throw new HttpRequestException("private-exception")
            });
    }

    [Fact]
    public async Task TracesRoutesContentsAndHttpFailuresWithoutLoggingIdentitiesOrSecrets()
    {
        var messages = new List<Message>();
        var warnings = new List<string>();
        byte[] wav = Enumerable.Repeat((byte)75, 3244).ToArray();
        using var http = new HttpClient(new Stub());
        using (var writer = new LogWriter(folder.FullName))
        {
            var t = new Translator(new ModelServices("private-key", client: http), messages.Add, warnings.Add, default)
            {
                Log = writer.NewSession(),
                Plan = new(new Options { ChatChineseFilter = false, TeamVoiceChineseFilter = false })
            };
            foreach (string body in new[] { "go B", "這裡", "秘密 abc", "private chat", "private chat" })
                await t.ChatAsync(new("队伍", "PrivateSpeaker", body), 1);
            await t.VoiceAsync(new(1, 100, wav));
            await t.VoiceAsync(new(101, 200, wav));
            await t.ChatAsync(new("队伍", "PrivateSpeaker", "rate limit"), 2);
            await t.ChatAsync(new("队伍", "PrivateSpeaker", "network error"), 3);
            Assert.Equal(7, messages.Count);
            Assert.Equal(2, warnings.Count);
            Assert.Contains("asr=2 mt=5 ready=7 ignored=0 failed=2", t.Summary);
            Assert.Contains(writer.Recent(), e => e.Code == "message.ready" &&
                e.Matches("source=Chat") && e.Matches("route=original") && e.Matches("這裡"));
            Assert.Equal(2, writer.Recent().Count(e => e.Code == "asr.hints" && e.Matches("input=cable")));
            Assert.DoesNotContain(writer.Recent(), e => e.Level == "DEBUG" || e.Code == "log.invalid");
        }
        string text = File.ReadAllText(Latest);
        foreach (string expected in new[] { "route=original", "route=cloud",
            "route=cache", "event=asr.ok", "input=cable", "stage=translation", "http=429", "type=HttpRequestException",
            "original=\"go B\"", "original=\"這裡\"", "original=\"秘密 abc\"", "original=\"声音原文\"", "original=\"Tumid.\"", "translation=\"私有译文\"" })
            Assert.Contains(expected, text);
        foreach (string secret in new[] { "PrivateSpeaker", "private-key", "private-response", "private-exception",
            "Bearer", Convert.ToBase64String(wav)[..20] })
            Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ContentFormattingEscapesLineBreaksAndQuotesWithoutForgingEvents()
    {
        using var writer = new LogWriter(folder.FullName);
        var log = writer.NewSession();
        log.Info("message.ready", "msg=1 source=Chat route=cloud queueMs=0 totalMs=5",
            LogEntry.FormatContent("line1\r\n\"event=fake\"\t\\end", "译文\"1\"\n换行"));
        var entry = Assert.Single(writer.Recent());
        Assert.Equal("message.ready", entry.Code);
        Assert.Equal("msg=1 source=Chat route=cloud queueMs=0 totalMs=5", entry.Fields);
        Assert.Contains("original=\"line1\\r\\n\\\"event=fake\\\"\\t\\\\end\"", entry.Content);
        Assert.Contains("translation=\"译文\\\"1\\\"\\n换行\"", entry.Content);
        Assert.DoesNotContain('\n', entry.ToString());
        Assert.DoesNotContain('\r', entry.ToString());
        Assert.True(entry.Matches("event=fake") == false);
        Assert.True(entry.Matches("line1"));
        Assert.True(entry.Matches("译文"));
    }

    [Theory]
    [InlineData("listen_disabled")]
    [InlineData("listen_target_missing")]
    [InlineData("listen_loopback")]
    [InlineData("default_render_cable")]
    [InlineData("listen_target_mismatch")]
    [InlineData("mic_access_denied")]
    [InlineData("cable_render_missing")]
    [InlineData("audio_muted")]
    [InlineData("mic_unavailable")]
    public void ListenWarningReasonsPassLogAllowlist(string reason)
    {
        var entry = LogEntry.Create("run12345", 1, "WARN", "audio.listen_warn", $"reason={reason}");
        Assert.Equal("WARN", entry.Level);
        Assert.Equal("audio.listen_warn", entry.Code);
        Assert.Equal($"reason={reason}", entry.Fields);
    }
}
