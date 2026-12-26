using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;

namespace Wayu.Tests;

public class ModelDiagnosticsTests : IDisposable
{
    const string Key = "private-key";
    readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("WayuModelTests-");
    readonly LogWriter writer;

    public ModelDiagnosticsTests() => writer = new(folder.FullName) { Detailed = true };
    public void Dispose()
    {
        writer.Dispose();
        foreach (var file in folder.GetFiles()) file.Delete();
        folder.Delete();
    }

    sealed class Stub(Func<int, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            respond(Interlocked.Increment(ref Calls), token);
    }

    static Task<HttpResponseMessage> Json(object payload) =>
        Task.FromResult(new HttpResponseMessage { Content = JsonContent.Create(payload) });

    sealed class FakeClipboard : IReplyClipboard
    {
        public uint Sequence => 1;
        public CopyResult TryWrite(string text, uint expected, Action checkCurrent) => CopyResult.Copied;
    }

    LogEntry[] Entries()
    {
        var entries = writer.Recent();
        Assert.DoesNotContain(entries, e => e.Code == "log.invalid" ||
            e.ToString().Contains("private", StringComparison.OrdinalIgnoreCase));
        return entries;
    }

    [Fact]
    public void ConfigSummariesNeverCopyUntrustedNamesAddressesOrWorkspace()
    {
        var mt = Providers.Tencent.Preset(false) with { Address = "https://private-host.invalid/v1", Model = "private-model" };
        var speech = Providers.Bailian.Preset(true) with
            { Address = Providers.BailianBase("private-space"), Workspace = "private-space" };
        var services = new ModelServices(new ModelClient(ModelEndpoint.Resolve(mt, false), Key),
            new ModelClient(ModelEndpoint.Resolve(speech, true), Key));
        var log = writer.NewSession();
        services.LogConfiguration(log);
        ModelServices.LogConfiguration(log, new(mt with { Provider = "private-provider", Protocol = "private-protocol" }, speech), false);
        var entries = Entries();
        Assert.Single(entries, e => e.Code == "model.config" && e.Matches("stage=translation") && e.Matches("model=custom")
            && e.Matches("provider=tencent") && e.Matches("protocol=chat") && e.Matches("official=False") && e.Matches("configured=True"));
        Assert.Single(entries, e => e.Code == "model.config" && e.Matches("stage=asr") && e.Matches("provider=bailian")
            && e.Matches("protocol=qwen-audio") && e.Matches("official=True"));
        Assert.Single(entries, e => e.Code == "model.config" && e.Matches("provider=unknown")
            && e.Matches("protocol=unknown") && !e.Fields.Contains("configured="));
    }

    [Fact]
    public async Task VoiceAndCachedChatLinkToTwoRequestsAndOnlyReportedUsage()
    {
        using var handler = new Stub((n, _) => n == 1
            ? Json(new { output = new { text = "wait here" }, usage = new { input_tokens = 8, output_tokens = 0, detail = "private" } })
            : Json(new { choices = new[] { new { message = new { content = "在这里等" } } },
                usage = new { prompt_tokens = 12, completion_tokens = 3, total_tokens = 15 }, id = "private" }));
        using var http = new HttpClient(handler);
        var live = new LiveSession(new(), new(Key, client: http), _ => { }, _ => { }, Assert.Fail, default)
            { Log = writer.NewSession() };
        await live.Translator.VoiceAsync(new(10, 110, new byte[3244]));
        await live.Translator.ChatAsync(new("队伍", "private-player", "WAIT HERE"), 120);
        live.LogStop();
        var entries = Entries();
        Assert.Equal(2, handler.Calls);
        foreach (string code in new[] { "asr.start", "asr.hints", "asr.ok" })
            Assert.Single(entries, e => e.Code == code && e.Matches("msg=1") && e.Matches("request=1"));
        foreach (string code in new[] { "translation.start", "translation.request", "translation.ok" })
            Assert.Single(entries, e => e.Code == code && e.Matches("msg=1") && e.Matches("request=2"));
        Assert.Single(entries, e => e.Code == "http.response" && e.Matches("request=1") && e.Matches("stage=asr")
            && e.Matches("inputTokens=8") && e.Matches("outputTokens=0") && !e.Fields.Contains("totalTokens="));
        Assert.Single(entries, e => e.Code == "http.response" && e.Matches("request=2") && e.Matches("stage=translation")
            && e.Matches("http=200") && e.Fields.Contains("ms=") && e.Matches("totalTokens=15"));
        Assert.Single(entries, e => e.Code == "message.ready" && e.Matches("msg=2") && e.Matches("request=2") && e.Matches("route=cache"));
        Assert.Single(entries, e => e.Code == "session.complete" && e.Matches("httpSent=2") && e.Matches("httpResponses=2")
            && e.Matches("usageReports=2") && e.Matches("inputTokens=20") && e.Matches("outputTokens=3") && e.Matches("totalTokens=15"));
    }

    [Fact]
    public async Task DictationCacheRefersToTheOriginalTranslationAndNotTheLatestSpeechRequest()
    {
        using var handler = new Stub((n, _) => n == 2
            ? Json(new { choices = new[] { new { message = new { content = "Wait here." } } } })
            : Json(new { output = new { text = "在这里等" } }));
        using var http = new HttpClient(handler);
        using var presses = new DictationPresses(new FakeClipboard(), default);
        var live = new LiveSession(new(), new(Key, client: http), _ => { }, _ => { }, Assert.Fail, default)
            { Log = writer.NewSession() };
        for (int i = 0; i < 2; i++)
            await live.Translator.DictateAsync(new(10, 110, new byte[3244]), presses.Begin());
        live.LogStop();
        var entries = Entries();
        Assert.Equal(3, handler.Calls);
        Assert.Single(entries, e => e.Code == "asr.ok" && e.Matches("msg=2") && e.Matches("request=3"));
        Assert.Single(entries, e => e.Code == "translation.cache" && e.Matches("msg=2") && e.Matches("request=2"));
        Assert.Single(entries, e => e.Code == "message.ready" && e.Matches("msg=2") && e.Matches("request=2") && e.Matches("route=cache"));
        Assert.Single(entries, e => e.Code == "session.source" && e.Matches("source=Dictation") &&
            e.Matches("asr=2") && e.Matches("mt=1") && e.Matches("cached=1") && e.Matches("joined=0"));
    }

    [Fact]
    public async Task InvalidUsageIsIgnoredWithoutSuppressingTheTranslation()
    {
        using var http = new HttpClient(new Stub((_, _) => Json(new
        {
            choices = new[] { new { message = new { content = "等等" } } },
            usage = new { prompt_tokens = -2, completion_tokens = "private", total_tokens = long.MaxValue }
        })));
        var tx = new Translator(new(Key, client: http), _ => { }, Assert.Fail, default) { Log = writer.NewSession() };
        await tx.ChatAsync(new("队伍", "private-player", "wait"), 10);
        var entries = Entries();
        Assert.Single(entries, e => e.Code == "message.ready");
        Assert.Single(entries, e => e.Code == "http.response" && !e.Fields.Contains("Tokens="));
        Assert.Contains("usageReports=0", tx.ModelSummary);
        Assert.DoesNotContain("Tokens=", tx.ModelSummary);
    }

    [Theory]
    [InlineData("private", "invalid_json")]
    [InlineData("""{"error":{"message":"private"}}""", "provider_error")]
    [InlineData("""{"choices":[]}""", "invalid_response")]
    [InlineData("""{"choices":[{"finish_reason":"length","message":{"content":"private"}}]}""", "incomplete")]
    [InlineData("""{"choices":[{"message":{"content":null}}]}""", "missing_text")]
    [InlineData("""{"choices":[{"message":{"content":"private-key"}}]}""", "sensitive_echo")]
    [InlineData("""{"choices":[{"message":{"content":"Suggested terms private"}}]}""", "instruction_echo")]
    [InlineData("""{"choices":[{"message":{"content":" "}}]}""", "empty")]
    public async Task SuccessfulHttpCanStillFailValidationWithoutExposingTheResponse(string payload, string reason)
    {
        using var http = new HttpClient(new Stub((_, _) =>
            Task.FromResult(new HttpResponseMessage { Content = new StringContent(payload) })));
        var tx = new Translator(new(Key, client: http), _ => Assert.Fail(), _ => { }, default) { Log = writer.NewSession() };
        await tx.ChatAsync(new("队伍", "private-player", "wait"), 10);
        var entries = Entries();
        Assert.Single(entries, e => e.Code == "http.response" && e.Matches("http=200") && e.Matches("request=1"));
        Assert.Single(entries, e => e.Code == "message.failed" && e.Matches("request=1") && e.Matches($"reason={reason}"));
        Assert.DoesNotContain(entries, e => e.Code is "message.ready" or "translation.ok");
    }

    [Fact]
    public async Task InvalidCredentialFailsBeforeHttpAndKeepsTheAttemptId()
    {
        using var handler = new Stub((_, _) => throw new InvalidOperationException());
        using var http = new HttpClient(handler);
        var tx = new Translator(new("AKIDprivate", client: http), _ => Assert.Fail(), _ => { }, default) { Log = writer.NewSession() };
        await tx.ChatAsync(new("队伍", "private-player", "wait"), 10);
        var entries = Entries();
        Assert.Equal(0, handler.Calls);
        Assert.Single(entries, e => e.Code == "translation.start" && e.Matches("request=1"));
        Assert.Single(entries, e => e.Code == "message.failed" && e.Matches("reason=invalid_credential") && e.Matches("request=1"));
        Assert.DoesNotContain(entries, e => e.Code.StartsWith("http.", StringComparison.Ordinal));
        Assert.Contains("httpSent=0", tx.ModelSummary);
    }

    [Theory]
    [InlineData("status")]
    [InlineData("network")]
    [InlineData("timeout")]
    [InlineData("pause")]
    public async Task TransportOutcomeIsDistinctFromMessageFailureAndDoesNotRetry(string mode)
    {
        using var stop = new CancellationTokenSource();
        using var handler = new Stub((_, token) =>
        {
            if (mode == "pause") { stop.Cancel(); token.ThrowIfCancellationRequested(); }
            if (mode == "timeout") throw new TaskCanceledException("private");
            if (mode == "network") throw new HttpRequestException("private");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("private") });
        });
        using var http = new HttpClient(handler);
        var tx = new Translator(new(Key, client: http), _ => Assert.Fail(), _ => { }, stop.Token) { Log = writer.NewSession() };
        await tx.VoiceAsync(new(10, 110, new byte[3244]));
        var entries = Entries();
        Assert.Equal(1, handler.Calls);
        Assert.Single(entries, e => e.Code == "http.start" && e.Matches("stage=asr") && e.Matches("request=1"));
        var end = Assert.Single(entries, e => e.Code is "http.response" or "http.failed" or "http.canceled");
        Assert.True(end.Matches("request=1") && end.Fields.Contains("ms="));
        var message = Assert.Single(entries, e => e.Code is "message.failed" or "message.canceled");
        Assert.True(message.Matches("stage=asr") && message.Matches("request=1"));
        if (mode == "pause")
        {
            Assert.Equal("http.canceled", end.Code);
            Assert.Equal("message.canceled", message.Code);
            Assert.Contains("httpCanceled=1", tx.ModelSummary);
        }
        else if (mode == "status")
        {
            Assert.Equal("http.response", end.Code);
            Assert.True(message.Matches("http=429") && message.Matches("reason=http_error"));
            Assert.Contains("httpResponses=1", tx.ModelSummary);
        }
        else
        {
            Assert.Equal("http.failed", end.Code);
            Assert.True(end.Matches(mode == "timeout" ? "reason=timeout" : "network=Unknown"));
            Assert.Contains("httpFailed=1", tx.ModelSummary);
        }
    }

    [Theory]
    [InlineData(400, "DataInspectionFailed", true)]
    [InlineData(400, "InvalidFile.Audio", true)]
    [InlineData(400, "Unknown", true)]
    [InlineData(502, "Unknown", true)]
    [InlineData(503, "Unknown", true)]
    [InlineData(400, "InvalidParameter", false)]
    [InlineData(400, "insufficient_quota", false)]
    [InlineData(401, "Unknown", false)]
    [InlineData(429, "Throttling", false)]
    public async Task OnlyContentOrUnclassifiedBadRequestsExpire(int status, string code, bool transient)
    {
        using var handler = new Stub((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
        { Content = JsonContent.Create(new { code }) }));
        using var http = new HttpClient(handler);
        List<bool> warnings = [];
        var tx = new Translator(new(Key, client: http), _ => Assert.Fail(), _ => warnings.Add(false), default)
        { TransientWarning = _ => warnings.Add(true) };
        await tx.VoiceAsync(new(10, 110, new byte[3244]));
        Assert.Equal(transient, Assert.Single(warnings));
    }

    [Fact]
    public async Task SingleRequestTimeoutUsesTransientWarning()
    {
        using var handler = new Stub((_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("timeout")));
        using var http = new HttpClient(handler);
        List<bool> warnings = [];
        var tx = new Translator(new(Key, client: http), _ => Assert.Fail(), _ => warnings.Add(false), default)
        { TransientWarning = _ => warnings.Add(true) };
        await tx.VoiceAsync(new(10, 110, new byte[3244]));
        Assert.True(Assert.Single(warnings));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"code":"DataInspectionFailed","message":"secret-body-text"}""", "data_inspection", "DataInspectionFailed", "服务审核未通过，已跳过本次内容（400）。")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":"InternalError.Algo.DataInspectionFailed","message":"secret-algo"}""", "data_inspection", "InternalError.Algo.DataInspectionFailed", "服务审核未通过，已跳过本次内容（400）。")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":"InvalidParameter","message":"secret-param"}""", "invalid_parameter", "InvalidParameter", "服务请求未成功（400）。")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":"InvalidParameter.AudioLength","message":"secret-len"}""", "invalid_parameter", "InvalidParameter.AudioLength", "服务请求未成功（400）。")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":"InvalidFile.Audio","message":"secret-audio"}""", "invalid_audio", "InvalidFile.Audio", "服务请求未成功（400）。")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":"Audio.NoSpeech","message":"secret-nospeech"}""", "invalid_audio", "Audio.NoSpeech", "服务请求未成功（400）。")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":"NoSpeech","message":"secret-empty"}""", "invalid_audio", "NoSpeech", "服务请求未成功（400）。")]
    [InlineData(HttpStatusCode.TooManyRequests, """{"code":"Throttling.RateQuota","message":"secret-rate"}""", "rate_limited", "Throttling.RateQuota", "请求限流或额度不足。")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":"insufficient_quota","message":"secret-quota"}}""", "quota_exceeded", "insufficient_quota", "服务请求未成功（400）。")]
    [InlineData(HttpStatusCode.NotFound, """{"error":{"code":"model_not_found","message":"secret-model"}}""", "model_not_found", "model_not_found", "找不到接口或模型，请核对 API 地址和模型名称。")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":"ArbitraryUnknownCode","message":"secret-unknown"}""", "http_error", "ArbitraryUnknownCode", "服务请求未成功（400）。")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":40001,"message":"secret-numeric"}""", "http_error", "40001", "服务请求未成功（400）。")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":"invalid code with spaces secret"}""", "http_error", null, "服务请求未成功（400）。")]
    [InlineData(HttpStatusCode.BadRequest, """{"code":"__SK__secret-key-leaked"}""", "http_error", null, "服务请求未成功（400）。")]
    [InlineData(HttpStatusCode.BadRequest, "not-json-secret", "http_error", null, "服务请求未成功（400）。")]
    public async Task HttpErrorPayloadMapsAllowlistedReasonWithoutLeakingBody(HttpStatusCode status, string body,
        string expectedReason, string? expectedProviderCode, string expectedMessage)
    {
        string? reported = null;
        string payload = body.Replace("__SK__", "sk-");
        using var handler = new Stub((_, _) => Task.FromResult(new HttpResponseMessage(status)
        { Content = new StringContent(payload) }));
        using var http = new HttpClient(handler);
        var tx = new Translator(new(Key, client: http), _ => Assert.Fail(), msg => reported = msg, default)
        { Log = writer.NewSession() };
        await tx.VoiceAsync(new(10, 110, new byte[3244]));
        var entries = Entries();
        Assert.DoesNotContain(entries, e => e.Code == "log.invalid");
        var failed = Assert.Single(entries, e => e.Code == "message.failed");
        Assert.True(failed.Matches($"http={(int)status}"));
        Assert.True(failed.Matches($"reason={expectedReason}"));
        if (expectedProviderCode != null) Assert.True(failed.Matches($"providerCode={expectedProviderCode}"));
        else Assert.DoesNotContain("providerCode=", failed.Fields);
        Assert.Equal(expectedMessage, reported);
        Assert.All(entries, e => Assert.DoesNotContain("secret", e.ToString(), StringComparison.OrdinalIgnoreCase));
    }
}
