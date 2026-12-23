using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Wayu.Tests;

public class CloudTests
{
    internal sealed class Stub(Func<HttpRequestMessage, JsonElement, string> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
            return new(HttpStatusCode.OK) { Content = new StringContent(respond(request, body.RootElement)) };
        }
    }

    [Theory]
    [InlineData(false, "Wayu.TestEn.wav")]
    [InlineData(true, "Wayu.TestJa.wav")]
    public async Task VoiceProbeSendsEmbeddedMonoPcmToAsr(bool japan, string resource)
    {
        var stub = new Stub((request, body) =>
        {
            Assert.EndsWith("/tenlai/asrproxy/hy/sentence_recognition", request.RequestUri!.AbsoluteUri);
            Assert.Equal(Providers.HyAsr, body.GetProperty("model").GetString());
            var wav = body.GetProperty("data").GetBytesFromBase64();
            using var sample = typeof(ConnectionTest).Assembly.GetManifestResourceStream(resource)!;
            using var expected = new System.IO.MemoryStream();
            sample.CopyTo(expected);
            Assert.Equal(expected.ToArray(), wav);
            Assert.Equal(wav.Length, body.GetProperty("data_len").GetInt32());
            Assert.True(wav.AsSpan(0, 4).SequenceEqual("RIFF"u8));
            Assert.True(wav.AsSpan(8, 8).SequenceEqual("WAVEfmt "u8));
            Assert.Equal(1, BitConverter.ToInt16(wav, 20));
            Assert.Equal(1, BitConverter.ToInt16(wav, 22));
            Assert.Equal(16000, BitConverter.ToInt32(wav, 24));
            Assert.Equal(16, BitConverter.ToInt16(wav, 34));
            Assert.Equal(wav.Length - 44, BitConverter.ToInt32(wav, 40));
            Assert.True(wav.AsSpan(44).ContainsAnyExcept((byte)0));
            return """{"output":{"status":"completed","text":"Hello"}}""";
        });
        using var http = new HttpClient(stub);
        var result = await ConnectionTest.RunAsync(new ModelServices("test", client: http).Speech!, default, japan: japan);
        Assert.Equal("Hello", result.Text);
        Assert.Equal(1, stub.Calls);
    }

    [Fact]
    public async Task TranslationProbeUsesSelectedModelWithoutLoadingAudio()
    {
        var stub = new Stub((request, body) =>
        {
            Assert.EndsWith("/chat/completions", request.RequestUri!.AbsoluteUri);
            Assert.Equal("hy-mt3-plus", body.GetProperty("model").GetString());
            return """{"choices":[{"message":{"content":"你好"}}]}""";
        });
        using var http = new HttpClient(stub);
        var result = await ConnectionTest.RunAsync(new ModelServices("test", "hy-mt3-plus", http).Translation, default, () => throw new Exception());
        Assert.Equal("你好", result.Text);
        Assert.Equal(1, stub.Calls);
    }

    [Fact]
    public async Task ProbeIsFailClosedOnMissingKeyMissingAudioCancellationAndEmptyRecognition()
    {
        var stub = new Stub((_, _) => """{"status":"completed","output":{"text":"   "}}""");
        using var http = new HttpClient(stub);
        var hub = new ModelServices("test", client: http).Speech!;
        int loads = 0;
        byte[] Fail() { loads++; throw new InvalidOperationException("private"); }
        await Assert.ThrowsAsync<HubException>(() => ConnectionTest.RunAsync(new ModelServices("", client: http).Speech!, default, Fail));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ConnectionTest.RunAsync(hub, new(true), Fail));
        Assert.Equal(0, loads);
        var ex = await Assert.ThrowsAsync<HubException>(() => ConnectionTest.RunAsync(hub, default, Fail));
        Assert.DoesNotContain("private", ex.Message);
        Assert.Equal(1, loads);
        Assert.Equal(0, stub.Calls);
        await Assert.ThrowsAsync<HubException>(() => ConnectionTest.RunAsync(hub, default, () => [1, 2]));
        Assert.Equal(1, stub.Calls);
    }

    [Fact]
    public async Task StartupRunsBothProbesTogetherAndOnlyRetriesTheFailedService()
    {
        var checks = new StartupConnections();
        var scheduler = new ModelScheduler();
        var models = new ModelServices("demo");
        var translation = new TaskCompletionSource<(string, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var speech = new TaskCompletionSource<(string, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
        List<bool> calls = [];
        Task<(string, long)> Probe(ModelClient service, CancellationToken _)
        {
            calls.Add(service.Voice);
            return service.Voice ? speech.Task : translation.Task;
        }
        Task<StartupConnections.Failure?> Start() => checks.CheckAsync(models, false, Probe, scheduler, default, default);

        var first = Start();
        Assert.Equal(new[] { false, true }, calls);
        Assert.Equal(2, scheduler.Active);
        speech.SetException(new HttpRequestException("private-response"));
        Assert.False(first.IsCompleted);
        translation.SetResult(("测试译文", 12));
        var error = Assert.IsType<StartupConnections.Failure>(await first);
        Assert.True(error.Voice);
        Assert.Contains("语音识别", error.Message);
        Assert.DoesNotContain("private-response", error.Message);
        Assert.Equal(0, scheduler.Active);
        speech = new();
        speech.SetResult(("Two mid", 10));
        Assert.Null(await Start());
        Assert.Null(await Start());
        Assert.Equal(new[] { false, true, true }, calls);
    }

    [Fact]
    public async Task StartupReuseIsScopedToModeAndEachSavedServiceIncludingItsCredential()
    {
        var checks = new StartupConnections();
        var scheduler = new ModelScheduler();
        var profile = Providers.DeepSeek.Preset(false);
        var voice = new ModelServices("speech").Speech;
        List<bool> calls = [];
        async Task Check(bool japan, ModelClient? speech, string key, params bool[] expected)
        {
            calls.Clear();
            var services = new ModelServices(new ModelClient(ModelEndpoint.Resolve(profile, false), key), speech);
            Assert.Null(await checks.CheckAsync(services, japan, (client, _) =>
            {
                calls.Add(client.Voice);
                return Task.FromResult(("ok", 1L));
            }, scheduler, default, default));
            Assert.Equal(expected, calls);
        }
        await Check(false, null, "demo", false);
        await Check(false, voice, "demo", true);
        await Check(false, null, "demo");
        await Check(false, voice, "demo");
        await Check(true, voice, "demo", false, true);
        profile = profile with { Model = "deepseek-v4-pro" };
        await Check(true, voice, "demo", false);
        profile = profile with { Credential = Guid.NewGuid() };
        await Check(true, voice, "demo", false);
        await Check(true, voice, "changed", false);
        await Check(true, new ModelServices("other").Speech, "changed", true);
    }

    [Fact]
    public async Task StartupReportsBothErrorsWithoutWritingProbeTextOrExceptionMessages()
    {
        var folder = Directory.CreateTempSubdirectory("WayuConnections-");
        try
        {
            using var writer = new LogWriter(folder.FullName);
            var models = new ModelServices("private-credential");
            var checks = new StartupConnections();
            var scheduler = new ModelScheduler();
            var error = Assert.IsType<StartupConnections.Failure>(await checks.CheckAsync(models, false, (client, _) =>
            {
                if (client.Voice) throw new HttpRequestException("private-http-data");
                throw new HubException("请检查密钥、地域和模型权限。", 401, "http_error");
            }, scheduler, writer.NewSession(), default));
            Assert.False(error.Voice);
            Assert.Contains("翻译服务", error.Message);
            Assert.Contains("语音识别", error.Message);
            Assert.DoesNotContain("private", error.Message);
            Assert.Null(await checks.CheckAsync(models, false, (_, _) => Task.FromResult(("private-reply", 15L)),
                scheduler, writer.NewSession(), default));
            var entries = writer.Recent();
            Assert.Contains(entries, e => e.Code == "connection.failed" && e.Matches("stage=translation") && e.Matches("http=401"));
            Assert.Contains(entries, e => e.Code == "connection.failed" && e.Matches("stage=asr"));
            Assert.Equal(2, entries.Count(e => e.Code == "connection.ok"));
            Assert.DoesNotContain(entries, e => e.Code == "log.invalid" || e.ToString().Contains("private"));
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CanceledOrExpiredStartupCannotReuseLateSuccessOrReleaseItsSlotEarly(bool cancel)
    {
        using var stop = new CancellationTokenSource();
        var checks = new StartupConnections(cancel ? null : TimeSpan.FromMilliseconds(200));
        var models = new ModelServices(new ModelServices("demo").Translation, null);
        var scheduler = new ModelScheduler();
        var late = new TaskCompletionSource<(string, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = checks.CheckAsync(models, false, (_, _) => late.Task, scheduler, default, stop.Token);
        if (cancel)
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        else
        {
            var failure = Assert.IsType<StartupConnections.Failure>(await start.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Contains("超时", failure.Message);
        }
        Assert.Equal(1, scheduler.Active);
        for (int i = 1; i < ModelScheduler.MaxParallel; i++) Assert.True(scheduler.TryEnter(default));
        var waiting = scheduler.WaitAsync(Source.Chat, default).AsTask();
        Assert.False(waiting.IsCompleted);
        late.SetResult(("late", 100));
        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(3)));
        for (int i = 0; i < ModelScheduler.MaxParallel; i++) scheduler.Release();
        int calls = 0;
        Assert.Null(await checks.CheckAsync(models, false, (_, _) =>
        {
            calls++;
            return Task.FromResult(("ok", 1L));
        }, scheduler, default, default));
        Assert.Equal(1, calls);
        Assert.Equal(0, scheduler.Active);
    }
}
