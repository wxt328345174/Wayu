using System.Net;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Wayu.Tests;

public partial class VoiceTests
{
    // The stub maps synthetic frame markers to the boundary probability. No recording devices.
    sealed class Marker : IVoiceDetector
    {
        public float Probability(ReadOnlySpan<short> frame)
        {
            Assert.Equal(512, frame.Length);
            return frame[0] == 2100 ? .5f : .49f;
        }
        public void Reset() { }
    }

    static short[] Sound(int ms, short amplitude = 2100) => Enumerable.Repeat(amplitude, ms * 16).ToArray();

    [Fact]
    public void AudioExistsOnlyInsideGateAndTailSentOnce()
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        for (int i = 0; i < 20; i++) gate.Feed(Sound(120), 200 * i);
        Assert.Empty(clips);
        gate.Gate(true);
        gate.Feed(Sound(92), 4100);
        gate.Gate(true); // overlapping speakers
        gate.Feed(Sound(53), 4153);
        gate.Gate(false);
        gate.Feed(Sound(50, 6000), 4203);
        gate.Gate(false);
        var clip = Assert.Single(clips);
        Assert.Equal(145, clip.DurationMs);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(clip.Wav, 0, 4));
        Assert.Equal(16000, BitConverter.ToInt32(clip.Wav, 24));
        Assert.Equal(clip.Wav.Length - 44, BitConverter.ToInt32(clip.Wav, 40));
        Assert.Equal((short)2100, BitConverter.ToInt16(clip.Wav, clip.Wav.Length - 2));
    }

    [Fact]
    public void NaturalPausesSplitWithoutReleasing()
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true);
        gate.Feed(Sound(192), 292);
        gate.Feed(Sound(320, 0), 612);
        Assert.Single(clips);
        Assert.True(gate.Open);
        gate.Feed(Sound(80), 692);
        gate.Gate(false);
        Assert.Equal(2, clips.Count);
        Assert.Equal(100, clips[0].Start);
        Assert.Equal(292, clips[0].LastSound);
        Assert.Equal(252, clips[0].DurationMs);
        Assert.Equal(80, clips[1].DurationMs);
    }

    [Fact]
    public void SilenceAndCancellationProduceNothing()
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true);
        gate.Feed(Sound(700, 10), 700);
        gate.Feed(Sound(80), 780);
        gate.Discard();
        gate.Gate(false);
        Assert.Empty(clips);
    }

    [Fact]
    public void CableOnlyAndPressToTalkAreSeparateChoices()
    {
        Assert.True(AudioChoice.IsCable("VB-Audio Virtual Cable"));
        Assert.True(AudioChoice.IsCable("VB-Audio Cable A"));
        Assert.False(AudioChoice.IsCable("CABLE Output"));
        var mic = new AudioChoice("mic", "CABLE Output");
        var cable = new AudioChoice("cable", "CABLE Out 16ch", true);
        var options = new Options { TeamVoiceEnabled = true, TeamInput = mic.Id };
        Assert.NotNull(AudioChoice.Validate(options, [mic, cable]));
        options.TeamInput = cable.Id;
        Assert.NotNull(AudioChoice.Validate(options, [mic]));
        Assert.Null(AudioChoice.Validate(options, [cable]));
        options.PushToTalk = 'V';
        Assert.Null(AudioChoice.Validate(options, [cable]));
        options.SelfVoiceEnabled = true;
        Assert.NotNull(AudioChoice.Validate(options, [mic, cable]));
        options.Microphone = cable.Id;
        Assert.NotNull(AudioChoice.Validate(options, [mic, cable]));
        options.Microphone = mic.Id;
        Assert.Null(AudioChoice.Validate(options, [mic, cable]));
        options.PushToTalk = 999;
        Assert.NotNull(AudioChoice.Validate(options, [mic, cable]));
    }

    [Fact]
    public void LegacyVoiceConsentAndScreenCalibrationCannotOpenCable()
    {
        var old = JsonSerializer.Deserialize<Options>("""{"VoiceEnabled":true,"Output":"mix","Self":"test","Cards":{},"ScreenW":1280,"ScreenH":720}""")!;
        Assert.False(old.TeamVoiceEnabled);
        Assert.False(old.SelfVoiceEnabled);
        Assert.Empty(old.TeamInput);
        Assert.Equal('V', old.PushToTalk);
        Assert.False(old.NeedsMicrophone);
        Assert.True(old.SizeMatches(1920, 1080));
        var config = old with { TeamInput = "cable", TeamVoiceEnabled = true, TextEnabled = false, PushToTalk = 5 };
        var json = JsonSerializer.Serialize(config);
        Assert.DoesNotContain("Cards", json);
        Assert.DoesNotContain("\"Self\"", json);
        Assert.Equal(config, JsonSerializer.Deserialize<Options>(json));
        config.Apply(new Region(1, 1, 500, 200), 1280, 720);
        Assert.False(config.SizeMatches(1920, 1080));
        var session = new LiveSession(config, new(""), _ => { }, _ => { }, Assert.Fail, default);
        Assert.True(session.ReadsVoice);
        Assert.False(session.ReadsChat);
    }

    [Fact]
    public void SavedCableAndTalkKeyDoNotEnablePersonalVoiceOnUpgrade()
    {
        var saved = JsonSerializer.Deserialize<Options>(
            """{"CableVoiceEnabled":true,"PushToTalk":86,"TeamInput":"cable","Microphone":"mic","DictationEnabled":true}""")!;
        Assert.True(saved.TeamVoiceEnabled);
        Assert.False(saved.SelfVoiceEnabled);
        Assert.True(saved.DictationEnabled);
        Assert.Equal('V', saved.PushToTalk);
        Assert.Equal("mic", saved.Microphone);
        Assert.Equal(TalkKey.Mouse4, saved.DictationKey);
        var personal = saved with { SelfVoiceEnabled = true, TeamVoiceEnabled = false };
        Assert.Equal(personal, JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(personal)));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void CablePersonalVoiceAndDictationRouteIndependently(bool team, bool self, bool dictation)
    {
        var mic = new AudioChoice("mic", "test");
        var cable = new AudioChoice("cable", "test", true);
        var options = new Options
        {
            TextEnabled = false, TeamVoiceEnabled = team, SelfVoiceEnabled = self, DictationEnabled = dictation,
            PushToTalk = 'V', Microphone = mic.Id, TeamInput = cable.Id
        };
        Assert.Null(AudioChoice.Validate(options, [mic, cable]));
        Assert.Equal(team, AudioChoice.Validate(options, [mic]) != null);
        Assert.Equal(self || dictation, AudioChoice.Validate(options, [cable]) != null);
        Assert.Equal(self, AudioChoice.Validate(options with { PushToTalk = 0 }, [mic, cable]) != null);
        var live = new LiveSession(options, new(""), _ => Assert.Fail(), _ => { }, Assert.Fail, default);
        Assert.Equal(team, live.ReadsCable);
        Assert.Equal(self || dictation, live.ReadsMicrophone);
        Assert.Equal(team || self || dictation, live.ReadsVoice);
        Assert.False(live.ReadsChat);
        int down = 0;
        var keys = new MicrophoneKeys(options, key => down == key);
        Assert.Null(keys.Next());
        down = 'V';
        Assert.Equal(self ? Source.Voice : (Source?)null, keys.Next());
        down = 0;
        Assert.Null(keys.Next());
        down = TalkKey.Mouse4;
        Assert.Equal(dictation ? Source.Dictation : (Source?)null, keys.Next());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task VoiceSessionRunsWithoutPixelsWhenOcrIsDisabledOrUnavailable(bool team, bool self)
    {
        foreach (var text in new[] { false, true })
        {
            using var stop = new CancellationTokenSource();
            int ocr = 0, warnings = 0, polls = 0;
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var session = new LiveSession(new Options
                { TextEnabled = text, TeamVoiceEnabled = team, SelfVoiceEnabled = self, PushToTalk = 'V' },
                new ModelServices(""), _ => Assert.Fail(), _ => { }, _ => warnings++, stop.Token)
            {
                CreateOcr = () => { ocr++; throw new InvalidOperationException(); },
                RunAudio = (_, token) => { polls++; waiting.TrySetResult(); return Task.Delay(Timeout.Infinite, token); },
                OpenCapture = (_, _, _) => throw new InvalidOperationException("Capture should not be opened"),
                FindScreen = _ => throw new InvalidOperationException("Screen should not be queried")
            };
            var worker = session.RunAsync();
            try { await waiting.Task.WaitAsync(TimeSpan.FromSeconds(3)); }
            finally { stop.Cancel(); }
            try { await worker; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Assert.Equal(text ? 1 : 0, ocr);
            Assert.Equal(ocr, warnings);
            Assert.True(polls > 0);
            Assert.Equal(0, session.Scans);
            Assert.Equal(0, session.Translator.Stats.Calls);
        }
    }

    [Fact]
    public void PreRollIsBoundedAndFalseStartsAreNotSent()
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true);
        gate.Feed(Sound(32), 32);
        gate.Feed(Sound(32, 20), 64);
        gate.Feed(Sound(32), 96);
        gate.Gate(false);
        Assert.Empty(clips);
        gate.Gate(true);
        gate.Feed(Sound(512, 9000), 700);
        gate.Feed(Sound(320, 45), 1020);
        gate.Feed(Sound(64), 1084);
        gate.Gate(false);
        var clip = Assert.Single(clips);
        Assert.Equal(700, clip.Start);
        Assert.Equal(384, clip.DurationMs);
        Assert.Equal(1084, clip.LastSound);
        Assert.Equal(45, BitConverter.ToInt16(clip.Wav, 44));
        Assert.Equal(2100, BitConverter.ToInt16(clip.Wav, 44 + 320 * 32));
    }

    [Fact]
    public void LongInputIsBoundedAndPacketGapsSeparateSentences()
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true);
        gate.Feed(Sound(6400), 6400);
        gate.Feed(Sound(100), 7200);
        gate.Gate(false);
        Assert.Equal(new[] { 5984, 416, 100 }, clips.Select(c => c.DurationMs));
        Assert.Equal(7100, clips[^1].Start);
    }

    [Fact]
    public void OverlappingInputsDiscardOnCancellationButFlushKeyUpOnlyOnce()
    {
        List<Clip> team = [], own = [];
        var remote = Permit.Capture;
        var key = Permit.Capture;
        var a = new VoiceGate(new Marker(), team.Add, () => remote);
        var b = new VoiceGate(new Marker(), own.Add, () => key);
        var bytes = MemoryMarshal.AsBytes(Sound(91).AsSpan());
        a.Samples(bytes, 0, 0, 0);
        b.Samples(bytes, 0, 0, 0);
        remote = Permit.Invalid;
        key = Permit.Released;
        a.Samples(bytes, 0, 0, 0);
        b.Samples(bytes, 0, 0, 0);
        remote = key = Permit.Capture;
        Assert.False(a.Poll());
        Assert.False(b.Poll());
        Assert.Empty(team);
        Assert.Equal(91, Assert.Single(own).DurationMs);
        Assert.Equal(new VoiceStats(1, 91, 0, 2, 0, 0, 1, Permit.Invalid), a.Stats);
        Assert.Equal(new VoiceStats(1, 91, 0, 3, 1, 0, 0, Permit.Released), b.Stats);
    }

    [Fact]
    public void DiscontinuityDropsOldSpeechAndSilentFlagIgnoresStaleBytes()
    {
        List<Clip> clips = [];
        var gate = new VoiceGate(new Marker(), clips.Add, () => Permit.Capture);
        var bytes = MemoryMarshal.AsBytes(Sound(96).AsSpan());
        gate.Samples(bytes, 0, 0, 0);
        gate.Samples(bytes, AudioClientBufferFlags.DataDiscontinuity | AudioClientBufferFlags.Silent, 0, 0);
        for (int i = 0; i < 4; i++) gate.Samples(bytes, AudioClientBufferFlags.Silent, 0, 0);
        Assert.Empty(clips);
        Assert.Equal("packets=6 receivedMs=576 silentMs=480 voicedFrames=3 segments=0 gaps=1 discarded=1", gate.Stats.Fields);
        gate.Samples(bytes, 0, 0, 0);
        gate.Discard();
        Assert.False(gate.Poll());
        Assert.Empty(clips);
        Assert.Equal(2, gate.Stats.Discarded);
    }

    [Fact]
    public void RealSileroHasIndependentStreamStateAndRejectsSyntheticNoise()
    {
        using var silero = new SileroModel();
        var a = silero.CreateDetector();
        var b = silero.CreateDetector();
        var silence = new short[512];
        float first = a.Probability(silence);
        Assert.InRange(first, 0, .49f);
        var noise = new short[16000];
        var random = new Random(1440);
        for (int i = 0; i < noise.Length; i++) noise[i] = (short)random.Next(-4000, 4001);
        var gate = new Utterances(a, _ => Assert.Fail("False trigger"));
        gate.Gate(true);
        gate.Feed(noise, 1000);
        Assert.Equal(first, b.Probability(silence), 5);
        gate.Feed(new short[16000], 2000);
        gate.Gate(false);
        Assert.Equal(first, a.Probability(silence), 5);
    }

    [Fact]
    public void NoMoreAudioPacketsStillCompletesSentence()
    {
        List<Clip> clips = [];
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true); gate.Feed(Sound(96), 196); gate.CheckPause(498); gate.Gate(false);
        var clip = Assert.Single(clips);
        Assert.Equal(96, clip.DurationMs);
        Assert.Equal(196, clip.LastSound);
    }

    sealed class Fake(Func<HttpRequestMessage, JsonElement, CancellationToken, Task<HttpResponseMessage>> run) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            using var data = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(token));
            return await run(req, data.RootElement, token);
        }
    }
    static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };
    static HttpResponseMessage Translated(string zh) => Json(new { choices = new[] { new { message = new { content = zh } } } });
    static HttpResponseMessage Transcript(string words) => Json(new { output = new { text = words }, status = "completed" });

    [Fact]
    public async Task RequestContainsNoSpeakerOrImageAndCachePreservesBothEvents()
    {
        List<Message> messages = [];
        string sent = "";
        using var http = new HttpClient(new Fake((request, root, _) =>
        {
            sent = request.RequestUri!.ToString() + " " + root.GetProperty("messages")[0].GetProperty("content").GetString();
            return Task.FromResult(Translated("等我轉點"));
        }));
        var translator = new Translator(new ModelServices("demo", client: http), messages.Add, Assert.Fail, default);
        var row = Assert.Single(ChatParser.Parse(["(隊伍) 聖祈: wait for me to rotate"]));
        await translator.ChatAsync(row, 123);
        await translator.ChatAsync(row, 200);
        Assert.StartsWith("https://tokenhub.tencentmaas.com/v1/chat/completions", sent);
        Assert.Contains("wait for me to rotate", sent);
        Assert.DoesNotContain("聖祈", sent);
        Assert.DoesNotContain("隊伍", sent);
        Assert.DoesNotContain("image", sent);
        Assert.Equal(1, translator.Stats.Calls);
        Assert.Equal(2, messages.Count);
        Assert.NotEqual(messages[0].Id, messages[1].Id);
        Assert.All(messages, message => Assert.Equal("等我轉點", message.Chinese));
    }

    [Fact]
    public async Task MockAsrShowsNonEnglishOnceWithoutMtAndReceivesOnlyWav()
    {
        string[] words = ["中路两个", "先别走", "wait，先别走", "別 peek", "了解です", "120", "Two mid",
            "Don't rotate", "", "……", "[BLANK_AUDIO]", "［背景音乐］", "<|nospeech|>"];
        List<Message> messages = [];
        int calls = 0;
        List<string> mtPrompts = [];
        var clips = new List<Clip>();
        var gate = new Utterances(new Marker(), clips.Add);
        gate.Gate(true); gate.Feed(Sound(271), 280); gate.Gate(false);
        var clip = Assert.Single(clips);
        using var http = new HttpClient(new Fake((req, root, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/chat/completions"))
            {
                mtPrompts.Add(root.GetProperty("messages")[0].GetProperty("content").GetString()!);
                return Task.FromResult(Translated($"模拟译文 {mtPrompts.Count}"));
            }
            Assert.Equal("/v1/tenlai/asrproxy/hy/sentence_recognition", req.RequestUri!.AbsolutePath);
            Assert.Equal("hy-asr-3.0", root.GetProperty("model").GetString());
            Assert.Equal(1, root.GetProperty("source_type").GetInt32());
            Assert.Equal(clip.Wav.Length, root.GetProperty("data_len").GetInt32());
            Assert.Equal(clip.Wav, root.GetProperty("data").GetBytesFromBase64());
            return Task.FromResult(Transcript(words[calls++]));
        }));
        var t = new Translator(new ModelServices("demo", client: http), messages.Add, Assert.Fail, default);
        for (int i = 0; i < words.Length; i++) await t.VoiceAsync(clip, i % 2 == 1);
        Assert.Equal(words.Length, calls);
        Assert.Equal(words.Length + 2, t.Stats.Calls);
        Assert.Equal(new[] { Lexicon.Prompt("Two mid"), Lexicon.Prompt("Don't rotate") }, mtPrompts);
        Assert.Equal(words.Take(6).Concat(["模拟译文 1", "模拟译文 2"]), messages.Select(m => m.Chinese));
        Assert.Equal("Two mid", messages[6].Original);
        Assert.Equal(new[] { "队友", "我", "队友", "我", "队友", "我", "队友", "我" },
            messages.Select(m => m.Speaker));
        Assert.All(messages.Take(6), m =>
        {
            Assert.True(m.OriginalOnly);
            Assert.Equal(m.Original, new Caption(m, true).Primary);
            Assert.Null(new Caption(m, true).Secondary);
            Assert.Equal(m.Original, new Caption(m, false).Primary);
        });
        Assert.NotNull(new Caption(messages[6], true).Secondary);
        Assert.Equal(271 * words.Length, t.Stats.AudioMs);
    }

    [Fact]
    public async Task FailedRecognitionDoesNotPublishSubtitle()
    {
        var messages = new List<Message>();
        var warnings = new List<string>();
        using var http = new HttpClient(new Fake((req, _, _) =>
        {
            Assert.EndsWith("sentence_recognition", req.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        }));
        var t = new Translator(new ModelServices("demo", client: http), messages.Add, warnings.Add, default);
        await t.VoiceAsync(new(1, 100, new byte[3244]));
        Assert.Empty(messages);
        Assert.Single(warnings);
        Assert.Equal(1, t.Stats.Calls);
    }

    [Fact]
    public async Task LateCloudResponseDoesNotBlockChatAndPauseCancelsDelivery()
    {
        using var stop = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new Fake(async (_, _, _) =>
        {
            await release.Task;
            return Translated("迟到的消息");
        }));
        var messages = new List<Message>();
        var t = new Translator(new ModelServices("demo", client: http), messages.Add, Assert.Fail, stop.Token);
        var first = t.ChatAsync(new("TEAM", "A", "please wait another minute"), 0);
        await t.ChatAsync(new("TEAM", "B", "等等"), 2);
        Assert.Equal("等等", Assert.Single(messages).Chinese);
        stop.Cancel(); release.SetResult(); await first;
        Assert.Single(messages);
    }

    [Fact]
    public async Task RateLimitDoesNotBlockLaterMessages()
    {
        int requests = 0;
        using var http = new HttpClient(new Fake((_, _, _) => Task.FromResult(++requests == 1
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : Translated("模拟译文"))));
        List<Message> rows = []; List<string> warnings = [];
        var t = new Translator(new ModelServices("demo", client: http), rows.Add, warnings.Add, default);
        await t.ChatAsync(new("TEAM", "A", "come and meet me"), 0);
        await t.ChatAsync(new("TEAM", "A", "go B"), 1);
        Assert.Contains("限流", Assert.Single(warnings));
        Assert.Equal("模拟译文", Assert.Single(rows).Chinese);
        Assert.Equal(2, requests);
    }
}
