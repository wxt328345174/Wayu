using System.Diagnostics;

namespace Wayu;

public record Metrics(int Calls, int AudioMs, int Dropped, long LastAsrMs, long LastMtMs, long LastQueueMs);

public sealed class Translator(ModelServices services, Action<Message> display, Action<string> error, CancellationToken session)
{
    internal LogScope Log { get; set; }
    internal string? EnglishPrompt { get; init; }
    internal string TeamVoiceLanguage { get; init; } = Lexicon.LanguageAuto;
    internal string TermStyle { get; init; } = Lexicon.TermStyleOfficial;
    const long ContextTtlMs = 30_000;
    const int MaxContextEntries = 3;
    readonly SemaphoreSlim parallel = new(4);
    readonly Dictionary<string, string> cache = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> englishCache = new(StringComparer.Ordinal);
    readonly List<(long At, string Original, string? Translation)> recentContext = [];
    long id, asrMs, mtMs, queueMs;
    int asrCalls, mtCalls, audioMs, failed, overflow, pending, ignored, canceled, ready;
    public Metrics Stats => new(asrCalls + mtCalls, audioMs, failed + overflow, asrMs, mtMs, queueMs);
    internal string Summary => $"asr={asrCalls} mt={mtCalls} ready={ready} ignored={ignored} failed={failed} overflow={overflow} canceled={canceled} pending={Volatile.Read(ref pending)}";
    string[] SnapshotRecentTranscripts(long now, int max = 2)
    {
        lock (recentContext)
        {
            recentContext.RemoveAll(item => now - item.At > ContextTtlMs);
            return [.. recentContext.TakeLast(max).Select(item => item.Original)];
        }
    }

    string[] SnapshotRecentContext(long now, int max = MaxContextEntries)
    {
        lock (recentContext)
        {
            recentContext.RemoveAll(item => now - item.At > ContextTtlMs);
            return [.. recentContext.TakeLast(max).Select(item =>
                string.IsNullOrEmpty(item.Translation) || string.Equals(item.Original, item.Translation, StringComparison.Ordinal)
                    ? item.Original
                    : $"{item.Original} => {item.Translation}")];
        }
    }

    // Never persist whispers, excluded channels, speaker nicknames, or outgoing dictation into context.
    void RecordContext(Source source, string? channel, string original, string? translation, long now)
    {
        if (source == Source.Dictation || string.IsNullOrWhiteSpace(original)) return;
        if (source == Source.Chat)
        {
            string normalizedChannel = ChatLine.NormalizeChannel(channel ?? "");
            if (normalizedChannel is "密语" || ChatParser.IsExcluded(normalizedChannel)) return;
        }
        lock (recentContext)
        {
            recentContext.RemoveAll(item => now - item.At > ContextTtlMs);
            recentContext.Add((now, original, translation));
            while (recentContext.Count > MaxContextEntries) recentContext.RemoveAt(0);
        }
    }

    public Task ChatAsync(ChatLine line, long at, int scan = 0) => !line.Eligible ? Task.CompletedTask :
        RunAsync(Source.Chat, line.Speaker, line.Body, null, at, scan, channel: line.Channel, teamColor: line.ColorTeam);
    public Task VoiceAsync(Clip clip, bool own = false) =>
        RunAsync(Source.Voice, own ? "我" : "队友", "", clip, clip.Start, own: own);
    internal Task DictateAsync(Clip clip, DictationRequest request) =>
        RunAsync(Source.Dictation, "我", "", clip, clip.Start, own: true, dictation: request);

    async Task RunAsync(Source source, string speaker, string body, Clip? clip, long at, int scan = 0, bool own = false,
        DictationRequest? dictation = null, string? channel = null, bool teamColor = false)
    {
        if (session.IsCancellationRequested || dictation is { Current: false }) return;
        var ct = dictation?.Token ?? session;
        long serial = Interlocked.Increment(ref id);
        string trace = $"msg={serial} source={source}";
        trace += source == Source.Chat ? $" scan={scan}" : $" input={(own ? "microphone" : "cable")}";
        int depth = Interlocked.Increment(ref pending);
        if (depth > 16)
        {
            Log.Warn("message.dropped", $"{trace} reason=queue_full pending={depth - 1}");
            Interlocked.Decrement(ref pending);
            Interlocked.Increment(ref overflow);
            error("请求积压，已跳过一条消息");
            return;
        }
        bool held = false;
        var queued = Stopwatch.StartNew();
        string stage = "queue";
        try
        {
            if (Log.Detailed)
                Log.Debug("message.queued", $"{trace} pending={depth} ageMs={Environment.TickCount64 - (clip?.LastSound ?? at)}");
            await parallel.WaitAsync(ct);
            held = true;
            dictation?.CheckCurrent();
            long wait = queued.ElapsedMilliseconds;
            Interlocked.Exchange(ref queueMs, wait);
            if (clip != null)
            {
                stage = "asr";
                Log.Info("asr.start", $"{trace} audioMs={clip.DurationMs} queueMs={wait}");
                var timer = Stopwatch.StartNew();
                Interlocked.Increment(ref asrCalls);
                Interlocked.Add(ref audioMs, clip.DurationMs);
                SpeechHints hints;
                if (dictation != null)
                {
                    hints = new("zh", Lexicon.AsrContext("zh"), Lexicon.AsrVocabulary("zh"));
                }
                else
                {
                    string? lang = Lexicon.NormalizeTeamLanguage(TeamVoiceLanguage) == Lexicon.LanguageEnglish ? "en" : null;
                    hints = new(lang, Lexicon.AsrContext(lang, SnapshotRecentTranscripts(Environment.TickCount64)), Lexicon.AsrVocabulary(lang));
                }
                body = await (services.Speech ?? throw new HubException("请先配置语音识别。")).RecognizeAsync(clip.Wav, ct, hints);
                Interlocked.Exchange(ref asrMs, timer.ElapsedMilliseconds);
                Log.Info("asr.ok", $"{trace} ms={timer.ElapsedMilliseconds}", LogEntry.FormatContent(original: body));
                dictation?.CheckCurrent();
            }
            stage = "language";
            if (body.Length is 0 or > 400)
            {
                Interlocked.Increment(ref ignored);
                Log.Info("message.ignored", $"{trace} reason={(body.Length == 0 ? "empty" : "too_long")}",
                    body.Length > 0 ? LogEntry.FormatContent(original: body) : "");
                if (dictation != null) error("未识别到有效短句，未复制。");
                return;
            }
            var action = source == Source.Voice ? Language.ClassifyVoiceCaption(body, out var reason) :
                Language.Classify(body, source, out reason);
            if (action == ActionKind.Ignore)
            {
                Interlocked.Increment(ref ignored);
                Log.Info("message.ignored", $"{trace} reason={reason}", LogEntry.FormatContent(original: body));
                if (dictation != null) error("未识别到中文，未复制。");
                return;
            }
            string? translation;
            string route;
            if (action == ActionKind.ShowOriginal)
            {
                translation = body;
                route = "original";
            }
            else
            {
                var mtContext = dictation != null ? null : SnapshotRecentContext(Environment.TickCount64);
                bool bypassCache = dictation == null && mtContext is { Length: > 0 } && Lexicon.NeedsContextRefresh(body);
                route = "cache";
                var translations = dictation != null ? englishCache : cache;
                if (!bypassCache)
                    lock (translations) translations.TryGetValue(body, out translation);
                else
                    translation = null;
                if (translation == null)
                {
                    stage = "missing_key";
                    if (!services.Translation.Configured) throw new HubException("请在「模型配置」中设置翻译服务。");
                    stage = "translation";
                    route = "cloud";
                    Log.Info("translation.start", $"{trace} queueMs={wait}");
                    var timer = Stopwatch.StartNew();
                    Interlocked.Increment(ref mtCalls);
                    translation = await services.Translation.TranslateAsync(body, ct,
                        toEnglish: dictation != null,
                        englishPrompt: EnglishPrompt,
                        termStyle: TermStyle,
                        context: mtContext);
                    Interlocked.Exchange(ref mtMs, timer.ElapsedMilliseconds);
                    Log.Info("translation.ok", $"{trace} ms={timer.ElapsedMilliseconds}", LogEntry.FormatContent(translation: translation));
                    dictation?.CheckCurrent();
                    if (!bypassCache)
                        lock (translations) { if (translations.Count >= 200) translations.Clear(); translations[body] = translation; }
                }
            }
            session.ThrowIfCancellationRequested();
            CopyResult? copy = null;
            if (dictation != null)
            {
                stage = "clipboard";
                copy = await dictation.CopyAsync(translation);
                dictation.CheckCurrent();
                // Time the outgoing entry at delivery, so it is the latest bilingual row even
                // when incoming messages arrived while we were dictating.
                at = Environment.TickCount64;
                if (copy == CopyResult.Copied) Log.Info("clipboard.copied", trace);
                else Log.Warn("clipboard.skipped", $"{trace} copy={copy}");
            }
            stage = "dispatch";
            RecordContext(source, channel, body, action == ActionKind.ShowOriginal ? null : translation, Environment.TickCount64);
            Interlocked.Increment(ref ready);
            string readyContent = action == ActionKind.ShowOriginal
                ? LogEntry.FormatContent(original: body)
                : LogEntry.FormatContent(original: body, translation: translation);
            Log.Info("message.ready", $"{trace} route={route} queueMs={wait} totalMs={queued.ElapsedMilliseconds}", readyContent);
            display(new(serial, at, source, speaker, body, translation, clip?.LastSound)
            {
                Channel = channel,
                TeamColor = teamColor,
                Copy = copy,
                OriginalOnly = action == ActionKind.ShowOriginal
            });
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested || dictation is { Current: false })
        {
            Interlocked.Increment(ref canceled);
            Log.Info("message.canceled", $"{trace} stage={stage} totalMs={queued.ElapsedMilliseconds}");
        }
        catch (Exception ex)
        {
            Log.Error("message.failed", ex, $"{trace} stage={stage} totalMs={queued.ElapsedMilliseconds}");
            Interlocked.Increment(ref failed);
            if (!session.IsCancellationRequested && dictation is not { Current: false }) error(ModelClient.Explain(ex));
        }
        finally
        {
            if (held) parallel.Release();
            Interlocked.Decrement(ref pending);
        }
    }
}
