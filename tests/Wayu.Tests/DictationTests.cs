using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using NAudio.CoreAudioApi;

namespace Wayu.Tests;

public partial class VoiceTests
{
    sealed class MemoryClipboard : IReplyClipboard
    {
        public uint Sequence { get; set; } = 1;
        public List<string> Writes { get; } = [];
        public int Attempts { get; private set; }
        public int Busy { get; init; }
        public Action? BeforeWrite { get; init; }

        public CopyResult TryWrite(string text, uint expected, Action checkCurrent)
        {
            if (++Attempts <= Busy) return CopyResult.Busy;
            if (Sequence != expected) return CopyResult.Changed;
            BeforeWrite?.Invoke();
            checkCurrent();
            Writes.Add(text);
            Sequence++;
            return CopyResult.Copied;
        }
    }

    static Clip Spoken(int durationMs = 192)
    {
        List<Clip> clips = [];
        var state = Permit.Capture;
        var gate = new VoiceGate(new Marker(), clips.Add, () => state, onRelease: true);
        gate.Samples(MemoryMarshal.AsBytes(Sound(durationMs).AsSpan()), 0, 0, 0);
        state = Permit.Released;
        gate.Poll();
        return Assert.Single(clips);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task MixedSessionPersistsSeparateMessageTraces(bool detailed, bool clipboardChanged)
    {
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        var voice = Spoken();
        var reply = Spoken(256);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Fake(async (_, root, ct) =>
        {
            if (!root.TryGetProperty("data_len", out var size))
            {
                var prompt = root.GetProperty("messages")[0].GetProperty("content").GetString();
                return Translated(prompt == new TranslationPlan().Compose("go B", Source.Chat).Prompt ? "模拟译文" : "Private reply.");
            }
            await release.Task.WaitAsync(ct);
            return Transcript(size.GetInt32() == reply.Wav.Length ? "等我一下" : "go B");
        }));
        var folder = Directory.CreateTempSubdirectory("WayuMixedLogs-");
        try
        {
            LogEntry[] entries;
            using (var writer = new LogWriter(folder.FullName) { Detailed = detailed })
            {
                var messages = new ConcurrentQueue<Message>();
                var chatReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var options = new Options { TextEnabled = true, TeamVoiceEnabled = true, DictationEnabled = true };
                var live = new LiveSession(options, new("private-key", client: http), message =>
                    {
                        messages.Enqueue(message);
                        if (message.Source == Source.Chat) chatReady.TrySetResult();
                    }, _ => { }, Assert.Fail, default)
                    { Log = writer.NewSession() };
                // Audio requests can still be in flight after each key has been released.
                var team = live.Translator.VoiceAsync(voice);
                var outgoing = live.Translator.DictateAsync(reply, presses.Begin());
                live.AcceptScan(new(), 1, [new("Team", "PrivatePlayer", "go B")], Environment.TickCount64);
                await chatReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(Source.Chat, Assert.Single(messages).Source);
                if (clipboardChanged) clipboard.Sequence++;
                release.SetResult();
                await Task.WhenAll(team, outgoing);
                foreach (var message in messages) live.CaptionRendered(message, 0, true);
                writer.Mark();
                entries = writer.Recent();
            }
            var disk = File.ReadAllLines(Path.Combine(folder.FullName, "wayu.log"));
            Assert.Equal(entries.Select(e => e.ToString()), disk);
            Assert.DoesNotContain(disk, line => line.Contains("private-key", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("PrivatePlayer", StringComparison.OrdinalIgnoreCase) || line.Contains("event=log.invalid"));
            Assert.Contains(disk, line => line.Contains("original=\"等我一下\"") && line.Contains("translation=\"Private reply.\""));
            Assert.Contains(disk, line => line.Contains("original=\"go B\"") && line.Contains("translation=\"模拟译文\""));
            if (clipboardChanged) Assert.Empty(clipboard.Writes);
            else Assert.Equal("Private reply", Assert.Single(clipboard.Writes));
            var session = entries.Where(e => e.Session == 1).ToArray();
            Assert.Equal("log.marker", session[^1].Code);
            Assert.Single(session, e => e.Code == "ocr.scan" && e.Matches("new=1"));
            var ready = session.Where(e => e.Code == "message.ready").ToArray();
            Assert.Equal(3, ready.Length);
            Assert.Single(ready, e => e.Matches("source=Chat") && e.Matches("scan=1"));
            Assert.Single(ready, e => e.Matches("source=Voice") && e.Matches("input=cable"));
            Assert.DoesNotContain(ready, e => e.Matches("source=Voice") && e.Matches("input=microphone"));
            Assert.Single(ready, e => e.Matches("source=Dictation") && e.Matches("input=microphone"));
            for (int id = 1; id <= 3; id++)
            {
                var trace = session.Where(e => e.Matches($"msg={id}")).ToArray();
                var result = Assert.Single(trace, e => e.Code == "message.ready");
                Assert.Equal(detailed ? 1 : 0, trace.Count(e => e.Code == "message.queued"));
                Assert.Equal(result.Matches("source=Chat") ? 0 : 1, trace.Count(e => e.Code == "asr.ok"));
                Assert.Equal("caption.render", trace[^1].Code);
                if (!result.Matches("source=Dictation")) continue;
                Assert.Single(trace, e => e.Code == "translation.ok");
                Assert.Single(trace, e => clipboardChanged
                    ? e.Code == "clipboard.skipped" && e.Matches("copy=Changed") : e.Code == "clipboard.copied");
            }
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }

    [Fact]
    public void DictationRequiresOptInAndAnIndependentKeyAndMicButNoCable()
    {
        var settings = JsonSerializer.Deserialize<Options>("""{"CableVoiceEnabled":true,"PushToTalk":5}""")!;
        Assert.False(settings.DictationEnabled);
        Assert.Equal(0x05, settings.DictationKey);
        var mic = new AudioChoice("mic", "test");
        var cable = new AudioChoice("cable", "test", true);
        var solo = settings with { TextEnabled = false, TeamVoiceEnabled = false, DictationEnabled = true, Microphone = mic.Id };
        Assert.Null(AudioChoice.Validate(solo, [mic]));
        Assert.NotNull(AudioChoice.Validate(solo, []));
        Assert.NotNull(AudioChoice.Validate(solo with { Microphone = cable.Id }, [mic, cable]));
        Assert.NotNull(AudioChoice.Validate(solo with { Microphone = "" }, [mic]));
        Assert.NotNull(AudioChoice.Validate(solo with { DictationKey = 0 }, [mic]));
        Assert.NotNull(AudioChoice.Validate(solo with { DictationKey = 999 }, [mic]));
        Assert.NotNull(AudioChoice.Validate(solo with { TeamVoiceEnabled = true }, [mic]));
        var combined = solo with { TeamVoiceEnabled = true, TeamInput = cable.Id, DictationKey = 6 };
        Assert.Null(AudioChoice.Validate(combined, [mic, cable]));
        Assert.Equal(combined, JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(combined)));

        LiveSession Session(Options options) =>
            new(options, new(""), _ => Assert.Fail(), _ => { }, Assert.Fail, default);
        var live = Session(solo);
        Assert.True(live.ReadsMicrophone);
        Assert.False(live.ReadsChat);
        Assert.False(live.ReadsCable);
        Assert.True(Session(combined).ReadsCable);
        Assert.False(Session(solo with { DictationEnabled = false }).ReadsVoice);
    }

    [Fact]
    public void DictationNeedsFreshPressAndIgnoresLegacyTalkKey()
    {
        HashSet<int> held = [5];
        var settings = new Options { DictationEnabled = true };
        var keys = new MicrophoneKeys(settings, held.Contains);
        Assert.Null(keys.Next()); // Already held at session start.
        held.Clear();
        Assert.Null(keys.Next());
        held.Add(5);
        Assert.Equal(Source.Dictation, keys.Next());
        Assert.Null(keys.Next());
        Assert.Equal(Permit.Capture, keys.Check());
        held.Add('V');
        Assert.Equal(Permit.Capture, keys.Check());
        held.Remove(5);
        Assert.Equal(Permit.Released, keys.Check());
        Assert.Null(keys.Next());
        held.Add(5);
        Assert.Equal(Source.Dictation, keys.Next());
        Assert.Null(keys.Next());
        held.Clear();
        Assert.Null(keys.Next());
        settings.DictationEnabled = false;
        held.Add(5);
        Assert.Null(keys.Next());
    }

    [Fact]
    public void DictationKeepsInternalPausesAndLongSpeechUntilOneRelease()
    {
        var state = Permit.Capture;
        List<Clip> clips = [];
        var gate = new VoiceGate(new Marker(), clips.Add, () => state, onRelease: true);
        var packet = MemoryMarshal.AsBytes(Sound(128).AsSpan());
        gate.Samples(packet, AudioClientBufferFlags.DataDiscontinuity, 0, 0);
        for (int i = 0; i < 5; i++) gate.Samples(packet, AudioClientBufferFlags.Silent, 0, 0);
        for (int i = 0; i < 50; i++) gate.Samples(packet, 0, 0, 0);
        Assert.True(gate.Poll());
        Assert.Empty(clips);
        state = Permit.Released;
        gate.Samples(packet, 0, 0, 0);
        Assert.False(gate.Poll());
        var clip = Assert.Single(clips);
        Assert.Equal(128 * 56, clip.DurationMs);
        Assert.Equal(0, BitConverter.ToInt16(clip.Wav, 44 + 128 * 32));
        Assert.Equal(2100, BitConverter.ToInt16(clip.Wav, clip.Wav.Length - 2));
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("silence")]
    [InlineData("gap")]
    [InlineData("limit")]
    [InlineData("cancel")]
    public void DictationNeverUploadsPartialOrSilentPress(string reason)
    {
        var state = Permit.Capture;
        var gate = new VoiceGate(new Marker(), _ => Assert.Fail("Unexpected submission"), () => state, onRelease: true);
        var packet = MemoryMarshal.AsBytes(Sound(128).AsSpan());
        gate.Samples(packet, reason == "silence" ? AudioClientBufferFlags.Silent : 0, 0, 0);
        switch (reason)
        {
            case "invalid": state = Permit.Invalid; break;
            case "gap": gate.Samples(packet, AudioClientBufferFlags.DataDiscontinuity, 0, 0); break;
            case "limit": gate.Samples(MemoryMarshal.AsBytes(Sound(Utterances.MaxPressMs).AsSpan()), 0, 0, 0); break;
            case "cancel": gate.Discard(); break;
            default: state = Permit.Released; break;
        }
        Assert.False(gate.Poll());
        state = Permit.Released;
        gate.Samples(packet, 0, 0, 0);
        Assert.False(gate.Poll());
        Assert.Equal(0, gate.Stats.Segments);
    }

    [Theory]
    [InlineData("中路好像有两个，先别转点", "maybe 2 mid, don't rotate yet")]
    [InlineData("我马上就到", "omw")]
    public async Task DictationRequestsShortGameChatOnlyForEnglish(string chinese, string english)
    {
        List<string> prompts = [];
        using var http = new HttpClient(new Fake((_, root, _) =>
        {
            prompts.Add(root.GetProperty("messages")[0].GetProperty("content").GetString()!);
            return Task.FromResult(Translated(prompts.Count == 1 ? english : chinese));
        }));
        var hub = new ModelServices("demo", client: http);
        Assert.Equal(english, await hub.Translation.TranslateAsync(chinese, default, source: Source.Dictation));
        Assert.Equal(chinese, await hub.Translation.TranslateAsync(english, default, source: Source.Voice));

        var plan = new TranslationPlan();
        Assert.Equal(plan.Compose(chinese, Source.Dictation).Prompt, prompts[0]);
        Assert.Equal(plan.Compose(english, Source.Voice).Prompt, prompts[1]);
    }

    [Fact]
    public void LegacyInstructionsAreIgnoredAndNotWrittenBack()
    {
        var options = JsonSerializer.Deserialize<Options>("""
            {
              "DictationEnabled": true,
              "EnglishPrompt": "private-style",
              "JapanesePrompt": "private-ja",
              "Rules": { "VoicePrompt": "private-voice", "UseTerms": false },
              "PersonalTerms": [{ "Chinese": "中路", "English": "private-term" }]
            }
            """)!;
        Assert.True(options.DictationEnabled);
        var plan = new TranslationPlan(options);
        var defaults = new TranslationPlan();
        foreach (var source in new[] { Source.Chat, Source.Voice, Source.Dictation })
        {
            var text = source == Source.Dictation ? "中路有人" : "Two mid";
            Assert.Equal(defaults.Compose(text, source).Prompt, plan.Compose(text, source).Prompt);
        }
        var saved = JsonSerializer.SerializeToElement(options);
        foreach (var key in new[] { "EnglishPrompt", "JapanesePrompt", "Rules", "PersonalTerms" })
            Assert.False(saved.TryGetProperty(key, out _));
    }

    [Fact]
    public async Task DictationIgnoresLegacyPromptAndCachesOnlyWithinItsSession()
    {
        const string chinese = "等我去中路";
        const string incoming = "let me check mid first";
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        List<string> prompts = [];
        using var http = new HttpClient(new Fake((_, root, _) =>
        {
            if (root.TryGetProperty("data", out _))
            {
                Assert.DoesNotContain("private-style", root.ToString());
                return Task.FromResult(Transcript(chinese));
            }
            var prompt = root.GetProperty("messages")[0].GetProperty("content").GetString()!;
            prompts.Add(prompt);
            Assert.DoesNotContain("private-style", prompt);
            return Task.FromResult(Translated(prompt.EndsWith(incoming) ? "我先看看中路" :
                prompts.Count == 1 ? "wait for me mid" : "wait for me at mid"));
        }));
        var settings = JsonSerializer.Deserialize<Options>(
            """{"DictationEnabled":true,"EnglishPrompt":"private-style"}""")!;
        var hub = new ModelServices("demo", client: http);
        Translator Session() => new LiveSession(settings, hub, _ => { }, _ => { }, Assert.Fail, default).Translator;
        var first = Session();
        await first.DictateAsync(Spoken(), presses.Begin());
        await first.DictateAsync(Spoken(), presses.Begin());
        await first.ChatAsync(new("team", "tester", incoming), 1);
        await Session().DictateAsync(Spoken(), presses.Begin());
        var plan = new TranslationPlan();
        var outgoing = plan.Compose(chinese, Source.Dictation).Prompt;
        Assert.Equal(new[] { outgoing, plan.Compose(incoming, Source.Chat).Prompt, outgoing }, prompts);
        Assert.Equal(new[] { "wait for me mid", "wait for me mid", "wait for me at mid" }, clipboard.Writes);
    }

    [Fact]
    public async Task DictationCopiesOnlyEnglishOncePerPressAndKeepsNormalVoiceRules()
    {
        const string mixed = "Two mid，先別 peek，wait for me to go B。";
        const string original = "Two mid，先别 peek，wait for me to go B";
        const string subtitle = "中路两个，先别拉，等我去 B。";
        const string english = "Two mid. Don't peek yet. Wait for me to go B";
        var clipboard = new MemoryClipboard { Busy = 1 };
        using var presses = new DictationPresses(clipboard, default);
        var clip = Spoken();
        List<Message> messages = [];
        List<string> prompts = [];
        using var http = new HttpClient(new Fake((req, root, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("sentence_recognition"))
            {
                Assert.Equal(clip.Wav, root.GetProperty("data").GetBytesFromBase64());
                return Task.FromResult(Transcript(mixed));
            }
            prompts.Add(root.GetProperty("messages")[0].GetProperty("content").GetString()!);
            if (prompts.Count == 1) return Task.FromResult(Translated(subtitle));
            return Task.FromResult(Translated("  Two mid.\r\nDon't peek yet.   Wait for me to go B.  "));
        }));
        var temp = Directory.CreateTempSubdirectory("WayuDictationTests-");
        try
        {
            using var writer = new LogWriter(temp.FullName) { Detailed = true };
            var t = new Translator(new("demo", client: http), messages.Add, Assert.Fail, default) { Log = writer.NewSession() };
            await t.VoiceAsync(clip);
            await t.VoiceAsync(clip);
            Assert.Equal(new[] { "队友", "队友" }, messages.Select(m => m.Speaker));
            Assert.All(messages, m =>
            {
                Assert.Equal(Source.Voice, m.Source);
                Assert.False(m.OriginalOnly);
                Assert.Equal(original, m.Original);
                Assert.Equal("中路两个，先别拉，等我去 B", m.Chinese);
            });
            Assert.Empty(clipboard.Writes);
            messages.Clear();
            var timeline = new Timeline();
            timeline.Add(new(-1, Environment.TickCount64 - 1, Source.Chat, "队友", "wait", "等等"));
            await t.DictateAsync(clip, presses.Begin());
            await t.DictateAsync(clip, presses.Begin());
            Assert.Equal(6, t.Stats.Calls); // Four ASR calls, one MT and one cache hit per direction.
            var plan = new TranslationPlan();
            Assert.Equal(new[] { plan.Compose(mixed, Source.Voice).Prompt,
                plan.Compose(mixed, Source.Dictation).Prompt }, prompts);
            Assert.Equal(new[] { english, english }, clipboard.Writes);
            Assert.Equal(3, clipboard.Attempts);
            Assert.Equal(2, messages.Count);
            Assert.NotEqual(messages[0].Id, messages[1].Id);
            foreach (var message in messages)
            {
                Assert.Equal("我", message.Speaker);
                Assert.Equal(Source.Dictation, message.Source);
                Assert.Equal(CopyResult.Copied, message.Copy);
                var latest = timeline.Add(message)[^1];
                Assert.Equal(english, latest.Primary);
                Assert.Equal(original, latest.Secondary);
            }
            var rows = timeline.Add(new(100, messages[^1].At + 1, Source.Chat, "我", "go B", "去 B 点"));
            Assert.Equal(original, rows[1].Primary);
            Assert.Null(rows[1].Secondary);
            Assert.Equal("去 B 点", rows[2].Primary);
            Assert.Equal("go B", rows[2].Secondary);
            var logs = writer.Recent();
            Assert.Equal(2, logs.Count(entry => entry.Code == "clipboard.copied"));
            Assert.DoesNotContain(logs, entry => entry.Code == "log.invalid" || entry.ToString().Contains("demo"));
            Assert.Contains(logs, entry => entry.Code == "asr.ok" && entry.Matches(mixed));
            Assert.Contains(logs, entry => entry.Code == "translation.ok" && entry.Matches(subtitle));
            Assert.Contains(logs, entry => entry.Code == "translation.ok" && entry.Matches("Two mid. Don't peek yet. Wait for me to go B."));
        }
        finally
        {
            foreach (var file in temp.GetFiles()) file.Delete();
            temp.Delete();
        }
    }

    [Theory]
    [InlineData(false, "Go B")]
    [InlineData(false, "117")]
    [InlineData(true, "117")]
    [InlineData(true, "Go B 123")]
    [InlineData(true, "待って！")]
    public async Task DictationShowsAndCopiesOriginalWithoutTranslation(bool japan, string input)
    {
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        using var http = new HttpClient(new Fake((_, root, _) =>
        {
            Assert.True(root.TryGetProperty("data", out _));
            return Task.FromResult(Transcript(input));
        }));
        List<Message> messages = [];
        var t = new LiveSession(new Options { JapanMode = japan, DictationEnabled = true },
            new("demo", client: http), messages.Add, _ => { }, Assert.Fail, default).Translator;
        await t.DictateAsync(Spoken(), presses.Begin());
        var reply = Assert.Single(messages);
        Assert.True(reply.OriginalOnly);
        Assert.Equal(input, reply.Original);
        Assert.Equal(input, reply.Translation);
        Assert.Equal(CopyResult.Copied, reply.Copy);
        Assert.Equal(input, Assert.Single(clipboard.Writes));
        Assert.Equal(1, t.Stats.Calls);
    }

    [Theory]
    [InlineData("...", "Empty", 1)]
    [InlineData("[SILENCE]", "Empty", 1)]
    [InlineData("", "Empty", 1)]
    [InlineData("谢谢", "", 2)]
    [InlineData("等等", "等一下", 2)]
    [InlineData("等等", "Wait 等一下", 2)]
    [InlineData("等等", "/all wait", 2)]
    [InlineData("等等", "Wait\0please", 2)]
    [InlineData("等等", "Wait", 2, "length")]
    public async Task DictationRejectsNonSpeechOrInvalidOutput(string input, string output, int calls,
        string finish = "stop")
    {
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        using var http = new HttpClient(new Fake((_, root, _) => Task.FromResult(root.TryGetProperty("data", out _)
            ? Transcript(input) : Json(new { choices = new[] { new { message = new { content = output }, finish_reason = finish } } }))));
        List<Message> messages = [];
        List<string> errors = [];
        var t = new Translator(new("demo", client: http), messages.Add, errors.Add, default);
        await t.DictateAsync(Spoken(), presses.Begin());
        Assert.Equal(calls, t.Stats.Calls);
        Assert.Empty(messages);
        Assert.Single(errors);
        Assert.Empty(clipboard.Writes);
    }

    [Fact]
    public async Task DictationPreservesANewerClipboardAndShowsAnUncopiedTranslation()
    {
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        using var http = new HttpClient(new Fake((_, root, _) =>
        {
            if (root.TryGetProperty("data", out _)) return Task.FromResult(Transcript("等我"));
            clipboard.Sequence++;
            return Task.FromResult(Translated("Wait for me."));
        }));
        List<Message> messages = [];
        var t = new Translator(new("demo", client: http), messages.Add, Assert.Fail, default);
        await t.DictateAsync(Spoken(), presses.Begin());
        var message = Assert.Single(messages);
        Assert.Equal("Wait for me", message.Translation);
        Assert.Equal(CopyResult.Changed, message.Copy);
        Assert.Empty(clipboard.Writes);

        var busy = new MemoryClipboard { Busy = 100 };
        using var more = new DictationPresses(busy, default);
        await t.DictateAsync(Spoken(), more.Begin());
        Assert.Equal(CopyResult.Busy, messages[^1].Copy);
        Assert.InRange(busy.Attempts, 2, 5);
        Assert.Empty(busy.Writes);
    }

    [Theory]
    [InlineData("new_press")]
    [InlineData("pause")]
    public async Task DictationCancelsLateResultsEvenIfTheServiceIgnoresCancellation(string cancel)
    {
        var clipboard = new MemoryClipboard();
        using var stop = new CancellationTokenSource();
        using var presses = new DictationPresses(clipboard, stop.Token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<Message> messages = [];
        int number = 0;
        using var http = new HttpClient(new Fake(async (_, root, _) =>
        {
            if (root.TryGetProperty("data", out _)) return Transcript(++number == 1 ? "上一句" : "下一句");
            if (number == 2) return Translated("Next.");
            await release.Task;
            return Translated("Previous.");
        }));
        var t = new Translator(new("demo", client: http), messages.Add, Assert.Fail, stop.Token);
        var old = t.DictateAsync(Spoken(), presses.Begin());
        Assert.False(old.IsCompleted);
        if (cancel == "new_press") await t.DictateAsync(Spoken(), presses.Begin());
        else stop.Cancel();
        release.SetResult();
        await old;
        if (cancel == "new_press")
        {
            Assert.Equal("Next", Assert.Single(clipboard.Writes));
            Assert.Equal("Next", Assert.Single(messages).Translation);
        }
        else
        {
            Assert.Empty(messages);
            Assert.Empty(clipboard.Writes);
        }
    }

    [Fact]
    public async Task DictationRechecksCancellationInsideTheClipboardLock()
    {
        using var stop = new CancellationTokenSource();
        var clipboard = new MemoryClipboard { BeforeWrite = stop.Cancel };
        using var presses = new DictationPresses(clipboard, stop.Token);
        await Assert.ThrowsAsync<OperationCanceledException>(() => presses.Begin().CopyAsync("Wait."));
        Assert.Empty(clipboard.Writes);
    }

    [Fact]
    public async Task DictationOnlySessionStartsWithoutOcrOrNetwork()
    {
        using var stop = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipboard = new MemoryClipboard();
        var session = new LiveSession(new Options { DictationEnabled = true, TextEnabled = false, Microphone = "test" },
            new(""), _ => Assert.Fail(), _ => { }, Assert.Fail, stop.Token)
        {
            ReplyClipboard = clipboard,
            RunAudio = (_, token) => { waiting.TrySetResult(); return Task.Delay(Timeout.Infinite, token); },
            CreateOcr = () => throw new InvalidOperationException("OCR should stay off"),
            ReplyPhaseChanged = (_, _) => Assert.Fail("No shortcut pressed")
        };
        var run = session.RunAsync();
        try { await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3)); }
        finally { stop.Cancel(); }
        try { await run; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Assert.False(session.ReadsCable);
        Assert.False(session.ReadsChat);
        Assert.Equal(0, session.Scans);
        Assert.Equal(0, session.VoiceSegments);
        Assert.Equal(0, session.Translator.Stats.Calls);
        Assert.Empty(clipboard.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DictationCloudFailureLeavesClipboardUntouched(bool beforeRecognition)
    {
        using var http = new HttpClient(new Fake((_, root, _) => Task.FromResult(!beforeRecognition && root.TryGetProperty("data", out _)
            ? Transcript("等一下") : new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests))));
        var clipboard = new MemoryClipboard();
        using var presses = new DictationPresses(clipboard, default);
        List<string> warnings = [];
        List<ReplyPhase> phases = [];
        var live = new LiveSession(new(), new("demo", client: http), _ => Assert.Fail(), _ => { }, warnings.Add, default)
        {
            ReplyPhaseChanged = (_, phase) => phases.Add(phase)
        };
        await live.TranslateReplyAsync(Spoken(), presses.Begin());
        Assert.Equal(new[] { ReplyPhase.Translating, ReplyPhase.Idle }, phases);
        var t = live.Translator;
        Assert.Contains("限流", Assert.Single(warnings));
        Assert.Equal(0, clipboard.Attempts);
        Assert.Equal(beforeRecognition ? 1 : 2, t.Stats.Calls);
        Assert.Equal(1, t.Stats.Dropped);
    }
}
