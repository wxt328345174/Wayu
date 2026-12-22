using System.Diagnostics;

namespace Wayu;

public record Metrics(int Calls, int AudioMs, int Dropped, long LastAsrMs, long LastMtMs, long LastQueueMs);

public sealed class Translator(ModelServices services, Action<Message> display, Action<string> error, CancellationToken session)
{
    internal LogScope Log { get; set; }
    TranslationPlan? plan;
    internal TranslationPlan Plan { get => LazyInitializer.EnsureInitialized(ref plan, () => new TranslationPlan()); init => plan = value; }
    // Both lists are fixed for the session. Build only the ones the client sends.
    SpeechHints? teamHints, dictationHints;
    SpeechHints? HintsFor(ModelClient speech, bool dictate)
    {
        if (!speech.UsesSpeechHints) return null;
        ref var hints = ref (dictate ? ref dictationHints : ref teamHints);
        return LazyInitializer.EnsureInitialized(ref hints, () => Plan.Speech(dictate));
    }

    readonly SemaphoreSlim parallel = new(4);
    readonly Dictionary<string, string> cache = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> outgoingCache = new(StringComparer.Ordinal);
    long id, asrMs, mtMs, queueMs;
    int asrCalls, mtCalls, audioMs, failed, overflow, pending, ignored, canceled, ready;
    public Metrics Stats => new(asrCalls + mtCalls, audioMs, failed + overflow, asrMs, mtMs, queueMs);
    internal string Summary => $"asr={asrCalls} mt={mtCalls} ready={ready} ignored={ignored} failed={failed} overflow={overflow} canceled={canceled} pending={Volatile.Read(ref pending)}";

    public Task ChatAsync(ChatLine line, long at, int scan = 0) => Plan.Japan || !line.Eligible ? Task.CompletedTask :
        RunAsync(Source.Chat, line.Speaker, line.Body, null, at, scan, channel: line.Channel, teamColor: line.ColorTeam,
            author: line.Author, displayBody: line.DisplayBody);
    public Task VoiceAsync(Clip clip) =>
        RunAsync(Source.Voice, "队友", "", clip, clip.Start);
    internal Task DictateAsync(Clip clip, DictationRequest request) =>
        RunAsync(Source.Dictation, "我", "", clip, clip.Start, dictation: request);

    async Task RunAsync(Source source, string speaker, string body, Clip? clip, long at, int scan = 0,
        DictationRequest? dictation = null, string? channel = null, bool teamColor = false, ChatAuthor? author = null,
        string? displayBody = null)
    {
        if (session.IsCancellationRequested || dictation is { Current: false }) return;
        var ct = dictation?.Token ?? session;
        long serial = Interlocked.Increment(ref id);
        string trace = $"msg={serial} source={source}";
        trace += source == Source.Chat ? $" scan={scan}" : $" input={(dictation != null ? "microphone" : "cable")}";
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
                var speech = services.Speech ?? throw new HubException("请先配置语音识别。");
                var hints = HintsFor(speech, dictation != null);
                Log.Info("asr.hints", $"{trace} model={speech.DiagnosticModel} words={hints?.Vocabulary?.Count ?? 0} contextChars={hints?.Context?.Length ?? 0} vocabulary={speech.UsesWeightedHotwords}");
                body = await speech.RecognizeAsync(clip.Wav, ct, hints);
                Interlocked.Exchange(ref asrMs, timer.ElapsedMilliseconds);
                Log.Info("asr.ok", $"{trace} ms={timer.ElapsedMilliseconds} sourceChars={body.Length}",
                    body.Length <= 400 ? LogEntry.FormatContent(original: body) : "");
                dictation?.CheckCurrent();
            }
            stage = "language";
            if (body.Length is 0 or > 400)
            {
                Interlocked.Increment(ref ignored);
                Log.Info("message.ignored", $"{trace} reason={(body.Length == 0 ? "empty" : "too_long")} sourceChars={body.Length}");
                if (dictation != null) error("未识别到有效短句，未复制。");
                return;
            }
            var action = Language.ClassifyIncoming(body, source, Plan, out var reason, out int foreign, out int total);
            Log.Info("language.decision", $"{trace} decision={action} reason={reason} foreign={foreign} total={total}");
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
                string cacheKey = body;
                route = "cache";
                var translations = dictation != null ? outgoingCache : cache;
                lock (translations) translations.TryGetValue(cacheKey, out translation);
                if (translation == null)
                {
                    stage = "missing_key";
                    if (!services.Translation.Configured) throw new HubException("请在「模型配置」中设置翻译服务。");
                    stage = "translation";
                    route = "cloud";
                    Log.Info("translation.start", $"{trace} queueMs={wait}");
                    var timer = Stopwatch.StartNew();
                    Interlocked.Increment(ref mtCalls);
                    translation = await services.Translation.TranslateAsync(body, ct, plan: Plan, source: source,
                        prepared: (hits, size, structured) => Log.Info("translation.request",
                            $"{trace} model={services.Translation.DiagnosticModel} hits={hits} promptChars={size} structured={structured}"));
                    Interlocked.Exchange(ref mtMs, timer.ElapsedMilliseconds);
                    Log.Info("translation.ok", $"{trace} ms={timer.ElapsedMilliseconds}", LogEntry.FormatContent(translation: translation));
                    dictation?.CheckCurrent();
                    lock (translations) { if (translations.Count >= 200) translations.Clear(); translations[cacheKey] = translation; }
                }
            }
            session.ThrowIfCancellationRequested();
            string presentedSource = displayBody ?? body;
            var originalLanguage = CaptionText.OriginalLanguage(presentedSource, source, Plan.Japan);
            var outputLanguage = action == ActionKind.ShowOriginal ? originalLanguage : dictation == null ?
                CaptionLanguage.Chinese : Plan.Japan ? CaptionLanguage.Japanese : CaptionLanguage.Neutral;
            string original = CaptionText.Format(presentedSource, originalLanguage);
            string output = action == ActionKind.ShowOriginal ? original : CaptionText.Format(translation, outputLanguage);
            if (Log.Detailed)
                Log.Debug("message.format", $"{trace} sourceChars={body.Length} outputChars={output.Length} cleaned={original != body || output != translation}");
            CopyResult? copy = null;
            if (dictation != null)
            {
                stage = "clipboard";
                copy = await dictation.CopyAsync(output);
                dictation.CheckCurrent();
                // Timestamp the temporary reply when the clipboard result is ready.
                at = Environment.TickCount64;
                if (copy == CopyResult.Copied) Log.Info("clipboard.copied", trace);
                else Log.Warn("clipboard.skipped", $"{trace} copy={copy}");
            }
            stage = "dispatch";
            Interlocked.Increment(ref ready);
            string readyContent = action == ActionKind.ShowOriginal
                ? LogEntry.FormatContent(original: body)
                : LogEntry.FormatContent(original: body, translation: translation);
            Log.Info("message.ready", $"{trace} route={route} queueMs={wait} totalMs={queued.ElapsedMilliseconds}", readyContent);
            display(new(serial, at, source, speaker, original, output, clip?.LastSound)
            {
                Author = author,
                Channel = channel,
                TeamColor = teamColor,
                Copy = copy,
                JapaneseOutput = Plan.Japan && dictation != null,
                OriginalOnly = action == ActionKind.ShowOriginal,
                OriginalLanguage = originalLanguage,
                TranslationLanguage = outputLanguage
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
