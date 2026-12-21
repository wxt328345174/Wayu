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

    public void Error(string code, Exception error, string fields = "")
    {
        if (Writer == null) return;
        string detail = error switch
        {
            HubException { Status: int status } => $" http={status}",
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
            "pack" => value is "builtin" or "updated" or "older" or "invalid" or "signature" or "oversize" or "unreadable",
            "decision" => value is "Translate" or "Ignore" or "ShowOriginal",
            "source" => value is "Chat" or "Voice" or "Dictation",
            "copy" => value is "Copied" or "Changed" or "Busy" or "Failed",
            "input" => value is "cable" or "microphone",
            "trigger" => value is "change" or "timer",
            "align" => value is "empty" or "latest" or "history" or "recent" or "pending",
            "route" => value is "original" or "cache" or "cloud",
            "stage" => value is "queue" or "asr" or "language" or "missing_key" or "translation" or "clipboard" or "dispatch",
            "state" => value is "loading" or "listening" or "screen_missing" or "reading" or "resolution_mismatch" or "retry",
            "reason" => value is "majority" or "minority" or "half" or "english" or "no_source" or "missing_key" or "voice_route"
                or "queue_full" or "timeout" or "canceled" or "released" or "invalid" or "device" or "error"
                or "empty" or "too_long" or "unsupported" or "mixed" or "chinese" or "no_words" or "gap" or "no_chinese"
                or "held" or "initialize_failed" or "target_missing" or "target_closed"
                or "size_changed" or "frame_failed" or "access_lost" or "device_lost" or "cursor_disable_failed" or "no_first_frame"
                or "listen_disabled" or "listen_target_missing" or "listen_loopback" or "default_render_cable" or "listen_target_mismatch"
                or "mic_access_denied" or "cable_render_missing" or "audio_muted" or "mic_unavailable",
            "japan" or "structured" or "vocabulary" or "cleaned" or "enabled" or "text" or "teamVoice" or "cloud" or "running" or "overlay" or "excluded" or "ocr" or "vad"
                or "detailed" or "microphone" or "duplicate" or "dictation" or "expanded" or "raw" or "self" or "locked"
                => value is "True" or "False",
            "voice" => value is "True" or "False" || !value.ContainsAnyExceptInRange('0', '9'),
            "screen" or "calibrated" => !value.ContainsAnyExcept(ScreenChars),
            "box" or "chat" => !value.ContainsAnyExcept(BoxChars),
            "version" => !value.ContainsAnyExcept(VersionChars),
            "hr" => value.Length == 10 && value.StartsWith("0x") && !value[2..].ContainsAnyExcept(HexUpperChars),
            "type" => value.EndsWith("Exception") && !value.ContainsAnyExcept(TypeNameChars),
            "network" => Enum.TryParse<HttpRequestError>(value, out var error) && value.SequenceEqual(error.ToString()),
            "revision" or "feishu" or "terms" or "words" or "contextChars" or "hits" or "foreign" or "total"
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
    const int FileCount = 5;
    public const int HistoryLimit = 500;
    public string Folder { get; }
    public string Run { get; } = Guid.NewGuid().ToString("N")[..8];
    public int LastSession => Volatile.Read(ref session);
    public int Revision => Volatile.Read(ref revision);
    public int Skipped => Volatile.Read(ref skipped);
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
    readonly int limit;
    readonly Channel<LogEntry> buffer = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(512)
    {
        SingleReader = true, AllowSynchronousContinuations = false, FullMode = BoundedChannelFullMode.Wait
    });
    readonly Task worker;
    int session, skipped, revision, marker;
    volatile bool closing, blocked, detailed;

    public LogWriter(string directory, int maxBytes = 2 * 1024 * 1024)
    {
        Folder = directory;
        limit = maxBytes;
        worker = Task.Run(ConsumeAsync);
    }

    public LogScope NewSession() => new(this, Interlocked.Increment(ref session));

    public int Mark()
    {
        int number = Interlocked.Increment(ref marker);
        Post(LastSession, "INFO", "log.marker", $"number={number}");
        return number;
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
            if (persist && !buffer.Writer.TryWrite(entry)) Interlocked.Increment(ref skipped);
            revision++;
        }
    }

    public void Post(int sessionId, string level, string code, string fields, string content = "")
    {
        if (closing) return;
        Remember(LogEntry.Create(Run, sessionId, level, code, fields, content), persist: true);
    }

    string PathFor(int index) => Path.Combine(Folder, index == 0 ? "wayu.log" : $"wayu.{index}.log");

    void Rotate()
    {
        for (int i = FileCount - 1; i > 0; --i)
            if (File.Exists(PathFor(i - 1))) File.Move(PathFor(i - 1), PathFor(i), true);
    }

    async Task ConsumeAsync()
    {
        FileStream? file = null;
        long retryAt = 0;
        void Write(LogEntry entry)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(entry.ToString() + "\n");
            if (bytes.Length > limit)
            {
                Interlocked.Increment(ref skipped);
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
        }
        FileStream Open() => new(PathFor(0), FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);
        while (await buffer.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            // Batch bursts, then release the handle so a running app's log can be copied.
            if (!closing) await Task.Delay(80).ConfigureAwait(false);
            if (!closing && Environment.TickCount64 < retryAt)
            {
                while (buffer.Reader.TryRead(out _)) Interlocked.Increment(ref skipped);
                continue;
            }
            int lost = Interlocked.Exchange(ref skipped, 0);
            var report = lost == 0 ? null : LogEntry.Create(Run, 0, "WARN", "log.skipped", $"count={lost}");
            try
            {
                try
                {
                    if (report != null) Write(report);
                    for (int i = 0; i < 128 && buffer.Reader.TryRead(out var entry); i++)
                    {
                        lost++;
                        Write(entry);
                    }
                }
                finally { file?.Dispose(); }
                blocked = false;
                if (report != null) Remember(report);
            }
            catch (Exception ex)
            {
                // Permission errors, rotation conflicts and full disks are non-fatal.
                Interlocked.Add(ref skipped, lost);
                if (!blocked) Remember(LogEntry.Create(Run, 0, "ERROR", "log.write_failed", $"hr=0x{ex.HResult:X8}"));
                retryAt = Environment.TickCount64 + 5000;
                while (buffer.Reader.TryRead(out _)) Interlocked.Increment(ref skipped);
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
