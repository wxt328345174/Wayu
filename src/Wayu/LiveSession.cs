using System.Diagnostics;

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

    internal void AcceptScan(ChatTracker tracker, int lines, IReadOnlyList<ChatLine> rows, long now,
        int? candidates = null, bool changed = true, int reused = 0)
    {
        Scans++;
        var fresh = tracker.Advance(rows, out var match);
        int added = fresh.Length;
        int eligible = rows.Count(row => row.Eligible);
        var snapshot = (lines, rows.Count, eligible);
        // Report changes immediately and periodically summarize identical OCR snapshots.
        bool report = Scans == 1 || added != 0 || snapshot != lastScan || now >= nextScanLog;
        if (report || Log.Detailed)
        {
            int broadcast = rows.Count(row => ChatParser.IsBroadcast(row.Channel));
            string fields = $"scan={Scans} ms={OcrMs} lines={lines} parsed={rows.Count} eligible={eligible} repeated={eligible - added} new={added}" +
                $" align={match.Kind} view={match.View} skip={match.Skipped} broadcast={broadcast} invalid={rows.Count - eligible - broadcast}";
            if (candidates is int boxes)
                fields += $" frame={frames} trigger={(changed ? "change" : "timer")} boxes={boxes} rejected={Math.Min(LocalOcr.MaxLines, boxes) - lines} reused={reused}";
            if (report)
            {
                Log.Info("ocr.scan", fields);
                lastScan = snapshot;
                nextScanLog = now + 5000;
            }
            else Log.Debug("ocr.scan", fields);
        }
        foreach (var line in fresh)
        {
            ChatRows++;
            // Resolve the label only after alignment, keeping senders distinct in the tracker.
            var chat = line.MatchesNickname(settings.ChatNickname) ? line with { Speaker = "我" } : line;
            _ = Translator.ChatAsync(chat, now, Scans);
        }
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
    internal Func<CaptureScreen, Region, SkiaSharp.SKBitmap> Capture { get; init; } = (screen, box) => screen.Copy(box);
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

    async Task ReadChatAsync(LocalOcr ocr, CancellationToken ct)
    {
        CaptureScreen? previous = null;
        var changes = new FrameChanges();
        var tracker = new ChatTracker();
        long lastRead = 0;
        while (!ct.IsCancellationRequested)
        {
            long now = Environment.TickCount64;
            try
            {
                var screen = FindScreen(settings.ChatDisplay);
                if (screen == null || screen.Resolve(settings) is not { } box)
                {
                    if (screen != null && state != "resolution_mismatch")
                        Log.Warn("capture.mismatch", $"screen={screen.Width}x{screen.Height} calibrated={settings.ScreenW}x{settings.ScreenH}");
                    State(screen == null ? "screen_missing" : "resolution_mismatch",
                        (screen == null ? "显示器已断开" : "请重新框选") + (ReadsVoice ? " · 语音运行中" : ""));
                    previous = null;
                    await Task.Delay(500, ct);
                    continue;
                }
                if (previous != screen)
                {
                    previous = screen;
                    changes = new();
                    tracker = new();
                    ocr.ClearCache();
                    Log.Info("capture.geometry", $"screen={screen.Width}x{screen.Height} calibrated={settings.ScreenW}x{settings.ScreenH} chat={box.X},{box.Y},{box.Width},{box.Height}");
                }
                using var image = Capture(screen, box);
                State("reading", ReadsVoice ? "文字与语音翻译中" : "文字翻译中");
                TrackFrame(image, now);
                bool changed = changes.Changed(image);
                if (changed || now - lastRead > 1800)
                {
                    lastRead = now;
                    try
                    {
                        var timer = Stopwatch.StartNew();
                        var lines = ocr.Read(image, ct, out int boxes, out int reused);
                        var rows = ChatParser.Parse(lines);
                        OcrMs = timer.ElapsedMilliseconds;
                        ct.ThrowIfCancellationRequested();
                        if (FindScreen(settings.ChatDisplay) != screen)
                        {
                            previous = null;
                            stale++;
                            Log.Info("ocr.stale", $"scan={++Scans} frame={frames} ms={OcrMs}");
                        }
                        else AcceptScan(tracker, lines.Length, rows, now, boxes, changed, reused);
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
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                if (now >= nextCaptureError)
                {
                    Log.Error("capture.failed", ex);
                    nextCaptureError = now + 5000;
                }
                State("retry", ReadsVoice ? "文字重试中 · 语音运行中" : "取图重试中");
            }
            await Task.Delay((int)Math.Max(20, 220 - (Environment.TickCount64 - now)), ct);
        }
    }
}
