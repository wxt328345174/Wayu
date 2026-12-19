using System.Diagnostics;
using Windows.Security.Authorization.AppCapabilityAccess;

namespace Wayu;

public sealed class LiveSession(Options settings, ModelServices services, Action<Message> show,
    Action<string> status, Action<string> warn, CancellationToken stop)
{
    public Translator Translator { get; } = new(services, show, warn, stop) { EnglishPrompt = settings.EnglishPrompt };
    internal LogScope Log { get => Translator.Log; init => Translator.Log = value; }
    public long OcrMs { get; private set; }
    public int Scans { get; private set; }
    public int ChatRows { get; private set; }
    readonly long started = Environment.TickCount64;
    int frames, stale, rendered, outside, duplicates;
    bool black;
    int segments;
    public int VoiceSegments => Volatile.Read(ref segments);
    long nextScanLog, nextCaptureError, nextBlackLog, nextOcrError;
    (int Lines, int Parsed, int Eligible) lastScan;
    string state = "";
    void State(string code, string value)
    {
        if (code == state) return;
        state = code;
        Log.Info("capture.state", $"state={code}");
        status(value);
    }

    internal void TrackFrame(SkiaSharp.SKBitmap image, long now)
    {
        frames++;
        var pixels = image.GetPixelSpan();
        bool blank = true;
        for (int i = 0; i + 2 < pixels.Length; i += 4 * 17)
            if (pixels[i] > 10 || pixels[i + 1] > 10 || pixels[i + 2] > 10) { blank = false; break; }
        if (blank && (!black || now >= nextBlackLog))
        {
            Log.Warn("capture.black", $"frame={frames}");
            nextBlackLog = now + 5000;
        }
        else if (!blank && black) Log.Info("capture.recovered", $"frame={frames}");
        black = blank;
    }

    sealed record PendingChat(ChatMatchKey Key, int Lines, int Eligible, IReadOnlyList<ChatLine> Rows,
        int Candidates, int Reused, int Colored, int Inferred, int Rejected, long At);

    void LogScan(int lines, IReadOnlyList<ChatLine> rows, long now, ChatTracker.Alignment match, int added,
        int? candidates, bool changed, int reused, int colored, int? inferred, int? rejected, bool updateLastScan)
    {
        int eligible = 0, broadcast = 0, system = 0, party = 0;
        foreach (var row in rows)
        {
            if (row.Eligible) eligible++;
            switch (ChatLine.NormalizeChannel(row.Channel))
            {
                case "广播": broadcast++; break;
                case "系统": system++; break;
                case "群组": party++; break;
            }
        }
        var snapshot = (lines, rows.Count, eligible);
        // Report changes immediately and periodically summarize identical OCR snapshots.
        bool report = Scans == 1 || added != 0 || snapshot != lastScan || now >= nextScanLog;
        if (report || Log.Detailed)
        {
            string fields = $"scan={Scans} ms={OcrMs} lines={lines} parsed={rows.Count} eligible={eligible} suppressed={eligible - added} new={added}" +
                $" align={match.Kind} matched={match.Matched} retained={match.Retained} history={match.History} recent={match.Recent} registered={match.Registered} broadcast={broadcast} system={system} party={party} invalid={rows.Count - eligible - broadcast - system - party}";
            if (candidates is int boxes)
                fields += $" frame={frames} trigger={(changed ? "change" : "timer")} boxes={boxes} rejected={rejected ?? (Math.Min(LocalOcr.MaxLines, boxes) - lines)} reused={reused} colored={colored} inferred={inferred ?? (Math.Min(LocalOcr.MaxLines, boxes) - reused - colored)}";
            if (report)
            {
                Log.Info("ocr.scan", fields);
                if (updateLastScan) lastScan = snapshot;
                nextScanLog = now + 5000;
            }
            else Log.Debug("ocr.scan", fields);
        }
    }

    void DispatchRows(ChatLine[] fresh, long at)
    {
        foreach (var line in fresh)
        {
            ChatRows++;
            // Display the same local identity the tracker used without changing the parsed row.
            var chat = line.IsSelf(settings.ChatNickname) ? line with { Speaker = "我" } : line;
            _ = Translator.ChatAsync(chat, at, Scans);
        }
    }

    internal void AcceptScan(ChatTracker tracker, int lines, IReadOnlyList<ChatLine> rows, long now,
        int? candidates = null, bool changed = true, int reused = 0, int colored = 0,
        int? inferred = null, int? rejected = null)
    {
        var plan = tracker.Evaluate(rows, settings.ChatNickname);
        AcceptScan(tracker, in plan, lines, rows, now, candidates, changed, reused, colored, inferred, rejected);
    }

    void AcceptScan(ChatTracker tracker, in ChatTracker.ScanPlan plan, int lines, IReadOnlyList<ChatLine> rows, long now,
        int? candidates = null, bool changed = true, int reused = 0, int colored = 0,
        int? inferred = null, int? rejected = null)
    {
        Scans++;
        var fresh = tracker.Commit(in plan, out var match);
        LogScan(lines, rows, now, match, fresh.Length, candidates, changed, reused, colored, inferred, rejected, updateLastScan: true);
        DispatchRows(fresh, now);
    }

    void HoldPendingScan(int lines, IReadOnlyList<ChatLine> rows, long now, ChatTracker.Alignment preview,
        int candidates, bool changed, int reused, int colored, int inferred, int rejected)
    {
        Scans++;
        LogScan(lines, rows, now, preview, 0, candidates, changed, reused, colored, inferred, rejected, updateLastScan: false);
    }

    void CommitPending(ChatTracker tracker, ref PendingChat? pending, long now)
    {
        if (pending is not { } candidate) return;
        pending = null;
        var fresh = tracker.Advance(candidate.Rows, candidate.At, out var match, settings.ChatNickname);
        LogScan(candidate.Lines, candidate.Rows, now, match, fresh.Length,
            candidate.Candidates, changed: false, candidate.Reused, candidate.Colored,
            candidate.Inferred, candidate.Rejected, updateLastScan: true);
        DispatchRows(fresh, candidate.At);
    }

    internal void CaptionRendered(Message message, int slot, bool overlay, bool duplicate = false)
    {
        if (slot < 0) outside++;
        else if (duplicate) duplicates++;
        else rendered++;
        Log.Info("caption.render", $"msg={message.Id} source={message.Source} slot={slot} latencyMs={Environment.TickCount64 - (message.SoundEnd ?? message.At)} overlay={overlay} duplicate={duplicate} self={message.FromSelf}");
    }

    internal void LogStop()
    {
        var metrics = Translator.Stats;
        Log.Info("session.stop", $"scans={Scans} chat={ChatRows} voice={VoiceSegments} requests={metrics.Calls} audioMs={metrics.AudioMs} dropped={metrics.Dropped}" +
            $" durationMs={Environment.TickCount64 - started} frames={frames} stale={stale} rendered={rendered} outside={outside} duplicates={duplicates} {Translator.Summary}");
    }

    internal bool ReadsChat => settings.TextEnabled;
    internal bool ReadsCable => settings.TeamVoiceEnabled;
    internal bool ReadsMicrophone => settings.NeedsMicrophone;
    internal bool ReadsVoice => ReadsCable || ReadsMicrophone;
    internal IReplyClipboard ReplyClipboard { get; init; } = new WindowsReplyClipboard(0);
    internal Action? DictationStarted { get; init; }
    internal Func<SideButtonListener?>? ListenForSideButton { get; init; }
    internal Action<bool>? DictationRecording { get; init; }
    internal Func<AudioLane, CancellationToken, Task> RunAudio { get; init; } = (lane, token) => lane.RunAsync(token);
    internal Func<string, CaptureScreen?> FindScreen { get; init; } = CaptureScreen.Find;
    internal Func<Task<AppCapabilityAccessStatus>> RequestBorderless { get; init; } = WgcCapture.RequestBorderlessAsync;
    internal Func<CaptureScreen, Region, bool, ICaptureFeed> OpenCapture { get; init; } =
        (screen, box, borderless) => new WgcCapture(screen, box, borderless);
    internal Func<LocalOcr> CreateOcr { get; init; } = () => new LocalOcr();

    public async Task RunAsync()
    {
        State("loading", "正在加载本地模块");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var ct = lifetime.Token;
        using var model = LoadVoice();
        using var ocr = LoadOcr();
        Log.Info("session.loaded", $"ocr={ocr != null} vad={model != null} ms={Environment.TickCount64 - started}");
        var tasks = new List<Task>();
        if (model != null)
        {
            void Submit(Clip clip, bool own, DictationRequest? request)
            {
                if (ct.IsCancellationRequested) return;
                Interlocked.Increment(ref segments);
                _ = Task.Run(() => request == null ? Translator.VoiceAsync(clip, own) : Translator.DictateAsync(clip, request), ct);
            }
            if (ocr == null) State("listening", ReadsCable ? "语音翻译中" : "等待按键");
            AudioLane Lane(bool own) => new(own, settings, model.CreateDetector(),
                (clip, request) => Submit(clip, own, request), warn, Log, ReplyClipboard, DictationStarted,
                ListenForSideButton, DictationRecording);
            if (ReadsCable) tasks.Add(RunAudio(Lane(false), ct));
            if (ReadsMicrophone) tasks.Add(RunAudio(Lane(true), ct));
        }
        if (ocr != null) tasks.Add(ReadChatAsync(ocr, ct));
        if (tasks.Count == 0) return;
        // Join the capture workers before disposing either inference session.
        await Task.WhenAny(tasks);
        await lifetime.CancelAsync();
        await Task.WhenAll(tasks);
    }

    SileroModel? LoadVoice()
    {
        if (!ReadsVoice) return null;
        try { return new SileroModel(); }
        catch (Exception ex)
        {
            Log.Error("vad.load_failed", ex);
            throw;
        }
    }

    LocalOcr? LoadOcr()
    {
        if (!ReadsChat) return null;
        try { return CreateOcr(); }
        catch (Exception ex)
        {
            Log.Error("ocr.load_failed", ex);
            if (!ReadsVoice) throw;
            warn("本地文字模型加载失败，语音仍可使用。");
            return null;
        }
    }

    internal async Task<bool> AllowBorderlessAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            return await RequestBorderless().WaitAsync(ct) == AppCapabilityAccessStatus.Allowed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return false; } // Optional permission, independent of capture access.
    }

    async Task ReadChatAsync(LocalOcr ocr, CancellationToken ct)
    {
        (CaptureScreen Screen, Region Box)? geometry = null;
        ICaptureFeed? feed = null;
        bool? borderless = null;
        long openedAt = 0;
        bool gotFrame = false;
        var changes = new FrameChanges();
        var tracker = new ChatTracker();
        long lastRead = 0;
        PendingChat? pending = null;

        void CloseCapture()
        {
            pending = null;
            var old = feed;
            feed = null;
            try { old?.Dispose(); }
            catch (Exception ex) { Log.Error("capture.close_failed", ex); }
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                long now = Environment.TickCount64;
                int interval = 220;
                try
                {
                    var screen = FindScreen(settings.ChatDisplay);
                    if (screen == null || screen.Resolve(settings) is not { } box)
                    {
                        CloseCapture();
                        geometry = null;
                        if (screen != null && state != "resolution_mismatch")
                            Log.Warn("capture.mismatch", $"screen={screen.Width}x{screen.Height} calibrated={settings.ScreenW}x{settings.ScreenH}");
                        State(screen == null ? "screen_missing" : "resolution_mismatch",
                            (screen == null ? "显示器已断开" : "请重新框选") + (ReadsVoice ? " · 语音运行中" : ""));
                        interval = 500;
                        continue;
                    }

                    if (geometry != (screen, box))
                    {
                        CloseCapture();
                        geometry = (screen, box);
                        Log.Info("capture.geometry", $"screen={screen.Width}x{screen.Height} calibrated={settings.ScreenW}x{settings.ScreenH} chat={box.X},{box.Y},{box.Width},{box.Height}");
                    }

                    if (feed == null)
                    {
                        // Ask once per translation session, never on every device recovery.
                        borderless ??= await AllowBorderlessAsync(ct);
                        ct.ThrowIfCancellationRequested();
                        feed = OpenCapture(screen, box, borderless.Value);
                        if (feed is WgcCapture wgc)
                            Log.Info(wgc.BorderlessRequested ? "capture.borderless_requested" : "capture.system_border");
                        openedAt = Environment.TickCount64;
                        gotFrame = false;
                        changes = new();
                        ocr.ClearCache();
                        lastRead = 0;
                    }

                    using var image = feed.Read();
                    if (image == null)
                    {
                        // WGC can go quiet on an unchanged display; confirm a pending tail
                        // after one polling cycle without needing another frame or OCR scan.
                        if (pending != null && now - pending.At >= 180)
                            CommitPending(tracker, ref pending, now);
                        // WGC can go quiet on an unchanged display; do not turn that into a
                        // blank frame. Only a newly opened session has a first-frame deadline.
                        if (!gotFrame && now - openedAt >= 5000)
                            throw new CaptureUnavailableException("no_first_frame");
                        continue;
                    }

                    gotFrame = true;
                    State("reading", ReadsVoice ? "文字与语音翻译中" : "文字翻译中");
                    TrackFrame(image, now);
                    bool changed = changes.Changed(image);
                    if (changed || now - lastRead > 1800)
                    {
                        lastRead = now;
                        try
                        {
                            var timer = Stopwatch.StartNew();
                            var scan = ocr.ReadDetailed(image, ct);
                            var rows = ChatParser.Parse(scan.Rows);
                            OcrMs = timer.ElapsedMilliseconds;
                            ct.ThrowIfCancellationRequested();
                            if (FindScreen(settings.ChatDisplay) != screen)
                            {
                                CloseCapture();
                                geometry = null;
                                stale++;
                                Log.Info("ocr.stale", $"scan={++Scans} frame={frames} ms={OcrMs}");
                            }
                            else
                            {
                                int lines = scan.Rows.Count(row => row.Text.Length != 0);
                                int eligible = 0;
                                foreach (var row in rows)
                                    if (row.Eligible) eligible++;
                                var plan = tracker.Evaluate(rows, settings.ChatNickname);
                                if (!plan.EmitTail)
                                {
                                    pending = null;
                                    AcceptScan(tracker, in plan, lines, rows, now,
                                        scan.Candidates, changed, scan.Reused, scan.Filtered, scan.Inferred, scan.Rejected);
                                }
                                else if (pending != null && ChatTracker.SameCandidate(pending.Key, plan.Keys[^1]))
                                {
                                    if (eligible > pending.Eligible)
                                    {
                                        CommitPending(tracker, ref pending, now);
                                        AcceptScan(tracker, lines, rows, now,
                                            scan.Candidates, changed, scan.Reused, scan.Filtered, scan.Inferred, scan.Rejected);
                                    }
                                    else
                                    {
                                        pending = null;
                                        AcceptScan(tracker, in plan, lines, rows, now,
                                            scan.Candidates, changed, scan.Reused, scan.Filtered, scan.Inferred, scan.Rejected);
                                    }
                                }
                                else
                                {
                                    pending = new(plan.Keys[^1], lines, eligible, rows, scan.Candidates, scan.Reused, scan.Filtered, scan.Inferred, scan.Rejected, now);
                                    HoldPendingScan(lines, rows, now, tracker.PreviewPending(in plan),
                                        scan.Candidates, changed, scan.Reused, scan.Filtered, scan.Inferred, scan.Rejected);
                                }
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            if (now >= nextOcrError)
                            {
                                Log.Error("ocr.failed", ex);
                                nextOcrError = now + 5000;
                                warn("文字识别失败，请检查聊天区域。");
                            }
                        }
                    }
                    else if (pending != null && now - pending.At >= 180)
                    {
                        CommitPending(tracker, ref pending, now);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    CloseCapture();
                    if (now >= nextCaptureError)
                    {
                        Log.Error("capture.failed", ex);
                        nextCaptureError = now + 5000;
                    }
                    State("retry", ReadsVoice ? "Windows 图形采集不可用，正在重试 · 语音运行中" :
                        "Windows 图形采集不可用，正在重试");
                    interval = 1000;
                }
                finally
                {
                    if (!ct.IsCancellationRequested)
                        await Task.Delay((int)Math.Max(20, interval - (Environment.TickCount64 - now)), ct);
                }
            }
        }
        finally { CloseCapture(); }
    }
}
