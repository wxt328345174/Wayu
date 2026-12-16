using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wayu;

// Keep credentials out of Options, records (generated ToString) and diagnostic fields.
internal sealed class BillingCredentials(string secretId, string secretKey)
{
    public string SecretId { get; } = secretId;
    public string SecretKey { get; } = secretKey;
    public bool Valid => SecretId.Length is > 4 and <= 128 && SecretId.StartsWith("AKID", StringComparison.Ordinal)
        && SecretId.All(char.IsAsciiLetterOrDigit) && SecretKey.Length is > 0 and <= 256
        && SecretKey.All(c => c is >= '!' and <= '~');
}

internal sealed record BillDay(DateOnly Date, int Entries, decimal Cost, decimal Cash, decimal? Voucher, decimal? Incentive)
{
    public static string Money(decimal? amount) => amount?.ToString("0.00######", CultureInfo.InvariantCulture) ?? "—";
    public string CostText => Money(Cost);
    public string CashText => Money(Cash);
    public string VoucherText => Money(Voucher);
    public string IncentiveText => Money(Incentive);
}

internal sealed class BillingException(string message) : Exception(message);

internal sealed class BillingClient(HttpClient? client = null, TimeProvider? clock = null)
{
    const string Host = "billing.tencentcloudapi.com";
    const string Action = "DescribeAllocationBillDetail";
    const int Limit = 200;
    static readonly HttpClient Shared = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(8)
    }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4 * 1024 * 1024 };

    public static bool ValidId(string? id) => id != null && Regex.IsMatch(id, @"\Aak-[0-9]{8}-[0-9a-fA-F]{32}\z");
    public DateTimeOffset BeijingNow => (clock ?? TimeProvider.System).GetUtcNow().ToOffset(TimeSpan.FromHours(8));

    // TC3 signs the exact bytes sent. The signature date is UTC even for a China billing month.
    static HttpRequestMessage Request(string month, string id, int offset, BillingCredentials credentials, DateTimeOffset now)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Month = month, SearchKey = id, PayModes = new[] { "postPay" }, Limit, Offset = offset
        });
        string timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        string date = now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        const string headers = "content-type;host;x-tc-action";
        const string algorithm = "TC3-HMAC-SHA256";
        string scope = $"{date}/billing/tc3_request";
        string canonical = $"POST\n/\n\ncontent-type:application/json\nhost:{Host}\nx-tc-action:{Action.ToLowerInvariant()}\n\n" +
            $"{headers}\n{Convert.ToHexStringLower(SHA256.HashData(body))}";
        string digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        string toSign = $"{algorithm}\n{timestamp}\n{scope}\n{digest}";
        byte[] key = Encoding.UTF8.GetBytes("TC3" + credentials.SecretKey);
        foreach (string part in new[] { date, "billing", "tc3_request", toSign })
        {
            byte[] next = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));
            CryptographicOperations.ZeroMemory(key);
            key = next;
        }
        var request = new HttpRequestMessage(HttpMethod.Post, $"https://{Host}/") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-TC-Action", Action);
        request.Headers.Add("X-TC-Version", "2018-07-09");
        request.Headers.Add("X-TC-Timestamp", timestamp);
        request.Headers.TryAddWithoutValidation("Authorization", $"{algorithm} Credential={credentials.SecretId}/{scope}, " +
            $"SignedHeaders={headers}, Signature={Convert.ToHexStringLower(key)}");
        return request;
    }

    public async Task<BillDay?> QueryAsync(DateOnly day, string id, BillingCredentials credentials, CancellationToken ct)
    {
        if (!ValidId(id)) throw new BillingException("请输入完整的 TokenHub Key ID（ak- 开头）。");
        if (!credentials.Valid) throw new BillingException("请检查 CAM 子用户的 SecretId 和 SecretKey。");
        if (day > DateOnly.FromDateTime(BeijingNow.Date)) throw new BillingException("请选择今天或更早的结算日期。");
        // The API accepts Month but no day. Match the settlement date across every page of that month.
        string month = day.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var bill = new BillDay(day, 0, 0, 0, 0, 0);
        int offset = 0, count = -1;
        do
        {
            ct.ThrowIfCancellationRequested();
            using var request = Request(month, id, offset, credentials, (clock ?? TimeProvider.System).GetUtcNow());
            using var response = await (client ?? Shared).SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var data = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            var root = data.RootElement.GetProperty("Response");
            if (root.TryGetProperty("Error", out var error))
                throw new BillingException(ExplainError(error));
            int total = root.GetProperty("RecordNum").GetInt32();
            if (total < 0 || count >= 0 && total != count) throw Incomplete();
            count = total;
            bool hasRows = root.TryGetProperty("Detail", out var rows) && rows.ValueKind != JsonValueKind.Null;
            if (total == 0 && (!hasRows || rows.GetArrayLength() == 0)) return null;
            if (!hasRows || rows.GetArrayLength() is 0 or > Limit || rows.GetArrayLength() > total - offset)
                throw Incomplete();
            foreach (var item in rows.EnumerateArray())
            {
                // SearchKey also matches aliases and tags. Neither the fuzzy matches nor Response.Total are a bill for this key.
                if (item.GetProperty("ResourceId").GetString() != id) continue;
                if (item.GetProperty("BusinessCodeName").GetString()?.Contains("TokenHub", StringComparison.OrdinalIgnoreCase) != true)
                    continue;
                if (!DateOnly.TryParseExact(item.GetProperty("BillDate").GetString(), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) throw Incomplete();
                if (date != day) continue;
                bill = new(day, bill.Entries + 1, bill.Cost + (Amount(item, "RealTotalCost") ?? throw Incomplete()),
                    bill.Cash + (Amount(item, "CashPayAmount") ?? throw Incomplete()),
                    bill.Voucher + Amount(item, "VoucherPayAmount"), bill.Incentive + Amount(item, "IncentivePayAmount"));
            }
            offset += rows.GetArrayLength();
        } while (offset < count);
        return bill.Entries == 0 ? null : bill;
    }

    static decimal? Amount(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null) return null;
        if (field.ValueKind == JsonValueKind.Number) return field.GetDecimal();
        if (field.GetString() is not { Length: > 0 } value || value == "-") return null;
        if (decimal.TryParse(value, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out var result)) return result;
        throw Incomplete();
    }

    static BillingException Incomplete() => new("账单明细不完整或已变化，请重新查询。");

    // Tencent also reports an inactive splitting service as InvalidParameter.
    // Only classify the message in memory. It may contain account information.
    static bool NeedsActivation(JsonElement error)
    {
        if (!error.TryGetProperty("Message", out var field) || field.ValueKind != JsonValueKind.String) return false;
        string message = field.GetString()!;
        if (message.Contains("分账") && (message.Contains("未开通") || message.Contains("未启用") ||
            message.Contains("未开启") || message.Contains("请先开通"))) return true;
        return (message.Contains("splitting", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("allocation", StringComparison.OrdinalIgnoreCase)) &&
            Regex.IsMatch(message, @"\bnot (?:yet )?(?:been )?(?:activated|enabled)\b",
                RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    }

    static string ExplainError(JsonElement error)
    {
        string? code = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("Code", out var field) &&
            field.ValueKind == JsonValueKind.String ? field.GetString() : null;
        return code switch
        {
            "InvalidParameter" or "InvalidParameterValue" when NeedsActivation(error) =>
                "该账号尚未开通分账。请在「费用中心 → 分账管理 → 分账账单」开通后重试。",
            "InvalidParameter" or "InvalidParameterValue" or "MissingParameter" =>
                "腾讯云未接受账单查询参数。请在费用中心核对所选日期是否在可查账期内。",
            "InternalError" => "腾讯云分账服务暂时异常，请稍后重试。",
            "AuthFailure.SignatureExpire" or "RequestExpired" => "签名已过期，请同步 Windows 时间后重试。",
            "AuthFailure.UnauthorizedOperation" or "UnauthorizedOperation" => "子用户未获分账查询权限，请检查 CAM 策略。",
            "RequestLimitExceeded" => "查询过于频繁，请稍后再试。",
            _ when code?.StartsWith("AuthFailure", StringComparison.Ordinal) == true => "鉴权失败，请核对 CAM 凭据和系统时间。",
            _ => "腾讯云未能提供账单，请稍后重试或在费用中心核对。"
        };
    }

    public static string Explain(Exception ex) => ex switch
    {
        BillingException => ex.Message,
        OperationCanceledException => "查询超时，请稍后重试。",
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden }
            => "请检查 CAM 凭据和分账查询权限。",
        HttpRequestException => "无法连接腾讯云费用中心，请稍后重试。",
        _ => "无法读取账单明细，请稍后重试或前往费用中心核对。"
    };
}
