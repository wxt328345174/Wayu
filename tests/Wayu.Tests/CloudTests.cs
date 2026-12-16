using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Wayu.Tests;

public class CloudTests
{
    internal const string FakeId = "ak-20260601-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    static readonly BillingCredentials Credentials = new("AKIDtestaccount", "test-only-credential");
    static readonly DateOnly Period = new(2026, 12, 1);

    [Fact]
    public async Task ProbeAndLiveCallsPriceEachResponseAtTheModelInUse()
    {
        UsageEstimate sum = default;
        using var http = new HttpClient(new Stub((_, _) =>
            """{"usage":{"prompt_tokens":40,"completion_tokens":10,"total_tokens":50},"choices":[{"message":{"content":"你好"}}]}"""));
        var lite = new TokenHub("test", client: http) { Usage = item => sum += item };
        var plus = new TokenHub("test", "hy-mt3-plus", http) { Usage = item => sum += item };
        await ConnectionTest.RunAsync(lite, false, default);
        Assert.Equal(0.000024m, sum.Translation);
        await plus.TranslateAsync("test", default);
        Assert.Equal(0.000064m, sum.Total);
        Assert.Equal("¥0.000064", sum.Display);
        Assert.Equal(80, sum.Input);
        Assert.Equal(20, sum.Output);
        Assert.Equal(0, sum.Missing);
    }

    [Fact]
    public async Task LocalTranslationAndCacheHitsAddNoFeesAndFilteredAudioStillCounts()
    {
        UsageEstimate sum = default;
        var stub = new Stub((_, body) => body.GetProperty("model").GetString() == TokenHub.AsrModel
            ? """{"output":{"text":"你好","duration_ms":1500,"status":"completed"}}"""
            : """{"usage":{"prompt_tokens":50,"completion_tokens":5},"choices":[{"message":{"content":"等我转点"}}]}""");
        using var http = new HttpClient(stub);
        var tx = new Translator(new TokenHub("test", client: http) { Usage = item => sum += item }, _ => { }, Assert.Fail, default);
        await tx.ChatAsync(Assert.Single(ChatParser.Parse(["(队伍) 我: go B"])), 1);
        Assert.Equal(0, stub.Calls);
        var row = Assert.Single(ChatParser.Parse(["(队伍) 我: wait for me to rotate"]));
        await tx.ChatAsync(row, 2);
        await tx.ChatAsync(row, 3);
        await tx.VoiceAsync(new Clip(0, 500, Clip.EncodeWave(new short[8000])));
        Assert.Equal(2, stub.Calls);
        Assert.Equal(1500, sum.AudioMs);
        Assert.Equal(0, sum.LocalDurations);
        Assert.Equal(0.000330m, sum.Speech);
        Assert.Equal(0.000021m, sum.Translation);
        Assert.Equal(0.000351m, sum.Total);
    }

    [Fact]
    public async Task AbsentDurationFallsBackOnlyForCompletedAudio()
    {
        UsageEstimate sum = default;
        var reply = """{"output":{"text":"Hello","status":"completed"}}""";
        using var http = new HttpClient(new Stub((_, _) => reply));
        var hub = new TokenHub("test", client: http) { Usage = item => sum += item };
        var clip = Clip.EncodeWave(new short[16000]);
        await ConnectionTest.RunAsync(hub, true, default, () => clip);
        Assert.Equal(1000, sum.AudioMs);
        Assert.Equal(1, sum.LocalDurations);
        Assert.Equal(0.00022m, sum.Total);
        reply = """{"output":{"status":"failed","text":"private","duration_ms":1500}}""";
        await Assert.ThrowsAsync<HubException>(() => hub.RecognizeAsync(clip, default));
        Assert.Equal(1, sum.Missing);
        Assert.Equal("¥0.00022*", sum.Display);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"total_tokens":123}""")]
    [InlineData("""{"prompt_tokens":-1,"completion_tokens":0}""")]
    [InlineData("""{"prompt_tokens":"x","completion_tokens":4}""")]
    public async Task IncompleteUsageDoesNotBreakTranslationOrAppearFree(string usage)
    {
        UsageEstimate sum = default;
        using var http = new HttpClient(new Stub((_, _) =>
            "{\"choices\":[{\"message\":{\"content\":\"你好\"}}],\"usage\":" + usage + "}"));
        var hub = new TokenHub("test", client: http) { Usage = item => sum += item };
        Assert.Equal("你好", await hub.TranslateAsync("hello", default));
        Assert.Equal(1, sum.Missing);
        Assert.Equal("—", sum.Display);
    }

    [Fact]
    public async Task RequestsCancelledBeforeSendingAreSkippedAndTimeoutAfterSendingIsUnknown()
    {
        UsageEstimate sum = default;
        var stub = new Stub((_, _) => throw new TaskCanceledException());
        using var http = new HttpClient(stub);
        var hub = new TokenHub("test", client: http) { Usage = item => sum += item };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hub.TranslateAsync("test", new(true)));
        Assert.Equal(0, sum.Missing);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hub.TranslateAsync("test", default));
        Assert.Equal(1, sum.Missing);
        Assert.Equal(1, stub.Calls);
    }

    internal sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 3, 4, 5, TimeSpan.FromHours(8));
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }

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

    internal static string Page(int count, params object[] rows) => JsonSerializer.Serialize(new
    {
        Response = new { RecordNum = count, Detail = rows, Total = new { CashPayAmount = "999" } }
    });

    internal static object Row(string date, string cost, string cash, string id = FakeId, string product = "TokenHub") =>
        new { BillDate = date, BusinessCodeName = product, ResourceId = id, CashPayAmount = cash, RealTotalCost = cost,
            VoucherPayAmount = "0.00100000", IncentivePayAmount = "0.00200000" };

    [Fact]
    public async Task SignedRequestUsesUtcDayExactPayloadAndSeparateCredentials()
    {
        using var client = new HttpClient(new Stub((request, body) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://billing.tencentcloudapi.com/", request.RequestUri!.AbsoluteUri);
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.ToString());
            Assert.Equal("DescribeAllocationBillDetail", Assert.Single(request.Headers.GetValues("X-TC-Action")));
            Assert.Equal("2018-07-09", Assert.Single(request.Headers.GetValues("X-TC-Version")));
            Assert.Equal("1796065445", Assert.Single(request.Headers.GetValues("X-TC-Timestamp")));
            // Reference signature computed independently using Node crypto and this synthetic payload.
            Assert.Equal("TC3-HMAC-SHA256 Credential=AKIDtestaccount/2026-11-30/billing/tc3_request, " +
                "SignedHeaders=content-type;host;x-tc-action, Signature=" +
                "41ad08162a72101567a654ef09435f8003b741c40a1bd0e272211cdedf4a282a",
                Assert.Single(request.Headers.GetValues("Authorization")));
            Assert.Equal(FakeId, body.GetProperty("SearchKey").GetString());
            Assert.Equal("2026-12", body.GetProperty("Month").GetString());
            Assert.DoesNotContain(Credentials.SecretKey, body.GetRawText() + request.Headers);
            return Page(0);
        }));
        Assert.Null(await new BillingClient(client, new Clock()).QueryAsync(Period, FakeId, Credentials, default));
    }

    [Fact]
    public async Task OnlyTheSelectedKeyProductAndDayAreSummedAcrossAllPages()
    {
        var offsets = new List<int>();
        using var http = new HttpClient(new Stub((_, body) =>
        {
            int offset = body.GetProperty("Offset").GetInt32();
            offsets.Add(offset);
            return offset == 0
                ? Page(5, Row("2026-12-01", "28", "28", FakeId + "x"), Row("2026-12-01", "27", "27", product: "Other"),
                    Row("2026-12-01", "0.00300101", "0.00000101"))
                : Page(5, Row("2026-12-02", "0.003", "0"), Row("2026-12-01", "0.00300007", "0.00000007"));
        }));
        var day = await new BillingClient(http, new Clock()).QueryAsync(Period, FakeId, Credentials, default);
        Assert.Equal([0, 3], offsets);
        Assert.NotNull(day);
        Assert.Equal(Period, day.Date);
        Assert.Equal(2, day.Entries);
        Assert.Equal("0.00000108", day.CashText);
        Assert.Equal(0.00600108m, day.Cost);
        Assert.Equal(0.002m, day.Voucher);
        Assert.Equal(0.004m, day.Incentive);
    }

    [Fact]
    public async Task FirstOfMonthInBeijingCanQueryYesterdayEvenWhenUtcIsStillYesterday()
    {
        using var http = new HttpClient(new Stub((_, body) =>
        {
            Assert.Equal("2026-11", body.GetProperty("Month").GetString());
            Assert.False(body.TryGetProperty("BillDate", out var unused));
            return Page(2, Row("2026-11-29", "15", "14"), Row("2026-11-30", "0.003", "0"));
        }));
        var client = new BillingClient(http, new Clock());
        var day = await client.QueryAsync(Period.AddDays(-1), FakeId, Credentials, default);
        Assert.NotNull(day);
        Assert.Equal(new DateOnly(2026, 11, 30), day.Date);
        Assert.Equal("0.00", day.CashText);
        Assert.Equal("0.003", day.CostText);
    }

    [Fact]
    public async Task MissingSettlementDateIsNotAZeroCostDay()
    {
        using var http = new HttpClient(new Stub((_, _) =>
            Page(2, Row("2026-11-01", "99", "99"), Row("2026-12-02", "0.006", "0.003"))));
        Assert.Null(await new BillingClient(http, new Clock()).QueryAsync(Period, FakeId, Credentials, default));
    }

    [Fact]
    public async Task OnlyMatchingDatesNeedReadableAmountsButAnUnparseableDateIsIncomplete()
    {
        string otherDate = "2026-12-02";
        using var http = new HttpClient(new Stub((_, _) =>
            Page(2, Row("2026-12-01", "0.1", "0.1"), Row(otherDate, "0.1", "bad"))));
        var client = new BillingClient(http, new Clock());
        Assert.Equal("0.10", (await client.QueryAsync(Period, FakeId, Credentials, default))?.CashText);
        otherDate = "bad";
        await Assert.ThrowsAsync<BillingException>(() => client.QueryAsync(Period, FakeId, Credentials, default));
    }

    [Fact]
    public async Task NoCloudCallForAFutureDayInBeijing()
    {
        var stub = new Stub((_, _) => throw new InvalidOperationException());
        using var http = new HttpClient(stub);
        var client = new BillingClient(http, new Clock());
        await Assert.ThrowsAsync<BillingException>(() => client.QueryAsync(Period.AddDays(1), FakeId, Credentials, default));
        Assert.Equal(0, stub.Calls);
    }

    [Fact]
    public async Task AdjustmentsCanBeNegativeAndUnknownVouchersAreNotSetToZero()
    {
        using var http = new HttpClient(new Stub((_, _) => Page(1, new
        {
            BillDate = "2026-12-01", ResourceId = FakeId, BusinessCodeName = "大模型服务平台 TokenHub",
            CashPayAmount = -0.123m, RealTotalCost = "-0.12300000", VoucherPayAmount = "-"
        })));
        var day = await new BillingClient(http, new Clock()).QueryAsync(Period, FakeId, Credentials, default);
        Assert.NotNull(day);
        Assert.Equal("-0.123", day.CashText);
        Assert.Equal("—", day.VoucherText);
        Assert.Equal("—", day.IncentiveText);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("")]
    [InlineData("1,23")]
    [InlineData("-")]
    public async Task UnreadableCashNeverReturnsPartialOrZero(string bad)
    {
        using var http = new HttpClient(new Stub((_, _) =>
            Page(2, Row("2026-12-01", "1", "1"), Row("2026-12-01", "0.1", bad))));
        await Assert.ThrowsAsync<BillingException>(() => new BillingClient(http, new Clock()).QueryAsync(Period, FakeId, Credentials, default));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task TruncatedOrInconsistentPagesNeverProduceATotal(int nextCount)
    {
        using var http = new HttpClient(new Stub((_, body) =>
            body.GetProperty("Offset").GetInt32() == 0 ? Page(2, Row("2026-12-01", "1", "1")) : Page(nextCount)));
        await Assert.ThrowsAsync<BillingException>(() => new BillingClient(http, new Clock()).QueryAsync(Period, FakeId, Credentials, default));
    }

    [Theory]
    [InlineData("UnauthorizedOperation", "权限")]
    [InlineData("AuthFailure.SignatureFailure", "鉴权")]
    [InlineData("AuthFailure.SignatureExpire", "时间")]
    [InlineData("InvalidParameter", "查询参数")]
    [InlineData("InvalidParameterValue", "查询参数")]
    [InlineData("MissingParameter", "查询参数")]
    [InlineData("InternalError", "稍后重试")]
    [InlineData("private-message", "账单")]
    public async Task ServiceErrorsAreSanitizedEvenAtHttp200(string code, string hint)
    {
        using var http = new HttpClient(new Stub((_, _) => JsonSerializer.Serialize(new
        {
            Response = new { Error = new { Code = code, Message = "private account data" }, RequestId = "private-id" }
        })));
        var ex = await Assert.ThrowsAsync<BillingException>(() =>
            new BillingClient(http, new Clock()).QueryAsync(Period, FakeId, Credentials, default));
        Assert.Contains(hint, BillingClient.Explain(ex));
        Assert.DoesNotContain("private", ex.Message);
    }

    [Theory]
    [InlineData("InvalidParameter", "You have not yet activated the splitting function.")]
    [InlineData("InvalidParameterValue", "Cost ALLOCATION has not been enabled.")]
    [InlineData("InvalidParameter", "您尚未开通分账功能。")]
    [InlineData("InvalidParameter", "分账账单未启用")]
    public async Task InactiveAllocationExplainsTheConsolePathWithoutDisclosingProviderDetails(string code, string message)
    {
        using var http = new HttpClient(new Stub((_, _) => JsonSerializer.Serialize(new
        {
            Response = new { Error = new { Code = code, Message = $"private {message} {FakeId}" } }
        })));
        var ex = await Assert.ThrowsAsync<BillingException>(() =>
            new BillingClient(http, new Clock()).QueryAsync(Period, FakeId, Credentials, default));
        Assert.Contains("尚未开通分账", ex.Message);
        Assert.Contains("费用中心 → 分账管理 → 分账账单", ex.Message);
        Assert.DoesNotContain("private", ex.ToString());
        Assert.DoesNotContain(FakeId, ex.ToString());
    }

    [Theory]
    [InlineData("InvalidParameter", "所选月份早于分账开通月份。", "查询参数")]
    [InlineData("InvalidParameter", "You have not yet activated an unrelated feature.", "查询参数")]
    [InlineData("InvalidParameter", null, "查询参数")]
    [InlineData("AuthFailure.UnauthorizedOperation", "未开通分账", "权限")]
    public async Task OnlyAnExplicitServiceActivationErrorSuggestsActivation(string code, string? message, string expected)
    {
        using var http = new HttpClient(new Stub((_, _) => JsonSerializer.Serialize(new
        {
            Response = new { Error = new { Code = code, Message = message } }
        })));
        var ex = await Assert.ThrowsAsync<BillingException>(() =>
            new BillingClient(http, new Clock()).QueryAsync(Period, FakeId, Credentials, default));
        Assert.Contains(expected, ex.Message);
        Assert.DoesNotContain("尚未开通分账", ex.Message);
    }

    [Fact]
    public void CopiedPolicyOnlyAllowsTheAllocationReadAction()
    {
        using var policy = JsonDocument.Parse(BillingPanel.ReadOnlyPolicy);
        var rule = Assert.Single(policy.RootElement.GetProperty("statement").EnumerateArray());
        Assert.Equal("allow", rule.GetProperty("effect").GetString());
        Assert.Equal("finance:DescribeAllocationBillDetail", Assert.Single(rule.GetProperty("action").EnumerateArray()).GetString());
        Assert.Equal("*", Assert.Single(rule.GetProperty("resource").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task CancellingAfterFirstPageDiscardsPartialBill()
    {
        using var stop = new CancellationTokenSource();
        var stub = new Stub((_, _) =>
        {
            stop.Cancel();
            return Page(2, Row("2026-12-01", "1", "1"));
        });
        using var http = new HttpClient(stub);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new BillingClient(http, new Clock()).QueryAsync(Period, FakeId, Credentials, stop.Token));
        Assert.Equal(1, stub.Calls);
    }

    [Fact]
    public async Task NetworkFailureAndTimeoutDoNotRevealProviderText()
    {
        using var timeout = new HttpClient(new Stub((_, _) => throw new TaskCanceledException("private timeout")));
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new BillingClient(timeout, new Clock()).QueryAsync(Period, FakeId, Credentials, default));
        Assert.Contains("超时", BillingClient.Explain(ex));
        Assert.DoesNotContain("private", BillingClient.Explain(ex));
        using var denied = new HttpClient(new Stub((_, _) =>
            throw new HttpRequestException("private", null, HttpStatusCode.Forbidden)));
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            new BillingClient(denied, new Clock()).QueryAsync(Period, FakeId, Credentials, default));
        Assert.Contains("权限", BillingClient.Explain(failure));
        Assert.DoesNotContain("private", BillingClient.Explain(failure));
    }

    [Fact]
    public async Task OnlyAnAllocationIdFitsOptionsAndInvalidRequestsStayLocal()
    {
        var stub = new Stub((_, _) => throw new InvalidOperationException());
        using var http = new HttpClient(stub);
        var client = new BillingClient(http, new Clock());
        foreach (var id in new[] { "", "sk-private", "ak-123", FakeId + "\n", Credentials.SecretId })
        {
            Assert.Empty(new Options { BillingKeyId = id }.BillingKeyId);
            await Assert.ThrowsAsync<BillingException>(() => client.QueryAsync(Period, id, Credentials, default));
        }
        Assert.Equal(FakeId, JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(new Options { BillingKeyId = FakeId }))!.BillingKeyId);
        Assert.DoesNotContain(Credentials.SecretKey, Credentials.ToString());
        await Assert.ThrowsAsync<BillingException>(() => client.QueryAsync(Period, FakeId, new("sk-private", "secret"), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.QueryAsync(Period, FakeId, Credentials, new(true)));
        Assert.Equal(0, stub.Calls);
    }

    [Fact]
    public async Task VoiceProbeSynthesizesMonoPcmAndOnlyCallsAsr()
    {
        var stub = new Stub((request, body) =>
        {
            Assert.EndsWith("/tenlai/asrproxy/hy/sentence_recognition", request.RequestUri!.AbsoluteUri);
            Assert.Equal(TokenHub.AsrModel, body.GetProperty("model").GetString());
            var wav = body.GetProperty("data").GetBytesFromBase64();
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
        var result = await ConnectionTest.RunAsync(new("test", client: http), true, default);
        Assert.Equal("Hello", result.Text);
        Assert.Equal(1, stub.Calls);
    }

    [Fact]
    public async Task TranslationProbeUsesSelectedModelWithoutSynthesizing()
    {
        var stub = new Stub((request, body) =>
        {
            Assert.EndsWith("/chat/completions", request.RequestUri!.AbsoluteUri);
            Assert.Equal("hy-mt3-plus", body.GetProperty("model").GetString());
            return """{"choices":[{"message":{"content":"你好"}}]}""";
        });
        using var http = new HttpClient(stub);
        var result = await ConnectionTest.RunAsync(new("test", "hy-mt3-plus", http), false, default, () => throw new Exception());
        Assert.Equal("你好", result.Text);
        Assert.Equal(1, stub.Calls);
    }

    [Fact]
    public async Task ProbeIsFailClosedOnMissingKeyBadSynthesisCancellationAndEmptyRecognition()
    {
        var stub = new Stub((_, _) => """{"status":"completed","output":{"text":"   "}}""");
        using var http = new HttpClient(stub);
        var hub = new TokenHub("test", client: http);
        int syntheses = 0;
        byte[] Fail() { syntheses++; throw new InvalidOperationException("private"); }
        await Assert.ThrowsAsync<HubException>(() => ConnectionTest.RunAsync(new("", client: http), true, default, Fail));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ConnectionTest.RunAsync(hub, true, new(true), Fail));
        Assert.Equal(0, syntheses);
        var ex = await Assert.ThrowsAsync<HubException>(() => ConnectionTest.RunAsync(hub, true, default, Fail));
        Assert.DoesNotContain("private", ex.Message);
        Assert.Equal(1, syntheses);
        Assert.Equal(0, stub.Calls);
        await Assert.ThrowsAsync<HubException>(() => ConnectionTest.RunAsync(hub, true, default, () => [1, 2]));
        Assert.Equal(1, stub.Calls);
    }
}
