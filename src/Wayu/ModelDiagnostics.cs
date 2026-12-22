using System.Diagnostics;
using System.Text.Json;

namespace Wayu;

public sealed partial class ModelServices
{
    internal void LogConfiguration(LogScope log)
    {
        Translation.LogConfiguration(log);
        Speech?.LogConfiguration(log);
    }

    // Startup can fail before clients exist. Describe the selected profiles without
    // reading credentials again or inferring that either service is configured.
    internal static void LogConfiguration(LogScope log, ModelAccounts accounts, bool audio)
    {
        ModelClient.LogConfiguration(log, accounts.Translation, false);
        if (audio) ModelClient.LogConfiguration(log, accounts.Speech, true);
    }
}

internal sealed partial class ModelClient
{
    static string SafeModel(ModelProfile? profile, bool speech) => profile == null ? "none" :
        Providers.Find(profile.Provider, speech)?.Models(speech).Contains(profile.Model) == true
            ? profile.Model.Replace(' ', '_') : "custom";

    internal void LogConfiguration(LogScope log) => LogConfiguration(log, endpoint?.Profile, voice, Configured);

    internal static void LogConfiguration(LogScope log, ModelProfile? profile, bool speech, bool? configured = null)
    {
        if (log.Writer == null) return;
        var provider = profile == null ? null : Providers.Find(profile.Provider, speech);
        string protocol = profile?.Protocol is { } key && Providers.Protocols.ContainsKey(key) ? key : "unknown";
        if (protocol == "qwen" && provider == Providers.Bailian && ModelEndpoint.IsQwenAudioAsr(profile?.Model ?? ""))
            protocol = "qwen-audio";
        bool official = provider != null && (provider == Providers.Bailian
            ? !string.IsNullOrEmpty(profile!.Workspace) && profile.Address == Providers.BailianBase(profile.Workspace)
            : profile!.Address == provider.Address);
        log.Info("model.config", $"stage={(speech ? "asr" : "translation")} provider={provider?.Id ?? "unknown"}" +
            $" protocol={protocol} model={SafeModel(profile, speech)} official={official}" +
            (configured.HasValue ? $" configured={configured.Value}" : ""));
    }
}

// Only accept numeric counts the service actually returned. Do not estimate
// missing fields or retain any other properties from the response.
internal readonly record struct ModelUsage(long? Input, long? Output, long? Total)
{
    internal static ModelUsage Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("usage", out var usage) ||
            usage.ValueKind != JsonValueKind.Object) return default;
        int? Count(string key) => usage.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out int n) && n >= 0 ? n : null;
        return new(Count("input_tokens") ?? Count("prompt_tokens"),
            Count("output_tokens") ?? Count("completion_tokens"), Count("total_tokens"));
    }

    internal string Fields => (Input.HasValue ? $" inputTokens={Input}" : "") +
        (Output.HasValue ? $" outputTokens={Output}" : "") + (Total.HasValue ? $" totalTokens={Total}" : "");

    internal ModelUsage Add(ModelUsage other)
    {
        static long? Sum(long? a, long? b) => b.HasValue ? a.GetValueOrDefault() + b : a;
        return new(Sum(Input, other.Input), Sum(Output, other.Output), Sum(Total, other.Total));
    }
}

// One counter set per translator. A failed HTTP status still counts as a
// response. Failed/canceled here mean the transport returned no response.
internal sealed class ModelTraffic
{
    long serial;
    int sent, responses, failed, canceled, reports;
    ModelUsage usage;

    internal ModelRequest Next(LogScope log, string trace) => new(this, log, trace, Interlocked.Increment(ref serial));
    internal void Sent() { lock (this) sent++; }
    internal void Failed(bool stopped) { lock (this) { if (stopped) canceled++; else failed++; } }
    internal void Received(ModelUsage sample)
    {
        lock (this)
        {
            responses++;
            if (sample == default) return;
            reports++;
            usage = usage.Add(sample);
        }
    }

    internal string Summary
    {
        get
        {
            lock (this) return $"httpSent={sent} httpResponses={responses} httpFailed={failed} httpCanceled={canceled}" +
                $" usageReports={reports}{usage.Fields}";
        }
    }
}

internal sealed class ModelRequest(ModelTraffic traffic, LogScope log, string trace, long id)
{
    internal long Id { get; } = id;
    internal string Fields { get; } = $"{trace} request={id}";
    string httpFields = "";
    long started;

    internal void Start(bool speech)
    {
        httpFields = $"{Fields} stage={(speech ? "asr" : "translation")}";
        traffic.Sent();
        log.Info("http.start", httpFields);
        started = Stopwatch.GetTimestamp();
    }

    internal long ElapsedMs => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    internal void Failed(Exception ex, CancellationToken token)
    {
        string fields = $"{httpFields} ms={ElapsedMs}";
        bool stopped = ex is OperationCanceledException && token.IsCancellationRequested;
        traffic.Failed(stopped);
        if (stopped) log.Info("http.canceled", fields);
        else log.Error("http.failed", ex, fields);
    }

    internal void Received(int status, long elapsed, ModelUsage usage)
    {
        traffic.Received(usage);
        log.Info("http.response", $"{httpFields} http={status} ms={elapsed}{usage.Fields}");
    }
}
