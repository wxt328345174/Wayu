using System.Buffers;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Wayu;

// Operational metadata is strictly allowlisted in ValidField; optional escaped
// original/translation content belongs only in the dedicated Content payload.
// Never pass speaker names, drafts, API keys, raw responses, or exception messages.
internal readonly record struct LogScope(LogWriter? Writer, int Session = 0)
{
    public LogScope NewSession() => Writer?.NewSession() ?? default;
    public bool Detailed => Writer?.Detailed == true;
    public void Debug(string code, string fields)
    {
        if (Detailed) Writer!.Post(Session, "DEBUG", code, fields);
    }
    public void Info(string code, string fields = "", string content = "") => Writer?.Post(Session, "INFO", code, fields, content);
    public void Warn(string code, string fields = "") => Writer?.Post(Session, "WARN", code, fields);

    // OCR may have mistaken a player's name for a channel. Never log the raw label.
    internal static string Channel(string? channel) => ChatLine.NormalizeChannel(channel ?? "") switch
    {
        "队伍" or "TEAM" => "team",
        "全体" or "ALL" => "all",
        "密语" or "WHISPER" => "whisper",
        _ => "other"
    };

    internal void ChatAccepted(long msg, int scan, ChatAuthor author)
    {
        if (Writer == null) return;
        Info("chat.accepted", $"msg={msg} source=Chat scan={scan} channel={Channel(author.CurrentRoute?.Channel)}" +
            $" explicit={author.ExplicitChannel != false} self={author.Name == "我"} identity={author.InitialIdentity}");
    }

    internal void ChatCorrected(int scan, ChatMatchKey old, ChatMatchKey next)
    {
        if (Writer == null || old.Author is not { Id: > 0 } author) return;
        string change = old.Alternate != next.Alternate ? "body" : old.Channel != next.Channel ? "channel" : "identity";
        Info("chat.corrected", $"msg={author.Id} source=Chat scan={scan} change={change}" +
            $" oldChannel={Channel(old.Channel)} channel={Channel(next.Channel)} oldSelf={old.FromSelf} self={next.FromSelf}" +
            $" oldIdentity={old.Evidence} identity={next.Evidence}" +
            (Detailed ? Confidence(next.Reading?.Evidence) : ""));
    }

    internal static string Confidence(ChatEvidence? evidence)
    {
        if (evidence == null) return "";
        static string Minimum(string name, float[] scores)
        {
            float min = float.PositiveInfinity;
            foreach (float score in scores)
                if (score is >= 0 and <= 1 && score < min) min = score;
            return float.IsFinite(min) ? $" {name}={(int)MathF.Round(min * 1000)}" : "";
        }
        return Minimum("bodyMin", evidence.Body) + Minimum("speakerMin", evidence.Speaker);
    }

    public void Error(string code, Exception error, string fields = "")
    {
        if (Writer == null) return;
        string detail = error switch
        {
            HubException hub => (hub.Status is int status ? $" http={status}" : "") +
                (hub.Reason == null ? "" : $" reason={hub.Reason}") +
                (hub.ProviderCode == null ? "" : $" providerCode={hub.ProviderCode}"),
            HttpRequestException http => $" network={http.HttpRequestError}",
            OperationCanceledException => " reason=timeout",
            CaptureUnavailableException capture => $" reason={capture.DiagnosticReason}",
            System.ComponentModel.Win32Exception win => $" native={win.NativeErrorCode}",
            _ => ""
        };
        Writer.Post(Session, "ERROR", code, $"type={error.GetType().Name} hr=0x{error.HResult:X8}{detail} {fields}".TrimEnd());
    }
}

internal sealed partial record LogEntry(DateTimeOffset Time, string Run, int Session, string Level, string Code, string Fields, string Content = "")
{
    public string DisplayFields => string.IsNullOrEmpty(Content) ? Fields :
        string.IsNullOrEmpty(Fields) ? Content : $"{Fields} {Content}";

    public override string ToString() =>
        FormattableString.Invariant($"{Time:yyyy-MM-ddTHH:mm:ss.fffzzz} {Level} run={Run} session={Session} event={Code} {DisplayFields}").TrimEnd();

    static string FormatText(string key, string value)
    {
        var sb = new StringBuilder(key.Length + Math.Min(value.Length, 400) + 6);
        sb.Append(key).Append("=\"");
        int count = 0;
        bool truncated = false;
        foreach (var rune in value.EnumerateRunes())
        {
            if (count >= 400) { truncated = true; break; }
            switch (rune.Value)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (Rune.IsControl(rune) || rune.Value is 0x2028 or 0x2029)
                        sb.Append($"\\u{rune.Value:X4}");
                    else
                        sb.Append(rune);
                    break;
            }
            count++;
        }
        if (truncated) sb.Append("...");
        sb.Append('"');
        return sb.ToString();
    }

    internal static string FormatContent(string? original = null, string? translation = null)
    {
        if (string.IsNullOrEmpty(original))
            return string.IsNullOrEmpty(translation) ? "" : FormatText("translation", translation);
        if (string.IsNullOrEmpty(translation))
            return FormatText("original", original);
        return $"{FormatText("original", original)} {FormatText("translation", translation)}";
    }

    static readonly SearchValues<char> ScreenChars = SearchValues.Create("0123456789x");
    static readonly SearchValues<char> BoxChars = SearchValues.Create("0123456789,-");
    static readonly SearchValues<char> VersionChars = SearchValues.Create("0123456789.");
    static readonly SearchValues<char> HexUpperChars = SearchValues.Create("0123456789ABCDEF");
    static readonly SearchValues<char> TypeNameChars = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_");
    static readonly SearchValues<char> ProviderCodeChars = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-");
    static readonly SearchValues<char> IntChars = SearchValues.Create("0123456789-");

    // Check the same metadata before it reaches the preview, clipboard or disk.
    [GeneratedRegex(@"\A[a-z][a-z0-9_]*\.[a-z][a-z0-9_]*\z")]
    private static partial Regex EventCode();

    static readonly HashSet<string> KnownModels = Providers.All
        .SelectMany(p => p.Models(false).Concat(p.Models(true)))
        .Select(m => m.Replace(' ', '_')).ToHashSet(StringComparer.Ordinal);

    static bool ValidField(ReadOnlySpan<char> pair)
    {
        int split = pair.IndexOf('=');
        if (split <= 0 || split == pair.Length - 1) return false;
        var value = pair[(split + 1)..];
        return pair[..split] switch
        {
            "model" => value is "none" or "custom" || KnownModels.Contains(value.ToString()),
            "provider" => value is "bailian" or "deepseek" or "tencent" or "silicon" or "unknown",
            "protocol" => value is "chat" or "hy" or "qwen" or "qwen-audio" or "deepseek-asr" or "silicon-asr" or "unknown",
            "via" => value is "poll" or "raw" or "expired" or "removed" or "read_failed" or "stale" or "canceled",
            "audioStage" => value is "endpoint" or "build" or "start" or "capture" or "stop" or "close" or "first_packet",
            "pack" => value is "builtin" or "updated" or "older" or "invalid" or "signature" or "oversize" or "unreadable",
            "decision" => value is "Translate" or "Ignore" or "ShowOriginal",
            "source" => value is "Chat" or "Voice" or "Dictation",
            "copy" => value is "Copied" or "Changed" or "Busy" or "Failed" or "Command",
            "input" => value is "cable" or "microphone",
            "trigger" => value is "change" or "timer" or "retry",
            "align" => value is "empty" or "latest" or "history" or "recent" or "pending",
            "tail" => value is "empty" or "exact" or "fuzzy" or "aligned" or "shared" or "trailing" or "new",
            "review" => value is "Kept" or "Body" or "Author" or "Failed",
            "confirm" => value is "idle" or "append" or "repeat",
            "change" => value is "body" or "identity" or "channel",
            "channel" or "oldChannel" => value is "team" or "all" or "whisper" or "other",
            "identity" or "oldIdentity" => value is "Unknown" or "Color" or "Nickname" or "Label" or "ConflictingTag",
            "route" => value is "original" or "cache" or "cloud",
            "limit" => value is "jobs" or "waiters" or "replies" or "models",
            "pauseMode" or "shadowMode" => value is "fixed" or "warmup" or "quiet" or "guarded" or "burst",
            "gapSource" => value is "poll" or "qpc" or "arrival",
            "stage" => value is "queue" or "asr" or "language" or "missing_key" or "translation" or "clipboard" or "dispatch"
                or "prepare" or "end_to_end" or "recognize" or "parse" or "review" or "align" or "join"
                or "queue_worker" or "queue_asr" or "queue_translation" or "cancel_exit"
                or "queue_cache" or "queue_cloud" or "queue_join",
            "state" => value is "loading" or "listening" or "screen_missing" or "reading" or "resolution_mismatch" or "retry",
            "reason" => value is "majority" or "minority" or "half" or "english" or "no_source" or "missing_key" or "voice_route"
                or "unsaved" or "history_open" or "history" or "evicted" or "not_listed" or "filtered"
                or "silence" or "no_packets" or "short_voice" or "no_voice" or "limit" or "pause" or "new_press" or "disabled"
                or "http_error" or "data_inspection" or "invalid_audio" or "invalid_parameter" or "rate_limited"
                or "quota_exceeded" or "model_not_found" or "invalid_credential" or "provider_error" or "invalid_json" or "invalid_response"
                or "response_too_large" or "incomplete" or "sensitive_echo" or "instruction_echo" or "invalid_translation" or "missing_text"
                or "queue_full" or "budget" or "replaced" or "unconfirmed" or "reset" or "timeout" or "canceled" or "released" or "invalid" or "device" or "error"
                or "empty" or "too_long" or "unsupported" or "mixed" or "chinese" or "no_words" or "gap" or "no_chinese"
                or "held" or "initialize_failed" or "target_missing" or "target_closed"
                or "size_changed" or "frame_failed" or "access_lost" or "device_lost" or "cursor_disable_failed" or "no_first_frame"
                or "listen_disabled" or "listen_target_missing" or "listen_loopback" or "default_render_cable" or "listen_target_mismatch"
                or "mic_access_denied" or "cable_render_missing" or "audio_muted" or "mic_unavailable",
            "japan" or "structured" or "vocabulary" or "cleaned" or "enabled" or "text" or "teamVoice" or "cloud" or "running" or "overlay" or "excluded" or "ocr" or "vad"
                or "detailed" or "microphone" or "duplicate" or "dictation" or "direct" or "expanded" or "raw" or "self" or "locked"
                or "explicit" or "oldSelf" or "visible" or "previewVisible" or "allLabel" or "firstGap" or "official" or "configured" or "partial"
                => value is "True" or "False",
            "providerCode" => value.Length is >= 1 and <= 64 && !value.ContainsAnyExcept(ProviderCodeChars),
            "voice" => value is "True" or "False" || !value.ContainsAnyExceptInRange('0', '9'),
            "screen" or "calibrated" => !value.ContainsAnyExcept(ScreenChars),
            "box" or "chat" => !value.ContainsAnyExcept(BoxChars),
            "version" => !value.ContainsAnyExcept(VersionChars),
            "build" => value.Length == 12 && !value.ContainsAnyExcept(HexUpperChars),
            "hr" => value.Length == 10 && value.StartsWith("0x") && !value[2..].ContainsAnyExcept(HexUpperChars),
            "type" => value.EndsWith("Exception") && !value.ContainsAnyExcept(TypeNameChars),
            "network" => Enum.TryParse<HttpRequestError>(value, out var error) && value.SequenceEqual(error.ToString()),
            "revision" or "feishu" or "terms" or "words" or "contextChars" or "hits" or "foreign" or "total"
                or "request" or "httpSent" or "httpResponses" or "httpFailed" or "httpCanceled" or "usageReports"
                or "inputTokens" or "outputTokens" or "totalTokens" or "attempts"
                or "press" or "segment" or "preRollMs" or "tailMs" or "trimMs" or "firstPacketMs" or "heldMs"
                or "pauseMs" or "shadowMs" or "noiseRms"
                or "shadowTriggers" or "shadowResumed" or "shadowConfirmed" or "shadowEnded"
                or "shadowSavedMs" or "shadowWeakVetoes" or "shadowBurstEvents"
                or "shadow9Triggers" or "shadow9Resumed" or "shadow9Confirmed" or "shadow9SavedMs"
                or "shadow8Triggers" or "shadow8Resumed" or "shadow8Confirmed" or "shadow8SavedMs"
                or "earlyCuts" or "savedMs" or "weakVetoes" or "burstEvents" or "shortDropped"
                or "maxPacketGapMs" or "releaseGapMs"
                or "peakBufferedMs" or "overruns" or "droppedSamples"
                or "peak" or "rms" or "clipped" or "vadPeak" or "vadRun" or "rejectedStarts" or "measuredMs"
                or "messages" or "revisions" or "asrFailed" or "mtFailed" or "copied" or "skipped" or "corrected" or "deferred"
                or "samples" or "avgMs" or "p50Ms" or "p95Ms" or "maxMs" or "dispatchMs" or "prepareMs"
                or "noFrame" or "unchanged" or "captureErrors" or "ocrErrors" or "cableSegments" or "micSegments"
                or "bodyMin" or "speakerMin" or "beforeQueue"
                or "windowMs" or "windowPeak" or "windowRms" or "windowClipped" or "windowVadPeak" or "windowVadRun" or "windowVoiced"
                or "pendingScan" or "confirmedBy" or "chatCloud" or "correctionCloud" or "correctionLimit" or "joined" or "cached"
                or "requestSession" or "crossSession" or "crossSource" or "joinOk" or "joinFailed" or "joinCanceled"
                or "inPeak" or "outPeak" or "inEvicted" or "outEvicted" or "hitPermille"
                or "jobs" or "waiters" or "jobsPeak" or "waitersPeak" or "modelPeak" or "allModelPeak" or "otherModelPeak"
                or "overlapPeak" or "overlapMs"
                or "jobsDropped" or "waitersDropped" or "replyDropped" or "freeSlots"
                or "ocrReused" or "ocrInferred" or "ocrColored" or "ocrRetries"
                or "promptChars" or "outputChars" or "sourceChars" => !value.ContainsAnyExceptInRange('0', '9'),
            "ms" or "ageMs" or "audioMs" or "queueMs" or "totalMs" or "durationMs" or "latencyMs" or "receivedMs" or "silentMs"
                or "msg" or "slot" or "scan" or "scans" or "frame" or "frames" or "boxes" or "rejected" or "reused" or "colored" or "inferred" or "lines" or "parsed"
                or "eligible" or "suppressed" or "new" or "matched" or "retained" or "history" or "recent" or "registered" or "system" or "broadcast" or "party" or "invalid" or "stale" or "rendered"
                or "outside" or "duplicates" or "requests" or "asr" or "mt" or "ready" or "ignored" or "failed" or "dropped" or "overflow"
                or "canceled" or "pending" or "packets" or "voicedFrames" or "segments" or "gaps" or "discarded"
                or "number" or "count" or "osBuild" or "code" or "native" or "http" or "id"
                => !value.ContainsAnyExcept(IntChars),
            _ => false
        };
    }

    static bool ValidMetadata(string fields)
    {
        if (fields.Length == 0) return true;
        ReadOnlySpan<char> span = fields;
        foreach (var range in span.Split(' '))
            if (!ValidField(span[range])) return false;
        return true;
    }

    public static LogEntry Create(string run, int session, string level, string code, string fields, string content = "") =>
        level is "INFO" or "WARN" or "ERROR" or "DEBUG" &&
        code.Length <= 64 && EventCode().IsMatch(code) && fields.Length <= 1024 && ValidMetadata(fields) &&
        content.Length <= 2048 && !content.AsSpan().ContainsAny("\r\n\u0085\u2028\u2029")
            ? new(DateTimeOffset.Now, run, session, level, code, fields, content)
            : new(DateTimeOffset.Now, run, session, "WARN", "log.invalid", "reason=metadata");

    public bool Matches(string query)
    {
        if (query.Length == 0) return true;
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
        if (!query.Contains('=')) return Code.Contains(query, ignoreCase) || Fields.Contains(query, ignoreCase) ||
            Content.Contains(query, ignoreCase) || Level.Equals(query, ignoreCase);
        // Exact field boundaries distinguish msg=1 from msg=10.
        if (query.StartsWith("session=", ignoreCase)) return query.Equals($"session={Session}", ignoreCase);
        if (query.StartsWith("event=", ignoreCase)) return query.AsSpan(6).Equals(Code, ignoreCase);
        if (query.StartsWith("run=", ignoreCase)) return query.AsSpan(4).Equals(Run, ignoreCase);
        ReadOnlySpan<char> fields = Fields;
        foreach (var range in fields.Split(' '))
            if (fields[range].Equals(query, ignoreCase)) return true;
        return false;
    }
}

// Disk I/O runs on one consumer. A busy disk can cost diagnostics, never frames or audio.
internal sealed class LogWriter : IDisposable
{
    internal const int FileCount = 6;
    public const int HistoryLimit = 500;
    public string Folder { get; }
    public string Run { get; } = Guid.NewGuid().ToString("N")[..8];
    public int LastSession => Volatile.Read(ref session);
    public int Revision => Volatile.Read(ref revision);
    public int Skipped => Volatile.Read(ref skipped);
    internal int TotalSkipped => Volatile.Read(ref totalSkipped);
    internal int FlushedMarker => Volatile.Read(ref flushedMarker);
    public bool Blocked => blocked;
    public bool Detailed
    {
        get => detailed;
        set
        {
            if (detailed == value) return;
            detailed = value;
            Post(LastSession, "INFO", "log.detail", $"enabled={value}");
        }
    }
    readonly Queue<LogEntry> recent = new(HistoryLimit);
    readonly List<LogMarker> markers = [];
    int markedSession = -1, markedEvents, totalSkipped, flushedMarker;
    internal readonly object Rotation = new();
    readonly int limit;
    readonly Channel<LogEntry> buffer = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(512)
    {
        SingleReader = true, AllowSynchronousContinuations = false, FullMode = BoundedChannelFullMode.Wait
    });
    readonly Task worker;
    int session, skipped, revision, marker;
    volatile bool closing, blocked, detailed;

    public LogWriter(string directory, int maxBytes = 5 * 1024 * 1024)
    {
        Folder = directory;
        limit = maxBytes;
        worker = Task.Run(ConsumeAsync);
    }

    public LogScope NewSession() => new(this, Interlocked.Increment(ref session));

    public int Mark()
    {
        lock (recent)
        {
            int current = LastSession;
            if (current != markedSession) { markedSession = current; markedEvents = 0; }
            var entry = LogEntry.Create(Run, current, "INFO", "log.marker", $"number={++marker}");
            Remember(entry, persist: true);
            markers.Add(new(marker, entry, markedEvents));
            return marker;
        }
    }

    internal LogMarker[] Markers() { lock (recent) return markers.ToArray(); }

    void Missed(int count = 1)
    {
        Interlocked.Add(ref skipped, count);
        Interlocked.Add(ref totalSkipped, count);
    }

    public LogEntry[] Recent()
    {
        lock (recent) return recent.ToArray();
    }

    void Remember(LogEntry entry, bool persist = false)
    {
        lock (recent)
        {
            if (recent.Count == HistoryLimit) recent.Dequeue();
            recent.Enqueue(entry);
            if (persist)
            {
                // Count before enqueueing, including events lost to backpressure.
                if (entry.Session == markedSession) markedEvents++;
                if (!buffer.Writer.TryWrite(entry)) Missed();
            }
            revision++;
        }
    }

    public void Post(int sessionId, string level, string code, string fields, string content = "")
    {
        if (closing) return;
        Remember(LogEntry.Create(Run, sessionId, level, code, fields, content), persist: true);
    }

    internal string PathFor(int index) => Path.Combine(Folder, index == 0 ? "wayu.log" : $"wayu.{index}.log");

    void Rotate()
    {
        lock (Rotation)
            for (int i = FileCount - 1; i > 0; --i)
                if (File.Exists(PathFor(i - 1))) File.Move(PathFor(i - 1), PathFor(i), true);
    }

    async Task ConsumeAsync()
    {
        FileStream? file = null;
        long retryAt = 0;
        LogEntry? failure = null;
        int lastMarker = 0;
        void Write(LogEntry entry)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(entry.ToString() + "\n");
            if (bytes.Length > limit)
            {
                Missed();
                return;
            }
            if (file == null)
            {
                Directory.CreateDirectory(Folder);
                file = Open();
            }
            if (file.Position + bytes.Length > limit)
            {
                file.Dispose();
                file = null;
                Rotate();
                file = Open();
            }
            file.Write(bytes);
            if (entry.Code == "log.marker" && entry.Fields.StartsWith("number=", StringComparison.Ordinal) &&
                int.TryParse(entry.Fields.AsSpan(7), out int number)) lastMarker = number;
        }
        FileStream Open() => new(PathFor(0), FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);
        while (await buffer.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            // Batch bursts, then release the handle so a running app's log can be copied.
            if (!closing) await Task.Delay(80).ConfigureAwait(false);
            if (!closing && Environment.TickCount64 < retryAt)
            {
                while (buffer.Reader.TryRead(out _)) Missed();
                continue;
            }
            int lost = Interlocked.Exchange(ref skipped, 0);
            int attempted = 0;
            var report = lost == 0 ? null : LogEntry.Create(Run, 0, "WARN", "log.skipped", $"count={lost}");
            try
            {
                try
                {
                    if (failure != null) Write(failure);
                    if (report != null) Write(report);
                    for (int i = 0; i < 128 && buffer.Reader.TryRead(out var entry); i++)
                    {
                        attempted++;
                        Write(entry);
                    }
                }
                finally { file?.Dispose(); }
                Volatile.Write(ref flushedMarker, lastMarker);
                failure = null;
                blocked = false;
                if (report != null) Remember(report);
            }
            catch (Exception ex)
            {
                // Permission errors, rotation conflicts and full disks are non-fatal.
                Interlocked.Add(ref skipped, lost);
                Missed(attempted);
                lastMarker = FlushedMarker;
                if (!blocked)
                {
                    failure = LogEntry.Create(Run, 0, "ERROR", "log.write_failed", $"hr=0x{ex.HResult:X8}");
                    Remember(failure);
                }
                retryAt = Environment.TickCount64 + 5000;
                while (buffer.Reader.TryRead(out _)) Missed();
                blocked = true;
            }
            finally { file = null; }
        }
    }

    public void Dispose()
    {
        closing = true;
        buffer.Writer.TryComplete();
        try { worker.Wait(TimeSpan.FromSeconds(1)); }
        catch (AggregateException) { /* Logging must not prevent shutdown. */ }
    }
}
