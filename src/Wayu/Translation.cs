using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Wayu;

public record Metrics(int Calls, int AudioMs, int Dropped, long LastAsrMs, long LastMtMs, long LastQueueMs);

public sealed partial class Translator(ModelServices services, Action<Message> display, Action<string> error, CancellationToken session)
{
    internal SessionDiagnostics? Diagnostics { get; private set; }
    internal LogScope Log
    {
        get;
        set
        {
            field = value;
            Diagnostics = value.Writer == null ? null : new();
        }
    }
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

    const int MaxParallel = 4;
    readonly SemaphoreSlim parallel = new(MaxParallel);
    long id, asrMs, mtMs, queueMs;
    int asrCalls, mtCalls, audioMs, failed, overflow, pending, ignored, canceled, ready;
    public Metrics Stats => new(asrCalls + mtCalls, audioMs, failed + overflow, asrMs, mtMs, queueMs);
    internal string Summary => $"asr={asrCalls} mt={mtCalls} ready={ready} ignored={ignored} failed={failed} overflow={overflow} canceled={canceled} pending={Volatile.Read(ref pending)} {IncomingSummary}";

    public Task ChatAsync(ChatLine line, long at, int scan = 0) => Plan.Japan || !line.Eligible ? Task.CompletedTask :
        RunAsync(Source.Chat, line.Speaker, line.Body, null, at, scan, channel: line.Channel, teamColor: line.ColorTeam,
            author: line.Author, displayBody: line.DisplayBody);

    internal Task CorrectChatAsync(ChatAuthor author, ChatLine line, int scan, Action<ChatAuthor>? refresh)
    {
        if (Plan.Japan || !line.Eligible || session.IsCancellationRequested) return Task.CompletedTask;
        lock (author)
        {
            if (author.Improved != null || author.Id == 0) return Task.CompletedTask;
            author.Improved = line;
            // A queued request can still use the better reading at no extra cost.
            if (!author.Started) return Task.CompletedTask;
        }
        return RunAsync(Source.Chat, line.Speaker, line.Body, null, author.At, scan,
            channel: line.Channel, teamColor: line.ColorTeam, author: author, displayBody: line.DisplayBody,
            correction: true, refresh: refresh);
    }

    public Task VoiceAsync(Clip clip) =>
        RunAsync(Source.Voice, "队友", "", clip, clip.Start);
    internal Task DictateAsync(Clip clip, DictationRequest request, Action<long>? copied = null) =>
        RunAsync(Source.Dictation, "我", "", clip, clip.Start, dictation: request, copied: copied);

    // Only a standalone name or a direct call at the start of a microphone reply.
    [GeneratedRegex(@"\A\s*(瑕疵)(?=[\s。.!！?？…，,]*\z|[\s，,、:：!！]*(?:你(?:是|先|来|去|打|别|跟|帮|能不能|可以)|帮我|跟我|先上|架枪|封烟|打[ABCabc]))")]
    private static partial Regex HushCall();

    internal static string CorrectDictation(string text)
    {
        if (!text.AsSpan().TrimStart().StartsWith("瑕疵", StringComparison.Ordinal)) return text;
        var match = HushCall().Match(text);
        if (!match.Success) return text;
        int start = match.Groups[1].Index;
        return string.Concat(text.AsSpan(0, start), "遐思", text.AsSpan(start + 2));
    }

    internal void CancelSegment(Clip clip, DictationRequest? request)
    {
        var source = request == null ? Source.Voice : Source.Dictation;
        if (Diagnostics is { } stats)
        {
            Interlocked.Increment(ref stats[source].Messages);
            Interlocked.Increment(ref stats[source].Canceled);
            Interlocked.Increment(ref stats[source].BeforeQueue);
        }
        Log.Info("segment.canceled", $"source={source} input={(request == null ? "cable" : "microphone")}{clip.TraceIds}" +
            $" stage=queue reason={request?.CancelReason ?? (session.IsCancellationRequested ? "pause" : "canceled")}");
    }

    async Task RunAsync(Source source, string speaker, string body, Clip? clip, long at, int scan = 0,
        DictationRequest? dictation = null, string? channel = null, bool teamColor = false, ChatAuthor? author = null,
        string? displayBody = null, bool correction = false, Action<ChatAuthor>? refresh = null, Action<long>? copied = null)
    {
        using var work = Diagnostics?.Track();
        if (session.IsCancellationRequested || dictation is { Current: false })
        {
            if (clip != null) CancelSegment(clip, dictation);
            else Log.Info("message.canceled", $"source=Chat scan={scan} stage=queue reason=pause");
            return;
        }
        var ct = dictation?.Token ?? session;
        long serial = correction ? author!.Id : Interlocked.Increment(ref id);
        if (author != null && !correction)
        {
            (author.Id, author.At) = (serial, at);
            Log.ChatAccepted(serial, scan, author);
        }
        string capture = source == Source.Chat ? $" scan={scan}" :
            $" input={(dictation != null ? "microphone" : "cable")}{clip?.TraceIds}";
        string trace = $"msg={serial} source={source}{capture}";
        if (correction) trace += " revision=1";
        var stats = Diagnostics?[source];
        long prepareMs = Math.Max(0, Environment.TickCount64 - (clip?.LastSound ?? at));
        if (stats != null)
        {
            if (correction) Interlocked.Increment(ref stats.Revisions);
            else
            {
                Interlocked.Increment(ref stats.Messages);
                stats.Preparation.Add(prepareMs);
            }
        }
        int depth = Interlocked.Increment(ref pending);
        // Never queue speculative work ahead of a new callout.
        if (correction && depth > MaxParallel)
        {
            Interlocked.Decrement(ref pending);
            if (stats != null) Interlocked.Increment(ref stats.Deferred);
            Log.Info("correction.deferred", $"{trace} reason=queue_full pending={depth - 1}");
            return;
        }
        if (depth > 16)
        {
            Log.Warn("message.dropped", $"{trace} reason=queue_full pending={depth - 1}");
            Interlocked.Decrement(ref pending);
            Interlocked.Increment(ref overflow);
            if (stats != null) Interlocked.Increment(ref stats.Overflow);
            error("请求积压，已跳过一条消息");
            return;
        }
        bool held = false;
        var queued = Stopwatch.StartNew();
        string stage = "queue";
        long requestId = 0;
        string RequestField() => requestId > 0 ? $" request={requestId}" : "";
        try
        {
            if (Log.Detailed)
                Log.Debug("message.queued", $"{trace} pending={depth} ageMs={prepareMs}");
            await parallel.WaitAsync(ct);
            held = true;
            long wait = queued.ElapsedMilliseconds;
            stats?.Queue.Add(wait);
            if (author != null && !correction)
            {
                ChatLine? better;
                lock (author)
                {
                    author.Started = true;
                    better = author.Improved;
                }
                if (better != null)
                {
                    (body, displayBody) = (better.Body, better.DisplayBody);
                    if (stats != null) Interlocked.Increment(ref stats.Corrected);
                    Log.Info("correction.applied", $"{trace} stage=queue queueMs={wait}");
                }
            }
            dictation?.CheckCurrent();
            Interlocked.Exchange(ref queueMs, wait);
            if (clip != null)
            {
                stage = "asr";
                var asrRequest = NextRequest(trace);
                requestId = asrRequest.Id;
                Log.Info("asr.start", $"{asrRequest.Fields} audioMs={clip.DurationMs} queueMs={wait} prepareMs={prepareMs}");
                var timer = Stopwatch.StartNew();
                Interlocked.Increment(ref asrCalls);
                if (stats != null) Interlocked.Increment(ref stats.Asr);
                Interlocked.Add(ref audioMs, clip.DurationMs);
                var speech = services.Speech ?? throw new HubException("请先配置语音识别。");
                var hints = HintsFor(speech, dictation != null);
                Log.Info("asr.hints", $"{asrRequest.Fields} model={speech.DiagnosticModel} words={hints?.Vocabulary?.Count ?? 0} contextChars={hints?.Context?.Length ?? 0} vocabulary={speech.UsesWeightedHotwords}");
                body = await speech.RecognizeAsync(clip.Wav, ct, hints, asrRequest);
                long elapsed = timer.ElapsedMilliseconds;
                Interlocked.Exchange(ref asrMs, elapsed);
                stats?.AsrTime.Add(elapsed);
                Log.Info("asr.ok", $"{asrRequest.Fields} ms={elapsed} sourceChars={body.Length}",
                    body.Length <= 400 ? LogEntry.FormatContent(original: body) : "");
                dictation?.CheckCurrent();
                requestId = 0;
            }
            stage = "language";
            if (body.Length is 0 or > 400)
            {
                Interlocked.Increment(ref ignored);
                if (stats != null) Interlocked.Increment(ref stats.Ignored);
                Log.Info("message.ignored", $"{trace} reason={(body.Length == 0 ? "empty" : "too_long")} sourceChars={body.Length}");
                if (dictation != null) error("未识别到有效短句，未复制。");
                return;
            }
            if (dictation != null)
            {
                var corrected = CorrectDictation(body);
                if (corrected != body)
                {
                    body = corrected;
                    if (stats != null) Interlocked.Increment(ref stats.Corrected);
                    Log.Info("asr.corrected", trace, LogEntry.FormatContent(original: body));
                }
            }
            long languageStart = Stopwatch.GetTimestamp();
            var action = Language.ClassifyIncoming(body, source, Plan, out var reason, out int foreign, out int total);
            long languageMs = (long)Stopwatch.GetElapsedTime(languageStart).TotalMilliseconds;
            stats?.Language.Add(languageMs);
            Log.Info("language.decision", $"{trace} decision={action} reason={reason} foreign={foreign} total={total} ms={languageMs}");
            bool filtered = action == ActionKind.ShowOriginal && Plan.FilterOriginal(source);
            if (filtered || action == ActionKind.Ignore)
            {
                Interlocked.Increment(ref ignored);
                if (stats != null) Interlocked.Increment(ref stats.Ignored);
                if (filtered) Log.Info("message.ignored", $"{trace} reason=filtered");
                else Log.Info("message.ignored", $"{trace} reason={reason}", LogEntry.FormatContent(original: body));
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
            else if (dictation == null)
            {
                stage = services.Translation.Configured ? "translation" : "missing_key";
                (translation, route) = await IncomingAsync(body, source, trace, wait, correction, v => requestId = v);
                if (translation == null)
                {
                    if (stats != null) Interlocked.Increment(ref stats.Deferred);
                    return;
                }
            }
            else
            {
                stage = services.Translation.Configured ? "translation" : "missing_key";
                (translation, route) = await OutgoingAsync(body, trace, wait, dictation, v => requestId = v);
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
                long copying = Environment.TickCount64;
                copy = await dictation.CopyAsync(output);
                dictation.CheckCurrent();
                // Timestamp the temporary reply when the clipboard result is ready.
                at = Environment.TickCount64;
                stats?.Clipboard.Add(at - copying);
                string copyTrace = $"{trace} attempts={dictation.CopyAttempts} ms={at - copying}";
                if (copy == CopyResult.Copied)
                {
                    if (stats != null) Interlocked.Increment(ref stats.Copied);
                    Log.Info("clipboard.copied", copyTrace);
                }
                else Log.Warn("clipboard.skipped", $"{copyTrace} copy={copy}");
            }
            stage = "dispatch";
            var message = new Message(serial, at, source, speaker, original, output, clip?.LastSound)
            {
                ReadyAt = Environment.TickCount64,
                CaptureTrace = capture,
                Author = author,
                Channel = channel,
                TeamColor = teamColor,
                Copy = copy,
                JapaneseOutput = Plan.Japan && dictation != null,
                OriginalOnly = action == ActionKind.ShowOriginal,
                OriginalLanguage = originalLanguage,
                TranslationLanguage = outputLanguage
            };
            bool repaint = false;
            if (author != null)
            {
                bool superseded;
                lock (author)
                {
                    superseded = author.Revision != null;
                    if (!superseded)
                    {
                        if (correction) author.Revision = message;
                        repaint = author.Delivered;
                        author.Delivered = true;
                    }
                }
                if (superseded)
                {
                    Log.Info("translation.superseded", $"{trace} stage={stage} route={route} totalMs={queued.ElapsedMilliseconds}{RequestField()}");
                    return;
                }
            }
            if (repaint)
            {
                if (stats != null) Interlocked.Increment(ref stats.Corrected);
                Log.Info("caption.corrected", $"{trace} route={route} queueMs={wait} totalMs={queued.ElapsedMilliseconds} ageMs={Environment.TickCount64 - at}{RequestField()}",
                    Log.Detailed ? LogEntry.FormatContent(original, message.OriginalOnly ? null : output) : "");
                refresh?.Invoke(author!);
                return;
            }
            Interlocked.Increment(ref ready);
            if (stats != null)
            {
                Interlocked.Increment(ref stats.Ready);
                if (correction) Interlocked.Increment(ref stats.Corrected);
            }
            string readyContent = action == ActionKind.ShowOriginal
                ? LogEntry.FormatContent(original: body)
                : LogEntry.FormatContent(original: body, translation: translation);
            Log.Info("message.ready", $"{trace} route={route} queueMs={wait} totalMs={queued.ElapsedMilliseconds} prepareMs={prepareMs}{RequestField()}", readyContent);
            display(message);
            if (copy == CopyResult.Copied) copied?.Invoke(message.Id);
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested || dictation is { Current: false })
        {
            Interlocked.Increment(ref canceled);
            if (stats != null) Interlocked.Increment(ref stats.Canceled);
            string reason = dictation?.CancelReason ?? "pause";
            Log.Info("message.canceled", $"{trace} stage={stage} totalMs={queued.ElapsedMilliseconds} reason={reason}{RequestField()}");
        }
        catch (Exception ex)
        {
            if (stats != null)
            {
                if (stage == "asr") Interlocked.Increment(ref stats.AsrFailed);
                if (stage == "translation") Interlocked.Increment(ref stats.MtFailed);
                Interlocked.Increment(ref stats.Failed);
            }
            if (correction || author?.Revision != null)
            {
                Log.Error(correction ? "correction.failed" : "translation.superseded", ex,
                    $"{trace} stage={stage} totalMs={queued.ElapsedMilliseconds}{RequestField()}");
                return;
            }
            Log.Error("message.failed", ex, $"{trace} stage={stage} totalMs={queued.ElapsedMilliseconds}{RequestField()}");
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
