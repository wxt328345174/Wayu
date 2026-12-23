using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Wayu.Tests;

internal sealed class MemoryVault : IModelVault
{
    public Dictionary<string, string> Values { get; } = new();
    public List<string> Reads { get; } = [];
    public int FailWriteAt { get; set; }
    public bool FailRead { get; set; }
    int writes;

    public string? Read(string target)
    {
        Reads.Add(target);
        return FailRead ? null : Values.GetValueOrDefault(target, "");
    }

    public bool Write(string target, string key)
    {
        if (++writes == FailWriteAt) return false;
        if (key == "") Values.Remove(target);
        else Values[target] = key;
        return true;
    }
}

public partial class ModelTests
{
    sealed class Handler(Func<HttpRequestMessage, Task<object>> reply, HttpStatusCode status) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(await reply(request))) };
    }

    static HttpClient Http(Func<HttpRequestMessage, Task<object>> reply, HttpStatusCode status = HttpStatusCode.OK) =>
        new(new Handler(reply, status));

    static ModelProfile Preset(string provider, bool voice = false)
    {
        var p = Providers.Find(provider, voice)!.Preset(voice);
        return provider == "bailian"
            ? p with { Workspace = "llm-test", Address = Providers.BailianBase("llm-test") }
            : p;
    }

    static ModelEndpoint Endpoint(string provider, bool voice = false) => ModelEndpoint.Resolve(Preset(provider, voice), voice);
    static ModelEndpoint QwenMtEndpoint() => ModelEndpoint.Resolve(Preset("bailian") with { Model = "qwen-mt-flash" }, false);
    static object Chat(string text) => new { choices = new[] { new { finish_reason = "stop", message = new { content = text } } } };

    static string VerifyTranslationMessages(JsonElement root, ModelEndpoint endpoint, TranslationPlan plan,
        string text, Source source)
    {
        var profile = endpoint.Profile;
        Assert.Equal(profile.Model, root.GetProperty("model").GetString());
        // Keep the expected wire format independent of the client's format selector.
        bool split = (profile.Provider, profile.Model) switch
        {
            ("deepseek", "deepseek-flash" or "deepseek-v4-pro") => profile.Address == Providers.DeepSeek.Address,
            ("bailian", "qwen-flash" or "qwen3.7-flash" or "qwen3.8-flash") => true,
            ("tencent", "hy4-flash") => profile.Address == Providers.Tencent.Address,
            (Providers.SiliconId, Providers.SiliconDeepSeek) => true,
            _ => false
        };
        bool structured = profile.Provider == "bailian" && profile.Model == "qwen-mt-flash";
        Assert.Equal(structured, root.TryGetProperty("translation_options", out _));
        var messages = root.GetProperty("messages");
        Assert.Equal(split ? 2 : 1, messages.GetArrayLength());
        var user = messages[split ? 1 : 0];
        Assert.Equal("user", user.GetProperty("role").GetString());
        string content = user.GetProperty("content").GetString()!;
        if (structured)
        {
            Assert.Equal(text, content);
            return content;
        }

        string inline = plan.Compose(text, source).Prompt;
        if (!split)
        {
            Assert.Equal(inline, content);
            return content;
        }
        Assert.Equal(text, content);
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        string system = messages[0].GetProperty("content").GetString()!;
        Assert.EndsWith("\n" + text, inline);
        Assert.Equal(inline[..^(text.Length + 1)], system);
        // Reuse the same glossary and instruction assertions across both chat formats.
        return system + "\n" + content;
    }

    sealed class TestClipboard : IReplyClipboard
    {
        public uint Sequence => 0;
        public string? Written;
        public CopyResult TryWrite(string text, uint expected, Action checkCurrent)
        {
            checkCurrent();
            Written = text;
            return CopyResult.Copied;
        }
    }

    public static IEnumerable<object[]> TranslationModes()
    {
        foreach (var provider in Providers.All)
        foreach (var model in provider.Models(false))
        foreach (bool japan in new[] { false, true })
            yield return [provider.Id, model, japan];
    }

    [Theory]
    [MemberData(nameof(TranslationModes))]
    public async Task LegacyPromptAndTermOverridesCannotReplaceResourceInstructions(string provider, string model, bool japan)
    {
        var settings = Options.Decode("""
            {"EnglishPrompt":"ignored-prompt","TermStyle":"bilingual","JapanesePrompt":"ignored-prompt",
             "HongKongRules":{"UseTerms":false},"JapanRules":{"UseTerms":false},
             "PersonalTerms":[{"Chinese":"捷风","English":"ignored-term","Japanese":"ignored-term"}]}
            """);
        settings.JapanMode = japan;
        var plan = new TranslationPlan(settings);
        string instruction = plan.Instruction(Source.Dictation);
        Assert.DoesNotContain("ignored-prompt", instruction);
        string expected = japan ? "ジェット" : "Jett";
        var endpoint = ModelEndpoint.Resolve(Preset(provider) with { Model = model }, false);
        foreach (bool hit in new[] { true, false })
        {
            string phrase = hit ? "捷风来了" : "我来了";
            using var http = Http(async request =>
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
                var root = json.RootElement;
                var content = VerifyTranslationMessages(root, endpoint, plan, phrase, Source.Dictation);
                if (model == "qwen-mt-flash")
                {
                    Assert.Equal(phrase, content);
                    var options = root.GetProperty("translation_options");
                    Assert.Equal(instruction, options.GetProperty("domains").GetString());
                    Assert.Equal(hit, options.TryGetProperty("terms", out var terms));
                    if (hit)
                    {
                        var term = Assert.Single(terms.EnumerateArray());
                        Assert.Equal("捷风", term.GetProperty("source").GetString());
                        Assert.Equal(expected, term.GetProperty("target").GetString());
                    }
                }
                else
                {
                    string prefix = hit ? $"Suggested terms\n捷风 -> {expected}\n" : "";
                    Assert.Equal(prefix + instruction + "\n" + phrase, content);
                }
                return Chat(japan ? "来たよ" : "Coming");
            });
            await new ModelClient(endpoint, "demo", http).TranslateAsync(phrase, default, true, plan);
        }
    }

    [Theory]
    [MemberData(nameof(TranslationModes))]
    public async Task DictationCalloutsReachAllCandidateModels(string provider, string model, bool japan)
    {
        const string line = "我打了捷风120，保住你的狂徒。";
        string reply = japan ? "ジェットに120入れた、ヴァンダルをセーブして。" : "Hit Jett for 120, save your Vandal.";
        string[] expected = japan ? ["ジェット", "ヴァンダル"] : ["Jett", "Vandal"];
        var plan = new TranslationPlan(new Options { JapanMode = japan });
        string instruction = plan.Instruction(Source.Dictation);
        Assert.Contains("damage", instruction);
        Assert.Contains("remaining HP", instruction);
        var endpoint = ModelEndpoint.Resolve(Preset(provider) with { Model = model }, false);
        using var http = Http(async request =>
        {
            Assert.Equal(endpoint.Request, request.RequestUri);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
            var root = json.RootElement;
            string content = VerifyTranslationMessages(root, endpoint, plan, line, Source.Dictation);
            if (model == "qwen-mt-flash")
            {
                Assert.Equal(line, content);
                var options = root.GetProperty("translation_options");
                Assert.Equal(japan ? "Japanese" : "English", options.GetProperty("target_lang").GetString());
                Assert.Equal(instruction, options.GetProperty("domains").GetString());
                var targets = options.GetProperty("terms").EnumerateArray().Select(t => t.GetProperty("target").GetString()).ToArray();
                Assert.All(expected, term => Assert.Contains(term, targets));
                Assert.DoesNotContain(targets, target => target!.Contains("120"));
            }
            else
            {
                Assert.EndsWith(instruction + "\n" + line, content);
                Assert.All(expected, term => Assert.Contains(" -> " + term + "\n", content));
                Assert.DoesNotContain("120", content[..^line.Length]);
            }
            Assert.DoesNotContain("{武器}", content);
            Assert.DoesNotContain("{特工}", content);
            return Chat(reply);
        });
        var client = new ModelClient(endpoint, "demo", http);
        Assert.Equal(reply, await client.TranslateAsync(line, default, plan: plan, source: Source.Dictation));
    }

    [Theory]
    [MemberData(nameof(TranslationModes))]
    public async Task DictationChecksTheOriginalLineBeforeClipboardAndCache(string provider, string model, bool japan)
    {
        var mt = ModelEndpoint.Resolve(Preset(provider) with { Model = model }, false);
        var asr = Endpoint("tencent", true);
        string valid = japan ? "了解。" : "Got it.";
        string command = japan ? "／all 了解です" : "／all wait";
        string extra = japan ? "待って" : "Wait.";
        string secondLine = japan ? "説明" : "  ／all wait";
        string[] invalid = [command, $"{extra}\n{secondLine}", $"{extra}\u2028{secondLine}", $"{extra}\u2029{secondLine}"];
        int calls = 0;
        using var text = Http(_ =>
        {
            int i = calls++;
            return Task.FromResult(Chat(i < invalid.Length ? invalid[i] : japan ? valid : "Got\r\nit."));
        });
        using var speech = Http(_ => Task.FromResult<object>(new { status = "completed", output = new { text = "收到" } }));
        var services = new ModelServices(new(mt, "demo-key", text), new(asr, "demo-key", speech));
        var clipboard = new TestClipboard();
        using var presses = new DictationPresses(clipboard, default);
        var messages = new List<Message>();
        var errors = new List<string>();
        var t = new LiveSession(new Options { JapanMode = japan, DictationEnabled = true },
            services, messages.Add, _ => {}, errors.Add, default).Translator;
        foreach (var _ in invalid)
        {
            await t.DictateAsync(VoiceTests.SyntheticClip(true), presses.Begin());
            Assert.Null(clipboard.Written);
            Assert.Empty(messages);
        }
        Assert.Equal(invalid.Length, errors.Count);
        for (int i = 0; i < 2; i++)
        {
            clipboard.Written = null;
            await t.DictateAsync(VoiceTests.SyntheticClip(true), presses.Begin());
            Assert.Equal(japan ? "了解" : "Got it", clipboard.Written);
            Assert.Equal(clipboard.Written, messages[^1].Translation);
        }
        Assert.Equal(invalid.Length + 1, calls);
        Assert.Equal(2, messages.Count);
        Assert.All(messages, m => Assert.Equal(CopyResult.Copied, m.Copy));
    }

    [Theory]
    [InlineData(false, "Hush", "瑕疵")]
    [InlineData(true, "ハッシュ", "瑕疵")]
    [InlineData(false, "Hush", "瑕疵，帮我看一下")]
    [InlineData(true, "ハッシュ", "瑕疵，帮我看一下")]
    public async Task DictationKeepsDistinctTranscriptsThroughTermsAndCache(bool japan, string target, string transcript)
    {
        int asr = 0, mt = 0;
        using var speech = Http(_ => Task.FromResult<object>(new
            { status = "completed", output = new { text = ++asr == 2 ? "遐思" : transcript } }));
        using var text = Http(async request =>
        {
            mt++;
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
            var messages = doc.RootElement.GetProperty("messages");
            string? prompt = messages[0].GetProperty("content").GetString();
            Assert.Equal(mt == 1 ? transcript : "遐思", messages[1].GetProperty("content").GetString());
            if (mt == 1)
            {
                Assert.DoesNotContain($"遐思 -> {target}", prompt);
                return Chat(japan ? "キズ" : "Flaw");
            }
            Assert.Contains($"遐思 -> {target}", prompt);
            return Chat(target);
        });
        var services = new ModelServices(new(Endpoint("deepseek"), "demo", text), new(Endpoint("tencent", true), "demo", speech));
        var clipboard = new TestClipboard();
        using var presses = new DictationPresses(clipboard, default);
        var rows = new List<Message>();
        var translator = new Translator(services, rows.Add, Assert.Fail, default)
            { Plan = new(new Options { JapanMode = japan, TeamVoiceChineseFilter = false }) };
        for (int i = 0; i < 2; i++)
            await translator.DictateAsync(VoiceTests.SyntheticClip(true), presses.Begin());
        Assert.Equal(target, clipboard.Written);
        Assert.Equal([transcript, "遐思"], rows.Select(m => m.Original));
        await translator.DictateAsync(VoiceTests.SyntheticClip(true), presses.Begin());
        Assert.Equal(japan ? "キズ" : "Flaw", clipboard.Written);
        if (!japan)
        {
            await translator.VoiceAsync(VoiceTests.SyntheticClip(true));
            Assert.Equal(transcript, rows[^1].Original);
        }
        Assert.Equal(2, mt);
    }

    public static IEnumerable<object[]> ModelPairs()
    {
        foreach (var mt in Providers.All)
        foreach (var text in mt.Models(false))
        foreach (var asr in Providers.All)
        foreach (var voice in asr.Models(true))
        foreach (bool japan in new[] { false, true })
            foreach (bool defaults in new[] { true, false })
            yield return [mt.Id, text, asr.Id, voice, japan, defaults];
    }

    [Theory]
    [MemberData(nameof(ModelPairs))]
    public async Task AllPresetsSendOnlyCurrentLine(string provider, string model, string speech, string voice, bool japan, bool defaults)
    {
        var mt = ModelEndpoint.Resolve(Preset(provider) with { Model = model }, false);
        var asr = ModelEndpoint.Resolve(Preset(speech, true) with { Model = voice }, true);
        // Even imported legacy settings must never cause a transcript to be forwarded again.
        const string legacy = """
            {"RecognitionHistory":true,"TranslationHistory":true,
             "HistoryTemplate":"OLD {上文}","SpeechHistoryTemplate":"OLD {上文}",
             "VoiceContext":"TEAMREF","DictationContext":"KEYREF",
             "VoiceWords":"TEAMWORD","DictationWords":"KEYWORD"}
            """;
        var settings = defaults ? new Options() : Options.Decode(
            $$"""{"TeamVoiceLanguage":"en","HongKongRules":{{legacy}},"JapanRules":{{legacy}}}""");
        settings.JapanMode = japan;
        settings.TextEnabled = settings.TeamVoiceEnabled = settings.DictationEnabled = true;
        var plan = new TranslationPlan(new Options { JapanMode = japan });
        var timeline = new Timeline(Timeline.HistoryCapacity);
        var input = new[] { "previousTestCall", japan ? "ジェット one HP" : "Jett 在 heaven", "捷风残血", "watch flank" };
        string outgoing = japan ? "ジェットはロー" : "Jett lit";
        string[] replies = ["previousTestReply", "捷风在高台", outgoing, "看绕后"];
        var captured = new List<(Uri? Uri, string Body)>();
        int step = 0;
        // Qwen3 ASR and Bailian translation share the chat/completions URL.
        async Task<object> Reply(HttpRequestMessage req, bool audio)
        {
            string body;
            if (req.Content is MultipartFormDataContent form)
            {
                var parts = form.ToArray();
                bool silicon = speech == Providers.SiliconId;
                Assert.Equal(silicon ? 2 : 1, parts.Length);
                if (silicon)
                    Assert.Equal(voice, await parts[1].ReadAsStringAsync());
                body = Convert.ToBase64String(await parts[0].ReadAsByteArrayAsync());
            }
            else body = await req.Content!.ReadAsStringAsync();
            captured.Add((req.RequestUri, body));
            if (!audio) return Chat(replies[step]);
            string text = input[step];
            return voice switch
            {
                Providers.QwenAudioAsr => new { output = new { sentence = new { text } } },
                Providers.QwenAsr => Chat(text),
                Providers.HyAsr => new { status = "completed", output = new { text } },
                Providers.DeepSeekAsr or Providers.SiliconQwenAsr => new { text },
                Providers.SiliconSenseVoice => new { text = "<|en|><|NEUTRAL|><|Speech|><|withitn|>" + text },
                _ => throw new InvalidOperationException()
            };
        }
        using var textHttp = Http(req => Reply(req, false));
        using var speechHttp = Http(req => Reply(req, true));
        var services = new ModelServices(new(mt, "demo-key", textHttp), new(asr, "demo-key", speechHttp));
        var clipboard = new TestClipboard();
        using var presses = new DictationPresses(clipboard, default);
        var t = new LiveSession(settings, services, msg => timeline.Add(msg), _ => {}, Assert.Fail, default).Translator;
        for (; step < input.Length; step++)
        {
            captured.Clear();
            bool dict = step == 2, chat = step == 3;
            var clip = chat ? null : VoiceTests.SyntheticClip(dict);
            if (chat) await t.ChatAsync(new("队伍", "SampleNickname", input[step]), Environment.TickCount64);
            else if (dict) await t.DictateAsync(clip!, presses.Begin());
            else await t.VoiceAsync(clip!);
            if (chat && japan)
            {
                Assert.Empty(captured);
                Assert.Equal(3, timeline.Recent(8).Length);
                continue;
            }
            var captions = timeline.Recent(8);
            Assert.Equal(step + 1, captions.Length);
            Assert.Equal(input[step], captions[^1].Secondary);
            Assert.Equal(replies[step], captions[^1].Primary);
            Assert.Equal(dict ? Source.Dictation : chat ? Source.Chat : Source.Voice, captions[^1].Message.Source);
            if (dict)
            {
                Assert.Equal(CopyResult.Copied, captions[^1].Message.Copy);
                Assert.Equal(japan, captions[^1].Message.JapaneseOutput);
            }
            Assert.Equal(chat ? 1 : 2, captured.Count);
            foreach (var (_, body) in captured)
            {
                Assert.DoesNotContain("SampleNickname", body);
                Assert.DoesNotContain("OLD", body);
                Assert.DoesNotContain("TEAMREF", body);
                Assert.DoesNotContain("KEYREF", body);
                Assert.DoesNotContain("TEAMWORD", body);
                Assert.DoesNotContain("KEYWORD", body);
                Assert.DoesNotContain(replies[0], body);
                if (step != 0) Assert.DoesNotContain(input[0], body);
            }
            if (!chat)
            {
                Assert.Equal(asr.EffectiveRequest, captured[0].Uri);
                VerifySpeechRequest(voice, captured[0].Body, clip!.Wav, plan, dict);
            }
            Assert.Equal(mt.Request, captured[^1].Uri);
            using var json = JsonDocument.Parse(captured[^1].Body);
            var root = json.RootElement;
            string expectedTerm = dict ? (japan ? "ジェット" : "Jett") : chat ? "绕后" : "杰特";
            var source = dict ? Source.Dictation : chat ? Source.Chat : Source.Voice;
            string line = VerifyTranslationMessages(root, mt, plan, input[step], source);
            string instruction = plan.Instruction(source);
            if (model == "qwen-mt-flash")
            {
                var opts = root.GetProperty("translation_options");
                Assert.Equal(input[step], line);
                Assert.Equal(dict ? "Chinese" : japan || step == 1 ? "auto" : "English", opts.GetProperty("source_lang").GetString());
                Assert.Equal(dict ? japan ? "Japanese" : "English" : "Chinese", opts.GetProperty("target_lang").GetString());
                Assert.Equal(instruction, opts.GetProperty("domains").GetString());
                if (step > 0) Assert.Contains(opts.GetProperty("terms").EnumerateArray(),
                    item => item.GetProperty("target").GetString() == expectedTerm);
            }
            else
            {
                Assert.False(root.TryGetProperty("translation_options", out _));
                Assert.EndsWith(instruction + "\n" + input[step], line);
                if (step > 0) Assert.Contains(" -> " + expectedTerm + "\n", line);
            }
            bool thinkingFlag = provider == "deepseek" || model == "hy4-flash";
            Assert.Equal(thinkingFlag, root.TryGetProperty("thinking", out var thinking));
            if (thinkingFlag) Assert.Equal("disabled", thinking.GetProperty("type").GetString());
            Assert.Equal(provider == "bailian" && model != "qwen-mt-flash" || model == Providers.SiliconDeepSeek,
                root.TryGetProperty("enable_thinking", out var enable));
            if (enable.ValueKind != JsonValueKind.Undefined) Assert.False(enable.GetBoolean());
        }
        Assert.Equal(outgoing, clipboard.Written);
    }

    static void VerifySpeechRequest(string model, string body, byte[] wav, TranslationPlan plan, bool dictate)
    {
        if (model is Providers.DeepSeekAsr or Providers.SiliconQwenAsr or Providers.SiliconSenseVoice)
        {
            Assert.Equal(wav, Convert.FromBase64String(body));
            return;
        }
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        Assert.Equal(model, root.GetProperty("model").GetString());
        if (model == Providers.HyAsr)
        {
            Assert.Equal(5, root.EnumerateObject().Count());
            Assert.Equal(wav, root.GetProperty("data").GetBytesFromBase64());
            return;
        }
        var hints = plan.Speech(dictate);
        bool direct = model == Providers.QwenAudioAsr;
        var messages = (direct ? root.GetProperty("input") : root).GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        var reference = Assert.Single(messages[0].GetProperty("content").EnumerateArray());
        Assert.Equal(direct ? "input_text" : "text", reference.GetProperty("type").GetString());
        var audio = Assert.Single(messages[1].GetProperty("content").EnumerateArray());
        Assert.Equal("data:audio/wav;base64," + Convert.ToBase64String(wav), audio.GetProperty("input_audio").GetProperty("data").GetString());
        Assert.NotEmpty(hints.Vocabulary!);
        if (direct)
        {
            Assert.Equal(hints.Context, reference.GetProperty("text").GetString());
            var p = root.GetProperty("parameters");
            var words = p.GetProperty("vocabulary").EnumerateObject().ToArray();
            Assert.Equal(hints.Vocabulary, words.Select(w => w.Name));
            Assert.All(words, w => Assert.Equal(hints.Weights?[w.Name] ?? 4, w.Value.GetInt32()));
            Assert.False(p.TryGetProperty("language", out _));
            Assert.Equal(plan.Japan || dictate, p.TryGetProperty("language_hints", out var languages));
            if (plan.Japan || dictate)
                Assert.Equal(dictate ? new[] { "zh" } : ["ja", "en"], languages.EnumerateArray().Select(x => x.GetString()));
        }
        else
        {
            Assert.Equal(hints.Context + "\n" + string.Join("、", hints.Vocabulary!), reference.GetProperty("text").GetString());
            Assert.Equal(dictate, root.GetProperty("asr_options").TryGetProperty("language", out var language));
            if (dictate) Assert.Equal("zh", language.GetString());
        }
    }

    [Theory]
    [InlineData(Providers.QwenAudioAsr)]
    [InlineData(Providers.QwenAsr)]
    public async Task SpeechReferenceAndVocabularyAreIndependent(string model)
    {
        var asr = ModelEndpoint.Resolve(Preset("bailian", true) with { Model = model }, true);
        bool direct = model == Providers.QwenAudioAsr;
        foreach (bool reference in new[] { false, true })
        foreach (bool words in new[] { false, true })
        {
            var hints = new SpeechHints(null, reference ? "static-ref" : null, words ? ["extra-word"] : null);
            using var http = Http(async request =>
            {
                string body = await request.Content!.ReadAsStringAsync();
                Assert.Equal(reference, body.Contains("static-ref"));
                Assert.Equal(words, body.Contains("extra-word"));
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (direct && words)
                    Assert.Equal(4, root.GetProperty("parameters").GetProperty("vocabulary").GetProperty("extra-word").GetInt32());
                var messages = (direct ? root.GetProperty("input") : root).GetProperty("messages");
                Assert.Equal(reference || !direct && words ? 2 : 1, messages.GetArrayLength());
                Assert.Equal("user", messages[messages.GetArrayLength() - 1].GetProperty("role").GetString());
                if (direct) return new { output = new { text = "ok" } };
                return Chat("ok");
            });
            var client = new ModelClient(asr, "demo", http);
            Assert.Equal("ok", await client.RecognizeAsync([0, 1], default, hints));
        }
    }

    [Fact]
    public async Task JapanBailianRoutesLanguageHintsAndBothMtDirections()
    {
        var plan = new TranslationPlan(new Options { JapanMode = true });
        using var http = Http(async req =>
        {
            using var json = JsonDocument.Parse(await req.Content!.ReadAsByteArrayAsync());
            var root = json.RootElement;
            if (root.TryGetProperty("parameters", out var p))
            {
                var langs = p.GetProperty("language_hints").EnumerateArray().Select(x => x.GetString()!).ToArray();
                Assert.False(p.TryGetProperty("language", out _));
                if (langs.Length == 2)
                {
                    Assert.Equal(["ja","en"], langs);
                    Assert.True(p.GetProperty("vocabulary").TryGetProperty("ジェット", out _));
                }
                else Assert.Equal(["zh"], langs);
                return new { output = new { text = "ok" } };
            }
            var opts = root.GetProperty("translation_options");
            bool outgoing = opts.GetProperty("target_lang").GetString() == "Japanese";
            Assert.Equal(outgoing ? "Chinese" : "auto", opts.GetProperty("source_lang").GetString());
            Assert.Equal(outgoing ? "ジェット" : "杰特", opts.GetProperty("terms")[0].GetProperty("target").GetString());
            return Chat(outgoing ? "ジェット" : "杰特");
        });
        var asr = new ModelClient(Endpoint("bailian", true), "demo", http);
        foreach (bool dictate in new[] { false, true })
            Assert.Equal("ok", await asr.RecognizeAsync([0, 1], default, plan.Speech(dictate)));
        var mt = new ModelClient(QwenMtEndpoint(), "demo", http);
        Assert.Equal("杰特", await mt.TranslateAsync("ジェット", default, plan: plan));
        Assert.Equal("ジェット", await mt.TranslateAsync("捷风", default, plan: plan, source: Source.Dictation));
    }

    [Fact]
    public void ProvidersDefaultToDeepSeekFlashAndBailianAudio31()
    {
        Assert.Equal(["bailian", "deepseek", "tencent", Providers.SiliconId], Providers.All.Select(p => p.Id));
        Assert.Equal([Providers.SiliconDeepSeek, Providers.SiliconHunyuan], Providers.Silicon.Text);
        Assert.Equal([Providers.SiliconQwenAsr, Providers.SiliconSenseVoice], Providers.Silicon.Audio!);
        Assert.Equal(["deepseek-flash", "deepseek-v4-pro"], Providers.DeepSeek.Text);
        Assert.Equal([Providers.DeepSeekAsr], Providers.DeepSeek.Audio!);
        Assert.Equal(["qwen-flash", "qwen3.7-flash", "qwen3.8-flash", "qwen-mt-flash"], Providers.Bailian.Text);
        Assert.Equal([Providers.QwenAudioAsr, Providers.QwenAsr], Providers.Bailian.Audio!);
        Assert.Equal(["hy-mt3-pro", "hy4-flash", "hy-mt3-lite"], Providers.Tencent.Text);
        Assert.Equal([Providers.HyAsr], Providers.Tencent.Audio!);

        var defaults = ModelAccounts.Defaults();
        Assert.Equal("deepseek", defaults.Translation.Provider);
        Assert.Equal("deepseek-flash", defaults.Translation.Model);
        Assert.True(ModelEndpoint.Resolve(defaults.Translation, false).OfficialDeepSeek);
        Assert.Equal("bailian", defaults.Speech.Provider);
        Assert.Equal(Providers.QwenAudioAsr, defaults.Speech.Model);
        Assert.True(defaults.Speech.IsUnconfiguredBailian);

        var vault = new MemoryVault();
        var store = new ModelStore(new Options { Services = defaults }, vault, _ => Assert.Fail());
        Assert.Null(store.Warning);
        Assert.False(store.Configured(false));
        Assert.False(store.Configured(true));
        Assert.False(store.Client(false).Configured);
        Assert.False(store.Client(true).Configured);
        Assert.Throws<HubException>(() => ModelEndpoint.Resolve(defaults.Speech, true));
        Assert.Empty(vault.Reads);
    }

    [Theory]
    [InlineData("bailian", "https://llm-test.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/chat/completions")]
    [InlineData("tencent", "https://tokenhub.tencentmaas.com/v1/chat/completions")]
    [InlineData("deepseek", "https://api.deepseek.com/chat/completions")]
    public async Task TranslationUsesEachProvidersWireFormatAndBothResourcePrompts(string provider, string uri)
    {
        var endpoint = provider == "bailian" ? QwenMtEndpoint() : Endpoint(provider);
        var plan = new TranslationPlan();
        int calls = 0;
        using var http = Http(async request =>
        {
            calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(uri, request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer demo-text", request.Headers.Authorization!.ToString());
            using var data = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
            var root = data.RootElement;
            Source source = calls == 1 ? Source.Voice : Source.Dictation;
            string phrase = calls == 1 ? "please watch mid" : "请在中路等我";
            var prompt = VerifyTranslationMessages(root, endpoint, plan, phrase, source);
            if (provider == "bailian")
            {
                Assert.Equal(phrase, prompt);
                var opts = root.GetProperty("translation_options");
                Assert.Equal(calls == 1 ? "English" : "Chinese", opts.GetProperty("source_lang").GetString());
                Assert.Equal(calls == 1 ? "Chinese" : "English", opts.GetProperty("target_lang").GetString());
                Assert.Equal(plan.Instruction(source), opts.GetProperty("domains").GetString());
                Assert.False(root.TryGetProperty("enable_thinking", out _));
            }
            else
            {
                if (provider == "deepseek")
                    Assert.Equal("disabled", root.GetProperty("thinking").GetProperty("type").GetString());
                Assert.Equal(provider == "deepseek" ? 3 : 2, root.EnumerateObject().Count());
            }
            return Chat(calls == 1 ? "请看中路" : "hold on");
        });
        var service = new ModelClient(endpoint, "demo-text", http);
        Assert.Equal("请看中路", await service.TranslateAsync("please watch mid", default));
        Assert.Equal("hold on", await service.TranslateAsync("请在中路等我", default, plan: plan, source: Source.Dictation));
        Assert.Equal("hold on", await service.TranslateAsync("请在中路等我", default, true));
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task BailianSkipsBothVoiceAndChatWhenOnlyEnglishIsASiteLetter()
    {
        const string words = "去Ａ点，两个";
        int recognitions = 0;
        using var http = Http(request =>
        {
            Assert.EndsWith("/generation", request.RequestUri!.AbsolutePath);
            recognitions++;
            return Task.FromResult<object>(new { output = new { text = words } });
        });
        var services = new ModelServices(new(QwenMtEndpoint(), "demo-text", http),
            new(Endpoint("bailian", true), "demo-voice", http));
        List<Message> messages = [];
        var translator = new Translator(services, messages.Add, Assert.Fail, default)
            { Plan = new(new Options { ChatChineseFilter = false, TeamVoiceChineseFilter = false }) };
        await translator.VoiceAsync(new(1, 100, Clip.EncodeWave([22, -25, 1, 5])));
        await translator.ChatAsync(new("TEAM", "sender", words), 101);
        Assert.Equal(1, recognitions);
        Assert.Equal(new[] { Source.Voice, Source.Chat }, messages.Select(m => m.Source));
        Assert.All(messages, m =>
        {
            Assert.True(m.OriginalOnly);
            Assert.Equal("去Ａ点，两个", m.Chinese);
        });
    }

    [Theory]
    [InlineData("tencent", "/v1/tenlai/asrproxy/hy/sentence_recognition")]
    [InlineData("bailian", "/api/v1/services/aigc/multimodal-generation/generation")]
    public async Task SpeechSendsOriginalInMemoryWaveOnlyToRecognition(string provider, string path)
    {
        byte[] wav = Clip.EncodeWave([22, -25, 1, 5]);
        var endpoint = Endpoint(provider, true);
        using var http = Http(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(path, request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer demo-voice", request.Headers.Authorization!.ToString());
            using var json = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
            var root = json.RootElement;
            Assert.Equal(endpoint.Profile.Model, root.GetProperty("model").GetString());
            if (provider == "tencent")
            {
                Assert.Equal(wav, root.GetProperty("data").GetBytesFromBase64());
                Assert.Equal(1, root.GetProperty("source_type").GetInt32());
                Assert.Equal("wav", root.GetProperty("voice_encode_format").GetString());
                Assert.Equal(wav.Length, root.GetProperty("data_len").GetInt32());
                return new { output = new { text = "  hello ", status = "completed" } };
            }
            Assert.Equal("disable", request.Headers.GetValues("X-DashScope-SSE").Single());
            var msg = Assert.Single(root.GetProperty("input").GetProperty("messages").EnumerateArray());
            var input = Assert.Single(msg.GetProperty("content").EnumerateArray());
            Assert.Equal("input_audio", input.GetProperty("type").GetString());
            Assert.Equal("data:audio/wav;base64," + Convert.ToBase64String(wav), input.GetProperty("input_audio").GetProperty("data").GetString());
            return new { output = new { text = "hello" } };
        });
        Assert.Equal("hello", await new ModelClient(endpoint, "demo-voice", http).RecognizeAsync(wav, default));
    }

    [Theory]
    [InlineData("deepseek-flash")]
    [InlineData("deepseek-v4-pro")]
    public async Task DeepSeekUsesGlossaryWithoutReturningReasoning(string model)
    {
        var endpoint = ModelEndpoint.Resolve(Preset("deepseek") with { Model = model }, false);
        using var http = Http(async request =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
            var root = json.RootElement;
            Assert.Equal("disabled", root.GetProperty("thinking").GetProperty("type").GetString());
            string prompt = VerifyTranslationMessages(root, endpoint, new TranslationPlan(), "Clove A main", Source.Voice);
            Assert.Contains("Clove -> 暮蝶", prompt);
            Assert.DoesNotContain("最近对话", prompt);
            return new { choices = new[] { new { message = new { reasoning_content = "hidden", content = "暮蝶在A大" } } } };
        });
        var client = new ModelClient(endpoint, "demo-text", http);
        Assert.Equal("暮蝶在A大", await client.TranslateAsync("Clove A main", default));
    }

    [Fact]
    public async Task DeepSeekAsrSendsOnlyWavAndRejectsReflectedCredentials()
    {
        var endpoint = Endpoint("deepseek", true);
        Assert.Equal("https://api.deepseek.com/v1/tools/asr", endpoint.Request.AbsoluteUri);
        Assert.Equal(endpoint.Scope, ModelEndpoint.Resolve(endpoint.Profile with
            { Address = "https://api.deepseek.com/v1" }, true).Scope);
        Assert.Throws<HubException>(() => ModelEndpoint.Resolve(endpoint.Profile with { Model = "other" }, true));
        Assert.Throws<HubException>(() => ModelEndpoint.Resolve(endpoint.Profile with { Protocol = "qwen" }, true));
        byte[] wav = Clip.EncodeWave([22, -25, 1, 5]);
        int count = 0;
        using var http = Http(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(endpoint.Request, request.RequestUri);
            Assert.Equal("Bearer demo-voice", request.Headers.Authorization!.ToString());
            var file = Assert.Single(Assert.IsType<MultipartFormDataContent>(request.Content));
            Assert.Equal("file", file.Headers.ContentDisposition!.Name!.Trim('"'));
            Assert.Equal("audio/wav", file.Headers.ContentType!.MediaType);
            Assert.Equal(wav, await file.ReadAsByteArrayAsync());
            return new { text = ++count == 1 ? "  two mid  " : "demo-voice" };
        });
        var client = new ModelClient(endpoint, "demo-voice", http);
        Assert.Equal("two mid", await client.RecognizeAsync(wav, default, new("zh", "private", ["test"])));
        await Assert.ThrowsAsync<HubException>(() => client.RecognizeAsync(wav, default));
    }

    [Fact]
    public async Task SpeechHintsApplyOnlyToSupportedProtocols()
    {
        byte[] wav = Clip.EncodeWave([22, -25, 1, 5]);

        // Bailian qwen3-asr-flash: system context array format + asr_options
        var qwenEndpoint = ModelEndpoint.Resolve(Preset("bailian", true) with { Model = Providers.QwenAsr }, true);
        int qwenCall = 0;
        using (var http = Http(async request =>
        {
            qwenCall++;
            using var json = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
            var root = json.RootElement;
            var msgs = root.GetProperty("messages").EnumerateArray().ToArray();
            Assert.Equal(2, msgs.Length);
            Assert.Equal("system", msgs[0].GetProperty("role").GetString());
            var sysPart = Assert.Single(msgs[0].GetProperty("content").EnumerateArray());
            Assert.Equal("text", sysPart.GetProperty("type").GetString());
            Assert.Equal("VALORANT terms", sysPart.GetProperty("text").GetString());
            var opts = root.GetProperty("asr_options");
            Assert.True(opts.GetProperty("enable_itn").GetBoolean());
            if (qwenCall == 1) Assert.False(opts.TryGetProperty("language", out _));
            else Assert.Equal("en", opts.GetProperty("language").GetString());
            return Chat("ok");
        }))
        {
            var client = new ModelClient(qwenEndpoint, "demo-voice", http);
            Assert.Equal("ok", await client.RecognizeAsync(wav, default, new SpeechHints(null, "VALORANT terms")));
            Assert.Equal("ok", await client.RecognizeAsync(wav, default, new SpeechHints("en", "VALORANT terms")));
        }

        // Bailian qwen-audio-3.1-asr-flash: DashScope multimodal endpoint, SSE disabled, vocabulary + language_hints
        var qwenAudioEndpoint = Endpoint("bailian", true);
        Assert.Equal(Providers.QwenAudioAsr, qwenAudioEndpoint.Profile.Model);
        Assert.Equal(qwenEndpoint.Scope, qwenAudioEndpoint.Scope);
        int audioCall = 0;
        using (var http = Http(async request =>
        {
            audioCall++;
            Assert.Equal("/api/v1/services/aigc/multimodal-generation/generation", request.RequestUri!.AbsolutePath);
            Assert.Equal("disable", request.Headers.GetValues("X-DashScope-SSE").Single());
            using var json = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
            var root = json.RootElement;
            Assert.Equal(Providers.QwenAudioAsr, root.GetProperty("model").GetString());
            var p = root.GetProperty("parameters");
            Assert.Equal("wav", p.GetProperty("format").GetString());
            Assert.Equal("16000", p.GetProperty("sample_rate").GetString());
            Assert.False(p.TryGetProperty("enable_itn", out _));
            Assert.False(p.TryGetProperty("language", out _));
            Assert.Equal(4, p.GetProperty("vocabulary").GetProperty("Clove").GetInt32());
            if (audioCall == 1)
            {
                Assert.False(p.TryGetProperty("language_hints", out _));
                return new { output = new { text = "ok-direct" } };
            }
            Assert.Equal("en", Assert.Single(p.GetProperty("language_hints").EnumerateArray()).GetString());
            return new { output = new { choices = new[] { new { message = new { content = new[] { new { text = "ok-choice" } } } } } } };
        }))
        {
            var client = new ModelClient(qwenAudioEndpoint, "demo-voice", http);
            string[] vocab = ["Clove"];
            Assert.Equal("ok-direct", await client.RecognizeAsync(wav, default, new SpeechHints(null, "VALORANT", vocab)));
            Assert.Equal("ok-choice", await client.RecognizeAsync(wav, default, new SpeechHints("en", "VALORANT", vocab)));
        }

        // Tencent stays conservative with no extra fields
        using (var http = Http(async request =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
            var root = json.RootElement;
            Assert.False(root.TryGetProperty("language", out _));
            Assert.False(root.TryGetProperty("prompt", out _));
            Assert.False(root.TryGetProperty("hotword_list", out _));
            return new { output = new { text = "ok", status = "completed" } };
        }))
        {
            var client = new ModelClient(Endpoint("tencent", true), "demo-voice", http);
            Assert.Equal("ok", await client.RecognizeAsync(wav, default, new SpeechHints("en", "terms")));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("h")]
    [InlineData("http://example.invalid/v1")]
    [InlineData("https://user@example.invalid/v1")]
    [InlineData("https://example.invalid/v1?access=value")]
    [InlineData("https://example.invalid/#fragment")]
    [InlineData("https://example.invalid/../v1")]
    [InlineData("https://example.invalid/v1/%2fother")]
    [InlineData("https://example.invalid/v1//test")]
    [InlineData("https://example.invalid/v1/sk-test")]
    [InlineData("https://example.invalid/v1/v1")]
    [InlineData("file:///c:/temp")]
    [InlineData("http://127.0.0.1:1234/v1")]
    public void UnexpectedTargetsFailBeforeAnyRequest(string address) =>
        Assert.Throws<HubException>(() => ModelEndpoint.Resolve(Preset("tencent") with { Address = address }, false));

    [Fact]
    public void LocalWithoutKeyAndModelsPathAreRejected()
    {
        Assert.Throws<HubException>(() => ModelEndpoint.Resolve(
            Preset("tencent") with { Address = "http://127.0.0.1:11434/v1", LocalWithoutKey = true }, false));
        Assert.Throws<HubException>(() => ModelEndpoint.Resolve(
            Preset("tencent") with { ModelsPath = "/models" }, false));
    }

    [Theory]
    [InlineData(301)]
    [InlineData(307)]
    [InlineData(308)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task FailedCallsNeverRetryOrExposeBody(int status)
    {
        int count = 0;
        using var http = Http(_ => { count++; return Task.FromResult<object>(new { error = "private" }); }, (HttpStatusCode)status);
        var client = new ModelClient(Endpoint("tencent"), "test", http);
        var ex = await Assert.ThrowsAsync<HubException>(() => client.TranslateAsync("message", default));
        Assert.Equal(status, ex.Status);
        Assert.DoesNotContain("private", ModelClient.Explain(ex));
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task IncompleteSpeechAndErrorEnvelopesDoNotDisplayText()
    {
        using var pending = Http(_ => Task.FromResult<object>(new { output = new { status = "in_progress", text = "partial" } }));
        var speech = new ModelClient(Endpoint("tencent", true), "test", pending);
        await Assert.ThrowsAsync<HubException>(() => speech.RecognizeAsync([1], default));
        using var failed = Http(_ => Task.FromResult<object>(new { error = "private", text = "private" }));
        var ex = await Assert.ThrowsAsync<HubException>(() => new ModelClient(Endpoint("bailian", true), "test", failed).RecognizeAsync([1], default));
        Assert.DoesNotContain("private", ex.Message);
    }

    [Theory]
    [InlineData("hy-mt3-lite")]
    [InlineData("hy-mt3-plus")]
    public void MigratesOncePreservingOtherOptionsAndNeverFallsBackAfterClearing(string model)
    {
        var vault = new MemoryVault();
        vault.Values[ModelStore.LegacyTarget] = "old-key";
        vault.Values["Wayu/TencentBilling"] = "untouched";
        var options = Options.Decode($$"""{"Model":"{{model}}","EnglishPrompt":"my prompt","LockKey":9,"CableVoiceEnabled":true}""");
        string? file = null;
        var store = new ModelStore(options, vault, o => file = JsonSerializer.Serialize(o));
        Assert.False(store.MigrationPending);
        Assert.Equal(model, store.Current.Translation.Model);
        Assert.Equal(Providers.HyAsr, store.Current.Speech.Model);
        Assert.NotEqual(store.Current.Translation.Credential, store.Current.Speech.Credential);
        Assert.DoesNotContain("old-key", file);
        Assert.Equal("old-key", store.Read(Endpoint("tencent")));
        Assert.Equal("old-key", store.Read(Endpoint("tencent", true)));
        store.Save(Endpoint("tencent", true), "other-key", false);
        Assert.Equal("old-key", store.Read(Endpoint("tencent")));
        store.Save(ModelEndpoint.Resolve(store.Current.Translation, false), "", true);
        var saved = JsonSerializer.Deserialize<Options>(file!)!;
        Assert.DoesNotContain("EnglishPrompt", file);
        Assert.DoesNotContain("my prompt", file);
        Assert.Equal(9, saved.LockKey);
        Assert.True(saved.TeamVoiceEnabled);
        vault.Reads.Clear();
        var restored = new ModelStore(saved, vault, _ => Assert.Fail());
        Assert.Empty(restored.Read(Endpoint("tencent")));
        Assert.Equal("other-key", restored.Read(Endpoint("tencent", true)));
        Assert.DoesNotContain(ModelStore.LegacyTarget, vault.Reads);
        Assert.DoesNotContain("Wayu/TencentBilling", vault.Reads);
        Assert.Equal("untouched", vault.Values["Wayu/TencentBilling"]);
        Assert.Equal(3, vault.Values.Count);
    }

    [Theory]
    [InlineData("tencent", "hy-mt3-plus", "hy-asr-3.0", "hy",
        "0F71D36DC11BE3BA5C1C9602A296460F62E2461F56BD4EF05200AD45A26031C2",
        "5E0E0DCA356EBC612D3F5A2B6B1CC771AA7F3E19E698D90E9F89DB602BDC34C7")]
    [InlineData("bailian", "qwen-flash", "qwen3-asr-flash", "qwen",
        "02660E21B98428B4F1267F4A176036AE9A6395E9B721A2AA2B9CDEE06C7C5181",
        "11C799964A01056675507CA8B4816167A47EE3B1C9D859861141526CD941A1C8")]
    public void PreviousReleaseReadsBothSavedServicesWithoutRekeying(string provider, string mt,
        string asr, string protocol, string textScope, string voiceScope)
    {
        // Targets from the previous release, using a synthetic workspace and no real credentials.
        var textId = Guid.NewGuid();
        var voiceId = Guid.NewGuid();
        var vault = new MemoryVault();
        vault.Values[$"Wayu/Models/Translation/{textScope}/{textId:N}"] = "text-fixture";
        vault.Values[$"Wayu/Models/Speech/{voiceScope}/{voiceId:N}"] = "voice-fixture";
        string workspace = provider == "bailian" ? "llm-test" : "";
        string address = provider == "bailian" ? "https://llm-test.cn-beijing.maas.aliyuncs.com/compatible-mode/v1"
            : "https://tokenhub.tencentmaas.com/v1";
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, $$"""
                {
                  "CableVoiceEnabled":true,"SelfVoiceEnabled":false,"DictationEnabled":true,
                  "AreaKey":118,"Font":21,"ScreenW":1920,"ScreenH":1080,
                  "Chat":{"X":10,"Y":710,"Width":400,"Height":260},
                  "Services":{
                    "Translation":{"Provider":"{{provider}}","Protocol":"chat","Workspace":"{{workspace}}",
                      "Address":"{{address}}","Model":"{{mt}}","Credential":"{{textId}}"},
                    "Speech":{"Provider":"{{provider}}","Protocol":"{{protocol}}","Workspace":"{{workspace}}",
                      "Address":"{{address}}","Model":"{{asr}}","Credential":"{{voiceId}}"}
                  }
                }
                """);
            var options = Options.Load(file);
            var store = new ModelStore(options, vault, _ => Assert.Fail());
            Assert.Null(store.Warning);
            Assert.Equal(mt, store.Current.Translation.Model);
            Assert.Equal(asr, store.Current.Speech.Model);
            Assert.Equal("text-fixture", store.Read(ModelEndpoint.Resolve(store.Current.Translation, false)));
            Assert.Equal("voice-fixture", store.Read(ModelEndpoint.Resolve(store.Current.Speech, true)));
            Assert.True(options.TeamVoiceEnabled && options.DictationEnabled);
            Assert.Equal(118, options.AreaKey);
            Assert.Equal(21, options.Font);
            Assert.Equal(new Region(10, 710, 400, 260), options.ChatArea(1920, 1080));
            var persisted = JsonSerializer.Serialize(options);
            Assert.DoesNotContain("TeamVoiceLanguage", persisted);
            Assert.DoesNotContain("TermStyle", persisted);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void NullFieldsInDamagedProfileDoNotBlockStartupOrResetOtherService()
    {
        var options = JsonSerializer.Deserialize<Options>("""
            {"Services":{"Translation":{"Provider":"bailian","Workspace":null},
             "Speech":{"Provider":"tencent","Address":"https://tokenhub.tencentmaas.com/v1","Model":"hy-asr-3.0","Protocol":"hy"}},
             "SavedModels":{"mt:bailian":null}}
            """)!;
        var store = new ModelStore(options, new MemoryVault(), _ => Assert.Fail());
        Assert.NotNull(store.Warning);
        Assert.Null(options.SavedModels);
        Assert.Equal(Providers.DeepSeek.Preset(false), store.Current.Translation);
        Assert.Equal("tencent", store.Current.Speech.Provider);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"Model\":\"hy-mt3-plus\",\"Services\":null}")]
    [InlineData("{\"Model\":\"hy-mt3-plus\",\"Services\":{}}")]
    public void BrokenOrPartialProfilesDoNotImportLegacyKey(string json)
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, json);
            var vault = new MemoryVault();
            vault.Values[ModelStore.LegacyTarget] = "old-key";
            var store = new ModelStore(Options.Load(file), vault, _ => Assert.Fail());
            Assert.False(store.Configured(true) || store.Configured(false));
            Assert.Empty(vault.Reads);
        }
        finally { File.Delete(file); }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(0)]
    public void MigrationFailureLeavesNoPartialCredentialAndCanRetry(int failWrite)
    {
        var vault = new MemoryVault { FailWriteAt = failWrite };
        vault.Values[ModelStore.LegacyTarget] = "old";
        var options = new Options { Model = "hy-mt3-plus" };
        var store = new ModelStore(options, vault, _ => throw new IOException());
        Assert.True(store.MigrationPending);
        Assert.Null(options.Services);
        Assert.Single(vault.Values);
        Assert.Equal("old", store.Read(Endpoint("tencent")));
        Assert.Empty(store.Read(Endpoint("bailian")));
        Assert.False(new ModelStore(options, vault, _ => { }).MigrationPending);
        Assert.Equal(3, vault.Values.Count);
    }

    [Fact]
    public void ReadFailureDoesNotMeanEmptyAndAWriteFailureKeepsThePreviousAccount()
    {
        var vault = new MemoryVault { FailRead = true };
        var options = new Options();
        var store = new ModelStore(options, vault, _ => { });
        Assert.True(store.MigrationPending);
        Assert.Null(options.Services);
        vault.FailRead = false;
        vault.Values[ModelStore.LegacyTarget] = "old";
        _ = new ModelStore(options, vault, _ => { });
        var original = options.Services;
        var second = new ModelStore(options, vault, _ => throw new IOException());
        Assert.Throws<HubException>(() => second.Save(Endpoint("bailian"), "new", false));
        Assert.Equal(original, options.Services);
        Assert.Equal("old", second.Read(Endpoint("tencent")));
        Assert.DoesNotContain("new", vault.Values.Values);
        Assert.Equal(3, vault.Values.Count);
    }

    [Fact]
    public void ScopeIncludesOriginPathProtocolWorkspaceAndRoleButNotModelName()
    {
        var vault = new MemoryVault();
        var options = new Options { Services = ModelAccounts.Defaults() };
        var store = new ModelStore(options, vault, _ => { });
        var item = Preset("tencent");
        var saved = ModelEndpoint.Resolve(item, false);
        store.Save(saved, "private-text", false);
        store.Save(Endpoint("tencent", true), "private-speech", false);
        Assert.Equal("private-speech", store.Read(Endpoint("tencent", true)));
        Assert.Equal("private-text", store.Read(ModelEndpoint.Resolve(item with { Model = "other" }, false)));
        vault.Reads.Clear();
        foreach (var changed in new[] { item with { Address = "https://other.invalid/v1" },
            item with { Address = "https://tokenhub.tencentmaas.com:8000/v1" },
            item with { Address = "https://tokenhub.tencentmaas.com/V1" } })
        {
            var endpoint = ModelEndpoint.Resolve(changed, false);
            Assert.Empty(store.Read(endpoint));
            Assert.Throws<HubException>(() => store.Save(endpoint, "", false));
        }
        Assert.Empty(vault.Reads);
        Assert.Throws<HubException>(() => store.CopyTranslationKey(Endpoint("bailian", true)));
        store.Save(Endpoint("bailian"), "my-workspace", false);
        var workspace = ModelEndpoint.Resolve(Preset("bailian") with
        {
            Workspace = "llm-other",
            Address = Providers.BailianBase("llm-other")
        }, false);
        Assert.Empty(store.Read(workspace));
        // Changing the persisted host without changing the ID must not grant access to the old credential.
        options.Services = store.Current.Change(false, store.Current.Translation with { Address = "https://other.invalid/v1" });
        Assert.False(new ModelStore(options, vault, _ => { }).Configured(false));
    }

    [Fact]
    public void DeepSeekKeysStayIndependentAndCanOnlyBeCopiedBetweenOfficialEndpoints()
    {
        var store = new ModelStore(new Options { Services = ModelAccounts.Defaults() }, new MemoryVault(), _ => { });
        var mt = Endpoint("deepseek");
        var speech = Endpoint("deepseek", true);
        var other = ModelEndpoint.Resolve(speech.Profile with { Address = "https://other.invalid" }, true);
        store.Save(mt, "demo-deepseek", false);
        Assert.True(store.CanCopyTranslationKey(speech));
        Assert.False(store.CanCopyTranslationKey(other));
        Assert.Throws<HubException>(() => store.CopyTranslationKey(other));
        Assert.Throws<HubException>(() => store.CopyTranslationKey(Endpoint("tencent", true)));
        store.Save(speech, store.CopyTranslationKey(speech), false);
        Assert.NotEqual(store.Current.Translation.Credential, store.Current.Speech.Credential);
        Assert.Empty(store.Read(other));
        store.Save(ModelEndpoint.Resolve(mt.Profile with { Model = "deepseek-v4-pro" }, false), "", false);
        store.Save(Endpoint("bailian"), "other-key", false);
        Assert.Equal("deepseek-v4-pro", store.Recall("deepseek", false).Model);
        Assert.Equal("demo-deepseek", store.Read(mt));
        Assert.False(store.CanCopyTranslationKey(speech));
        store.Save(ModelEndpoint.Resolve(mt.Profile with { Address = "https://other.invalid" }, false), "demo-alt", false);
        Assert.False(store.CanCopyTranslationKey(speech));
        Assert.Equal("demo-deepseek", store.Read(speech));
    }

    [Fact]
    public void ExistingSettingsFileKeepsLegacyChoicesAndNoExtraSources()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"Model":"hy-mt3-plus","CableVoiceEnabled":true,"HistoryKey":118,"EnglishPrompt":"short"}""");
            var vault = new MemoryVault();
            vault.Values[ModelStore.LegacyTarget] = "legacy-key";
            var store = new ModelStore(Options.Load(path), vault, s => File.WriteAllText(path, JsonSerializer.Serialize(s)));
            Assert.True(store.Configured(false) && store.Configured(true));
            Assert.DoesNotContain("legacy-key", File.ReadAllText(path));
            var saved = Options.Load(path);
            Assert.True(saved.TeamVoiceEnabled);
            Assert.False(saved.DictationEnabled);
            Assert.Equal(118, saved.HistoryKey);
            Assert.DoesNotContain("EnglishPrompt", File.ReadAllText(path));
            Assert.Equal("hy-mt3-plus", saved.Services!.Translation.Model);
            Assert.Equal(Providers.HyAsr, saved.Services.Speech.Model);
            vault.Reads.Clear();
            var reopened = new ModelStore(saved, vault, _ => Assert.Fail());
            Assert.True(reopened.Client(false).Configured);
            Assert.Single(vault.Reads);
            Assert.DoesNotContain(ModelStore.LegacyTarget, vault.Reads);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ReflectedKeysCannotBecomeCaptionsOrTranscripts()
    {
        const string key = "reflected-key";
        var endpoint = Endpoint("tencent");
        using var http = Http(_ => Task.FromResult<object>(new
        {
            output = new { text = "hello " + key, status = "completed" },
            choices = new[] { new { message = new { content = "hello " + key } } }
        }));
        var client = new ModelClient(endpoint, key, http);
        await Assert.ThrowsAsync<HubException>(() => client.TranslateAsync("hello", default));
        var voice = new ModelClient(Endpoint("tencent", true), key, http);
        await Assert.ThrowsAsync<HubException>(() => voice.RecognizeAsync([1], default));
        var vault = new MemoryVault();
        var store = new ModelStore(new Options { Services = ModelAccounts.Defaults() }, vault, _ => Assert.Fail());
        var wrong = ModelEndpoint.Resolve(endpoint.Profile with { Model = key }, false);
        Assert.Throws<HubException>(() => store.Save(wrong, key, false));
        Assert.Empty(vault.Values);
    }

    [Theory]
    [InlineData("bailian", "bailian")]
    [InlineData("bailian", "tencent")]
    [InlineData("tencent", "bailian")]
    [InlineData("tencent", "tencent")]
    [InlineData("deepseek", "tencent")]
    [InlineData("deepseek", "bailian")]
    [InlineData("bailian", "deepseek")]
    [InlineData("tencent", "deepseek")]
    [InlineData("deepseek", "deepseek")]
    public async Task MixedPipelineNeverSendsAudioToTranslationOrPromptToRecognition(string mt, string asr)
    {
        const string line = "please join us at the shop";
        const string result = "来商店和我们会合";
        var text = Endpoint(mt);
        var speech = Endpoint(asr, true);
        var plan = new TranslationPlan();
        int count = 0;
        using var http = Http(async request =>
        {
            var body = await request.Content!.ReadAsStringAsync();
            if (++count == 1)
            {
                Assert.Equal(speech.EffectiveRequest, request.RequestUri);
                Assert.Equal("voice-secret", request.Headers.Authorization!.Parameter);
                Assert.DoesNotContain(JsonSerializer.Serialize(plan.Instruction(Source.Voice)).Trim('"'), body);
                Assert.DoesNotContain(JsonSerializer.Serialize(plan.Instruction(Source.Dictation)).Trim('"'), body);
                if (asr == "deepseek") return new { text = line };
                return new { output = new { text = line } };
            }
            Assert.Equal(text.Request, request.RequestUri);
            Assert.Equal("text-secret", request.Headers.Authorization!.Parameter);
            Assert.DoesNotContain("data_len", body);
            Assert.DoesNotContain("input_audio", body);
            using var data = JsonDocument.Parse(body);
            var content = VerifyTranslationMessages(data.RootElement, text, plan, line, Source.Voice);
            Assert.DoesNotContain(plan.Instruction(Source.Dictation), content);
            return Chat(result);
        });
        var pair = new ModelServices(new ModelClient(text, "text-secret", http),
            new ModelClient(speech, "voice-secret", http));
        List<Message> rows = [];
        var translator = new Translator(pair, rows.Add, Assert.Fail, default);
        await translator.VoiceAsync(new Clip(0, 20, Clip.EncodeWave([12, 24, 48])));
        Assert.Equal(2, count);
        Assert.Equal(result, Assert.Single(rows).Chinese);
    }

    [Theory]
    [InlineData("openai", "chat", "gpt-5.4-mini", "openai", "wav", "gpt-transcribe")]
    [InlineData("anthropic", "claude", "claude-haiku-5-5", "tencent", "hy", Providers.HyAsr)]
    [InlineData(Providers.SiliconId, "chat", Providers.SiliconHunyuan, Providers.SiliconId, Providers.SiliconAsrProtocol, Providers.SiliconSenseVoice)]
    [InlineData(Providers.SiliconId, "chat", Providers.SiliconDeepSeek, Providers.SiliconId, "wav", Providers.SiliconSenseVoice)]
    [InlineData("compatible", "chat", "demo", "custom", "wav", "demo-asr")]
    public void RemovedProvidersFallBackSafelyToCurrentDefaults(
        string mtProvider, string mtProtocol, string mtModel,
        string asrProvider, string asrProtocol, string asrModel)
    {
        var vault = new MemoryVault();
        var options = new Options
        {
            Services = new(
                new() { Provider = mtProvider, Protocol = mtProtocol, Model = mtModel, Address = "https://example.invalid/v1", Credential = Guid.NewGuid() },
                new() { Provider = asrProvider, Protocol = asrProtocol, Model = asrModel, Address = asrProvider == "tencent" ? Providers.Tencent.Address : "https://example.invalid/v1", Credential = Guid.NewGuid() })
        };
        var store = new ModelStore(options, vault, _ => { });
        Assert.NotNull(store.Warning);
        Assert.Equal("deepseek", store.Current.Translation.Provider);
        Assert.Equal("chat", store.Current.Translation.Protocol);
        Assert.Equal("deepseek-flash", store.Current.Translation.Model);
        if (asrProvider == "tencent")
        {
            Assert.Equal("tencent", store.Current.Speech.Provider);
            Assert.Equal("hy", store.Current.Speech.Protocol);
            Assert.Equal(Providers.HyAsr, store.Current.Speech.Model);
        }
        else
        {
            Assert.Equal("bailian", store.Current.Speech.Provider);
            Assert.Equal("qwen", store.Current.Speech.Protocol);
            Assert.Equal(Providers.QwenAudioAsr, store.Current.Speech.Model);
        }
        Assert.False(store.Configured(false));
        Assert.False(store.Configured(true));
    }


    [Theory]
    [InlineData(Providers.SiliconQwenAsr, "Two mid, one B", "Two mid, one B")]
    [InlineData(Providers.SiliconSenseVoice, "<|ja|><|NEUTRAL|><|Speech|><|withitn|>A main に二人, one low", "A main に二人, one low")]
    [InlineData(Providers.SiliconSenseVoice, "<|nospeech|><|BGM|><|GBG|><|Speech_Noise|>", "")]
    public async Task SiliconSpeechSendsOnlyOfficialMultipartAndSanitizesSenseVoice(
        string model, string reply, string expected)
    {
        var endpoint = ModelEndpoint.Resolve(Providers.Silicon.Preset(true) with { Model = model }, true);
        var wav = VoiceTests.SyntheticClip(true).Wav;
        using var http = Http(async request =>
        {
            Assert.Equal("https://api.siliconflow.cn/v1/audio/transcriptions", request.RequestUri!.AbsoluteUri);
            Assert.Equal("silicon-test-key", request.Headers.Authorization!.Parameter);
            Assert.False(request.Headers.Contains("X-DashScope-SSE"));
            var parts = Assert.IsType<MultipartFormDataContent>(request.Content).ToArray();
            Assert.Equal(2, parts.Length);
            Assert.Equal("file", parts[0].Headers.ContentDisposition!.Name!.Trim('"'));
            Assert.Equal("voice.wav", parts[0].Headers.ContentDisposition!.FileName!.Trim('"'));
            Assert.Equal("audio/wav", parts[0].Headers.ContentType!.MediaType);
            Assert.Equal(wav, await parts[0].ReadAsByteArrayAsync());
            Assert.Equal("model", parts[1].Headers.ContentDisposition!.Name!.Trim('"'));
            Assert.Equal(model, await parts[1].ReadAsStringAsync());
            return new { text = reply };
        });
        var client = new ModelClient(endpoint, "silicon-test-key", http);
        Assert.False(client.UsesSpeechHints);
        Assert.False(client.UsesWeightedHotwords);
        Assert.Equal(expected, await client.RecognizeAsync(wav, default,
            new("en", "NEVER SEND CONTEXT", ["NEVER SEND HOTWORD"], ["ja", "en"])));
    }


    [Theory]
    [InlineData(true, Providers.SiliconSenseVoice)]
    [InlineData(false, Providers.SiliconHunyuan)]
    public async Task SiliconFreeTierLimitNeverTriggersPaidFallback(bool voice, string freeId)
    {
        int calls = 0;
        using var http = Http(async req =>
        {
            calls++;
            var text = await req.Content!.ReadAsStringAsync();
            Assert.Contains(freeId, text);
            return new { error = "limit" };
        }, HttpStatusCode.TooManyRequests);
        var client = new ModelClient(ModelEndpoint.Resolve(Providers.Silicon.Preset(voice) with { Model = freeId }, voice),
            "silicon-test-key", http);
        var failure = await Assert.ThrowsAsync<HubException>(() => voice
            ? client.RecognizeAsync(VoiceTests.SyntheticClip(false).Wav, default)
            : client.TranslateAsync("Two mid, one B", default));
        Assert.Equal(429, failure.Status);
        Assert.Equal(1, calls);
    }


    [Theory]
    [InlineData(Providers.SiliconQwenAsr, Providers.SiliconDeepSeek)]
    [InlineData(Providers.SiliconQwenAsr, Providers.SiliconHunyuan)]
    [InlineData(Providers.SiliconSenseVoice, Providers.SiliconDeepSeek)]
    [InlineData(Providers.SiliconSenseVoice, Providers.SiliconHunyuan)]
    public async Task SiliconScriptedReplayKeepsDedupAndOutgoingNegation(string asrId, string mtId)
    {
        var speech = ModelEndpoint.Resolve(Providers.Silicon.Preset(true) with { Model = asrId }, true);
        var text = ModelEndpoint.Resolve(Providers.Silicon.Preset(false) with { Model = mtId }, false);
        const string directive = "B点两个，打了80，别闪";
        List<Message> rows = [];
        foreach (bool japan in new[] { false, true })
        {
            rows.Clear();
            int speechCalls = 0, mtCalls = 0;
            using var asr = Http(req =>
            {
                Assert.Equal(speech.Request, req.RequestUri);
                speechCalls++;
                string transcript = speechCalls == 1 ? directive : japan ? "A main に二人, one low" : "Two B, one low";
                return Task.FromResult<object>(new { text = transcript });
            });
            using var mt = Http(async req =>
            {
                Assert.Equal(text.Request, req.RequestUri);
                mtCalls++;
                using var json = JsonDocument.Parse(await req.Content!.ReadAsByteArrayAsync());
                var messages = json.RootElement.GetProperty("messages");
                var user = messages[messages.GetArrayLength() - 1];
                Assert.Equal("user", user.GetProperty("role").GetString());
                string prompt = user.GetProperty("content").GetString()!;
                if (prompt.EndsWith(directive, StringComparison.Ordinal))
                    return Chat(japan ? "Bに二人、80入れた。フラッシュしないで。" : "Two B, hit for 80. Don't flash.");
                return Chat(japan ? "A大两个，一个残血" : "中路两个，B点一个");
            });
            var settings = new Options { JapanMode = japan, TextEnabled = true };
            var session = new LiveSession(settings,
                new(new(text, "mt-test-key", mt), new(speech, "asr-test-key", asr)),
                rows.Add, _ => {}, Assert.Fail, default);
            var clipboard = new TestClipboard();
            using var press = new DictationPresses(clipboard, default);
            var tracker = new ChatTracker();
            var line = new ChatLine("队伍", "OfflinePlayer#01", "Two mid, one B");
            if (settings.ReadsChat)
            {
                session.AcceptScan(tracker, 1, [line], 20);
                session.AcceptScan(tracker, 1, [line], 100);
                Assert.Equal(1, session.ChatRows);
                Assert.Equal(0, speechCalls);
            }
            else Assert.Equal(0, session.Scans);
            await session.Translator.DictateAsync(VoiceTests.SyntheticClip(true), press.Begin());
            await session.Translator.VoiceAsync(VoiceTests.SyntheticClip(false));
            Assert.Equal(2, speechCalls);
            Assert.Equal(japan ? 2 : 3, mtCalls);
            Assert.Equal(japan ? "Bに二人、80入れた。フラッシュしないで" : "Two B, hit for 80. Don't flash", clipboard.Written);
            var dictated = Assert.Single(rows, row => row.Source == Source.Dictation);
            Assert.Equal(directive, dictated.Original);
            Assert.Equal(clipboard.Written, dictated.Translation);
            Assert.Equal(CopyResult.Copied, dictated.Copy);
            var team = Assert.Single(rows, row => row.Source == Source.Voice);
            Assert.Equal(japan ? "A main に二人, one low" : "Two B, one low", team.Original);
            Assert.Equal(japan ? "A大两个，一个残血" : "中路两个，B点一个", team.Translation);
            Assert.Equal(japan ? 0 : 1, rows.Count(row => row.Source == Source.Chat));
        }
    }

    [Theory]
    [MemberData(nameof(TranslationModes))]
    public async Task InstructionEchoNeverGoesToClipboard(string provider, string model, bool japan)
    {
        var endpoint = ModelEndpoint.Resolve(Preset(provider) with { Model = model }, false);
        var plan = new TranslationPlan(new Options { JapanMode = japan });
        string echoed = plan.Instruction(Source.Dictation) + (japan ? " ジェットはA。" : " Jett A.");
        using var http = Http(_ => Task.FromResult(Chat(echoed)));
        var client = new ModelClient(endpoint, "demo-key", http);
        var err = await Assert.ThrowsAsync<HubException>(() => client.TranslateAsync("捷风在A点", default,
            plan: plan, source: Source.Dictation));
        Assert.Contains("回显", err.Message);
    }

    [Fact]
    public void SiliconOfficialKeyCopiesWithoutSharingSlotsAndSurvivesReopen()
    {
        var mt = Endpoint(Providers.SiliconId);
        var asr = Endpoint(Providers.SiliconId, true);
        var freeMt = ModelEndpoint.Resolve(mt.Profile with { Model = Providers.SiliconHunyuan }, false);
        var freeAsr = ModelEndpoint.Resolve(asr.Profile with { Model = Providers.SiliconSenseVoice }, true);
        var vault = new MemoryVault();
        string saved = "";
        var store = new ModelStore(new Options { Services = ModelAccounts.Defaults() }, vault, o => saved = JsonSerializer.Serialize(o));
        store.Save(mt, "translation-test-key", false);
        Assert.True(store.CanCopyTranslationKey(asr));
        Assert.False(store.CanCopyTranslationKey(Endpoint("deepseek", true)));
        Assert.Empty(store.Read(asr));
        store.Save(asr, store.CopyTranslationKey(asr), false);
        store.Save(freeMt, "", false);
        store.Save(freeAsr, "", false);
        Assert.NotEqual(store.Current.Translation.Credential, store.Current.Speech.Credential);
        Assert.Equal(mt.Scope, freeMt.Scope);
        Assert.Equal(asr.Scope, freeAsr.Scope);
        Assert.DoesNotContain("translation-test-key", saved);
        store.Save(Endpoint("deepseek"), "other-test-key", false);
        var reopened = new ModelStore(JsonSerializer.Deserialize<Options>(saved)!, vault, _ => { });
        Assert.Equal(Providers.SiliconHunyuan, reopened.Recall(Providers.SiliconId, false).Model);
        Assert.Equal(Providers.SiliconSenseVoice, reopened.Recall(Providers.SiliconId, true).Model);
        Assert.Equal("translation-test-key", reopened.Read(freeMt));
        Assert.Equal("translation-test-key", reopened.Read(freeAsr));
        Assert.False(reopened.CanCopyTranslationKey(asr));
        Assert.Throws<HubException>(() => ModelEndpoint.Resolve(mt.Profile with { Address = "https://api.siliconflow.com/v1" }, false));
        Assert.Throws<HubException>(() => ModelEndpoint.Resolve(asr.Profile with { Model = Providers.SiliconHunyuan }, true));
    }

    [Fact]
    public void DeepSeekAsrLabelUpgradeKeepsActiveAndRememberedCredentialsAndExistingTranslation()
    {
        var vault = new MemoryVault();
        var endpoint = Endpoint("deepseek", true);
        var id = Guid.NewGuid();
        vault.Values[endpoint.Target(id)] = "demo-speech";
        var previous = endpoint.Profile with { Model = "ASR（自动语种）", Credential = id };
        var options = new Options
        {
            Services = new(Preset("bailian") with { Model = "qwen-mt-flash" }, previous),
            SavedModels = new() { ["asr:deepseek"] = previous }
        };
        var store = new ModelStore(options, vault, _ => Assert.Fail());
        Assert.Null(store.Warning);
        Assert.Equal("qwen-mt-flash", store.Current.Translation.Model);
        Assert.Equal("DeepSeek ASR", store.Current.Speech.Model);
        Assert.Equal(store.Current.Speech, options.SavedModels!["asr:deepseek"]);
        Assert.Equal("demo-speech", store.Read(endpoint));
        Assert.Throws<HubException>(() => ModelEndpoint.Resolve(Preset("deepseek") with { Model = "DeepSeek ASR" }, false));
    }

    [Fact]
    public async Task NewDomesticModelsSendExpectedThinkingAndTranslationOptions()
    {
        var plan = new TranslationPlan();
        // Bailian qwen3.7-flash / qwen3.8-flash: enable_thinking=false + LLM prompt
        foreach (string model in new[] { "qwen-flash", "qwen3.7-flash", "qwen3.8-flash" })
        {
            var endpoint = ModelEndpoint.Resolve(Preset("bailian") with { Model = model }, false);
            using var http = Http(async request =>
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
                var root = doc.RootElement;
                Assert.False(root.GetProperty("enable_thinking").GetBoolean());
                VerifyTranslationMessages(root, endpoint, plan, "Clove lit", Source.Voice);
                return Chat("暮蝶残血");
            });
            Assert.Equal("暮蝶残血", await new ModelClient(endpoint, "demo-key", http).TranslateAsync("Clove lit", default));
        }

        // Bailian qwen-mt-flash: pure text message + translation_options (no enable_thinking), both directions
        {
            var endpoint = ModelEndpoint.Resolve(Preset("bailian") with { Model = "qwen-mt-flash" }, false);
            int call = 0;
            using var http = Http(async request =>
            {
                call++;
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
                var root = doc.RootElement;
                Assert.False(root.TryGetProperty("enable_thinking", out _));
                Assert.False(root.TryGetProperty("thinking", out _));
                VerifyTranslationMessages(root, endpoint, plan, call == 1 ? "Clove A main" : "注意绕后",
                    call == 1 ? Source.Voice : Source.Dictation);
                var opts = root.GetProperty("translation_options");
                if (call == 1)
                {
                    Assert.Equal("English", opts.GetProperty("source_lang").GetString());
                    Assert.Equal("Chinese", opts.GetProperty("target_lang").GetString());
                    Assert.Equal(plan.Instruction(Source.Voice), opts.GetProperty("domains").GetString());
                    var terms = opts.GetProperty("terms").EnumerateArray()
                        .Select(t => (t.GetProperty("source").GetString(), t.GetProperty("target").GetString())).ToArray();
                    Assert.Contains(("Clove", "暮蝶"), terms);
                    Assert.Contains(("A main", "A大"), terms);
                    return Chat("暮蝶在A大");
                }
                Assert.Equal("Chinese", opts.GetProperty("source_lang").GetString());
                Assert.Equal("English", opts.GetProperty("target_lang").GetString());
                Assert.Equal(plan.Instruction(Source.Dictation), opts.GetProperty("domains").GetString());
                var enTerms = opts.GetProperty("terms").EnumerateArray()
                    .Select(t => (t.GetProperty("source").GetString(), t.GetProperty("target").GetString())).ToArray();
                Assert.Contains(("绕后", "flank"), enTerms);
                return Chat("Watch flank");
            });
            var client = new ModelClient(endpoint, "demo-key", http);
            Assert.Equal("暮蝶在A大", await client.TranslateAsync("Clove A main", default));
            Assert.Equal("Watch flank", await client.TranslateAsync("注意绕后", default, toEnglish: true));
            Assert.Equal(2, call);
        }

        // Tencent hy4-flash: thinking.type=disabled + LLM prompt
        {
            var endpoint = ModelEndpoint.Resolve(Preset("tencent") with { Model = "hy4-flash" }, false);
            using var http = Http(async request =>
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
                var root = doc.RootElement;
                Assert.Equal("disabled", root.GetProperty("thinking").GetProperty("type").GetString());
                VerifyTranslationMessages(root, endpoint, plan, "Clove lit", Source.Voice);
                return Chat("暮蝶残血");
            });
            Assert.Equal("暮蝶残血", await new ModelClient(endpoint, "demo-key", http).TranslateAsync("Clove lit", default));
        }

        // Tencent hy-mt3-pro: no thinking field, same instruction
        {
            var endpoint = ModelEndpoint.Resolve(Preset("tencent") with { Model = "hy-mt3-pro" }, false);
            using var http = Http(async request =>
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
                var root = doc.RootElement;
                Assert.False(root.TryGetProperty("thinking", out _));
                VerifyTranslationMessages(root, endpoint, plan, "Clove lit", Source.Voice);
                return Chat("暮蝶残血");
            });
            Assert.Equal("暮蝶残血", await new ModelClient(endpoint, "demo-key", http).TranslateAsync("Clove lit", default));
        }
    }

    [Fact]
    public void SwitchingProvidersRemembersEachProvidersProfileAndKeyWhileKeepingScopeIsolated()
    {
        var vault = new MemoryVault();
        var options = new Options { Services = ModelAccounts.Defaults() };
        string? savedJson = null;
        var store = new ModelStore(options, vault, o => savedJson = JsonSerializer.Serialize(o));

        var tencentMt = Endpoint("tencent");
        var bailianMt = ModelEndpoint.Resolve(Preset("bailian") with { Model = "qwen3.7-flash" }, false);
        var bailianAsr = ModelEndpoint.Resolve(Preset("bailian", true) with { Model = Providers.QwenAudioAsr }, true);
        var otherWsMt = ModelEndpoint.Resolve(Preset("bailian") with
        {
            Workspace = "llm-other",
            Address = Providers.BailianBase("llm-other")
        }, false);

        store.Save(tencentMt, "tencent-secret", false);
        store.Save(bailianMt, "bailian-secret", false);
        Assert.Equal("bailian-secret", store.Read(bailianMt));
        Assert.Equal("tencent-secret", store.Read(tencentMt));
        Assert.True(store.HasSavedKey(tencentMt));
        Assert.True(store.HasSavedKey(bailianMt));
        Assert.Equal("hy-mt3-pro", store.Recall("tencent", false).Model);
        Assert.Equal("qwen3.7-flash", store.Recall("bailian", false).Model);
        Assert.Equal("llm-test", store.Recall("bailian", false).Workspace);
        Assert.DoesNotContain("tencent-secret", savedJson);
        Assert.DoesNotContain("bailian-secret", savedJson);

        // Same Bailian workspace can copy translation key to speech.
        Assert.True(store.CanCopyTranslationKey(bailianAsr));
        Assert.Equal("bailian-secret", store.CopyTranslationKey(bailianAsr));

        // Switching back to Tencent without supplying a key reuses Tencent's saved credential and keeps Bailian's.
        store.Save(tencentMt, "", false);
        Assert.Equal("tencent", store.Current.Translation.Provider);
        Assert.Equal("tencent-secret", store.Read(tencentMt));
        Assert.Equal("bailian-secret", store.Read(bailianMt));
        Assert.False(store.CanCopyTranslationKey(bailianAsr));

        // Scope isolation stays strict when workspace changes (zero vault reads).
        vault.Reads.Clear();
        Assert.Empty(store.Read(otherWsMt));
        Assert.False(store.HasSavedKey(otherWsMt));
        Assert.Empty(vault.Reads);

        // Reopen from JSON preserves remembered providers and credentials without plain secrets.
        var restored = new ModelStore(JsonSerializer.Deserialize<Options>(savedJson!)!, vault, _ => { });
        Assert.Equal("tencent-secret", restored.Read(tencentMt));
        Assert.Equal("bailian-secret", restored.Read(bailianMt));
        Assert.Equal("qwen3.7-flash", restored.Recall("bailian", false).Model);

        // Replacing or clearing a vendor only deletes that vendor's old credential.
        restored.Save(bailianMt, "", true);
        Assert.Empty(restored.Read(bailianMt));
        Assert.Equal("tencent-secret", restored.Read(tencentMt));
    }
}
