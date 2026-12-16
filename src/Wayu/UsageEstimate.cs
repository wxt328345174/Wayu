using System.Globalization;
using System.Text.Json;

namespace Wayu;

// TokenHub public on-demand prices checked 2026-12-15. Retain only numeric usage.
// https://cloud.tencent.com/document/product/1823/130055
internal readonly record struct UsageEstimate(long Input = 0, long Output = 0, long AudioMs = 0,
    decimal Translation = 0, int Missing = 0, int LocalDurations = 0)
{
    public decimal Speech => AudioMs * 0.00022m / 1000m;
    public decimal Total => Translation + Speech;
    public static string Yuan(decimal amount) => "¥" + amount.ToString("0.0000####", CultureInfo.InvariantCulture);
    public string Display => Missing == 0 ? Yuan(Total) : Total == 0 ? "—" : Yuan(Total) + "*";

    public static UsageEstimate operator +(UsageEstimate a, UsageEstimate b) => new(
        a.Input + b.Input, a.Output + b.Output, a.AudioMs + b.AudioMs, a.Translation + b.Translation,
        a.Missing + b.Missing, a.LocalDurations + b.LocalDurations);

    static int? Number(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var field) &&
        field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var n) && n >= 0 ? n : null;

    static bool Completed(JsonElement obj) =>
        !obj.TryGetProperty("status", out var status) || status.ValueKind == JsonValueKind.String && status.ValueEquals("completed");

    // Read the receipt before filtering the message. Never let missing usage break translation.
    public static UsageEstimate FromResponse(JsonElement root, string model, int? wavBytes)
    {
        var missing = new UsageEstimate(Missing: 1);
        if (root.ValueKind != JsonValueKind.Object) return missing;
        if (wavBytes is int length)
        {
            if (!root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Object ||
                !Completed(root) || !Completed(output) || !output.TryGetProperty("text", out var text) ||
                text.ValueKind != JsonValueKind.String) return missing;
            if (Number(output, "duration_ms") is int ms && ms is > 0 and <= 60000) return new(AudioMs: ms);
            // Both live capture and the local SAPI probe use Clip.EncodeWave (32 bytes/ms).
            return length is >= 76 and <= 1920044 ? new(AudioMs: (length - 44) / 32, LocalDurations: 1) : missing;
        }
        if (!root.TryGetProperty("usage", out var usage) || Number(usage, "prompt_tokens") is not int input ||
            Number(usage, "completion_tokens") is not int outputTokens) return missing;
        decimal? rate = model switch
        {
            "hy-mt3-lite" => (0.3m * input + 1.2m * outputTokens) / 1_000_000m,
            "hy-mt3-plus" => (0.5m * input + 2m * outputTokens) / 1_000_000m,
            _ => null
        };
        return rate.HasValue ? new(Input: input, Output: outputTokens, Translation: rate.Value) : missing;
    }
}
