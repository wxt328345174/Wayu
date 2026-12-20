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
}
