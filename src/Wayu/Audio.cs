using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Wayu;

internal sealed record AudioChoice(string Id, string Label, bool Cable = false)
{
    // Use the adapter name as well as endpoint direction. A renamed physical mic must
    // never become eligible for continuous capture just because it is called "CABLE Output".
    internal static bool IsCable(string adapter) =>
        adapter.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) &&
        adapter.Contains("Cable", StringComparison.OrdinalIgnoreCase);

    public static List<AudioChoice> Devices()
    {
        List<AudioChoice> list = [];
        using var devices = new MMDeviceEnumerator();
        foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            using (device) list.Add(new(device.ID, device.FriendlyName, IsCable(device.DeviceFriendlyName)));
        return list;
    }

    public static string? Validate(Options options, IReadOnlyList<AudioChoice> devices)
    {
        if (options.DictationEnabled && !TalkKey.CanDictate(options))
            return "请选择与开麦键不同的中译英快捷键。";
        if (options.TeamVoiceEnabled && !devices.Any(d => d.Cable && d.Id.Length > 0 && d.Id == options.TeamInput))
            return "请安装 VB-CABLE，刷新设备并选择队友声道 CABLE Output。";
        if (options.SelfVoiceEnabled && !TalkKey.Valid(options.PushToTalk))
            return "请选择本人语音的开麦键。";
        if (!options.NeedsMicrophone) return null;
        if (options.Microphone == options.TeamInput ||
            !devices.Any(d => !d.Cable && d.Id.Length > 0 && d.Id == options.Microphone))
            return "请选择可用的独立麦克风。";
        return null;
    }
}

internal sealed record TalkKey(int Code, string Label)
{
    public const int Mouse4 = 0x05; // VK_XBUTTON1
    public const int Mouse5 = 0x06; // VK_XBUTTON2
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    public static bool Held(int key) => key != 0 && (GetAsyncKeyState(key) & 0x8000) != 0;
    public static bool Valid(int key) => key != 0 && Choices.Any(k => k.Code == key);
    public static bool CanDictate(Options config) => Valid(config.DictationKey) && config.DictationKey != config.PushToTalk;
    public string ShortLabel => Code switch { Mouse4 => "Mouse4", Mouse5 => "Mouse5", _ => Label };
    public static readonly TalkKey[] Choices = [
        new(0, "未设置"), new(Mouse4, "Mouse4 · 鼠标侧键 1"), new(Mouse5, "Mouse5 · 鼠标侧键 2"), new(4, "鼠标中键"),
        .. Enumerable.Range('A', 26).Select(c => new TalkKey(c, ((char)c).ToString())),
        .. Enumerable.Range(1, 12).Select(i => new TalkKey(0x6F + i, $"F{i}")),
        new(0xA2, "左 Ctrl"), new(0xA3, "右 Ctrl"), new(0xA4, "左 Alt"), new(0xA5, "右 Alt"),
        new(0x14, "Caps Lock"), new(0xC0, "反引号"), new(0x20, "空格")
    ];
    public static readonly TalkKey[] CaptionChoices = [
        .. Choices.Skip(1).OrderByDescending(k => k.Code is >= 0x70 and <= 0x7B)
            .Select(k => new TalkKey(k.Code, k.ShortLabel)),
        .. Enumerable.Range('0', 10).Select(c => new TalkKey(c, ((char)c).ToString())),
        new(9, "Tab")
    ];
}

internal enum Permit { Capture, Buffering, Released, TooShort, Invalid, TooLong, Gap }

// The two shortcuts share one microphone. Always wait for both keys to be up
// after startup, conflicts or a recording, so holding a key cannot retrigger.
internal sealed class MicrophoneKeys(Options config, Func<int, bool> held, SideButtonState? side = null,
    LogScope log = default, Func<long>? clock = null)
{
    internal const int MinTalkMs = 200;
    long Now => clock?.Invoke() ?? Environment.TickCount64;
    long talkStarted;
    bool armed, first = true, polling;
    SideButtonState.Press? press;
    public Source? Next()
    {
        bool talk = config.PushToTalk != 0 && held(config.PushToTalk);
        bool polled = config.DictationEnabled && held(config.DictationKey);
        var raw = config.DictationEnabled ? side?.Current : null;
        bool dictate = polled || raw != null;
        if (first)
        {
            first = false;
            if (dictate) log.Debug("hotkey.blocked", "source=Dictation reason=held");
        }
        if (!talk && !dictate) { armed = true; return null; }
        if (!armed) return null;
        armed = false;
        if (talk && dictate)
        {
            log.Debug("hotkey.blocked", "source=Dictation reason=conflict");
            return null;
        }
        if (talk)
        {
            if (!config.SelfVoiceEnabled) return null;
            // Count from key-down, including device startup. Keep the first syllable in memory.
            talkStarted = Now;
            return Source.Voice;
        }
        press = raw;
        polling = polled;
        log.Info("hotkey.down", $"source=Dictation raw={!polled}");
        return Source.Dictation;
    }

    public Permit Check(Source source)
    {
        if (source == Source.Voice)
        {
            bool down = held(config.PushToTalk);
            if (Now - talkStarted < MinTalkMs) return down ? Permit.Buffering : Permit.TooShort;
            return down ? Permit.Capture : Permit.Released;
        }
        if (config.PushToTalk != 0 && held(config.PushToTalk)) return Permit.Invalid;
        if (press != null)
        {
            var state = press.Check(Environment.TickCount);
            if (state != Permit.Capture) return state;
        }
        // Once Windows reports a held key, a release wins even if its matching
        // window message is still queued. Never switch to a newer raw press.
        if (held(config.DictationKey)) polling = true;
        else if (polling || press == null) return Permit.Released;
        return Permit.Capture;
    }
}

internal readonly record struct VoiceStats(int Packets, long ReceivedMs, long SilentMs, int VoicedFrames,
    int Segments, int Gaps, int Discarded, Permit? End)
{
    public string Fields => $"packets={Packets} receivedMs={ReceivedMs} silentMs={SilentMs} voicedFrames={VoicedFrames} segments={Segments} gaps={Gaps} discarded={Discarded}";
}

// Both polling and WASAPI callbacks check authorization. The first close is final for this recorder.
internal sealed class VoiceGate
{
    readonly Utterances phrases;
    readonly Func<Permit> permission;
    readonly bool onRelease;
    readonly long opened = Environment.TickCount64;
    readonly object sync = new();
    bool closed;
    Permit? endReason;
    long receivedSamples, silentSamples;
    int packets, segments, gaps, discarded;
    static readonly short[] Silence = new short[Utterances.Frame];

    public VoiceGate(IVoiceDetector detector, Action<Clip> emit, Func<Permit> permission, bool onRelease = false)
    {
        this.permission = permission;
        this.onRelease = onRelease;
        phrases = new(detector, clip =>
        {
            if (permission() is not (Permit.Capture or Permit.Released)) { discarded++; return; }
            segments++;
            emit(clip);
        }, onRelease);
    }

    // Snapshot counters under the gate lock. Format and log only on the polling worker.
    public VoiceStats Stats
    {
        get
        {
            lock (sync) return new(packets, receivedSamples / 16, silentSamples / 16,
                phrases.VoicedFrames, segments, gaps, discarded, endReason);
        }
    }

    void DropBuffer()
    {
        if (phrases.HasSpeech) discarded++;
        phrases.Discard();
    }

    public bool Poll()
    {
        lock (sync)
        {
            if (!Allowed()) return false;
            phrases.CheckPause(Environment.TickCount64);
            return true;
        }
    }

    // Both states may open the shared stream. Only a confirmed hold may submit audio.
    internal static bool CanRecord(Permit state) => state is Permit.Capture or Permit.Buffering;

    bool Allowed()
    {
        if (closed) return false;
        var state = permission();
        if (onRelease && Environment.TickCount64 - opened > Utterances.MaxPressMs)
            state = Permit.TooLong;
        if (CanRecord(state))
        {
            phrases.Gate(true);
            return true;
        }
        return Close(state);
    }

    bool Close(Permit state)
    {
        closed = true;
        endReason = state;
        if (state == Permit.Released) phrases.Gate(false);
        else DropBuffer();
        return false;
    }

    public void Samples(ReadOnlySpan<byte> data, AudioClientBufferFlags flags, long devicePosition, long qpc)
    {
        lock (sync)
        {
            if (!Allowed()) return;
            packets++;
            receivedSamples += data.Length / 2;
            if (onRelease && receivedSamples > Utterances.MaxPressMs * 16)
            {
                Close(Permit.TooLong);
                return;
            }
            if ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0)
            {
                gaps++;
                // Some devices flag their first packet. A later gap invalidates the whole reply.
                if (onRelease && packets > 1) { Close(Permit.Gap); return; }
                DropBuffer();
                phrases.Gate(true);
            }
            long end = Environment.TickCount64;
            if ((flags & AudioClientBufferFlags.Silent) == 0)
                phrases.Feed(MemoryMarshal.Cast<byte, short>(data), end);
            else
            {
                silentSamples += data.Length / 2;
                for (int remaining = data.Length / 2; remaining > 0;)
                {
                    int n = Math.Min(remaining, Silence.Length);
                    remaining -= n;
                    phrases.Feed(Silence.AsSpan(0, n), end - remaining / 16);
                }
            }
        }
    }

    public void Discard()
    {
        lock (sync)
        {
            closed = true;
            DropBuffer();
        }
    }
}

internal sealed class AudioLane(bool own, Options config, IVoiceDetector detector, Action<Clip, DictationRequest?> emit,
    Action<string> warn, LogScope log, IReplyClipboard clipboard, Action? dictationStarted = null,
    Func<SideButtonListener?>? listen = null, Action<bool>? recording = null)
{
    string Input => own ? "microphone" : "cable";

    internal static string EndReason(Permit? state) => state switch
    {
        Permit.Released => "released", Permit.TooShort => "too_short",
        Permit.Invalid => "invalid",
        Permit.TooLong => "too_long", Permit.Gap => "gap", _ => "error"
    };

    public async Task RunAsync(CancellationToken ct)
    {
        if (own && config.DictationEnabled && !TalkKey.CanDictate(config))
            throw new InvalidOperationException();
        if (own && !config.DictationEnabled && (!config.SelfVoiceEnabled || !TalkKey.Valid(config.PushToTalk))) return;
        using var side = own && config.DictationEnabled && config.DictationKey is TalkKey.Mouse4 or TalkKey.Mouse5
            ? listen?.Invoke() : null;
        var keys = own ? new MicrophoneKeys(config, TalkKey.Held, side?.Button, log) : null;
        if (own && config.DictationEnabled)
            log.Debug("hotkey.ready", $"source=Dictation raw={side != null}");
        using var presses = own && config.DictationEnabled ? new DictationPresses(clipboard, ct) : null;
        while (!ct.IsCancellationRequested)
        {
            var input = keys == null ? Source.Voice : keys.Next();
            if (input == null) { await Task.Delay(10, ct); continue; }
            try
            {
                var request = input == Source.Dictation ? presses!.Begin() : null;
                if (request != null) dictationStarted?.Invoke();
                await RecordAsync(ct, keys, request);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.Error("audio.failed", ex, $"input={Input} source={input}");
                warn(own ? "麦克风不可用，请检查设备和录音权限。" : "队友声道不可用，请检查 VB-CABLE 和录音权限。");
                await Task.Delay(3000, ct);
            }
        }
    }

    async Task RecordAsync(CancellationToken ct, MicrophoneKeys? keys, DictationRequest? request)
    {
        bool stopped = false;
        var source = request == null ? Source.Voice : Source.Dictation;
        string trace = $"input={Input} source={source}";
        Permit Permission() => Volatile.Read(ref stopped) || ct.IsCancellationRequested
            ? Permit.Invalid : keys?.Check(source) ?? Permit.Capture;

        bool CanStart()
        {
            var state = Permission();
            if (VoiceGate.CanRecord(state)) return true;
            log.Info("audio.skipped", $"{trace} reason={EndReason(state)}");
            return false;
        }

        if (!CanStart()) return;
        string id = own ? config.Microphone : config.TeamInput;
        if (string.IsNullOrEmpty(id) || (own && id == config.TeamInput)) throw new InvalidOperationException();
        using var devices = new MMDeviceEnumerator();
        using var endpoint = devices.GetDevice(id);
        if (endpoint.DataFlow != DataFlow.Capture || endpoint.State != DeviceState.Active ||
            AudioChoice.IsCable(endpoint.DeviceFriendlyName) == own) throw new InvalidOperationException();

        // Only open the selected endpoint in shared mode.
        long started = Environment.TickCount64;
        await using var recorder = await new WasapiRecorderBuilder().WithDevice(endpoint).WithSharedMode().WithBufferLength(30)
            .WithFormat(new WaveFormat(16000, 16, 1)).BuildAsync();
        if (recorder.WaveFormat is not { SampleRate: 16000, BitsPerSample: 16, Channels: 1 })
            throw new NotSupportedException();
        if (!CanStart()) return;
        var gate = new VoiceGate(detector, clip => emit(clip, request), Permission, onRelease: request != null);
        recorder.RecordingStopped += (_, _) => Volatile.Write(ref stopped, true);
        recorder.DataAvailable += gate.Samples;
        try
        {
            recorder.StartRecording();
            log.Info("audio.open", $"{trace} ms={Environment.TickCount64 - started}");
            if (request != null) recording?.Invoke(true);
            long nextReport = Environment.TickCount64 + 5000;
            while (gate.Poll())
            {
                if (log.Detailed && Environment.TickCount64 >= nextReport)
                {
                    log.Debug("audio.stats", $"{trace} {gate.Stats.Fields}");
                    nextReport = Environment.TickCount64 + 5000;
                }
                await Task.Delay(own ? 10 : 40, ct);
            }
            if (Volatile.Read(ref stopped)) throw new InvalidOperationException();
        }
        finally
        {
            gate.Discard();
            if (request != null) recording?.Invoke(false);
            recorder.DataAvailable -= gate.Samples;
            var stats = gate.Stats;
            string reason = ct.IsCancellationRequested ? "canceled" : Volatile.Read(ref stopped) ? "device" :
                EndReason(stats.End);
            try { if (recorder.CaptureState == CaptureState.Capturing) recorder.StopRecording(); }
            finally { log.Info("audio.close", $"{trace} reason={reason} {stats.Fields}"); }
            if (request is { Current: true } && stats.Segments == 0)
                warn(stats.End switch
                {
                    Permit.TooLong => "单次中译英限 15 秒，请松开后分句重说。",
                    Permit.Gap => "麦克风录音中断，未复制，请重说。",
                    Permit.Released => "未检测到人声，未复制。",
                    _ => "中译英已取消，未复制。"
                });
        }
    }
}
