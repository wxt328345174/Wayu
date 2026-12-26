using System.Diagnostics;
using Choice = Wayu.TranslationJobs.Choice;
using Entry = Wayu.TranslationMemory.Entry;

namespace Wayu;

public record Metrics(int Calls, int AudioMs, int Dropped, long LastAsrMs, long LastMtMs, long LastQueueMs);

public sealed partial class Translator
{
    readonly ModelServices services;
    readonly Action<Message> display;
    readonly Action<string> error;
    readonly CancellationToken session;

    public Translator(ModelServices services, Action<Message> display, Action<string> error, CancellationToken session)
    {
        this.services = services;
        this.display = display;
        this.error = error;
        this.session = session;
        jobs = new(Memory.Incoming, session, traffic, FetchIncomingAsync);
    }

    internal Action<string>? TransientWarning { get; set; }
    internal Action<Message>? ShowPending { get; set; }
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

    const int TeamAsrWaitMs = 2000;
    int replyDropped;
    long id, asrMs, mtMs, queueMs;
    int asrCalls, mtCalls, audioMs, failed, overflow, pending, ignored, canceled, ready;
    int Pending => Volatile.Read(ref pending);
    public Metrics Stats => new(asrCalls + mtCalls, audioMs, failed + overflow, asrMs, mtMs, queueMs);
    internal string Summary => $"asr={asrCalls} mt={mtCalls} ready={ready} ignored={ignored} failed={failed} overflow={overflow} canceled={canceled} pending={Pending} {IncomingSummary}";

    // Measure cancellation to actual slot release, including transports that
    // finish late. No registration for cache hits or followers of another call.
    sealed class CancellationWatch : IDisposable
    {
        readonly SessionDiagnostics.Timing timing;
        readonly CancellationTokenRegistration registration;
        long canceledAt;

        internal CancellationWatch(SessionDiagnostics.Timing timing, CancellationToken token)
        {
            this.timing = timing;
            registration = token.UnsafeRegister(static state =>
                Volatile.Write(ref ((CancellationWatch)state!).canceledAt, Stopwatch.GetTimestamp()), this);
        }

        public void Dispose()
        {
            bool canceled = registration.Token.IsCancellationRequested;
            registration.Dispose();
            if (!canceled) return;
            long at = Volatile.Read(ref canceledAt);
            timing.Add(at == 0 ? 0 : (long)Stopwatch.GetElapsedTime(at).TotalMilliseconds);
        }
    }

    CancellationWatch? TrackCancellation(Source source, CancellationToken token) =>
        Diagnostics != null && token.CanBeCanceled ? new(Diagnostics[source].CancelExit, token) : null;

    public Task ChatAsync(ChatLine line, long at, int scan = 0) => Plan.Japan || !line.Eligible ? Task.CompletedTask :
        RunAsync(Source.Chat, line.Speaker, line.Body, null, at, scan, channel: line.Channel, teamColor: line.ColorTeam,
            author: line.Author, displayBody: line.DisplayBody);

    internal Task CorrectChatAsync(ChatAuthor author, ChatLine line, int scan, Action<ChatAuthor>? refresh)
    {
        if (Plan.Japan || !line.Eligible || session.IsCancellationRequested) return Task.CompletedTask;
        CancellationTokenSource? wake = null;
        lock (author)
        {
            if (author.Improved != null || author.Id == 0) return Task.CompletedTask;
            author.Improved = line;
            if (!author.Started)
            {
                wake = author.QueueWait;
                if (wake == null) return Task.CompletedTask;
                author.QueueWait = null;
            }
        }
        // Interrupt only this occurrence's queue wait. The corrected body may
        // already be cached, even when all model permits are occupied.
        if (wake != null)
        {
            using (wake) wake.Cancel();
            return Task.CompletedTask;
        }
        return RunAsync(Source.Chat, line.Speaker, line.Body, null, author.At, scan,
            channel: line.Channel, teamColor: line.ColorTeam, author: author, displayBody: line.DisplayBody,
            correction: true, refresh: refresh);
    }

    public Task VoiceAsync(Clip clip) =>
        RunAsync(Source.Voice, "队友", "", clip, clip.Start);
    internal Task DictateAsync(Clip clip, DictationRequest request, Action<long>? copied = null) =>
        RunAsync(Source.Dictation, "我", "", clip, clip.Start, dictation: request, copied: copied);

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
        Interlocked.Increment(ref pending);
        bool held = false, admitted = true, speechJob = false, pendingShown = false;
        CancellationWatch? exit = null;
        long? soundEnd = clip?.LastSound;
        Message? pendingMessage = null;
        void ReleaseSlot()
        {
            if (!held) return;
            held = false;
            jobs.Scheduler.Release(jobs.Usage);
            exit?.Dispose();
        }
        long queued = Stopwatch.GetTimestamp();
        long Elapsed() => (long)Stopwatch.GetElapsedTime(queued).TotalMilliseconds;
        long wait = 0, requestId = 0;
        int requestSession = Log.Session;
        string stage = "queue";
        string RequestField() => requestId == 0 ? "" : $" request={requestId}" +
            (requestSession == Log.Session ? "" : $" requestSession={requestSession}");
        void Overflow(string? limit = null, bool timedOut = false)
        {
            admitted = false;
            string Full() => $"{trace} reason=queue_full pending={Pending - 1} limit={limit}" +
                $" freeSlots={ModelScheduler.MaxParallel - jobs.Scheduler.Active}";
            if (correction)
            {
                if (stats != null) Interlocked.Increment(ref stats.Deferred);
                Log.Info("correction.deferred", Full());
                return;
            }
            if (timedOut)
            {
                Log.Warn("message.dropped", $"{trace} stage=queue reason=timeout queueMs={wait}");
                Interlocked.Exchange(ref queueMs, wait);
                stats?.Queue.Add(wait);
            }
            else Log.Warn("message.dropped", Full());
            Interlocked.Increment(ref overflow);
            if (stats != null) Interlocked.Increment(ref stats.Overflow);
            error(timedOut ? "队友语音排队超时，已跳过一条" : "请求积压，已跳过一条消息");
        }
        try
        {
            // Completed chat hits and original-only messages never wait for a model
            // and can finish inline even when all outstanding work is occupied.
            if (source == Source.Voice && !(speechJob = jobs.TryReserveSpeech()))
            {
                Overflow("jobs");
                return;
            }
            if (Log.Detailed)
                Log.Debug("message.queued", $"{trace} pending={Pending} ageMs={prepareMs}");
            if (clip != null)
            {
                // Expire only queue time before team ASR. Capture timestamps
                // include endpoint detection and may use a different time base.
                try
                {
                    held = await jobs.Scheduler.WaitAsync(source, ct,
                        dictation == null ? TeamAsrWaitMs : Timeout.Infinite, jobs.Usage);
                }
                finally
                {
                    wait = Elapsed();
                    stats?.AsrQueue.Add(wait);
                }
                ct.ThrowIfCancellationRequested();
                if (dictation != null && !held)
                {
                    Interlocked.Increment(ref replyDropped);
                    Overflow("replies");
                    return;
                }
                if (dictation == null && (!held || wait >= TeamAsrWaitMs)) { Overflow(timedOut: true); return; }
                exit = TrackCancellation(source, ct);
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
                // Keep a press's slot through its own outgoing translation.
                // Team translations can join an incoming job and must release first.
                clip = null; // Do not keep audio while waiting for another speaker's translation.
                if (dictation == null) ReleaseSlot();
                ct.ThrowIfCancellationRequested();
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
            // Finalize the reading only when a cached value, shared job, or
            // actual request slot is available. Reclassify a queued correction.
            Choice choice = default;
            ActionKind action;
            string reason;
            int foreign, total;
            long languageStart, languageMs;
            var reading = correction ? null : author;
            long asrWait = wait;
            while (true)
            {
                languageStart = Stopwatch.GetTimestamp();
                action = Language.ClassifyIncoming(body, source, Plan, out reason, out foreign, out total);
                languageMs = (long)Stopwatch.GetElapsedTime(languageStart).TotalMilliseconds;
                ChatLine? better;
                if (action == ActionKind.Translate && dictation == null && services.Translation.Configured)
                {
                    stage = "queue";
                    bool transferSpeech = speechJob;
                    speechJob = false;
                    choice = await jobs.SelectAsync(body, source, trace, wait, correction, reading, transferSpeech, Log);
                    wait = choice.Wait;
                    better = choice.Replacement;
                }
                else better = TranslationJobs.StartReading(reading);
                if (better == null) break;
                reading = null;
                (body, displayBody) = (better.Body, better.DisplayBody);
                if (stats != null) Interlocked.Increment(ref stats.Corrected);
                Log.Info("correction.applied", $"{trace} stage=queue queueMs={wait}");
            }
            if (speechJob)
            {
                jobs.ReleaseSpeech();
                speechJob = false;
            }
            stats?.Language.Add(languageMs);
            if (Log.Writer != null) Log.Info("language.decision", $"{trace} decision={action} reason={reason} foreign={foreign} total={total} ms={languageMs}");
            bool filtered = action == ActionKind.ShowOriginal && total > 0 && Plan.FilterOriginal(source);
            if (filtered || action == ActionKind.Ignore)
            {
                Interlocked.Increment(ref ignored);
                if (stats != null) Interlocked.Increment(ref stats.Ignored);
                if (filtered) Log.Info("message.ignored", $"{trace} reason=filtered");
                else Log.Info("message.ignored", $"{trace} reason={reason}", LogEntry.FormatContent(original: body));
                if (dictation != null) error("未识别到有效短句，未复制。");
                return;
            }
            string translation;
            string route;
            void PublishPending()
            {
                if (ShowPending == null || source == Source.Chat) return;
                string presented = displayBody ?? body;
                var srcLang = CaptionText.OriginalLanguage(presented, source, Plan.Japan);
                var dstLang = dictation == null ? CaptionLanguage.Chinese :
                    Plan.Japan ? CaptionLanguage.Japanese : CaptionLanguage.Neutral;
                string formatted = CaptionText.Format(presented, srcLang);
                pendingMessage = new Message(serial, at, source, speaker, formatted, "", soundEnd)
                {
                    ReadyAt = Environment.TickCount64,
                    CaptureTrace = capture,
                    Author = author,
                    Channel = channel,
                    TeamColor = teamColor,
                    JapaneseOutput = Plan.Japan && dictation != null,
                    PendingTranslation = true,
                    OriginalLanguage = srcLang,
                    TranslationLanguage = dstLang
                };
                pendingShown = true;
                ShowPending(pendingMessage);
            }
            if (action == ActionKind.ShowOriginal)
            {
                ReleaseSlot();
                translation = body;
                route = "original";
            }
            else if (!services.Translation.Configured)
            {
                stage = "missing_key";
                throw new HubException("请在「模型配置」中设置翻译服务。", reason: "missing_key");
            }
            else if (dictation == null)
            {
                if (choice.Limit != null) { Overflow(choice.Limit); return; }
                stage = "translation";
                if (choice.Hit != null || choice.Job != null) stats?.TranslationQueue.Add(wait - asrWait);
                requestId = choice.Request;
                requestSession = choice.Hit?.Session ?? Log.Session;
                if (choice.Hit == null) PublishPending();
                var text = await ResolveIncomingAsync(choice, source, trace);
                if (text == null)
                {
                    if (stats != null) Interlocked.Increment(ref stats.Deferred);
                    return;
                }
                translation = text;
                route = choice.Route;
            }
            else
            {
                dictation.CheckCurrent();
                stats?.TranslationQueue.Add(0); // ASR and the outgoing translation use a single grant.
                Entry? hit;
                lock (Memory.Outgoing) hit = Memory.Outgoing.Get(body);
                if (hit != null)
                {
                    (requestId, requestSession) = (hit.Request, hit.Session);
                    translation = Cached(hit, source, trace, wait);
                    route = "cache";
                }
                else
                {
                    stage = "translation";
                    PublishPending();
                    var request = NextRequest(trace);
                    requestId = request.Id;
                    translation = await TranslateReplyAsync(body, request, wait, dictation);
                    route = "cloud";
                }
                ReleaseSlot();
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
                copy = action == ActionKind.ShowOriginal && TranslationPlan.ContainsCommand(body.Normalize(System.Text.NormalizationForm.FormKC))
                    ? CopyResult.Command : await dictation.CopyAsync(output);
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
            var message = new Message(serial, at, source, speaker, original, output, soundEnd)
            {
                ReadyAt = Environment.TickCount64,
                CaptureTrace = capture,
                Author = author,
                Channel = channel,
                TeamColor = teamColor,
                Copy = copy,
                JapaneseOutput = Plan.Japan && dictation != null && action == ActionKind.Translate,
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
                    Log.Info("translation.superseded", $"{trace} stage={stage} route={route} totalMs={Elapsed()}{RequestField()}");
                    return;
                }
            }
            if (repaint)
            {
                if (stats != null) Interlocked.Increment(ref stats.Corrected);
                Log.Info("caption.corrected", $"{trace} route={route} queueMs={wait} totalMs={Elapsed()} ageMs={Environment.TickCount64 - at}{RequestField()}",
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
            if (Log.Writer != null)
            {
                string readyContent = action == ActionKind.ShowOriginal
                    ? LogEntry.FormatContent(original: body)
                    : LogEntry.FormatContent(original: body, translation: translation);
                Log.Info("message.ready", $"{trace} route={route} queueMs={wait} totalMs={Elapsed()} prepareMs={prepareMs}{RequestField()}", readyContent);
            }
            display(message);
            if (copy == CopyResult.Copied) copied?.Invoke(message.Id);
        }
        catch (OperationCanceledException) when (session.IsCancellationRequested || dictation is { Current: false })
        {
            Interlocked.Increment(ref canceled);
            if (stats != null) Interlocked.Increment(ref stats.Canceled);
            string reason = dictation?.CancelReason ?? "pause";
            Log.Info("message.canceled", $"{trace} stage={stage} totalMs={Elapsed()} reason={reason}{RequestField()}");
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
                    $"{trace} stage={stage} totalMs={Elapsed()}{RequestField()}");
                return;
            }
            Log.Error("message.failed", ex, $"{trace} stage={stage} totalMs={Elapsed()}{RequestField()}");
            Interlocked.Increment(ref failed);
            if (source == Source.Voice && pendingShown && pendingMessage != null && !session.IsCancellationRequested)
            {
                ShowPending?.Invoke(pendingMessage with
                {
                    Translation = pendingMessage.Original,
                    OriginalOnly = true,
                    PendingTranslation = false,
                    TranslationLanguage = pendingMessage.OriginalLanguage
                });
            }
            if (!session.IsCancellationRequested && dictation is not { Current: false })
            {
                bool transient = ex is OperationCanceledException or
                    HubException { Status: 400, Reason: "data_inspection" or "invalid_audio" or "http_error" } or
                    HubException { Status: >= 500 and < 600 };
                var report = transient ? TransientWarning ?? error : error;
                report(ModelClient.Explain(ex));
            }
        }
        finally
        {
            ReleaseSlot();
            if (speechJob) jobs.ReleaseSpeech();
            if (admitted && stage != "queue")
            {
                Interlocked.Exchange(ref queueMs, wait);
                stats?.Queue.Add(wait);
            }
            Interlocked.Decrement(ref pending);
        }
    }
}
