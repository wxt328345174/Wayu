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

public class ModelTests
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
    static object Chat(string text) => new { choices = new[] { new { finish_reason = "stop", message = new { content = text } } } };

    [Fact]
    public void ProvidersDefaultToDeepSeekFlashAndBailianAudio31()
    {
        Assert.Equal(["bailian", "tencent", "deepseek"], Providers.All.Select(p => p.Id));
        Assert.Equal(["deepseek-flash", "deepseek-v4-pro"], Providers.DeepSeek.Text);
        Assert.Equal([Providers.DeepSeekAsr], Providers.DeepSeek.Audio!);
        Assert.Equal(["qwen-mt-flash", "qwen-flash", "qwen3.7-flash", "qwen3.8-flash"], Providers.Bailian.Text);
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
    public async Task TranslationUsesEachProvidersWireFormatAndBothOriginalPrompts(string provider, string uri)
    {
        var endpoint = Endpoint(provider);
        int calls = 0;
        using var http = Http(async request =>
        {
            calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(uri, request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer demo-text", request.Headers.Authorization!.ToString());
            using var data = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
            var root = data.RootElement;
            Assert.Equal(endpoint.Profile.Model, root.GetProperty("model").GetString());
            var message = Assert.Single(root.GetProperty("messages").EnumerateArray());
            Assert.Equal("user", message.GetProperty("role").GetString());
            var prompt = message.GetProperty("content").GetString();
            if (provider == "bailian")
            {
                Assert.Equal(calls == 1 ? "please watch mid" : "请在中路等我", prompt);
                var opts = root.GetProperty("translation_options");
                Assert.Equal(calls == 1 ? "English" : "Chinese", opts.GetProperty("source_lang").GetString());
                Assert.Equal(calls == 1 ? "Chinese" : "English", opts.GetProperty("target_lang").GetString());
                if (calls == 2) Assert.Contains("test-style", opts.GetProperty("domains").GetString());
                Assert.False(root.TryGetProperty("enable_thinking", out _));
            }
            else
            {
                bool dedicatedMt = Lexicon.IsDedicatedMt(endpoint.Profile.Model);
                Assert.Equal(calls switch
                {
                    1 => Lexicon.Prompt("please watch mid", dedicatedMt: dedicatedMt),
                    2 => "test-style\n请在中路等我",
                    _ => Lexicon.EnglishPrompt("请在中路等我", null, dedicatedMt: dedicatedMt)
                }, prompt);
                if (provider == "deepseek")
                    Assert.Equal("disabled", root.GetProperty("thinking").GetProperty("type").GetString());
                Assert.Equal(provider == "deepseek" ? 3 : 2, root.EnumerateObject().Count());
            }
            return Chat(calls == 1 ? "请看中路" : "hold on");
        });
        var service = new ModelClient(endpoint, "demo-text", http);
        Assert.Equal("请看中路", await service.TranslateAsync("please watch mid", default));
        Assert.Equal("hold on", await service.TranslateAsync("请在中路等我", default, true, "test-style"));
        Assert.Equal("hold on", await service.TranslateAsync("请在中路等我", default, true));
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task BailianTranslatesMixedVoiceWithSiteLetterButKeepsIdenticalChatOriginal()
    {
        const string words = "去Ａ点，两个";
        int translations = 0;
        using var http = Http(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/generation"))
                return new { output = new { text = words } };
            translations++;
            using var data = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
            var root = data.RootElement;
            Assert.Equal(words, root.GetProperty("messages")[0].GetProperty("content").GetString());
            var options = root.GetProperty("translation_options");
            Assert.Equal("Chinese", options.GetProperty("target_lang").GetString());
            Assert.Contains("mixed Chinese and English", options.GetProperty("domains").GetString());
            return Chat("去 A 点，有两个人");
        });
        var services = new ModelServices(new(Endpoint("bailian"), "demo-text", http),
            new(Endpoint("bailian", true), "demo-voice", http));
        List<Message> messages = [];
        var translator = new Translator(services, messages.Add, Assert.Fail, default);
        await translator.VoiceAsync(new(1, 100, Clip.EncodeWave([22, -25, 1, 5])));
        await translator.ChatAsync(new("TEAM", "sender", words), 101);
        Assert.Equal(1, translations);
        Assert.Equal("去 A 点，有两个人", messages[0].Chinese);
        Assert.True(messages[1].OriginalOnly);
        Assert.Equal(words, messages[1].Chinese);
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
    public async Task DeepSeekUsesGlossaryAndContextWithoutReturningReasoning(string model)
    {
        var endpoint = ModelEndpoint.Resolve(Preset("deepseek") with { Model = model }, false);
        string[] context = ["They are at A"];
        using var http = Http(async request =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
            var root = json.RootElement;
            Assert.Equal(model, root.GetProperty("model").GetString());
            Assert.Equal("disabled", root.GetProperty("thinking").GetProperty("type").GetString());
            string? prompt = root.GetProperty("messages")[0].GetProperty("content").GetString();
            Assert.Equal(Lexicon.Prompt("Clove A main", Lexicon.TermStyleBilingual, context), prompt);
            Assert.Contains("暮蝶", prompt);
            Assert.Contains(context[0], prompt);
            return new { choices = new[] { new { message = new { reasoning_content = "hidden", content = "暮蝶在A大" } } } };
        });
        var client = new ModelClient(endpoint, "demo-text", http);
        Assert.Equal("暮蝶在A大", await client.TranslateAsync("Clove A main", default,
            termStyle: Lexicon.TermStyleBilingual, context: context));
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
        Assert.Equal("two mid", await client.RecognizeAsync(wav, default, new("zh", "private", new Dictionary<string, int> { ["test"] = 1 })));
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

        // Bailian qwen-audio-3.1-asr-flash: DashScope multimodal endpoint, SSE disabled, vocabulary + language + enable_itn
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
            Assert.Equal(16000, p.GetProperty("sample_rate").GetInt32());
            Assert.True(p.GetProperty("enable_itn").GetBoolean());
            Assert.Equal(5, p.GetProperty("vocabulary").GetProperty("Clove").GetInt32());
            if (audioCall == 1)
            {
                Assert.False(p.TryGetProperty("language", out _));
                return new { output = new { text = "ok-direct" } };
            }
            Assert.Equal("en", p.GetProperty("language").GetString());
            return new { output = new { choices = new[] { new { message = new { content = new[] { new { text = "ok-choice" } } } } } } };
        }))
        {
            var client = new ModelClient(qwenAudioEndpoint, "demo-voice", http);
            var vocab = new Dictionary<string, int> { ["Clove"] = 5 };
            Assert.Equal("ok-direct", await client.RecognizeAsync(wav, default, new SpeechHints(null, "ignored", vocab)));
            Assert.Equal("ok-choice", await client.RecognizeAsync(wav, default, new SpeechHints("en", "ignored", vocab)));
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
        var options = new Options { Model = model, EnglishPrompt = "my prompt", LockKey = 9, TeamVoiceEnabled = true };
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
        Assert.Equal("my prompt", saved.EnglishPrompt);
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
            Assert.False(options.SelfVoiceEnabled);
            Assert.Equal(118, options.AreaKey);
            Assert.Equal(21, options.Font);
            Assert.Equal(new Region(10, 710, 400, 260), options.ChatArea(1920, 1080));
            Assert.Equal(Lexicon.LanguageAuto, options.TeamVoiceLanguage);
            Assert.Equal(Lexicon.TermStyleOfficial, options.TermStyle);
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
            Assert.False(saved.SelfVoiceEnabled || saved.DictationEnabled);
            Assert.Equal(118, saved.HistoryKey);
            Assert.Equal("short", saved.EnglishPrompt);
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
        int count = 0;
        using var http = Http(async request =>
        {
            var body = await request.Content!.ReadAsStringAsync();
            if (++count == 1)
            {
                Assert.Equal(speech.EffectiveRequest, request.RequestUri);
                Assert.Equal("voice-secret", request.Headers.Authorization!.Parameter);
                Assert.DoesNotContain("my-prompt", body);
                Assert.DoesNotContain("将以下", body);
                if (asr == "deepseek") return new { text = line };
                return new { output = new { text = line } };
            }
            Assert.Equal(text.Request, request.RequestUri);
            Assert.Equal("text-secret", request.Headers.Authorization!.Parameter);
            Assert.DoesNotContain("data_len", body);
            Assert.DoesNotContain("input_audio", body);
            Assert.Contains("VALORANT", body);
            Assert.Contains(line, body);
            Assert.DoesNotContain("my-prompt", body);
            return Chat(result);
        });
        var pair = new ModelServices(new ModelClient(text, "text-secret", http),
            new ModelClient(speech, "voice-secret", http));
        List<Message> rows = [];
        var translator = new Translator(pair, rows.Add, Assert.Fail, default) { EnglishPrompt = "my-prompt" };
        await translator.VoiceAsync(new Clip(0, 20, Clip.EncodeWave([12, 24, 48])));
        Assert.Equal(2, count);
        Assert.Equal(result, Assert.Single(rows).Chinese);
    }

    [Theory]
    [InlineData("openai", "chat", "gpt-5.4-mini", "openai", "wav", "gpt-transcribe")]
    [InlineData("anthropic", "claude", "claude-haiku-5-5", "tencent", "hy", Providers.HyAsr)]
    [InlineData("silicon", "chat", "demo", "silicon", "wav", "FunAudioLLM/SenseVoiceSmall")]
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
            Services = new(Preset("bailian"), previous),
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
        // Bailian qwen3.7-flash / qwen3.8-flash: enable_thinking=false + LLM prompt
        foreach (string model in new[] { "qwen-flash", "qwen3.7-flash", "qwen3.8-flash" })
        {
            var endpoint = ModelEndpoint.Resolve(Preset("bailian") with { Model = model }, false);
            using var http = Http(async request =>
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
                var root = doc.RootElement;
                Assert.Equal(model, root.GetProperty("model").GetString());
                Assert.False(root.GetProperty("enable_thinking").GetBoolean());
                Assert.False(root.TryGetProperty("translation_options", out _));
                string prompt = root.GetProperty("messages")[0].GetProperty("content").GetString()!;
                Assert.Contains("同音听错", prompt);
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
                Assert.Equal("qwen-mt-flash", root.GetProperty("model").GetString());
                Assert.False(root.TryGetProperty("enable_thinking", out _));
                Assert.False(root.TryGetProperty("thinking", out _));
                var msg = Assert.Single(root.GetProperty("messages").EnumerateArray());
                var opts = root.GetProperty("translation_options");
                if (call == 1)
                {
                    Assert.Equal("Clove A main", msg.GetProperty("content").GetString());
                    Assert.Equal("English", opts.GetProperty("source_lang").GetString());
                    Assert.Equal("Chinese", opts.GetProperty("target_lang").GetString());
                    Assert.Contains("VALORANT", opts.GetProperty("domains").GetString());
                    var terms = opts.GetProperty("terms").EnumerateArray()
                        .Select(t => (t.GetProperty("source").GetString(), t.GetProperty("target").GetString())).ToArray();
                    Assert.Contains(("clove", "暮蝶"), terms);
                    Assert.Contains(("a main", "A大"), terms);
                    return Chat("暮蝶在A大");
                }
                Assert.Equal("让我吸球", msg.GetProperty("content").GetString());
                Assert.Equal("Chinese", opts.GetProperty("source_lang").GetString());
                Assert.Equal("English", opts.GetProperty("target_lang").GetString());
                var enTerms = opts.GetProperty("terms").EnumerateArray()
                    .Select(t => (t.GetProperty("source").GetString(), t.GetProperty("target").GetString())).ToArray();
                Assert.Contains(("吸球", "orb"), enTerms);
                return Chat("Let me orb");
            });
            var client = new ModelClient(endpoint, "demo-key", http);
            Assert.Equal("暮蝶在A大", await client.TranslateAsync("Clove A main", default));
            Assert.Equal("Let me orb", await client.TranslateAsync("让我吸球", default, toEnglish: true));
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
                string prompt = root.GetProperty("messages")[0].GetProperty("content").GetString()!;
                Assert.Contains("同音听错", prompt);
                return Chat("暮蝶残血");
            });
            Assert.Equal("暮蝶残血", await new ModelClient(endpoint, "demo-key", http).TranslateAsync("Clove lit", default));
        }

        // Tencent hy-mt3-pro: no thinking field + dedicated MT prompt
        {
            var endpoint = ModelEndpoint.Resolve(Preset("tencent") with { Model = "hy-mt3-pro" }, false);
            using var http = Http(async request =>
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync());
                var root = doc.RootElement;
                Assert.False(root.TryGetProperty("thinking", out _));
                string prompt = root.GetProperty("messages")[0].GetProperty("content").GetString()!;
                Assert.Contains("参考下面的翻译：", prompt);
                Assert.DoesNotContain("同音听错", prompt);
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
