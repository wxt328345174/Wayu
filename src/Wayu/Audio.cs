using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Wayu;

internal sealed record AudioChoice(string Id, string Label, bool Cable = false, string Adapter = "", bool IsDefault = false)
{
    // Use the adapter name as well as endpoint direction. A renamed physical mic must
    // never become eligible for continuous capture just because it is called "CABLE Output".
    internal static bool IsCable(string adapter) =>
        adapter.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) &&
        adapter.Contains("Cable", StringComparison.OrdinalIgnoreCase);

    static string TryReadDefaultId(MMDeviceEnumerator devices, DataFlow flow, Role role, bool excludeCable)
    {
        if (!devices.TryGetDefaultAudioEndpoint(flow, role, out var device) || device == null) return "";
        using (device)
            return excludeCable && IsCable(device.DeviceFriendlyName) ? "" : device.ID;
    }

    public static List<AudioChoice> Devices()
    {
        List<AudioChoice> list = [];
        using var devices = new MMDeviceEnumerator();
        string defaultMic = TryReadDefaultId(devices, DataFlow.Capture, Role.Communications, excludeCable: true);
        if (defaultMic.Length == 0)
            defaultMic = TryReadDefaultId(devices, DataFlow.Capture, Role.Multimedia, excludeCable: true);
        foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            using (device)
            {
                var adapter = device.DeviceFriendlyName;
                bool cable = IsCable(adapter);
                list.Add(new(device.ID, device.FriendlyName, cable, adapter,
                    !cable && string.Equals(device.ID, defaultMic, StringComparison.OrdinalIgnoreCase)));
            }
        return list;
    }

    public static List<PlaybackChoice> PlaybackDevices()
    {
        List<PlaybackChoice> list = [];
        using var devices = new MMDeviceEnumerator();
        string defaultRender = TryReadDefaultId(devices, DataFlow.Render, Role.Multimedia, excludeCable: true);
        if (defaultRender.Length == 0)
            defaultRender = TryReadDefaultId(devices, DataFlow.Render, Role.Communications, excludeCable: true);
        foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            using (device)
            {
                var adapter = device.DeviceFriendlyName;
                if (IsCable(adapter)) continue;
                list.Add(new(device.ID, device.FriendlyName, adapter,
                    string.Equals(device.ID, defaultRender, StringComparison.OrdinalIgnoreCase)));
            }
        return list;
    }

    public static string ReadListenTargetId(string teamInputId)
    {
        if (string.IsNullOrEmpty(teamInputId)) return "";
        try
        {
            using var devices = new MMDeviceEnumerator();
            using var endpoint = devices.GetDevice(teamInputId);
            if (endpoint.DataFlow != DataFlow.Capture || endpoint.State != DeviceState.Active ||
                !IsCable(endpoint.DeviceFriendlyName))
                return "";
            var props = endpoint.Properties;
            return TeamListenCheck.ReadListenEnabled(props) ? TeamListenCheck.ReadListenTarget(props) : "";
        }
        catch { return ""; }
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

internal sealed record PlaybackChoice(string Id, string Label, string Adapter = "", bool IsDefault = false);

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
    public bool CanAutoConfigure => State is TeamListenState.CableRenderMissing
        or TeamListenState.DefaultRenderIsCable
        or TeamListenState.EndpointMuted
        or TeamListenState.ListenDisabled
        or TeamListenState.TargetIsCable
        or TeamListenState.TargetUnavailable;
}

internal static class TeamListenCheck
{
    internal const float MinVolume = 0.01f;
    internal static readonly Guid ListenPropertySet = new("24dbb0fc-9311-4b3d-9cf0-18ff155639d4");
    internal static readonly PropertyKey ListenEnabledKey = new(ListenPropertySet, 1);
    internal static readonly PropertyKey ListenTargetKey = new(ListenPropertySet, 0);

    const string SetupSteps =
        "1. 安装 VB-CABLE 并重启电脑；\n" +
        "2. 游戏里只把「语音聊天输出」改为 CABLE Input（游戏音效留在耳机）；\n" +
        "3. 点右上角「打开声音设置」，在「录制」页双击 CABLE Output →「侦听」→ 勾选「侦听此设备」并选你的耳机 → 点「应用」，再回来点「检测」。";

    static bool IsMutedOrSilent(bool muted, float volume) => muted || volume < MinVolume;
    static bool VolumeKnown(float volume) => volume is >= 0f and <= 1f;

    static TeamListenReport UnknownVolume(string device) => new(
        TeamListenState.Unknown,
        "待确认",
        $"无法读取{device}的音量或静音状态",
        "请点「打开声音设置」，确认设备已启用并检查「级别」，再回来点「刷新设备」和「检测」。",
        $"检测未通过：无法读取{device}的音量或静音状态。",
        null);

    public static TeamListenReport Evaluate(
        string teamInputId,
        bool teamInputAvailable,
        TeamListenSnapshot snapshot,
        bool checkTeam = true,
        bool checkMicrophone = false)
    {
        if (!checkTeam && !checkMicrophone)
            return new(
                TeamListenState.Unknown,
                "待配置",
                "尚未启用语音功能或选择设备",
                "请在主页启用「队友语音」或按键翻译，或在上方选择对应设备后再点「检测」。",
                "检测未通过：尚未启用语音功能或选择设备。",
                null);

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

        if (checkMicrophone && snapshot.Known)
        {
            if (!snapshot.MicrophoneAvailable)
                return new(
                    TeamListenState.MicrophoneUnavailable,
                    "待配置",
                    "尚未选择可用的独立麦克风",
                    "请在上方「麦克风」下拉框中选择当前使用的麦克风，或点右上角「刷新设备」后重试。",
                    "检测未通过：尚未选择可用的独立麦克风。",
                    "mic_unavailable");

            if (!VolumeKnown(snapshot.MicrophoneVolume)) return UnknownVolume("所选麦克风");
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
                    "请点「刷新设备」，重新确认 CABLE Output 的侦听设置后再点「检测」。\n" +
                    "如需先使用其他功能，请在主页关闭「队友语音」。",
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

            if (!VolumeKnown(snapshot.TeamCaptureVolume)) return UnknownVolume("「CABLE Output」");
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

            if (!cableRenders.Any(d => VolumeKnown(d.Volume) && !IsMutedOrSilent(d.Muted, d.Volume)))
            {
                if (cableRenders.Any(d => !VolumeKnown(d.Volume))) return UnknownVolume("「CABLE Input」");
                return new(
                    TeamListenState.EndpointMuted,
                    "已静音",
                    "虚拟播放端 CABLE Input 当前已静音或音量为 0",
                    "1. 点右上角「打开声音设置」→ 切到「播放」页\n" +
                    "2. 双击 CABLE Input → 切到「级别」，取消静音并调高音量（建议 100）→ 点「应用」\n" +
                    "3. 回到瓦语点「检测」确认",
                    "检测未通过：CABLE Input 已静音或音量为 0。",
                    "audio_muted");
            }

            if (!snapshot.ListenEnabled)
                return new(
                    TeamListenState.ListenDisabled,
                    "需配置",
                    "使用队友语音前，请开启 Windows「侦听此设备」",
                    "1. 点右上角「打开声音设置」（进入「录制」页）\n" +
                    "2. 双击 CABLE Output → 切到「侦听」→ 勾选「侦听此设备」→ 选择你的耳机 → 点「应用」\n" +
                    "3. 回到这里点「检测」确认。如需先使用其他功能，请在主页关闭「队友语音」。",
                    "检测未通过：请开启 CABLE Output 的「侦听此设备」。",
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

            if (!VolumeKnown(effectiveTarget.Volume)) return UnknownVolume("侦听输出设备");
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

            var targetText = usingDefault ? $"默认播放设备（{effectiveTarget.Label}）" : effectiveTarget.Label;
            return new(
                TeamListenState.Ok,
                "正常",
                $"已开启原声监听 → {targetText}",
                "暂停瓦语时也能听到队友。游戏里只把语音聊天输出选为 CABLE Input；笔记本拔电若听不到，请在侦听页勾选「使用电池供电时继续运行」。",
                $"检测通过：队友原声监听正常 → {targetText}。",
                null);
        }

        if (!snapshot.Known)
            return new(
                TeamListenState.Unknown,
                "待确认",
                "暂时无法读取麦克风状态",
                "请确认已在上方选择可用麦克风，并检查 Windows 麦克风权限和音量。",
                "检测未通过：暂时无法读取麦克风状态。",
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
        const string store = @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
        return !Denied(Microsoft.Win32.Registry.LocalMachine, store) &&
               !Denied(Microsoft.Win32.Registry.CurrentUser, store) &&
               !Denied(Microsoft.Win32.Registry.CurrentUser, store + @"\NonPackaged");
    }

    static (bool Muted, float Volume) TryReadVolume(MMDevice device)
    {
        try
        {
            var volume = device.AudioEndpointVolume;
            return (volume.Mute, volume.MasterVolumeLevelScalar);
        }
        // Only a required endpoint with an unreadable level should prevent startup.
        catch { return (false, float.NaN); }
    }

    static PlaybackEndpoint ReadRender(MMDevice device)
    {
        var (muted, volume) = TryReadVolume(device);
        var adapter = device.DeviceFriendlyName;
        return new(device.ID, device.FriendlyName, AudioChoice.IsCable(adapter), adapter, muted, volume);
    }

    static PlaybackEndpoint? ReadDefaultRender(MMDeviceEnumerator devices, Role role)
    {
        if (!devices.TryGetDefaultAudioEndpoint(DataFlow.Render, role, out var device) || device == null) return null;
        using (device) return ReadRender(device);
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

    internal static bool ReadListenEnabled(PropertyStore properties)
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

    internal static string ReadListenTarget(PropertyStore properties)
    {
        if (!properties.Contains(ListenTargetKey)) return "";
        return (string?)properties[ListenTargetKey].Value ?? "";
    }

    public static TeamListenReport Inspect(
        string teamInputId,
        bool teamInputAvailable,
        string microphoneId = "",
        bool checkTeam = true,
        bool checkMicrophone = false)
    {
        if (!checkTeam && !checkMicrophone)
            return Evaluate(teamInputId, teamInputAvailable, default, checkTeam, checkMicrophone);
        try
        {
            if (!IsMicrophoneAccessAllowed())
                return Evaluate(teamInputId, teamInputAvailable,
                    new(true, false, "", [], null, null, MicrophoneAccessAllowed: false), checkTeam, checkMicrophone);

            using var devices = new MMDeviceEnumerator();
            var (micAvailable, micAdapter, micMuted, micVolume) =
                TryReadMicrophone(devices, checkMicrophone ? microphoneId : "");
            List<PlaybackEndpoint> renderDevices = [];
            PlaybackEndpoint? defaultRender = null, defaultComm = null;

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
                    if (listenEnabled) listenTargetId = ReadListenTarget(props);
                    (teamMuted, teamVolume) = TryReadVolume(endpoint);
                    defaultRender = ReadDefaultRender(devices, Role.Multimedia);
                    defaultComm = ReadDefaultRender(devices, Role.Communications);
                    foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                        using (device)
                        {
                            // A disconnected, unrelated speaker must not invalidate the selected route.
                            // Evaluate still requires CABLE Input and the actual listening target.
                            try { renderDevices.Add(ReadRender(device)); }
                            catch { continue; }
                        }
                }
            }

            return Evaluate(teamInputId, teamAvailable,
                new(true, listenEnabled, listenTargetId, renderDevices, defaultRender, defaultComm,
                    micAdapter, true, teamMuted, teamVolume, micAvailable, micMuted, micVolume),
                checkTeam, checkMicrophone);
        }
        catch
        {
            return Evaluate(teamInputId, teamInputAvailable, default, checkTeam, checkMicrophone);
        }
    }
}

internal readonly record struct TeamAudioEndpoint(
    string Id,
    string Label,
    bool Cable,
    bool Active,
    bool Muted = false,
    float Volume = 1f);

internal readonly record struct TeamAudioSystemState(
    IReadOnlyList<TeamAudioEndpoint> Captures,
    IReadOnlyList<TeamAudioEndpoint> Renders,
    string DefaultRenderId = "",
    bool DefaultRenderIsCable = false,
    string DefaultCommRenderId = "",
    bool DefaultCommRenderIsCable = false,
    string DefaultCaptureId = "",
    bool DefaultCaptureIsCable = false,
    string DefaultCommCaptureId = "",
    bool DefaultCommCaptureIsCable = false,
    bool ListenEnabled = false,
    string ListenTargetId = "");

internal sealed record TeamAudioSetupResult(
    bool Succeeded,
    string TeamInputId,
    string TargetRenderId,
    IReadOnlyList<string> Actions,
    string Message);

internal interface ITeamAudioSystem
{
    TeamAudioSystemState ReadState(string preferredTeamInputId);
    void EnableEndpoint(string deviceId);
    void SetDefaultEndpoint(string deviceId, bool multimediaAndConsole, bool communications);
    void EnsureAudible(string deviceId, float fallbackVolume);
    void SetListen(string captureDeviceId, string targetRenderId, bool restart);
}

internal static class TeamAudioSetup
{
    public const float CableFallbackVolume = 1.0f;
    public const float HeadsetFallbackVolume = 0.5f;
    public const float MicrophoneFallbackVolume = 0.8f;

    public static string PickPreferredRender(
        IReadOnlyList<PlaybackChoice> renders,
        string savedRenderId,
        string currentListenTargetId,
        string microphoneAdapter,
        string defaultRenderId = "")
    {
        if (renders.Count == 0) return "";
        static bool Match(PlaybackChoice item, string id) =>
            !string.IsNullOrEmpty(id) && string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase);

        if (renders.FirstOrDefault(r => Match(r, savedRenderId)) is { } saved) return saved.Id;
        if (renders.FirstOrDefault(r => Match(r, currentListenTargetId)) is { } listened) return listened.Id;
        string adapter = microphoneAdapter.Trim();
        if (adapter.Length > 0 && renders.FirstOrDefault(r =>
                string.Equals(r.Adapter.Trim(), adapter, StringComparison.OrdinalIgnoreCase)) is { } paired)
            return paired.Id;
        if (renders.FirstOrDefault(r => Match(r, defaultRenderId)) is { } explicitDefault) return explicitDefault.Id;
        if (renders.FirstOrDefault(r => r.IsDefault) is { } systemDefault) return systemDefault.Id;
        return renders.Count == 1 ? renders[0].Id : "";
    }

    static bool NeedsUnmuteOrBoost(TeamAudioEndpoint endpoint) =>
        endpoint.Muted || endpoint.Volume is >= 0f and < TeamListenCheck.MinVolume;

    public static TeamAudioSetupResult Configure(
        string preferredTeamInputId,
        string targetRenderId,
        string microphoneId = "")
    {
        using var system = new WindowsTeamAudioSystem();
        return Configure(system, preferredTeamInputId, targetRenderId, microphoneId);
    }

    public static TeamAudioSetupResult Configure(
        ITeamAudioSystem system,
        string preferredTeamInputId,
        string targetRenderId,
        string microphoneId = "")
    {
        var state = system.ReadState(preferredTeamInputId);
        var cableCaptures = state.Captures.Where(c => c.Cable).ToList();
        var cableRenders = state.Renders.Where(r => r.Cable).ToList();
        if (cableCaptures.Count == 0 && cableRenders.Count == 0)
            return new(false, "", targetRenderId, [],
                "未检测到 VB-CABLE。请先安装 VB-CABLE 并重启电脑，再回来点「一键配置」。");
        if (cableCaptures.Count == 0)
            return new(false, "", targetRenderId, [],
                "未检测到队友声道 CABLE Output，请重新安装 VB-CABLE 并重启电脑。");
        if (cableRenders.Count == 0)
            return new(false, "", targetRenderId, [],
                "未检测到虚拟播放端 CABLE Input，请重新安装 VB-CABLE 并重启电脑。");

        var targetRender = state.Renders.FirstOrDefault(r =>
            !r.Cable && r.Active && string.Equals(r.Id, targetRenderId, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(targetRender.Id))
            return new(false, preferredTeamInputId, "", [],
                "请先在「收听耳机」中选择当前使用的耳机或扬声器。");

        var cableCapture = cableCaptures.FirstOrDefault(c =>
            string.Equals(c.Id, preferredTeamInputId, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(cableCapture.Id))
            cableCapture = cableCaptures.FirstOrDefault(c => c.Active);
        if (string.IsNullOrEmpty(cableCapture.Id))
            cableCapture = cableCaptures[0];

        List<string> actions = [];
        bool enabledAny = false;
        if (!cableCapture.Active)
        {
            system.EnableEndpoint(cableCapture.Id);
            actions.Add("启用 CABLE Output");
            enabledAny = true;
        }
        if (!cableRenders.Any(r => r.Active))
        {
            foreach (var disabledRender in cableRenders.Where(r => !r.Active))
                system.EnableEndpoint(disabledRender.Id);
            actions.Add("启用 CABLE Input");
            enabledAny = true;
        }
        if (enabledAny)
        {
            state = system.ReadState(cableCapture.Id);
            cableCapture = state.Captures.FirstOrDefault(c =>
                string.Equals(c.Id, cableCapture.Id, StringComparison.OrdinalIgnoreCase));
            cableRenders = state.Renders.Where(r => r.Cable).ToList();
            targetRender = state.Renders.FirstOrDefault(r =>
                !r.Cable && r.Active && string.Equals(r.Id, targetRenderId, StringComparison.OrdinalIgnoreCase));
            if (!cableCapture.Active || !cableRenders.Any(r => r.Active))
                return new(false, cableCapture.Id, targetRenderId, actions,
                    "已尝试启用 VB-CABLE 设备但尚未上线，请点「刷新设备」后重试，或在系统声音面板手动启用。");
            if (string.IsNullOrEmpty(targetRender.Id))
                return new(false, cableCapture.Id, "", actions,
                    "所选耳机已断开，请重新选择「收听耳机」后再试。");
        }

        if (state.DefaultRenderIsCable || state.DefaultCommRenderIsCable)
        {
            system.SetDefaultEndpoint(targetRender.Id, state.DefaultRenderIsCable, state.DefaultCommRenderIsCable);
            actions.Add("恢复默认播放设备");
        }

        var physicalMics = state.Captures.Where(c => !c.Cable && c.Active).ToList();
        var chosenMic = !string.IsNullOrEmpty(microphoneId)
            ? physicalMics.FirstOrDefault(c => string.Equals(c.Id, microphoneId, StringComparison.OrdinalIgnoreCase))
            : default;
        var restoreMic = !string.IsNullOrEmpty(chosenMic.Id)
            ? chosenMic
            : physicalMics.Count == 1 ? physicalMics[0] : default;
        if (!string.IsNullOrEmpty(restoreMic.Id) && (state.DefaultCaptureIsCable || state.DefaultCommCaptureIsCable))
        {
            system.SetDefaultEndpoint(restoreMic.Id, state.DefaultCaptureIsCable, state.DefaultCommCaptureIsCable);
            actions.Add("恢复默认麦克风");
        }

        if (NeedsUnmuteOrBoost(cableCapture))
        {
            system.EnsureAudible(cableCapture.Id, CableFallbackVolume);
            actions.Add("恢复 CABLE Output 音量");
        }
        bool boostedCableRender = false;
        foreach (var render in cableRenders.Where(r => r.Active))
        {
            if (!NeedsUnmuteOrBoost(render)) continue;
            system.EnsureAudible(render.Id, CableFallbackVolume);
            boostedCableRender = true;
        }
        if (boostedCableRender) actions.Add("恢复 CABLE Input 音量");

        if (NeedsUnmuteOrBoost(targetRender))
        {
            system.EnsureAudible(targetRender.Id, HeadsetFallbackVolume);
            actions.Add("恢复耳机音量");
        }
        if (!string.IsNullOrEmpty(chosenMic.Id) && NeedsUnmuteOrBoost(chosenMic))
        {
            system.EnsureAudible(chosenMic.Id, MicrophoneFallbackVolume);
            actions.Add("恢复麦克风音量");
        }

        bool sameListen = state.ListenEnabled &&
            string.Equals(state.ListenTargetId, targetRender.Id, StringComparison.OrdinalIgnoreCase);
        system.SetListen(cableCapture.Id, targetRender.Id, restart: state.ListenEnabled);
        actions.Add(sameListen ? $"刷新原声监听 → {targetRender.Label}" : $"开启原声监听 → {targetRender.Label}");

        string detail = string.Join("、", actions);
        return new(true, cableCapture.Id, targetRender.Id, actions,
            $"已完成配置（{detail}）。最后请在游戏「语音聊天」里把输出设备选为 CABLE Input。");
    }
}

internal sealed class WindowsTeamAudioSystem : ITeamAudioSystem, IDisposable
{
    static readonly Guid ClsidPolicyConfigClient = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
    readonly IPolicyConfig policy;

    public WindowsTeamAudioSystem()
    {
        var type = Type.GetTypeFromCLSID(ClsidPolicyConfigClient)
            ?? throw new InvalidOperationException("无法初始化 Windows 音频策略接口。");
        policy = (IPolicyConfig)(Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("无法创建 Windows 音频策略对象。"));
    }

    public void Dispose() => Marshal.ReleaseComObject(policy);

    static (bool Muted, float Volume) TryReadVolume(MMDevice device)
    {
        if (device.State != DeviceState.Active) return (false, float.NaN);
        try
        {
            var volume = device.AudioEndpointVolume;
            return (volume.Mute, volume.MasterVolumeLevelScalar);
        }
        catch { return (false, float.NaN); }
    }

    static TeamAudioEndpoint ReadEndpoint(MMDevice device)
    {
        var (muted, volume) = TryReadVolume(device);
        return new(device.ID, device.FriendlyName, AudioChoice.IsCable(device.DeviceFriendlyName),
            device.State == DeviceState.Active, muted, volume);
    }

    static (string Id, bool Cable) TryReadDefault(MMDeviceEnumerator devices, DataFlow flow, Role role)
    {
        if (!devices.TryGetDefaultAudioEndpoint(flow, role, out var device) || device == null)
            return ("", false);
        using (device) return (device.ID, AudioChoice.IsCable(device.DeviceFriendlyName));
    }

    public TeamAudioSystemState ReadState(string preferredTeamInputId)
    {
        using var devices = new MMDeviceEnumerator();
        List<TeamAudioEndpoint> captures = [];
        List<TeamAudioEndpoint> renders = [];

        foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active | DeviceState.Disabled))
            using (device)
            {
                try { captures.Add(ReadEndpoint(device)); }
                catch { continue; }
            }
        foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active | DeviceState.Disabled))
            using (device)
            {
                try { renders.Add(ReadEndpoint(device)); }
                catch { continue; }
            }

        var (defRenderId, defRenderCable) = TryReadDefault(devices, DataFlow.Render, Role.Multimedia);
        var (defCommRenderId, defCommRenderCable) = TryReadDefault(devices, DataFlow.Render, Role.Communications);
        var (defCapId, defCapCable) = TryReadDefault(devices, DataFlow.Capture, Role.Multimedia);
        var (defCommCapId, defCommCapCable) = TryReadDefault(devices, DataFlow.Capture, Role.Communications);

        bool listenEnabled = false;
        string listenTargetId = "";
        var team = captures.FirstOrDefault(c => c.Cable && c.Active &&
            string.Equals(c.Id, preferredTeamInputId, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(team.Id))
            team = captures.FirstOrDefault(c => c.Cable && c.Active);
        if (!string.IsNullOrEmpty(team.Id))
        {
            try
            {
                using var endpoint = devices.GetDevice(team.Id);
                var props = endpoint.Properties;
                listenEnabled = TeamListenCheck.ReadListenEnabled(props);
                if (listenEnabled) listenTargetId = TeamListenCheck.ReadListenTarget(props);
            }
            catch { }
        }

        return new(captures, renders, defRenderId, defRenderCable, defCommRenderId, defCommRenderCable,
            defCapId, defCapCable, defCommCapId, defCommCapCable, listenEnabled, listenTargetId);
    }

    public void EnableEndpoint(string deviceId)
    {
        Marshal.ThrowExceptionForHR(policy.SetEndpointVisibility(deviceId, true));
        using var devices = new MMDeviceEnumerator();
        for (int i = 0; i < 20; i++)
        {
            try
            {
                using var endpoint = devices.GetDevice(deviceId);
                if (endpoint.State == DeviceState.Active) return;
            }
            catch { }
            Thread.Sleep(50);
        }
    }

    public void SetDefaultEndpoint(string deviceId, bool multimediaAndConsole, bool communications)
    {
        if (multimediaAndConsole)
        {
            Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(deviceId, 0)); // eConsole
            Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(deviceId, 1)); // eMultimedia
        }
        if (communications)
            Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(deviceId, 2)); // eCommunications
    }

    public void EnsureAudible(string deviceId, float fallbackVolume)
    {
        using var devices = new MMDeviceEnumerator();
        using var endpoint = devices.GetDevice(deviceId);
        var volume = endpoint.AudioEndpointVolume;
        if (volume.Mute) volume.Mute = false;
        if (volume.MasterVolumeLevelScalar < TeamListenCheck.MinVolume)
            volume.MasterVolumeLevelScalar = Math.Clamp(fallbackVolume, 0.05f, 1.0f);
    }

    public void SetListen(string captureDeviceId, string targetRenderId, bool restart)
    {
        if (restart)
        {
            WriteBoolProperty(captureDeviceId, 1, false);
            Thread.Sleep(60);
        }
        WriteStringProperty(captureDeviceId, 0, targetRenderId);
        WriteBoolProperty(captureDeviceId, 1, true);
    }

    void WriteBoolProperty(string deviceId, int propertyId, bool value)
    {
        var key = new NativePropertyKey(TeamListenCheck.ListenPropertySet, propertyId);
        var pv = new NativePropVariant { Vt = 11, BoolVal = value ? (short)-1 : (short)0 }; // VT_BOOL
        Marshal.ThrowExceptionForHR(policy.SetPropertyValue(deviceId, false, ref key, ref pv));
    }

    void WriteStringProperty(string deviceId, int propertyId, string value)
    {
        var ptr = Marshal.StringToCoTaskMemUni(value);
        try
        {
            var key = new NativePropertyKey(TeamListenCheck.ListenPropertySet, propertyId);
            var pv = new NativePropVariant { Vt = 31, PtrVal = ptr }; // VT_LPWSTR
            Marshal.ThrowExceptionForHR(policy.SetPropertyValue(deviceId, false, ref key, ref pv));
        }
        finally { Marshal.FreeCoTaskMem(ptr); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativePropertyKey(Guid formatId, int propertyId)
    {
        public Guid FormatId = formatId;
        public int PropertyId = propertyId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct NativePropVariant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public short BoolVal;
        [FieldOffset(8)] public IntPtr PtrVal;
    }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string deviceName, out IntPtr format);
        [PreserveSig] int GetDeviceFormat(string deviceName, [MarshalAs(UnmanagedType.Bool)] bool defaultFormat, out IntPtr format);
        [PreserveSig] int ResetDeviceFormat(string deviceName);
        [PreserveSig] int SetDeviceFormat(string deviceName, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod(string deviceName, [MarshalAs(UnmanagedType.Bool)] bool defaultPeriod, out long defaultVal, out long minVal);
        [PreserveSig] int SetProcessingPeriod(string deviceName, ref long period);
        [PreserveSig] int GetShareMode(string deviceName, out IntPtr mode);
        [PreserveSig] int SetShareMode(string deviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue(string deviceName, [MarshalAs(UnmanagedType.Bool)] bool fxStore, ref NativePropertyKey key, out NativePropVariant value);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string deviceName, [MarshalAs(UnmanagedType.Bool)] bool fxStore, ref NativePropertyKey key, ref NativePropVariant value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceName, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string deviceName, [MarshalAs(UnmanagedType.Bool)] bool visible);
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
        // Snapshot the press before polling so a concurrent raw up/down cannot
        // attach a later press to the recording being opened.
        var copyPress = side?.CurrentOrNext;
        bool copyPolled = held(config.DictationKey);
        bool copy = copyPolled || copyPress is { RawDown: true, State: Permit.Capture };
        var directPress = separate ? directSide?.CurrentOrNext : null;
        bool directPolled = separate && held(directKey);
        bool direct = directPolled || directPress is { RawDown: true, State: Permit.Capture };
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
        bool down = held(activeKey);
        if (press != null)
        {
            var state = press.Check(Environment.TickCount);
            if (state != Permit.Capture) return End(state, state == Permit.Released ? "raw" : press.InvalidReason);
        }
        // Once Windows reports a held key, a release wins even if its matching
        // window message is still queued. Never switch to a newer raw press.
        if (down) polling = true;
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
    readonly bool onRelease, waitForStop;
    readonly Func<long> now;
    readonly AudioBuffer? buffer;
    // The gate lock protects permission, counters and the packet ring. Only the
    // consumer and diagnostic snapshots need the separate processing lock.
    readonly object sync = new(), processing;
    internal const int PacketStallMs = 250;
    const int TimestampToleranceMs = 40;
    const long SampleTicks = TimeSpan.TicksPerSecond / 16000;
    long lastPacketAt, expectedQpc, lastPosition;
    long? maxPacketGapMs, releaseGapMs;
    bool closed, awaitingStop, detailed;
    Permit? endReason;
    long receivedSamples, silentSamples, processedSamples;
    int packets, segments, gaps, clockGaps, discarded, discardedOnGap, rejectedSegment;
    readonly long started;
    bool firstGap;
    long firstPacketMs;

    // Real recorders always use the bounded buffer. Direct replay uses the
    // same consumer synchronously with a caller-controlled packet clock.
    public VoiceGate(IVoiceDetector detector, Action<Clip> emit, Func<Permit> permission, bool onRelease = false,
        SegmentCounter? counter = null, int press = 0, long? pressedAt = null, bool detailed = false,
        bool waitForStop = false, Func<long>? clock = null, bool buffered = false, int bufferMs = 256,
        ITeamPauseAdvisor? pauseAdvisor = null, int minTeamSpeechMs = 0)
    {
        this.permission = permission;
        this.onRelease = onRelease;
        this.waitForStop = (waitForStop || buffered) && onRelease;
        this.detailed = detailed;
        now = clock ?? (static () => Environment.TickCount64);
        started = pressedAt ?? now();
        processing = buffered ? new() : sync;
        phrases = new(detector, clip =>
        {
            lock (sync)
            {
                var state = permission();
                bool approved = onRelease ? endReason == Permit.Released && state == Permit.Released
                    : (!closed || endReason == Permit.Released) && state is Permit.Capture or Permit.Released;
                if (!approved)
                {
                    if (onRelease) endReason = Permit.Invalid;
                    rejectedSegment = clip.Segment;
                    discarded++;
                    return;
                }
                segments++;
            }
            emit(clip);
        }, onRelease, counter, press, pauseAdvisor, minTeamSpeechMs) { Detailed = detailed };
        if (buffered) buffer = new(sync, bufferMs, Consume, CheckIdle);
    }

    public VoiceStats Stats => Snapshot.Stats;
    internal bool HasPackets => Volatile.Read(ref packets) > 0;
    internal bool AwaitingStop { get { lock (sync) return awaitingStop; } }
    internal int Gaps => Volatile.Read(ref gaps) + Volatile.Read(ref clockGaps);
    internal int ShortDropped { get { lock (processing) return phrases.ShortDropped; } }
    internal AudioSnapshot Snapshot => ReadStats(false);

    // A progress report can wait for the next tick. Never block the key and
    // recorder control loop on an in-flight detector call just to log levels.
    internal bool TryReadStats(bool finishWindow, out AudioSnapshot snapshot)
    {
        snapshot = default;
        if (!Monitor.TryEnter(processing)) return false;
        try { snapshot = ReadStats(finishWindow); return true; }
        finally { Monitor.Exit(processing); }
    }

    internal AudioSnapshot ReadStats(bool finishWindow)
    {
        lock (processing)
        lock (sync)
        {
            var snapshot = new AudioSnapshot(new(packets, receivedSamples / 16, silentSamples / 16,
                phrases.VoicedFrames, segments, Gaps, discarded + phrases.ClockDrops, endReason), firstGap,
                firstPacketMs, phrases.Levels, discardedOnGap + phrases.ClockDrops, rejectedSegment,
                phrases.Window, maxPacketGapMs, releaseGapMs, buffer?.PeakBufferedMs ?? 0,
                buffer?.Overruns ?? 0, buffer?.DroppedSamples ?? 0);
            if (finishWindow) phrases.Window = default;
            return snapshot;
        }
    }

    void DropBuffer()
    {
        if (phrases.HasSpeech) discarded++;
        phrases.Discard();
    }

    void SetDetail(bool enabled)
    {
        if (enabled == phrases.Detailed) return;
        phrases.Levels.EndRun(false);
        phrases.Window = default;
        phrases.Detailed = enabled;
    }

    void Consume(AudioPacket packet, ReadOnlySpan<short> pcm)
    {
        lock (processing)
        {
            SetDetail(packet.Detailed);
            if (onRelease && packet.StartSample != processedSamples)
                throw new InvalidOperationException("Non-contiguous microphone samples.");
            if (packet.Gap)
            {
                if (phrases.HasSpeech) discardedOnGap++;
                DropBuffer();
            }
            if (pcm.IsEmpty) return;
            phrases.Gate(true);
            phrases.FeedPacket(pcm, packet.Arrived, packet.Position, packet.Qpc);
            processedSamples = packet.StartSample + pcm.Length;
            Volatile.Write(ref clockGaps, phrases.ClockGaps);
        }
    }

    void CheckIdle(long at)
    {
        lock (processing) phrases.PollAt(at);
    }

    public bool Poll(bool? detailed = null)
    {
        lock (sync)
        {
            if (closed) return false;
            buffer?.Check();
            if (detailed is bool enabled) this.detailed = enabled;
            var at = now();
            if (!Allowed(at)) return false;
            if (buffer == null)
            {
                SetDetail(this.detailed);
                CheckIdle(at);
            }
            else if (!onRelease && packets != 0) buffer.Poll(at);
            return true;
        }
    }

    bool Allowed(long at)
    {
        if (closed) return false;
        var state = permission();
        if (onRelease && at - started > Utterances.MaxPressMs)
            state = Permit.TooLong;
        if (onRelease && state == Permit.Released && packets > 0)
        {
            releaseGapMs = at - lastPacketAt;
            if (releaseGapMs >= PacketStallMs) return Interrupt();
        }
        return state == Permit.Capture || Close(state);
    }

    bool Close(Permit state)
    {
        closed = true;
        endReason = state;
        awaitingStop = waitForStop && state == Permit.Released;
        if (buffer != null) buffer.Stop(discard: !awaitingStop);
        else if (!awaitingStop)
        {
            if (state == Permit.Released) phrases.Gate(false);
            else DropBuffer();
        }
        return false;
    }

    bool Interrupt()
    {
        gaps++;
        return Close(Permit.Gap);
    }

    // No new samples after release. Let the consumer finish only the authorized
    // prefix while the device stops. Late flags can still veto the whole press.
    internal void CompleteRelease()
    {
        lock (sync) if (!awaitingStop) return;
        buffer?.Join();
        lock (processing)
        lock (sync)
        {
            if (!awaitingStop) return;
            buffer?.Check();
            awaitingStop = false;
            // No incoming packets can advance receivedSamples after Close.
            if (processedSamples != receivedSamples)
            {
                Interrupt();
                DropBuffer();
            }
            else if (permission() != Permit.Released)
            {
                endReason = Permit.Invalid;
                DropBuffer();
            }
            else phrases.Gate(false);
        }
    }

    bool MissingAudio(long at, long position, long qpc)
    {
        // Shared mode device positions can use a different native sample rate.
        if (position > 0 && position < lastPosition) return true;
        if (expectedQpc > 0 && qpc > 0)
            return Math.Abs(qpc - expectedQpc) > TimestampToleranceMs * TimeSpan.TicksPerMillisecond;
        return at - lastPacketAt >= PacketStallMs;
    }

    public void Samples(ReadOnlySpan<byte> data, AudioClientBufferFlags flags, long devicePosition, long qpc)
    {
        long end = now();
        lock (sync)
        {
            if (closed && !awaitingStop) return;
            bool gap = (flags & AudioClientBufferFlags.DataDiscontinuity) != 0;
            if ((flags & AudioClientBufferFlags.TimestampError) != 0) qpc = devicePosition = 0;
            if (onRelease && packets > 0)
            {
                if (!closed && !data.IsEmpty)
                    maxPacketGapMs = Math.Max(maxPacketGapMs ?? 0, end - lastPacketAt);
                if (gap || MissingAudio(end, devicePosition, qpc))
                {
                    Interrupt();
                    return;
                }
            }
            if (!Allowed(end) || data.IsEmpty) return;
            var pcm = MemoryMarshal.Cast<byte, short>(data);
            if (++packets == 1) firstPacketMs = end - started;
            if (onRelease)
            {
                lastPacketAt = end;
                lastPosition = devicePosition;
                expectedQpc = qpc > 0 ? qpc + pcm.Length * SampleTicks : 0;
            }
            receivedSamples += pcm.Length;
            if (onRelease && receivedSamples > Utterances.MaxPressMs * 16)
            {
                Close(Permit.TooLong);
                return;
            }
            if (gap)
            {
                gaps++;
                if (packets == 1) firstGap = true;
            }
            bool silent = (flags & AudioClientBufferFlags.Silent) != 0;
            if (silent) silentSamples += pcm.Length;
            var packet = new AudioPacket(receivedSamples - pcm.Length, pcm.Length, end, devicePosition, qpc,
                silent, gap, detailed);
            if (buffer == null) Consume(packet, silent ? new short[pcm.Length] : pcm);
            else if (!buffer.Write(packet, pcm, onRelease))
            {
                if (onRelease) Interrupt();
                else if (!gap) gaps++;
            }
        }
    }

    internal void Drain() => buffer?.Drain();

    public void Discard()
    {
        lock (sync)
        {
            closed = true;
            if (awaitingStop) endReason = Permit.Invalid;
            awaitingStop = false;
            buffer?.Stop(discard: true);
        }
        // Never join while holding the lock needed by the consumer to finish.
        buffer?.Join();
        lock (processing) DropBuffer();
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
        var recorder = new AudioRecorder(microphone ? RecorderSlot.Microphone : RecorderSlot.Cable);
        Permit Permission() => ct.IsCancellationRequested || recorder.Failed
            ? Permit.Invalid : keys?.Check() ?? Permit.Capture;

        var state = Permission();
        if (state != Permit.Capture)
        {
            string reason = ct.IsCancellationRequested ? "canceled" : EndReason(state);
            log.Info("audio.skipped", $"{trace} reason={reason} audioStage={audioStage}{keys?.EndFields}");
            if (request is { Current: true } && state == Permit.Released)
                warn("麦克风尚未就绪，请等出现“录音中”再说话。");
            return;
        }

        if (request != null) phaseChanged?.Invoke(request, ReplyPhase.Preparing);
        string id = microphone ? config.Microphone : config.TeamInput;
        if (string.IsNullOrEmpty(id) || (microphone && id == config.TeamInput)) throw new InvalidOperationException();
        long started = Environment.TickCount64;
        var adaptive = microphone ? null : new TeamPauseAdaptive();
        var gate = new VoiceGate(detector, submit, Permission, request != null, counter, request?.Press ?? 0,
            keys?.PressedAt, log.Detailed, waitForStop: true, buffered: true, pauseAdvisor: adaptive,
            minTeamSpeechMs: microphone ? 0 : Utterances.MinTeamSpeechMs);
        var reports = new AudioReports(log, trace, microphone);

        bool opened = false, ready = false;
        long nextReport = 0;
        void Observe()
        {
            if (!opened)
            {
                opened = true;
                log.Info("audio.open", $"{trace} ms={Environment.TickCount64 - started}");
            }
            if (!ready && request != null && gate.HasPackets)
            {
                ready = true;
                phaseChanged?.Invoke(request, ReplyPhase.Recording);
            }
            reports.Poll(gate);
            if (!log.Detailed) nextReport = 0;
            else if (nextReport == 0) nextReport = Environment.TickCount64 + 5000;
            else if (Environment.TickCount64 >= nextReport && gate.TryReadStats(!microphone, out var detail))
            {
                log.Debug("audio.stats", $"{trace} {detail.Fields(true, !microphone)}{keys?.EndFields}");
                nextReport = Environment.TickCount64 + 5000;
            }
        }
        try { await recorder.RunAsync(id, gate, ct, Observe, log); }
        finally
        {
            audioStage = recorder.Stage;
            bool deviceFailed = gate.AwaitingStop || recorder.Failed;
            gate.Discard();
            var snapshot = gate.Snapshot;
            var stats = snapshot.Stats;
            string reason = ct.IsCancellationRequested ? "canceled" : deviceFailed ? "device" :
                EndReason(stats.End);
            reports.Close(snapshot, reason, keys?.EndFields);
            if (adaptive is { HasData: true })
                log.Info("audio.adaptive", $"{trace} {adaptive.SummaryFields} shortDropped={gate.ShortDropped}");
            if (!deviceFailed && request is { Current: true } && stats.Segments == 0)
                warn(stats.End switch
                {
                    Permit.TooLong => $"单次{config.DictationLabel}限 15 秒，请松开后分句重说。",
                    Permit.Gap => "麦克风录音中断，未复制，请重说。",
                    Permit.Released when stats.Packets == 0 => "麦克风尚未就绪，请等出现“录音中”再说话。",
                    Permit.Released => "未检测到人声，未复制。",
                    _ => $"{config.DictationLabel}已取消，未复制。"
                });
        }
    }
}
