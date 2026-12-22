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

    public static void OpenSoundRecordingSettings() =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("control.exe", "mmsys.cpl,,1")
        {
            UseShellExecute = true
        });

    public static void OpenMicrophonePrivacySettings() =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:privacy-microphone")
        {
            UseShellExecute = true
        });

    public static string? Validate(Options options, IReadOnlyList<AudioChoice> devices)
    {
        if (options.DictationEnabled && !TalkKey.CanDictate(options))
            return $"请选择有效的{options.DictationLabel}快捷键。";
        if (options.TeamVoiceEnabled && !devices.Any(d => d.Cable && d.Id.Length > 0 && d.Id == options.TeamInput))
            return "请安装 VB-CABLE，刷新设备并选择队友声道 CABLE Output。";
        if (!options.NeedsMicrophone) return null;
        if (options.Microphone == options.TeamInput ||
            !devices.Any(d => !d.Cable && d.Id.Length > 0 && d.Id == options.Microphone))
            return "请选择可用的独立麦克风。";
        return null;
    }
}

internal enum TeamListenState
{
    Unknown,
    Ok,
    MicrophoneAccessDenied,
    CableRenderMissing,
    DefaultRenderIsCable,
    EndpointMuted,
    ListenDisabled,
    TargetIsCable,
    TargetUnavailable,
    TargetDiffersFromMicrophone,
    MicrophoneUnavailable
}

internal readonly record struct PlaybackEndpoint(
    string Id,
    string Label,
    bool Cable,
    string Adapter = "",
    bool Muted = false,
    float Volume = 1f);

internal readonly record struct TeamListenSnapshot(
    bool Known,
    bool ListenEnabled,
    string ListenTargetId,
    IReadOnlyList<PlaybackEndpoint> ActiveRenderDevices,
    PlaybackEndpoint? DefaultRender,
    PlaybackEndpoint? DefaultComm,
    string MicrophoneAdapter = "",
    bool MicrophoneAccessAllowed = true,
    bool TeamCaptureMuted = false,
    float TeamCaptureVolume = 1f,
    bool MicrophoneAvailable = false,
    bool MicrophoneMuted = false,
    float MicrophoneVolume = 1f);

internal sealed record TeamListenReport(
    TeamListenState State,
    string Badge,
    string Title,
    string Guide,
    string Summary,
    string? LogReason)
{
    public bool Passed => State == TeamListenState.Ok;
    public bool IsWarning => State is not (TeamListenState.Unknown or TeamListenState.Ok);
}

internal static class TeamListenCheck
{
    const float MinVolume = 0.01f;
    static readonly Guid ListenPropertySet = new("24dbb0fc-9311-4b3d-9cf0-18ff155639d4");
    static readonly PropertyKey ListenEnabledKey = new(ListenPropertySet, 1);
    static readonly PropertyKey ListenTargetKey = new(ListenPropertySet, 0);

    const string SetupSteps =
        "1. 安装 VB-CABLE 并重启电脑；\n" +
        "2. 游戏里只把「语音聊天输出」改为 CABLE Input（游戏音效留在耳机）；\n" +
        "3. 点右上角「打开声音设置」，在「录制」页双击 CABLE Output →「侦听」→ 勾选「侦听此设备」并选你的耳机 → 点「应用」，再回来点「检测」。";

    static bool IsMutedOrSilent(bool muted, float volume) => muted || volume < MinVolume;

    public static TeamListenReport Evaluate(
        string teamInputId,
        bool teamInputAvailable,
        TeamListenSnapshot snapshot,
        bool checkTeam = true,
        bool checkMicrophone = false)
    {
        if (snapshot.Known && !snapshot.MicrophoneAccessAllowed)
            return new(
                TeamListenState.MicrophoneAccessDenied,
                "无权限",
                "Windows 禁止桌面应用访问麦克风（队友语音和麦克风都会静默无声）",
                "1. 点下方「打开麦克风权限」进入 Windows 隐私设置\n" +
                "2. 开启「麦克风访问权限」「允许应用访问你的麦克风」以及「允许桌面应用访问你的麦克风」\n" +
                "3. 回到瓦语点「检测」确认",
                "检测未通过：Windows 麦克风隐私权限未开启。",
                "mic_access_denied");

        if (!checkTeam && !checkMicrophone)
            return new(
                TeamListenState.Unknown,
                "待配置",
                "尚未启用语音功能或选择设备",
                "请在主页启用「队友语音」或按键翻译，或在上方选择对应设备后再点「检测」。",
                "检测未通过：尚未启用语音功能或选择设备。",
                null);

        string? targetText = null;
        if (checkTeam)
        {
            if (!teamInputAvailable || string.IsNullOrEmpty(teamInputId))
                return new(
                    TeamListenState.Unknown,
                    "待配置",
                    "尚未选择可用的 CABLE Output",
                    SetupSteps,
                    "检测未通过：尚未选择可用的 CABLE Output。",
                    null);

            if (!snapshot.Known)
                return new(
                    TeamListenState.Unknown,
                    "待确认",
                    "暂时无法读取 Windows 侦听状态",
                    SetupSteps + "\n如果已经能听到队友原声，或使用 Voicemeeter 等软件转发，可以忽略。",
                    "检测未通过：暂时无法读取 Windows 侦听状态。",
                    null);

            var cableRenders = snapshot.ActiveRenderDevices.Where(d => d.Cable).ToList();
            if (cableRenders.Count == 0)
                return new(
                    TeamListenState.CableRenderMissing,
                    "需修复",
                    "未检测到启用的 CABLE Input 播放设备",
                    "这会导致游戏里无法选择 CABLE Input 或队友语音无声：\n" +
                    "1. 点右上角「打开声音设置」→ 切到「播放」页\n" +
                    "2. 在空白处右击勾选「显示禁用的设备」，右击 CABLE Input 选择「启用」\n" +
                    "3. 回到瓦语点「检测」确认",
                    "检测未通过：CABLE Input 播放端被禁用或缺失。",
                    "cable_render_missing");

            if (snapshot.DefaultRender?.Cable == true || snapshot.DefaultComm?.Cable == true)
                return new(
                    TeamListenState.DefaultRenderIsCable,
                    "需修复",
                    "Windows 默认播放设备被 CABLE Input 抢占",
                    "这会导致听不到声音、回环，或把游戏音效混入翻译：\n" +
                    "1. 点右上角「打开声音设置」→ 切到「播放」页\n" +
                    "2. 右击你的耳机 → 设为「默认设备」和「默认通信设备」（只留游戏语音输出选 CABLE Input）\n" +
                    "3. 回到瓦语点「检测」确认",
                    "检测未通过：Windows 默认播放设备当前是 CABLE Input。",
                    "default_render_cable");

            if (IsMutedOrSilent(snapshot.TeamCaptureMuted, snapshot.TeamCaptureVolume))
                return new(
                    TeamListenState.EndpointMuted,
                    "已静音",
                    "队友声道 CABLE Output 当前已静音或音量为 0",
                    "1. 点右上角「打开声音设置」（进入「录制」页）\n" +
                    "2. 双击 CABLE Output → 切到「级别」，取消静音并调高音量（建议 100）→ 点「应用」\n" +
                    "3. 回到瓦语点「检测」确认",
                    "检测未通过：CABLE Output 已静音或音量为 0。",
                    "audio_muted");

            if (cableRenders.All(d => IsMutedOrSilent(d.Muted, d.Volume)))
                return new(
                    TeamListenState.EndpointMuted,
                    "已静音",
                    "虚拟播放端 CABLE Input 当前已静音或音量为 0",
                    "1. 点右上角「打开声音设置」→ 切到「播放」页\n" +
                    "2. 双击 CABLE Input → 切到「级别」，取消静音并调高音量（建议 100）→ 点「应用」\n" +
                    "3. 回到瓦语点「检测」确认",
                    "检测未通过：CABLE Input 已静音或音量为 0。",
                    "audio_muted");

            if (!snapshot.ListenEnabled)
                return new(
                    TeamListenState.ListenDisabled,
                    "需配置",
                    "未开启 Windows「侦听此设备」，能翻译但会听不到队友原声",
                    "1. 点右上角「打开声音设置」（进入「录制」页）\n" +
                    "2. 双击 CABLE Output → 切到「侦听」→ 勾选「侦听此设备」→ 选择你的耳机 → 点「应用」\n" +
                    "3. 回到这里点「检测」确认（使用 Voicemeeter 等软件转发可忽略）",
                    "检测未通过：未开启 CABLE Output 系统侦听，可能听不到队友原声。",
                    "listen_disabled");

            bool usingDefault = string.IsNullOrEmpty(snapshot.ListenTargetId);
            PlaybackEndpoint effectiveTarget;
            if (usingDefault)
            {
                if (snapshot.DefaultRender is not { } defaultRender)
                    return new(
                        TeamListenState.TargetUnavailable,
                        "需修复",
                        "侦听指向默认播放设备，但当前未检测到可用耳机或扬声器",
                        "1. 点右上角「打开声音设置」→ 确认耳机已连接并启用\n" +
                        "2. 双击 CABLE Output → 切到「侦听」→ 选择你的耳机 → 点「应用」\n" +
                        "3. 回到这里点「检测」确认",
                        "检测未通过：未检测到可用的默认播放设备。",
                        "listen_target_missing");

                if (defaultRender.Cable)
                    return new(
                        TeamListenState.TargetIsCable,
                        "需修复",
                        "侦听目标误选成了 CABLE Input，耳机将听不到队友原声",
                        "1. 点右上角「打开声音设置」→ 双击 CABLE Output → 切到「侦听」\n" +
                        "2. 把「通过此设备播放」改为你的耳机 → 点「应用」\n" +
                        "3. 回到这里点「检测」确认",
                        "检测未通过：CABLE Output 侦听目标指向了 CABLE Input。",
                        "listen_loopback");

                effectiveTarget = defaultRender;
            }
            else
            {
                effectiveTarget = snapshot.ActiveRenderDevices.FirstOrDefault(
                    d => string.Equals(d.Id, snapshot.ListenTargetId, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrEmpty(effectiveTarget.Id))
                    return new(
                        TeamListenState.TargetUnavailable,
                        "需修复",
                        "侦听指向的耳机已断开或被禁用，会听不到队友原声",
                        "1. 点右上角「打开声音设置」→ 双击 CABLE Output → 切到「侦听」\n" +
                        "2. 把「通过此设备播放」重新选成当前使用的耳机 → 点「应用」\n" +
                        "3. 回到这里点「检测」确认",
                        "检测未通过：CABLE Output 侦听指向的耳机已断开。",
                        "listen_target_missing");

                if (effectiveTarget.Cable)
                    return new(
                        TeamListenState.TargetIsCable,
                        "需修复",
                        "侦听目标误选成了 CABLE Input，耳机将听不到队友原声",
                        "1. 点右上角「打开声音设置」→ 双击 CABLE Output → 切到「侦听」\n" +
                        "2. 把「通过此设备播放」改为你的耳机 → 点「应用」\n" +
                        "3. 回到这里点「检测」确认",
                        "检测未通过：CABLE Output 侦听目标指向了 CABLE Input。",
                        "listen_loopback");
            }

            if (IsMutedOrSilent(effectiveTarget.Muted, effectiveTarget.Volume))
                return new(
                    TeamListenState.EndpointMuted,
                    "已静音",
                    $"侦听输出的耳机「{effectiveTarget.Label}」当前已静音或音量为 0",
                    $"1. 点右上角「打开声音设置」→ 切到「播放」页\n" +
                    $"2. 双击「{effectiveTarget.Label}」→ 切到「级别」，取消静音并调高音量 → 点「应用」\n" +
                    "3. 回到瓦语点「检测」确认",
                    $"检测未通过：耳机「{effectiveTarget.Label}」已静音或音量为 0。",
                    "audio_muted");

            string micAdapter = snapshot.MicrophoneAdapter.Trim();
            if (micAdapter.Length > 0)
            {
                var matched = snapshot.ActiveRenderDevices
                    .Where(d => !d.Cable && string.Equals(d.Adapter.Trim(), micAdapter, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (matched.Count > 0 &&
                    !matched.Any(m => string.Equals(m.Id, effectiveTarget.Id, StringComparison.OrdinalIgnoreCase)))
                    return new(
                        TeamListenState.TargetDiffersFromMicrophone,
                        "需核对",
                        $"侦听输出到「{effectiveTarget.Label}」，与所选麦克风对应的播放设备「{matched[0].Label}」不同",
                        $"你设置的麦克风属于「{micAdapter}」。如果你正戴着这副耳麦，请点右上角「打开声音设置」→ 双击 CABLE Output →「侦听」，把「通过此设备播放」改为「{matched[0].Label}」→ 点「应用」，再回来点「检测」。若故意用另一台设备听队友，可忽略。",
                        "检测未通过：侦听输出与所选麦克风对应的耳麦不一致。",
                        "listen_target_mismatch");
            }

            targetText = usingDefault ? $"默认播放设备（{effectiveTarget.Label}）" : effectiveTarget.Label;
        }

        if (checkMicrophone)
        {
            if (!snapshot.Known)
                return new(
                    TeamListenState.Unknown,
                    "待确认",
                    "暂时无法读取麦克风状态",
                    "请确认已在上方选择可用麦克风，并检查 Windows 麦克风权限和音量。",
                    "检测未通过：暂时无法读取麦克风状态。",
                    null);

            if (!snapshot.MicrophoneAvailable)
                return new(
                    TeamListenState.MicrophoneUnavailable,
                    "待配置",
                    "尚未选择可用的独立麦克风",
                    "请在上方「麦克风」下拉框中选择当前使用的麦克风，或点右上角「刷新设备」后重试。",
                    "检测未通过：尚未选择可用的独立麦克风。",
                    "mic_unavailable");

            if (IsMutedOrSilent(snapshot.MicrophoneMuted, snapshot.MicrophoneVolume))
                return new(
                    TeamListenState.EndpointMuted,
                    "已静音",
                    "所选麦克风当前已静音或音量为 0",
                    "1. 点右上角「打开声音设置」（进入「录制」页）\n" +
                    "2. 双击你的麦克风 → 切到「级别」，取消静音并调高音量 → 点「应用」\n" +
                    "3. 回到瓦语点「检测」确认",
                    "检测未通过：所选麦克风已静音或音量为 0。",
                    "audio_muted");
        }

        if (checkTeam)
            return new(
                TeamListenState.Ok,
                "正常",
                $"已开启原声监听 → {targetText}",
                "暂停瓦语时也能听到队友。游戏里只把语音聊天输出选为 CABLE Input；笔记本拔电若听不到，请在侦听页勾选「使用电池供电时继续运行」。",
                $"检测通过：队友原声监听正常 → {targetText}。",
                null);

        return new(
            TeamListenState.Ok,
            "正常",
            "麦克风已就绪，录音权限与音量正常",
            "麦克风隐私权限、设备状态与音量检查均已通过。",
            "检测通过：麦克风权限与音量正常。",
            null);
    }

    static bool IsMicrophoneAccessAllowed()
    {
        static bool Denied(Microsoft.Win32.RegistryKey root, string subKey)
        {
            using var key = root.OpenSubKey(subKey, writable: false);
            return string.Equals(key?.GetValue("Value") as string, "Deny", StringComparison.OrdinalIgnoreCase);
        }
        try
        {
            const string store = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
            return !Denied(Microsoft.Win32.Registry.LocalMachine, store) &&
                   !Denied(Microsoft.Win32.Registry.CurrentUser, store) &&
                   !Denied(Microsoft.Win32.Registry.CurrentUser, store + @"\NonPackaged");
        }
        catch { return true; }
    }

    static (bool Muted, float Volume) TryReadVolume(MMDevice device)
    {
        try
        {
            var volume = device.AudioEndpointVolume;
            return (volume.Mute, volume.MasterVolumeLevelScalar);
        }
        catch { return (false, 1f); }
    }

    static PlaybackEndpoint? TryGetDefaultRender(MMDeviceEnumerator devices, Role role)
    {
        try
        {
            using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, role);
            var (muted, volume) = TryReadVolume(device);
            return new(device.ID, device.FriendlyName, AudioChoice.IsCable(device.DeviceFriendlyName), device.DeviceFriendlyName, muted, volume);
        }
        catch { return null; }
    }

    static (bool Available, string Adapter, bool Muted, float Volume) TryReadMicrophone(MMDeviceEnumerator devices, string microphoneId)
    {
        if (string.IsNullOrEmpty(microphoneId)) return (false, "", false, 1f);
        try
        {
            using var mic = devices.GetDevice(microphoneId);
            if (mic.DataFlow != DataFlow.Capture || mic.State != DeviceState.Active ||
                AudioChoice.IsCable(mic.DeviceFriendlyName))
                return (false, "", false, 1f);
            var (muted, volume) = TryReadVolume(mic);
            return (true, mic.DeviceFriendlyName ?? "", muted, volume);
        }
        catch { return (false, "", false, 1f); }
    }

    static bool ReadListenEnabled(PropertyStore properties)
    {
        if (!properties.Contains(ListenEnabledKey)) return false;
        return properties[ListenEnabledKey].Value switch
        {
            bool enabled => enabled,
            short value => value != 0,
            int value => value != 0,
            uint value => value != 0,
            byte value => value != 0,
            _ => false
        };
    }

    static string ReadListenTarget(PropertyStore properties)
    {
        if (!properties.Contains(ListenTargetKey)) return "";
        return properties[ListenTargetKey].Value as string ?? "";
    }

    public static TeamListenReport Inspect(
        string teamInputId,
        bool teamInputAvailable,
        string microphoneId = "",
        bool checkTeam = true,
        bool checkMicrophone = false)
    {
        try
        {
            bool micAccessAllowed = IsMicrophoneAccessAllowed();
            using var devices = new MMDeviceEnumerator();
            List<PlaybackEndpoint> renderDevices = [];
            foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                using (device)
                {
                    var (muted, volume) = TryReadVolume(device);
                    renderDevices.Add(new(device.ID, device.FriendlyName, AudioChoice.IsCable(device.DeviceFriendlyName), device.DeviceFriendlyName, muted, volume));
                }

            var defaultRender = TryGetDefaultRender(devices, Role.Multimedia);
            var defaultComm = TryGetDefaultRender(devices, Role.Communications);
            var (micAvailable, micAdapter, micMuted, micVolume) = TryReadMicrophone(devices, microphoneId);

            bool listenEnabled = false;
            string listenTargetId = "";
            bool teamMuted = false;
            float teamVolume = 1f;
            bool teamAvailable = teamInputAvailable && !string.IsNullOrEmpty(teamInputId);
            if (checkTeam && teamAvailable)
            {
                using var endpoint = devices.GetDevice(teamInputId);
                if (endpoint.DataFlow != DataFlow.Capture || endpoint.State != DeviceState.Active ||
                    !AudioChoice.IsCable(endpoint.DeviceFriendlyName))
                    teamAvailable = false;
                else
                {
                    var props = endpoint.Properties;
                    listenEnabled = ReadListenEnabled(props);
                    listenTargetId = ReadListenTarget(props);
                    (teamMuted, teamVolume) = TryReadVolume(endpoint);
                }
            }

            return Evaluate(teamInputId, teamAvailable,
                new(true, listenEnabled, listenTargetId, renderDevices, defaultRender, defaultComm,
                    micAdapter, micAccessAllowed, teamMuted, teamVolume, micAvailable, micMuted, micVolume),
                checkTeam, checkMicrophone);
        }
        catch
        {
            return Evaluate(teamInputId, teamInputAvailable, default, checkTeam, checkMicrophone);
        }
    }
}

internal sealed record TalkKey(int Code, string Label)
{
    public const int Mouse4 = 0x05; // VK_XBUTTON1
    public const int Mouse5 = 0x06; // VK_XBUTTON2
    public static bool IsSideButton(int key) => key is Mouse4 or Mouse5;
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    public static bool Held(int key) => key != 0 && (GetAsyncKeyState(key) & 0x8000) != 0;
    public static bool Valid(int key) => key != 0 && Choices.Any(k => k.Code == key);
    public static bool CanDictate(Options config) => Valid(config.DictationKey);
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

internal enum Permit { Capture, Released, Invalid, TooLong, Gap }

// Both actions share a microphone. Latch the intent on down, then require all
// enabled keys up before accepting a new recording.
internal sealed class MicrophoneKeys(Options config, Func<int, bool> held, SideButtonState? side = null,
    LogScope log = default, SideButtonState? directSide = null)
{
    // Bindings stay fixed for the session. Only the enabled flag changes live.
    readonly int directKey = config.SupportsDirectSend ? config.DirectSendKey : 0;
    int activeKey;
    bool armed, first = true, polling, separateWasEnabled;
    SideButtonState.Press? press;
    long endedAt;
    string? via;
    internal bool DirectSend { get; private set; }
    internal int Number { get; private set; }
    internal long PressedAt { get; private set; }
    internal string EndFields => $" heldMs={(endedAt == 0 ? Environment.TickCount64 : endedAt) - PressedAt}" +
        (via == null ? "" : $" via={via}");

    public Source? Next(CancellationToken? sendToken = null)
    {
        if (!config.DictationEnabled) return null;
        bool enabled = directKey != 0 && (sendToken is { } token ? !token.IsCancellationRequested : config.DirectSendEnabled);
        bool separate = enabled && directKey != config.DictationKey;
        bool copyPolled = held(config.DictationKey);
        var copyPress = side?.Current;
        bool copy = copyPolled || copyPress != null;
        bool directPolled = separate && held(directKey);
        var directPress = separate ? directSide?.Current : null;
        bool direct = directPolled || directPress != null;
        // Enabling a separate key already held must not start a recording.
        if (first || direct && !separateWasEnabled)
        {
            armed = false;
            if (copy || direct) log.Debug("hotkey.blocked", "source=Dictation reason=held");
        }
        first = false;
        separateWasEnabled = separate;
        if (!copy && !direct) { armed = true; return null; }
        if (!armed) return null;
        armed = false;
        if (copy && direct) return null;
        activeKey = direct ? directKey : config.DictationKey;
        DirectSend = enabled && activeKey == directKey;
        press = direct ? directPress : copyPress;
        polling = direct ? directPolled : copyPolled;
        PressedAt = Environment.TickCount64;
        endedAt = 0;
        via = null;
        Number++;
        log.Info("hotkey.down", $"source=Dictation raw={!polling} press={Number} direct={DirectSend}");
        return Source.Dictation;
    }

    public Permit Check()
    {
        if (press != null)
        {
            var state = press.Check(Environment.TickCount);
            if (state != Permit.Capture) return End(state, state == Permit.Released ? "raw" : press.InvalidReason);
        }
        // Once Windows reports a held key, a release wins even if its matching
        // window message is still queued. Never switch to a newer raw press.
        if (held(activeKey)) polling = true;
        else if (polling || press == null) return End(Permit.Released, "poll");
        return Permit.Capture;
    }

    Permit End(Permit state, string origin)
    {
        if (via == null)
        {
            endedAt = Environment.TickCount64;
            via = origin;
        }
        return state;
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
    int packets, segments, gaps, discarded, discardedOnGap, rejectedSegment;
    readonly long started;
    bool firstGap;
    long firstPacketMs;
    static readonly short[] Silence = new short[Utterances.Frame];

    public VoiceGate(IVoiceDetector detector, Action<Clip> emit, Func<Permit> permission, bool onRelease = false,
        SegmentCounter? counter = null, int press = 0, long? pressedAt = null, bool detailed = false)
    {
        this.permission = permission;
        this.onRelease = onRelease;
        started = pressedAt ?? opened;
        phrases = new(detector, clip =>
        {
            if (permission() is not (Permit.Capture or Permit.Released))
            {
                rejectedSegment = clip.Segment;
                discarded++;
                return;
            }
            segments++;
            emit(clip);
        }, onRelease, counter, press) { Detailed = detailed };
    }

    // Snapshot counters under the gate lock. Format and log only on the polling worker.
    public VoiceStats Stats => Snapshot.Stats;
    internal int Gaps => Volatile.Read(ref gaps);
    internal AudioSnapshot Snapshot => ReadStats(false);
    internal AudioSnapshot ReadStats(bool finishWindow)
    {
        lock (sync)
        {
            var snapshot = new AudioSnapshot(new(packets, receivedSamples / 16, silentSamples / 16,
                phrases.VoicedFrames, segments, gaps, discarded, endReason), firstGap, firstPacketMs, phrases.Levels,
                discardedOnGap, rejectedSegment, phrases.Window);
            if (finishWindow) phrases.Window = default;
            return snapshot;
        }
    }

    void DropBuffer()
    {
        if (phrases.HasSpeech) discarded++;
        phrases.Discard();
    }

    public bool Poll(bool? detailed = null)
    {
        lock (sync)
        {
            if (detailed is bool enabled && enabled != phrases.Detailed)
            {
                phrases.Levels.EndRun(false);
                phrases.Window = default;
                phrases.Detailed = enabled;
            }
            if (!Allowed()) return false;
            phrases.CheckPause(Environment.TickCount64);
            return true;
        }
    }

    bool Allowed()
    {
        if (closed) return false;
        var state = permission();
        if (onRelease && Environment.TickCount64 - opened > Utterances.MaxPressMs)
            state = Permit.TooLong;
        if (state == Permit.Capture)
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
            if (++packets == 1) firstPacketMs = Environment.TickCount64 - started;
            receivedSamples += data.Length / 2;
            if (onRelease && receivedSamples > Utterances.MaxPressMs * 16)
            {
                Close(Permit.TooLong);
                return;
            }
            if ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0)
            {
                gaps++;
                if (packets == 1) firstGap = true;
                // Some devices flag their first packet. A later gap invalidates the whole reply.
                if (onRelease && packets > 1) { Close(Permit.Gap); return; }
                if (phrases.HasSpeech) discardedOnGap++;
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

internal sealed class AudioLane(bool microphone, Options config, IVoiceDetector detector, Action<Clip, DictationRequest?> emit,
    Action<string> warn, LogScope log, IReplyClipboard clipboard,
    Func<SideButtonListener?>? listen = null, Action<DictationRequest, ReplyPhase>? phaseChanged = null,
    Func<CancellationToken>? directSendToken = null)
{
    string Input => microphone ? "microphone" : "cable";
    readonly SegmentCounter counter = new();
    string audioStage = "endpoint";

    internal static string EndReason(Permit? state) => state switch
    {
        Permit.Released => "released",
        Permit.Invalid => "invalid",
        Permit.TooLong => "too_long", Permit.Gap => "gap", _ => "error"
    };

    public async Task RunAsync(CancellationToken ct)
    {
        if (microphone && !config.DictationEnabled) return;
        if (microphone && !TalkKey.CanDictate(config)) throw new InvalidOperationException();
        using var side = microphone && (TalkKey.IsSideButton(config.DictationKey) ||
            config.SupportsDirectSend && TalkKey.IsSideButton(config.DirectSendKey))
            ? listen?.Invoke() : null;
        var keys = microphone ? new MicrophoneKeys(config, TalkKey.Held, side?.Button, log, side?.DirectButton) : null;
        if (microphone)
            log.Debug("hotkey.ready", $"source=Dictation raw={side != null}");
        using var presses = microphone ? new DictationPresses(clipboard, ct) : null;
        while (!ct.IsCancellationRequested)
        {
            var sendToken = keys == null ? null : directSendToken?.Invoke();
            var input = keys == null ? Source.Voice : keys.Next(sendToken);
            if (input == null) { await Task.Delay(10, ct); continue; }
            string trace = $"input={Input} source={input}" + (keys == null ? "" : $" press={keys.Number}");
            audioStage = "endpoint";
            try
            {
                var request = presses?.Begin(keys!.Number, keys.DirectSend, sendToken.GetValueOrDefault());
                bool submitted = false;
                void Submit(Clip clip)
                {
                    submitted = true;
                    emit(clip, request);
                }
                try { await RecordAsync(ct, keys, request, Submit, trace); }
                finally
                {
                    // Do not collapse an existing header between consecutive recordings.
                    // After the gate closes, a submitted clip owns the status until translation finishes.
                    if (request != null && !submitted) phaseChanged?.Invoke(request, ReplyPhase.Idle);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.Error("audio.failed", ex, $"{trace} audioStage={audioStage}{keys?.EndFields}");
                warn(microphone ? "麦克风不可用，请检查设备和录音权限。" : "队友声道不可用，请检查 VB-CABLE 和录音权限。");
                await Task.Delay(3000, ct);
            }
        }
    }

    async Task RecordAsync(CancellationToken ct, MicrophoneKeys? keys, DictationRequest? request, Action<Clip> submit,
        string trace)
    {
        bool stopped = false;
        Permit Permission() => Volatile.Read(ref stopped) || ct.IsCancellationRequested
            ? Permit.Invalid : keys?.Check() ?? Permit.Capture;

        bool CanStart()
        {
            var state = Permission();
            if (state == Permit.Capture) return true;
            string reason = ct.IsCancellationRequested ? "canceled" : EndReason(state);
            log.Info("audio.skipped", $"{trace} reason={reason} audioStage={audioStage}{keys?.EndFields}");
            return false;
        }

        if (!CanStart()) return;
        string id = microphone ? config.Microphone : config.TeamInput;
        if (string.IsNullOrEmpty(id) || (microphone && id == config.TeamInput)) throw new InvalidOperationException();
        using var devices = new MMDeviceEnumerator();
        using var endpoint = devices.GetDevice(id);
        if (endpoint.DataFlow != DataFlow.Capture || endpoint.State != DeviceState.Active ||
            AudioChoice.IsCable(endpoint.DeviceFriendlyName) == microphone) throw new InvalidOperationException();

        // Only open the selected endpoint in shared mode.
        audioStage = "build";
        long started = Environment.TickCount64;
        await using var recorder = await new WasapiRecorderBuilder().WithDevice(endpoint).WithSharedMode().WithBufferLength(30)
            .WithFormat(new WaveFormat(16000, 16, 1)).BuildAsync();
        if (recorder.WaveFormat is not { SampleRate: 16000, BitsPerSample: 16, Channels: 1 })
            throw new NotSupportedException();
        if (!CanStart()) return;
        var gate = new VoiceGate(detector, submit, Permission, request != null, counter, request?.Press ?? 0,
            keys?.PressedAt, log.Detailed);
        var reports = new AudioReports(log, trace, microphone);
        recorder.RecordingStopped += (_, _) => Volatile.Write(ref stopped, true);
        recorder.DataAvailable += gate.Samples;
        try
        {
            audioStage = "start";
            recorder.StartRecording();
            audioStage = "capture";
            log.Info("audio.open", $"{trace} ms={Environment.TickCount64 - started}");
            if (request != null) phaseChanged?.Invoke(request, ReplyPhase.Recording);
            long nextReport = log.Detailed ? Environment.TickCount64 + 5000 : 0;
            while (gate.Poll(log.Detailed))
            {
                reports.Poll(gate);
                if (!log.Detailed) nextReport = 0;
                else if (nextReport == 0) nextReport = Environment.TickCount64 + 5000;
                else if (Environment.TickCount64 >= nextReport)
                {
                    var detail = gate.ReadStats(finishWindow: !microphone);
                    log.Debug("audio.stats", $"{trace} {detail.Fields(true, !microphone)}{keys?.EndFields}");
                    nextReport = Environment.TickCount64 + 5000;
                }
                await Task.Delay(microphone ? 10 : 40, ct);
            }
            if (Volatile.Read(ref stopped)) throw new InvalidOperationException();
        }
        finally
        {
            gate.Discard();
            recorder.DataAvailable -= gate.Samples;
            var snapshot = gate.Snapshot;
            var stats = snapshot.Stats;
            string reason = ct.IsCancellationRequested ? "canceled" : Volatile.Read(ref stopped) ? "device" :
                EndReason(stats.End);
            try { if (recorder.CaptureState == CaptureState.Capturing) recorder.StopRecording(); }
            finally { reports.Close(snapshot, reason, keys?.EndFields); }
            if (request is { Current: true } && stats.Segments == 0)
                warn(stats.End switch
                {
                    Permit.TooLong => $"单次{config.DictationLabel}限 15 秒，请松开后分句重说。",
                    Permit.Gap => "麦克风录音中断，未复制，请重说。",
                    Permit.Released => "未检测到人声，未复制。",
                    _ => $"{config.DictationLabel}已取消，未复制。"
                });
        }
    }
}
