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
        return provider switch
        {
            "bailian" => p with { Workspace = "llm-test", Address = Providers.BailianBase("llm-test") },
            "compatible" => p with { Address = "https://example.invalid/team/v1", Model = "my-model" },
            "custom" => p with { Address = "https://example.invalid/infer", Model = "my-model", ModelsPath = "/catalog" },
            _ => p
        };
    }

    static ModelEndpoint Endpoint(string provider, bool voice = false) => ModelEndpoint.Resolve(Preset(provider, voice), voice);
    static object Chat(string text) => new { choices = new[] { new { finish_reason = "stop", message = new { content = text } } } };
    static object Claude(string text) => new
    {
        stop_reason = "end_turn",
        content = new[] { new { type = "thinking", text = "private" }, new { type = "text", text } }
    };

    [Theory]
    [InlineData("tencent", "https://tokenhub.tencentmaas.com/v1/chat/completions")]
    [InlineData("deepseek", "https://api.deepseek.com/chat/completions")]
    [InlineData("openai", "https://api.openai.com/v1/chat/completions")]
    [InlineData("silicon", "https://api.siliconflow.cn/v1/chat/completions")]
    [InlineData("anthropic", "https://api.anthropic.com/v1/messages")]
    [InlineData("bailian", "https://llm-test.cn-beijing.maas.aliyuncs.com/compatible-mode/v1/chat/completions")]
    [InlineData("compatible", "https://example.invalid/team/v1/chat/completions")]
    [InlineData("custom", "https://example.invalid/infer")]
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
            Assert.Equal(calls switch
            {
                1 => Lexicon.Prompt("please watch mid"),
                2 => "中路 翻译成 mid\ntest-style\n请在中路等我",
                _ => Lexicon.EnglishPrompt("请在中路等我")
            }, prompt);
            Assert.Equal(provider == "anthropic", request.Headers.Contains("anthropic-version"));
            if (provider == "anthropic") Assert.True(root.GetProperty("max_tokens").GetInt32() > 0);
            if (provider == "deepseek") Assert.Equal("disabled", root.GetProperty("thinking").GetProperty("type").GetString());
            if (provider is "silicon" or "bailian") Assert.False(root.GetProperty("enable_thinking").GetBoolean());
            if (provider is "tencent" or "openai" or "compatible" or "custom") Assert.Equal(2, root.EnumerateObject().Count());
            string answer = calls == 1 ? "请看中路" : "hold on";
            return provider == "anthropic" ? Claude(answer) : Chat(answer);
        });
        var service = new ModelClient(endpoint, "demo-text", http);
        Assert.Equal("请看中路", await service.TranslateAsync("please watch mid", default));
        Assert.Equal("hold on", await service.TranslateAsync("请在中路等我", default, true, "test-style"));
        Assert.Equal("hold on", await service.TranslateAsync("请在中路等我", default, true));
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData("tencent", "/v1/tenlai/asrproxy/hy/sentence_recognition")]
    [InlineData("silicon", "/v1/audio/transcriptions")]
    [InlineData("openai", "/v1/audio/transcriptions")]
    [InlineData("bailian", "/compatible-mode/v1/chat/completions")]
    [InlineData("compatible", "/team/v1/audio/transcriptions")]
    [InlineData("custom", "/infer")]
    public async Task SpeechSendsOriginalInMemoryWaveOnlyToRecognition(string provider, string path)
    {
        byte[] wav = Clip.EncodeWave([22, -25, 1, 5]);
        var endpoint = Endpoint(provider, true);
        using var http = Http(async request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(path, request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer demo-voice", request.Headers.Authorization!.ToString());
            if (provider is "tencent" or "bailian")
            {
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
                var msg = Assert.Single(root.GetProperty("messages").EnumerateArray());
                var input = Assert.Single(msg.GetProperty("content").EnumerateArray());
                Assert.Equal("input_audio", input.GetProperty("type").GetString());
                Assert.Equal("data:audio/wav;base64," + Convert.ToBase64String(wav), input.GetProperty("input_audio").GetProperty("data").GetString());
                return Chat("hello");
            }
            var parts = Assert.IsType<MultipartFormDataContent>(request.Content).ToArray();
            Assert.Equal(2, parts.Length);
            Assert.Equal("model", parts[0].Headers.ContentDisposition!.Name!.Trim('"'));
            Assert.Equal(endpoint.Profile.Model, await parts[0].ReadAsStringAsync());
            Assert.Equal("file", parts[1].Headers.ContentDisposition!.Name!.Trim('"'));
            Assert.Equal("audio/wav", parts[1].Headers.ContentType!.MediaType);
            Assert.Equal(wav, await parts[1].ReadAsByteArrayAsync());
            return new { text = "hello" };
        });
        Assert.Equal("hello", await new ModelClient(endpoint, "demo-voice", http).RecognizeAsync(wav, default));
    }

    [Theory]
    [InlineData("tencent", false, "/v1/models")]
    [InlineData("tencent", true, "/v1/models")]
    [InlineData("deepseek", false, "/models")]
    [InlineData("openai", true, "/v1/models")]
    [InlineData("openai", false, "/v1/models")]
    [InlineData("silicon", false, "/v1/models?sub_type=chat")]
    [InlineData("silicon", true, "/v1/models?sub_type=speech-to-text")]
    [InlineData("compatible", true, "/team/v1/models")]
    [InlineData("custom", false, "/catalog")]
    public async Task ModelListsUseCurrentCredentialsAndIgnoreDuplicatesAndUnsafeNames(string provider, bool voice, string path)
    {
        var endpoint = Endpoint(provider, voice);
        using var http = Http(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Content);
            Assert.Equal("Bearer list-only", request.Headers.Authorization!.ToString());
            Assert.Equal(path, request.RequestUri!.PathAndQuery);
            string model = endpoint.Profile.Model;
            return Task.FromResult<object>(new { data = new object[]
            {
                new { id = model }, new { id = model }, new { id = "a\nb" }, new { id = "unavailable", status = "offline" },
                new { id = "sk-test" }, new { name = "missing id" }
            }});
        });
        var service = new ModelClient(endpoint, "list-only", http);
        Assert.Equal(endpoint.Profile.Model, Assert.Single(await service.ModelsAsync(default)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BailianCatalogUsesWorkspaceRootAndPagedCapabilities(bool voice)
    {
        int page = 0;
        using var http = Http(request =>
        {
            page++;
            var url = request.RequestUri!;
            Assert.Equal("llm-test.cn-beijing.maas.aliyuncs.com", url.Host);
            Assert.Equal("/api/v1/models", url.AbsolutePath);
            Assert.Contains(voice ? "capabilities=ASR" : "capabilities=TG", url.Query);
            Assert.Contains("page_no=" + page, url.Query);
            return Task.FromResult<object>(new
            {
                output = new { total = 51, models = new[] { new { model = voice ?
                    page == 1 ? Providers.QwenAsr : "qwen3-asr-flash-filetrans" : "model" + page } } }
            });
        });
        var models = await new ModelClient(Endpoint("bailian", voice), "test", http).ModelsAsync(default);
        Assert.Equal(2, page);
        Assert.Equal(voice ? [Providers.QwenAsr] : new[] { "model1", "model2" }, models);
    }

    [Fact]
    public async Task ClaudeCatalogUsesOnlyAConstrainedCursor()
    {
        int page = 0;
        using var http = Http(request =>
        {
            page++;
            Assert.Equal("api.anthropic.com", request.RequestUri!.Host);
            Assert.Equal(page == 1 ? "" : "?after_id=foo%26next%3Dbar", request.RequestUri.Query);
            Assert.Equal("wrkspc_sample", request.Headers.GetValues("anthropic-workspace-id").Single());
            return Task.FromResult<object>(new { has_more = page == 1, last_id = "foo&next=bar", data = new[] { new { id = "c" + page } } });
        });
        var endpoint = ModelEndpoint.Resolve(Preset("anthropic") with { Workspace = "wrkspc_sample" }, false);
        Assert.Equal(new[] { "c1", "c2" }, await new ModelClient(endpoint, "test", http).ModelsAsync(default));
    }

    [Theory]
    [InlineData("https://example.invalid/a/v1/", false, "/a/v1/chat/completions")]
    [InlineData("https://example.invalid/a/v1/chat/completions", false, "/a/v1/chat/completions")]
    [InlineData("https://example.invalid/v1/audio/transcriptions/", true, "/v1/audio/transcriptions")]
    [InlineData("https://example.invalid:444/proxy/v2", true, "/proxy/v2/audio/transcriptions")]
    public void CompatibleBaseKeepsPrefixWithoutDuplicatingARoute(string url, bool voice, string path)
    {
        var endpoint = ModelEndpoint.Resolve(Preset("compatible", voice) with { Address = url }, voice);
        Assert.Equal(path, endpoint.Request.AbsolutePath);
        Assert.EndsWith("/models", endpoint.Directory!.AbsolutePath);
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
    [InlineData("https://example.invalid/v1/audio/transcriptions")]
    [InlineData("file:///c:/temp")]
    [InlineData("http://127.0.0.1:1234/v1")]
    public void UnexpectedTargetsFailBeforeAnyRequest(string address) =>
        Assert.Throws<HubException>(() => ModelEndpoint.Resolve(Preset("compatible") with { Address = address }, false));

    [Theory]
    [InlineData("//example.invalid/path")]
    [InlineData("/v1/../models")]
    [InlineData("https://example.invalid/v1")]
    [InlineData("/v1/models?other=test")]
    [InlineData("/%5cother")]
    [InlineData("/v1\\other")]
    public void CatalogCannotSupplyANewAuthorityOrQuery(string path) =>
        Assert.Throws<HubException>(() => ModelEndpoint.Resolve(Preset("custom") with { ModelsPath = path }, false));

    [Theory]
    [InlineData("http://127.0.0.1:11434/v1")]
    [InlineData("http://[::1]:8000/proxy")]
    public async Task ExplicitLoopbackSkipsAuthenticationEvenIfAKeyWasProvided(string url)
    {
        var profile = Preset("compatible") with { Address = url, LocalWithoutKey = true };
        var endpoint = ModelEndpoint.Resolve(profile, false);
        using var http = Http(request =>
        {
            Assert.True(request.RequestUri!.IsLoopback);
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(Chat("本地"));
        });
        Assert.Equal("本地", await new ModelClient(endpoint, "wrong", http).TranslateAsync("local", default));
        foreach (string wrong in new[] { "http://127.0.0.1.example.invalid", "https://example.invalid", "http://example.invalid" })
            Assert.Throws<HubException>(() => ModelEndpoint.Resolve(profile with { Address = wrong }, false));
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
        var client = new ModelClient(Endpoint("openai"), "test", http);
        var ex = await Assert.ThrowsAsync<HubException>(() => client.TranslateAsync("message", default));
        Assert.Equal(status, ex.Status);
        Assert.DoesNotContain("private", ModelClient.Explain(ex));
        Assert.Equal(1, count);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ModelsAsync(new(true)));
        Assert.Equal(1, count);
    }

    [Theory]
    [InlineData("max_tokens")]
    [InlineData("refusal")]
    [InlineData("tool_use")]
    public async Task TruncatedOrNonTextClaudeResponsesAreNotCopied(string stop)
    {
        using var http = Http(_ => Task.FromResult<object>(new
        {
            stop_reason = stop, content = new[] { new { type = "text", text = "hello" } }
        }));
        var service = new ModelClient(Endpoint("anthropic"), "test", http);
        await Assert.ThrowsAsync<HubException>(() => service.TranslateAsync("你好", default, true));
    }

    [Fact]
    public async Task IncompleteSpeechAndErrorEnvelopesDoNotDisplayText()
    {
        using var pending = Http(_ => Task.FromResult<object>(new { output = new { status = "in_progress", text = "partial" } }));
        var speech = new ModelClient(Endpoint("tencent", true), "test", pending);
        await Assert.ThrowsAsync<HubException>(() => speech.RecognizeAsync([1], default));
        using var failed = Http(_ => Task.FromResult<object>(new { error = "private", text = "private" }));
        var ex = await Assert.ThrowsAsync<HubException>(() => new ModelClient(Endpoint("openai", true), "test", failed).RecognizeAsync([1], default));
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
        Assert.Empty(store.Read(Endpoint("deepseek")));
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
        Assert.Throws<HubException>(() => second.Save(Endpoint("deepseek"), "new", false));
        Assert.Equal(original, options.Services);
        Assert.Equal("old", second.Read(Endpoint("tencent")));
        Assert.DoesNotContain("new", vault.Values.Values);
        Assert.Equal(3, vault.Values.Count);
    }

    [Fact]
    public void ScopeIncludesOriginPathCatalogProtocolWorkspaceAndRoleButNotModelName()
    {
        var vault = new MemoryVault();
        var options = new Options();
        var store = new ModelStore(options, vault, _ => { });
        var item = Preset("custom");
        var saved = ModelEndpoint.Resolve(item, false);
        store.Save(saved, "private-text", false);
        store.Save(Endpoint("custom", true), "private-speech", false);
        Assert.Equal("private-speech", store.Read(Endpoint("custom", true)));
        Assert.Equal("private-text", store.Read(ModelEndpoint.Resolve(item with { Model = "other" }, false)));
        vault.Reads.Clear();
        foreach (var changed in new[] { item with { Address = "https://other.invalid/infer" },
            item with { Address = "https://example.invalid:8000/infer" },
            item with { Address = "https://example.invalid/Infer" }, item with { ModelsPath = "/else" },
            item with { Protocol = "claude" }, Preset("deepseek") })
        {
            var endpoint = ModelEndpoint.Resolve(changed, false);
            Assert.Empty(store.Read(endpoint));
            Assert.Throws<HubException>(() => store.Save(endpoint, "", false));
        }
        Assert.Empty(vault.Reads);
        Assert.Throws<HubException>(() => store.CopyTranslationKey(Endpoint("custom", true)));
        store.Save(Endpoint("anthropic"), "my-workspace", false);
        var workspace = ModelEndpoint.Resolve(Preset("anthropic") with { Workspace = "different" }, false);
        Assert.Empty(store.Read(workspace));
        // Changing the persisted host without changing the ID must not grant access to the old credential.
        options.Services = store.Current.Change(false, store.Current.Translation with { Address = "https://other.invalid/v1" });
        Assert.False(new ModelStore(options, vault, _ => { }).Configured(false));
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
    public async Task ReflectedKeysCannotBecomeModelNamesCaptionsOrTranscripts()
    {
        const string key = "reflected-key";
        var endpoint = Endpoint("compatible");
        using var http = Http(_ => Task.FromResult<object>(new
        {
            data = new[] { new { id = "prefix-" + key }, new { id = "real-model" } },
            text = "hello " + key,
            choices = new[] { new { message = new { content = "hello " + key } } }
        }));
        var client = new ModelClient(endpoint, key, http);
        Assert.Equal("real-model", Assert.Single(await client.ModelsAsync(default)));
        await Assert.ThrowsAsync<HubException>(() => client.TranslateAsync("hello", default));
        var voice = new ModelClient(Endpoint("compatible", true), key, http);
        await Assert.ThrowsAsync<HubException>(() => voice.RecognizeAsync([1], default));
        var vault = new MemoryVault();
        var store = new ModelStore(new(), vault, _ => Assert.Fail());
        var wrong = ModelEndpoint.Resolve(endpoint.Profile with { Model = key }, false);
        Assert.Throws<HubException>(() => store.Save(wrong, key, false));
        Assert.Empty(vault.Values);
    }

    [Theory]
    [InlineData("claude", false)]
    [InlineData("chat", false)]
    [InlineData("hy", true)]
    [InlineData("wav", true)]
    [InlineData("qwen", true)]
    public async Task CustomProtocolUsesExactUrlAndExpectedResponseParser(string protocol, bool voice)
    {
        var endpoint = ModelEndpoint.Resolve(Preset("custom", voice) with { Protocol = protocol }, voice);
        using var http = Http(r =>
        {
            Assert.Equal("https://example.invalid/infer", r.RequestUri!.AbsoluteUri);
            Assert.Equal(protocol == "claude", r.Headers.Contains("anthropic-version"));
            return Task.FromResult<object>(protocol switch
            {
                "claude" => Claude("done"),
                "hy" => new { output = new { text = "done" } },
                "wav" => new { text = "done" },
                _ => Chat("done")
            });
        });
        var service = new ModelClient(endpoint, "sample-key", http);
        Assert.Equal("done", voice ? await service.RecognizeAsync([1], default) : await service.TranslateAsync("hello", default));
    }

    [Theory]
    [InlineData("chat", false)]
    [InlineData("claude", false)]
    [InlineData("hy", true)]
    [InlineData("wav", true)]
    [InlineData("qwen", true)]
    public async Task CanceledOrFailedRequestsDoNotTryAnotherProtocol(string protocol, bool voice)
    {
        var endpoint = ModelEndpoint.Resolve(Preset("custom", voice) with { Protocol = protocol }, voice);
        int count = 0;
        using var http = Http(_ => { count++; return Task.FromResult<object>(new { error = "private" }); }, HttpStatusCode.Unauthorized);
        var client = new ModelClient(endpoint, "sample-key", http);
        Task<string> Call(CancellationToken ct) => voice ? client.RecognizeAsync([1], ct) : client.TranslateAsync("hello", ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(new(true)));
        Assert.Equal(0, count);
        var error = await Assert.ThrowsAsync<HubException>(() => Call(default));
        Assert.Equal(401, error.Status);
        Assert.Equal(1, count);
    }

    [Theory]
    [InlineData("tencent", "tencent")]
    [InlineData("deepseek", "tencent")]
    [InlineData("silicon", "bailian")]
    [InlineData("anthropic", "openai")]
    [InlineData("compatible", "custom")]
    [InlineData("openai", "silicon")]
    [InlineData("bailian", "compatible")]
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
                Assert.Equal(speech.Request, request.RequestUri);
                Assert.Equal("voice-secret", request.Headers.Authorization!.Parameter);
                Assert.DoesNotContain("VALORANT", body);
                return speech.Profile.Protocol switch
                {
                    "hy" => new { output = new { text = line } },
                    "qwen" => Chat(line),
                    _ => new { text = line }
                };
            }
            Assert.Equal(text.Request, request.RequestUri);
            Assert.Equal("text-secret", request.Headers.Authorization!.Parameter);
            Assert.DoesNotContain("data_len", body);
            Assert.DoesNotContain("input_audio", body);
            Assert.DoesNotContain("voice.wav", body);
            Assert.Contains("VALORANT", body);
            Assert.Contains(line, body);
            Assert.DoesNotContain("my-prompt", body);
            return mt == "anthropic" ? Claude(result) : Chat(result);
        });
        var pair = new ModelServices(new ModelClient(text, "text-secret", http),
            new ModelClient(speech, "voice-secret", http));
        List<Message> rows = [];
        var translator = new Translator(pair, rows.Add, Assert.Fail, default) { EnglishPrompt = "my-prompt" };
        await translator.VoiceAsync(new Clip(0, 20, Clip.EncodeWave([12, 24, 48])));
        Assert.Equal(2, count);
        Assert.Equal(result, Assert.Single(rows).Chinese);
    }
}
