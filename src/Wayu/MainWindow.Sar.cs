using System.IO;
using System.Windows;
using System.Windows.Controls;
using NAudio.CoreAudioApi;

namespace Wayu;

public partial class MainWindow
{
    private void OpenSarGuide(object sender, System.Windows.RoutedEventArgs e)
    {
        try { BrowseRelease("https://github.com/wxt328345174/Wayu/blob/main/docs/voice.md"); }
        catch { Feedback.Text="无法打开浏览器，请查看安装包中的 docs/voice.md。"; }
    }

    SarHostClient? sarHost;

    bool routeChanging,sarQuarantined;
    readonly bool syntheticSar;
    AudioSelections? draft;
    List<PlaybackChoice> sarPlayback=[];
    List<AudioChoice> sarCapture=[];

    static bool CoversActual(SarHostClient? host,AudioRouting actual,bool japan)=>
        host?.Healthy==true&&
        (!actual.Receive(japan)||host.Endpoints.Rx!=null&&host.Route.RxName==actual.RxName)&&
        (!actual.Send(japan)||host.Endpoints.Tx!=null&&host.Route.TxName==actual.TxName)&&
        (host.Endpoints.Rx==null||host.Route.RxName==actual.RxName)&&
        (host.Endpoints.Tx==null||host.Route.TxName==actual.TxName);
    void InitializeSarUi()
    {
        SarRouteExpander.Expanded += RouteExpansionChanged;
        SarRouteExpander.Collapsed += RouteExpansionChanged;
        ResetSarDraft();
        KeepAudioHost.IsChecked=settings.AudioHostBackground==true;
        LoginAudioHost.IsChecked=settings.AudioHostLogin;
        Loaded+=RestorePreparedSar;
    }

    async void RestorePreparedSar(object sender,RoutedEventArgs e)
    {
        // Only the first load of this window restores the already-authorized
        // preparation scope. Tray restores after a failure do not retry it.
        Loaded-=RestorePreparedSar;
        var plan=settings.AudioRouting;
        if(syntheticSar||closing||!AudioRouting.ShouldRestore(plan,settings.JapanMode)||sarHost!=null)return;
        if(await InspectSarDriverAsync()!=SarProvisionState.Ready||closing)return;
        Feedback.Text="正在准备声卡…";
        WorkspaceHeader.IsEnabled=WorkspaceBody.IsEnabled=false;
        try
        {
            if(await RebuildSarAsync(plan,false,false)&&!closing)
                Feedback.Text=CoversActual(sarHost,plan!,settings.JapanMode)?"声卡已准备。":"请检查声卡状态。";
            if(!closing){LoadDevices();RefreshVoiceDevices();RefreshSarStatus();RefreshCaptionHints();}
        }
        finally{if(!closing&&running==null)WorkspaceHeader.IsEnabled=WorkspaceBody.IsEnabled=true;}
    }

    AudioSelections Applied(Options config)=>AudioSelections.Resolve(config,sarPlayback.Select(x=>x.Id));

    AudioRouting SavedNames => settings.AudioRouting is { Valid: true } plan ? plan : new();
    internal bool HasPendingSarChanges => draft != null || SarRxName.Text.Trim() != SavedNames.RxName ||
        SarTxName.Text.Trim() != SavedNames.TxName;

    void ResetSarDraft()
    {
        draft = null;
        refreshing = true;
        try { SarRxName.Text = SavedNames.RxName; SarTxName.Text = SavedNames.TxName; }
        finally { refreshing = false; }
    }

    void DiscardSarDraft(object sender, RoutedEventArgs e)
    {
        ResetSarDraft();
        ShowSarDevices(sarCapture);
        RefreshSarStatus();
    }

    void SarNameChanged(object sender, TextChangedEventArgs e)
    {
        if (ready && !refreshing) RefreshSarStatus();
    }

    string PlannedGameDevice(bool output)
    {
        string name=(output?SarRxName.Text:SarTxName.Text).Trim();
        return AudioRouting.ValidName(name)?name:(output?"瓦语扬声器":"瓦语麦克风");
    }

    bool? sarRouteExpanded;
    bool updatingRoute;
    void RouteExpansionChanged(object sender, RoutedEventArgs e)
    {
        if (!updatingRoute && e.OriginalSource == SarRouteExpander)
        {
            sarRouteExpanded = SarRouteExpander.IsExpanded;
            RefreshRouteExpansion();
        }
    }

    void RefreshRouteExpansion()
    {
        var s = draft ?? Applied(settings);
        bool expand = sarRouteExpanded ?? (settings.TeamVoiceEnabled || settings.VoiceOutputEnabled ||
            HasPreparedSar || s.WantsRx || s.WantsTx || s.WantsGame);
        updatingRoute = true;
        SarRouteExpander.IsExpanded = expand;
        updatingRoute = false;
        SarRouteExpander.Header = expand ? "游戏虚拟声卡" : $"游戏虚拟声卡（队友语音或游戏内{settings.TargetLanguageLabel}播报时展开配置）";
        GameOutputHint.Text = settings.TeamVoiceEnabled && Device.SelectedItem == null ?
            "请选择（听队友选「瓦语扬声器」）" : s.GameOutput.Kind == GameDeviceKind.PhysicalPlayback ? "设备不可用" : "请选择";
        var play = sarPlayback.FirstOrDefault(x => x.IsDefault);
        var mic = sarCapture.FirstOrDefault(x => x.IsDefault);
        bool available = play != null && play.Id != s.ListenOutput || mic != null && mic.Id != s.Microphone;
        FillDefaultDevicesButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        FillDefaultDevicesButton.IsEnabled = running == null && !routeChanging;
        DeviceRecommendation.Text = string.Join("  ·  ", new[]
        {
            play == null ? null : $"系统默认耳机：{play.Label}",
            mic == null ? null : $"系统默认麦克风：{mic.Label}"
        }.OfType<string>());
        DeviceRecommendation.Visibility = DeviceRecommendation.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        FillDefaultDevicesButton.ToolTip = string.Join("、", new[] { play?.Label, mic?.Label }.OfType<string>());
    }

    void FillDefaultDevices(object sender, RoutedEventArgs e)
    {
        if (running != null || routeChanging) return;
        var applied = Applied(settings);
        var current = draft ?? applied;
        var play = sarPlayback.FirstOrDefault(x => x.IsDefault);
        var mic = sarCapture.FirstOrDefault(x => x.IsDefault);
        var next = current with { ListenOutput = play?.Id ?? current.ListenOutput, Microphone = mic?.Id ?? current.Microphone };
        if (next == current) return;
        draft = next == applied ? null : next;
        refreshing = true;
        try
        {
            if (play != null) ListenOutput.SelectedItem = play;
            if (mic != null) Mic.SelectedItem = mic;
        }
        finally { refreshing = false; }
        RefreshSarStatus();
        Confirm("已填入当前系统设备，点「一键配置」或「开始翻译」后生效。");
    }

    string? cachedRxId, cachedTxId;
    string cachedRxFriendlyName = "", cachedTxFriendlyName = "";
    void CacheGameDevices(bool force = false)
    {
        var host = sarHost;
        string? rx = host?.Healthy == true ? host.Endpoints.Rx : null;
        string? tx = host?.Healthy == true ? host.Endpoints.Tx : null;
        if (force || rx != cachedRxId) cachedRxFriendlyName = ActualGameDevice(true);
        if (force || tx != cachedTxId) cachedTxFriendlyName = ActualGameDevice(false);
        (cachedRxId, cachedTxId) = (rx, tx);
    }

    string ActualGameDevice(bool output)
    {
        var host=sarHost;string? id=output?host?.Endpoints.Rx:host?.Endpoints.Tx;
        if(host?.Healthy==true&&!string.IsNullOrEmpty(id))
        {
            try{using var e=new MMDeviceEnumerator();using var d=e.GetDevice(id);return d.FriendlyName;}catch{}
        }
        return PlannedGameDevice(output);
    }

    bool playbackFailed;
    void ShowSarDevices(IReadOnlyList<AudioChoice> devices)
    {
        CacheGameDevices(true);
        var keep=draft;
        sarCapture=devices.Where(d=>!VoiceOutputCheck.IsVirtualAudioAdapter(d.Adapter)&&GameDevicePlan.ValidId(d.Id)).ToList();
        playbackFailed=false;
        try{sarPlayback=listPlaybackDevices().Where(d=>!VoiceOutputCheck.IsVirtualAudioAdapter(d.Adapter)&&GameDevicePlan.ValidId(d.Id)).ToList();}
        catch(Exception ex){appLog.Error("audio.playback_devices_failed",ex);sarPlayback=[];playbackFailed=true;Feedback.Text="暂时无法列出播放设备，请稍后刷新。";}
        var selection=keep??Applied(settings);
        refreshing=true;
        try
        {
            Mic.ItemsSource=sarCapture;Mic.SelectedItem=sarCapture.FirstOrDefault(x=>x.Id==selection.Microphone);
            ListenOutput.ItemsSource=sarPlayback;ListenOutput.SelectedItem=sarPlayback.FirstOrDefault(x=>x.Id==selection.ListenOutput);
            var gameOut=AudioSelections.GameChoices(true,settings.JapanMode,PlannedGameDevice(true),
                sarPlayback.Select(x=>(x.Id,x.Label)),cachedRxFriendlyName);
            var gameIn=AudioSelections.GameChoices(false,settings.JapanMode,PlannedGameDevice(false),
                sarCapture.Select(x=>(x.Id,x.Label)),cachedTxFriendlyName);
            Device.ItemsSource=gameOut;Device.SelectedItem=gameOut.FirstOrDefault(x=>x.Plan==selection.GameOutput);
            GameVoiceInput.ItemsSource=gameIn;GameVoiceInput.SelectedItem=gameIn.FirstOrDefault(x=>x.Plan==selection.GameInput);
            var spoken=AudioSelections.EnglishChoices(sarPlayback.Select(x=>(x.Id,x.Label)),PlannedGameDevice(false),cachedTxFriendlyName);
            var grouped=System.Windows.Data.CollectionViewSource.GetDefaultView(spoken);
            grouped.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(EnglishDeviceChoice.Group)));
            EnglishDestination.ItemsSource=grouped;EnglishDestination.SelectedItem=spoken.FirstOrDefault(x=>x.Target==selection.Destination&&
                (x.Target==EnglishDeliveryTarget.Game||x.LocalId==selection.LocalOutput));
            GameOutputHint.Text=selection.GameOutput.Kind==GameDeviceKind.PhysicalPlayback?"设备不可用":"请选择";
            GameInputHint.Text=selection.GameInput.Kind==GameDeviceKind.PhysicalCapture?"设备不可用":"请选择";
            MicHint.Text=string.IsNullOrEmpty(selection.Microphone)?"请选择":"设备不可用";
            ListenHint.Text=string.IsNullOrEmpty(selection.ListenOutput)?"请选择":"设备不可用";
            EnglishHint.Text=string.IsNullOrEmpty(selection.LocalOutput)?"请选择":"设备不可用";
        }
        finally{refreshing=false;}
        RefreshSarModeVisibility();RefreshSarStatus();
    }

    void RefreshSarModeVisibility()
    {
        SarGameInputLabel.Visibility=GameVoiceInput.Visibility=EnglishDestinationLabel.Visibility=EnglishDestination.Visibility=
            SarTxName.Visibility=SarTxNameLabel.Visibility=Visibility.Visible;
    }

    void InferVirtualRole(bool receive)
    {
        var s = draft ?? Applied(settings);
        if (settings.AudioRouting is { Mode: SarRouteMode.LocalOnly } ||
            (receive ? s.GameOutput : s.GameInput).Kind != GameDeviceKind.Unspecified) return;
        draft = receive ? s with { GameOutput = new(GameDeviceKind.SarRx) }
            : s with { GameInput = new(GameDeviceKind.SarTx) };
        var combo = receive ? Device : GameVoiceInput;
        refreshing = true;
        try { combo.SelectedItem = combo.Items.Cast<GameDeviceChoice>().FirstOrDefault(x =>
            x.Plan == (receive ? draft.GameOutput : draft.GameInput)); }
        finally { refreshing = false; }
        RefreshSarStatus();
    }

    void DeviceSelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(ready&&!refreshing)
        {
            var previous=draft??Applied(settings);
            var english=EnglishDestination.SelectedItem as EnglishDeviceChoice;
            draft=previous with{
                GameOutput=(Device.SelectedItem as GameDeviceChoice)?.Plan??previous.GameOutput,
                GameInput=(GameVoiceInput.SelectedItem as GameDeviceChoice)?.Plan??previous.GameInput,
                Microphone=(Mic.SelectedItem as AudioChoice)?.Id??previous.Microphone,
                ListenOutput=(ListenOutput.SelectedItem as PlaybackChoice)?.Id??previous.ListenOutput,
                Destination=english?.Target??previous.Destination,
                LocalOutput=english?.Target==EnglishDeliveryTarget.Game?previous.LocalOutput:english?.LocalId??previous.LocalOutput,
                LocalVolume=Applied(settings).LocalVolume
            };
            if (draft.GameOutput != previous.GameOutput || draft.GameInput != previous.GameInput ||
                draft.Destination != previous.Destination || draft.LocalOutput != previous.LocalOutput) sarRouteExpanded = true;
            if (sender == EnglishDestination && draft.WantsGame)
                InferVirtualRole(receive: false);
            if(draft==Applied(settings))draft=null;
            RefreshSarStatus();
        }
    }

    string DraftStatus(AudioSelections s)=>s.WantsGame&&!s.WantsTx?
        "开始翻译时应用 · 游戏输入未选瓦语":"开始翻译时自动应用";

    const string MicDenied = "Windows 禁止桌面应用访问麦克风。";
    const string MicMuted = "本人麦克风已静音或音量为零。";

    internal Func<Options, bool>? ReceiveReadyOverride { get; init; }
    internal Func<Options, string?>? MicProblemOverride { get; init; }

    string? MicProblem(Options config)
    {
        if(!TalkKey.CanDictate(config))return $"请选择有效的{config.DictationLabel}快捷键。";
        if (syntheticSar && MicProblemOverride != null) return MicProblemOverride(config);
        if(string.IsNullOrEmpty(config.Microphone))return "请选择本人麦克风。";
        if(syntheticSar)return AudioDeviceResolver.Microphone(config.Microphone,sarCapture)!=null?null:"本人麦克风已离线，请重新选择。";
        if(!TeamListenCheck.IsMicrophoneAccessAllowed())return MicDenied;
        try
        {
            using var e=new MMDeviceEnumerator();using var mic=e.GetDevice(config.Microphone);
            if(!SarWindowsIdentity.Physical(mic,DataFlow.Capture))return "本人麦克风已离线，请重新选择。";
            using var v=mic.AudioEndpointVolume;
            if(v.Mute||v.MasterVolumeLevelScalar<TeamListenCheck.MinVolume)return MicMuted;
        }
        catch{return "本人麦克风不可用，请检查连接。";}
        return null;
    }

    int lastMonitorError;
    bool lastMonitorCompat;
    const string MonitorFailure="收听设备播放失败，请检查语音收听";
    SarHostStatus? ActiveMonitor(Options config)
    {
        var host=sarHost;
        if(!Applied(config).WantsRx||host?.Healthy!=true)return null;
        return MatchingMonitor(config,host.Status);
    }
    internal static SarHostStatus? MatchingMonitor(Options config,SarHostStatus status)
    {
        var plan=config.AudioRouting;
        return status.Healthy&&plan?.Receive(config.JapanMode)==true&&status.Route is {} route&&route.Receive(config.JapanMode)&&
            route.RxName==plan.RxName&&route.PhysicalPlayback==config.TeamListenOutput&&
            plan.PhysicalPlayback==config.TeamListenOutput?status:null;
    }
    int ActiveMonitorError(Options config)=>ActiveMonitor(config)?.MonitorError??0;
    bool ReceiveReady(Options config)
    {
        if (syntheticSar) return ReceiveReadyOverride?.Invoke(config) ?? false;
        var plan=config.AudioRouting;var host=sarHost;
        return Applied(config).WantsRx&&plan?.Receive(config.JapanMode)==true&&host?.CanReceive==true&&
            host.Endpoints.Rx!=null&&host.Route.RxName==plan.RxName&&config.TeamListenOutput==host.Route.PhysicalPlayback&&plan.PhysicalPlayback==config.TeamListenOutput;
    }

    internal static TeamListenReport SarReport(string? issue)
    {
        if(issue==null)return new(TeamListenState.Ok,"就绪","设备已核对","","设备已核对。",null);
        var state = issue switch
        {
            MicDenied => TeamListenState.MicrophoneAccessDenied,
            MicMuted => TeamListenState.EndpointMuted,
            _ => TeamListenState.TargetUnavailable
        };
        return new(state, "待处理", issue, "", issue,
            issue switch { MicDenied => "mic_access_denied", MicMuted => "audio_muted", _ => "voice_route" });
    }

    // Saved device intent and actual control ownership are separate. Never
    // remove an existing virtual endpoint just because its physical consumer
    // changes or because the UI disconnects.
    static string CurrentHostPath()=>Path.Combine(SarIpc.RuntimeDirectory(SarIpc.Root,SarHostClient.PackageSource),SarIpc.HostExe);

    internal async Task<bool> RestartAudioHostAsync(CancellationToken ct=default)
    {
        if(sarHost is not { IsOutdated:true } host||closing||running!=null||routeChanging||VoiceBusy||
            HasPendingSarChanges||ct.IsCancellationRequested)return false;
        routeChanging=true;
        try
        {
            RefreshLanguageControls();
            await host.StopAsync(false);
            // The shutdown reply can precede release of the single-instance mutex.
            for(int i=0;i<60&&AudioHostStartup.Running();i++)await Task.Delay(50);
            if(AudioHostStartup.Running())return false;
        }
        catch(Exception ex){appLog.Error("audio.setup_failed",ex);return false;}
        finally{sarHost=null;routeChanging=false;RefreshLanguageControls();RefreshSarStatus();}
        if(closing||running!=null)return false;
        bool ok=await RebuildSarAsync(settings.AudioRouting,permitPrompt:true,savePlan:false);
        RefreshSarStatus();
        return ok&&sarHost is {Healthy:true,IsOutdated:false};
    }

    async Task<bool> RebuildSarAsync(AudioRouting? plan,bool permitPrompt,bool savePlan,Options? applied=null)
    {
        if(routeChanging||closing||sarQuarantined)return false;
        routeChanging=true; RefreshLanguageControls();
        var prior=settings with{};
        var next=applied??settings with{};
        bool needs=plan is {Valid:true}&&(plan.Receive(settings.JapanMode)||plan.Send(settings.JapanMode));
        bool disabling=savePlan&&plan?.Mode==SarRouteMode.LocalOnly;
        bool saved=false;
        try
        {
            if(syntheticSar)
            {
                if(needs){Feedback.Text="离线设备夹具不创建虚拟硬件。";return false;}
                if(savePlan&&applied!=null)
                {if(!Equals(settings,next)&&!TrySave(next))return false;Applied(next).CopyApplied(settings,next);}
                return true;
            }
            if(needs&&sarHost?.Healthy!=true&&await InspectSarDriverAsync()!=SarProvisionState.Ready)
            {Feedback.Text="SAR 声卡未就绪，请在语音设备中安装或重启。";return false;}
            if(disabling)
            {
                // Persist the revocation first. A failed scheduler removal cannot
                // reinterpret the old device plan as newly authorized.
                next.AudioHostLogin=false;
                if(!TrySave(next))return false;
                Applied(next).CopyApplied(settings,next);
                settings.AudioHostLogin=false;
                refreshing=true;LoginAudioHost.IsChecked=false;refreshing=false;
                SarIpc.SaveIntent(SarIpc.Root,null);
                if(sarHost==null&&AudioHostStartup.Running())AttachSarHost(await SarHostClient.ConnectAsync(false));
                if(sarHost!=null)await sarHost.StopAsync(true);
                sarHost=null;
                if(!await AudioHostStartup.Set(false,""))
                {Feedback.Text="声卡已停用；登录任务未确认移除，请重试。";return false;}
                return true;
            }
            if(!needs)
            {
                // No new virtual authority; physical-game input is always silent.
                if(sarHost==null&&AudioHostStartup.Running())AttachSarHost(await SarHostClient.ConnectAsync(false));
                if(sarHost==null)
                {
                    if(savePlan&&applied!=null){if(!TrySave(next))return false;Applied(next).CopyApplied(settings,next);}
                    return true;
                }
                if(plan is not {Valid:true})return false;
            }

            if(sarHost==null)AttachSarHost(await SarHostClient.ConnectAsync());
            if(closing)return false;
            var h=sarHost!;
            bool change=(h.Endpoints.Rx!=null||h.Endpoints.Tx!=null)&&!CoversActual(h,plan!,settings.JapanMode);
            if(change&&!permitPrompt)
            {
                if(h.Healthy)throw new InvalidOperationException("Audio host endpoint change requires approval.");
            }
            Feedback.Text="正在重新核对虚拟设备…";
            if(savePlan||!Equals(prior,next))
            {
                if(!TrySave(next))return false;
                saved=true;
            }
            var selected=Applied(next);
            bool tx=selected.WantsTx&&plan!.Send(false);
            string mic=tx?SarMicBridge.Device(next,plan!)??"":"";
            var intent=new SarHostIntent(plan!,settings.JapanMode,tx,mic,
                tx&&VoiceOutputCheck.ValidPtt(next)?next.GamePttKey:0,next.AudioHostBackground==true);
            await h.Configure(intent,change&&permitPrompt);
            if(next.AudioHostLogin&&intent.Background)
            {
                try
                {
                    if(!await AudioHostStartup.RefreshAuthorizedTarget(CurrentHostPath()))
                        Feedback.Text="登录恢复任务未核实，请重新设置。";
                }
                catch{Feedback.Text="登录恢复任务未核实，请重新设置。";}
            }
            if(savePlan&&applied!=null)Applied(next).CopyApplied(settings,next);
            settings.AudioHostBackground=next.AudioHostBackground;
            refreshing=true;try{KeepAudioHost.IsChecked=settings.AudioHostBackground==true;}finally{refreshing=false;}
            return true;
        }
        catch(Exception ex)
        {
            if(saved&&!TrySave(prior))sarQuarantined=true;
            appLog.Error("audio.setup_failed",ex);
            Feedback.Text=ex.Data["sarError"] switch
            {
                "driver_not_ready"=>"SAR 驱动未就绪，请检查安装状态，必要时重启电脑。",
                "endpoint_exists"=>"瓦语虚拟设备已存在，请退出其他瓦语实例后重新配置。",
                "name_conflict"=>"已有同名声音设备，请修改虚拟设备名称后重新配置。",
                "monitor_unavailable"=>"收听耳机不可用，请重新连接或选择在线耳机。",
                _=>"音频服务未就绪，请检查 SAR 驱动和设备后重新配置。"
            };
            return false;
        }
        finally{routeChanging=false; RefreshLanguageControls();}
    }

    void AttachSarHost(SarHostClient host)
    {
        sarHost=host;host.Diagnostics=appLog;timer.Start();
        host.Failed+=()=>Dispatcher.BeginInvoke(()=>{
            if(sarHost!=host)return;
            sarHost=null;host.Dispose();RefreshSarStatus();
            Feedback.Text="音频服务连接中断。暂停后可重新接入，独立本机功能不受影响。";
        });
    }

    internal static bool MustStopAudioHost(bool updating,bool? background) => !updating || background != true;

    async Task CloseSarHostAsync(bool updating)
    {
        var host=sarHost;sarHost=null;
        if(live==null)timer.Stop();
        try
        {
            // Only the updater can detach from an explicitly authorized host.
            bool stop=MustStopAudioHost(updating,settings.AudioHostBackground);
            if(stop&&!syntheticSar)
            {
                if(host is {Connected:false}){host.Dispose();host=null;}
                if(host==null&&AudioHostStartup.Running())host=await SarHostClient.ConnectAsync(false);
            }
            if(host!=null)
            {
                if(stop||!host.Background)await host.StopAsync(false);
                else await host.DetachAsync();
                appLog.Info("sar.closed",$"sarRxFrames={host.RxFrames} sarSkipped={host.Skipped} sarMonitorLost={host.MonitorDrops} sarMonitorUnderflows={host.MonitorUnderflows} sarSpeechLost={host.SpeechDrops}");
            }
        }
        catch(Exception ex){host?.Dispose();appLog.Error("audio.setup_failed",ex);Feedback.Text="音频服务未确认停止，请检查声卡状态。";}
    }

    async void ChangeBackgroundAudio(object sender,RoutedEventArgs e)
    {
        if(!ready||refreshing||syntheticSar||routeChanging||running!=null)return;
        bool keep=KeepAudioHost.IsChecked==true;
        if(keep && (!await ConfirmDialogAsync(new("后台音频","更新或异常关闭时，原声仍可通过虚拟麦克风传送。托盘退出会关闭声卡。是否允许？")) || running!=null || closing))
        {refreshing=true;KeepAudioHost.IsChecked=settings.AudioHostBackground==true;refreshing=false;return;}
        var next=settings with{AudioHostBackground=keep,AudioHostLogin=keep&&settings.AudioHostLogin};
        if(!keep&&settings.AudioHostLogin&&!await AudioHostStartup.Set(false,""))
        {Feedback.Text="登录启动未能关闭。";return;}
        if(settings.AudioRouting is {Valid:true} plan&&AudioRouting.ShouldRestore(plan,false))
        {
            if(!await RebuildSarAsync(plan,false,true,next))return;
        }
        else if(!TrySave(next))return;
        settings.AudioHostBackground=keep;settings.AudioHostLogin=next.AudioHostLogin;
        refreshing=true;LoginAudioHost.IsChecked=settings.AudioHostLogin;refreshing=false;
    }

    async void ChangeLoginAudio(object sender,RoutedEventArgs e)
    {
        if(!ready||refreshing||syntheticSar||routeChanging||running!=null)return;
        bool value=LoginAudioHost.IsChecked==true;
        try{
            if(value&&(settings.AudioHostBackground!=true||sarHost?.Healthy!=true))
                throw new InvalidOperationException();
            if(!await AudioHostStartup.Set(value,value?CurrentHostPath():""))throw new InvalidOperationException();
            if(!TrySave(settings with{AudioHostLogin=value}))
            {await AudioHostStartup.Set(settings.AudioHostLogin,settings.AudioHostLogin?CurrentHostPath():"");throw new IOException();}
            settings.AudioHostLogin=value;Feedback.Text=value?"登录时恢复音频服务。":"已关闭登录启动。";
        }
        catch{refreshing=true;LoginAudioHost.IsChecked=settings.AudioHostLogin;refreshing=false;Feedback.Text="请先配置声卡并允许后台通话。";}
    }
    internal static bool NeedsPlaybackAlignment(AudioSelections s,bool wantsLocal)=>
        s.WantsRx&&string.IsNullOrEmpty(s.ListenOutput)||wantsLocal&&s.WantsLocal&&string.IsNullOrEmpty(s.LocalOutput);

    internal static AudioSelections AlignPlayback(AudioSelections s,string id,bool wantsLocal)=>s with {
        ListenOutput=s.WantsRx&&string.IsNullOrEmpty(s.ListenOutput)?id:s.ListenOutput,
        LocalOutput=wantsLocal&&s.WantsLocal&&string.IsNullOrEmpty(s.LocalOutput)?id:s.LocalOutput };

    string AlignPlayback()
    {
        var choice=draft??Applied(settings);
        if(!NeedsPlaybackAlignment(choice,settings.CanVoiceOutput))return "";
        var fill=AudioDeviceResolver.Playback("",sarPlayback,true).Fill;
        if(fill==null)return "";
        draft=AlignPlayback(choice,fill.Id,settings.CanVoiceOutput);
        refreshing=true;
        try
        {
            if(draft.ListenOutput!=choice.ListenOutput)ListenOutput.SelectedItem=fill;
            if(draft.LocalOutput!=choice.LocalOutput)
                EnglishDestination.SelectedItem=EnglishDestination.Items.OfType<EnglishDeviceChoice>()
                    .FirstOrDefault(x=>x.Target==choice.Destination&&x.LocalId==fill.Id);
        }
        finally{refreshing=false;}
        return $"已选择播放耳机「{fill.Label}」";
    }

    async void ConfigureSar()=>await ApplySarSelectionsAsync();

    enum Repair { None, Defaults, Switch, Listen, Rx, Tx, Mic, UpgradeHost }
    Repair checklistAction;
    async void RepairAudio(object sender,RoutedEventArgs args)
    {
        if(closing||applyingSar||routeChanging||syntheticSar)return;
        var action=sender==ListenRepairButton?Repair.Mic:checklistAction;
        var host=sarHost;
        var selected=Applied(settings);
        try
        {
            if(action==Repair.Defaults&&host!=null)
            {
                await host.RepairDefaultsAsync(selected.ListenOutput,selected.Microphone);
                Feedback.Text=host.Status.RxDefaultConflict||host.Status.TxDefaultConflict?
                    "默认设备仍有冲突，请打开声音设置选择设备。":"已修复默认设备。";
            }
            else if(action==Repair.UpgradeHost)
            {
                if(running!=null||VoiceBusy||HasPendingSarChanges)
                {Feedback.Text="请先暂停翻译、结束试听并处理待应用的设备选择。";return;}
                if(!await ConfirmDialogAsync(new("更新音频服务","将重启虚拟声卡，通话会短暂中断。请在对局外操作，游戏已打开时可能需要重新选择语音设备。继续更新？")))return;
                Feedback.Text=await RestartAudioHostAsync()?"音频服务已更新。":"更新失败，请从托盘退出瓦语后重新打开。";
            }
            else if(action==Repair.Switch)
            {
                if(HasPendingSarChanges||VoiceBusy){Feedback.Text="请先处理待应用的设备选择或结束试听。";return;}
                if(!LoadDevices()||playbackFailed)return;
                var target=AudioDeviceResolver.Playback(selected.ListenOutput,sarPlayback,false).Switch;
                if(target==null)return;
                draft=selected with{ListenOutput=target.Id};
                if(await ApplySarSelectionsAsync(running!=null,running?.Token??default))
                    Feedback.Text=$"已切到「{target.Label}」。";
                else if(!closing)
                {
                    ResetSarDraft();
                    LoadDevices();
                }
            }
            else
            {
                string? id=action switch
                {
                    Repair.Mic=>AudioDeviceResolver.Microphone(selected.Microphone,sarCapture)?.Id,
                    Repair.Listen=>selected.ListenOutput,
                    Repair.Rx=>host?.Endpoints.Rx,
                    Repair.Tx=>host?.Endpoints.Tx,
                    _=>null
                };
                if(string.IsNullOrEmpty(id))return;
                bool ok=await Task.Run(()=>
                {
                    using var e=new MMDeviceEnumerator();
                    using var d=RenderSetup.Endpoint(e,id,action is Repair.Mic or Repair.Tx?DataFlow.Capture:DataFlow.Render);
                    bool verified=action switch
                    {
                        Repair.Mic=>SarWindowsIdentity.Physical(d,DataFlow.Capture),
                        Repair.Listen=>SarWindowsIdentity.Physical(d,DataFlow.Render),
                        Repair.Rx=>SarWindowsIdentity.LogicalId(d)==SarWire.RxId,
                        Repair.Tx=>SarWindowsIdentity.LogicalId(d)==SarWire.TxId,
                        _=>false
                    };
                    return verified&&SarWindowsIdentity.TryUnmuteEndpoint(d,action is Repair.Mic or Repair.Listen ? 0.5f : 1f);
                });
                if(ok&&action==Repair.Mic)ShowListenReport(SarReport(null),appLog);
                Feedback.Text=ok?"已解除静音。":"无法解除静音，请打开声音设置检查设备。";
            }
            RefreshSarStatus();
        }
        catch{Feedback.Text="设备状态已变化，请刷新设备后重试。";}
    }
    bool applyingSar;
    internal Task<bool> ApplySarSelectionsAsync(CancellationToken ct = default) => ApplySarSelectionsAsync(false, ct);

    async Task<bool> ApplySarSelectionsAsync(bool starting, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || closing || applyingSar || driverInstalling ||
            routeChanging || !starting && running != null || VoiceBusy) return false;
        applyingSar = true; RefreshLanguageControls();
        AudioCard.IsEnabled = false;
        if (!starting) StartButton.IsEnabled = false;
        try { return await ApplySarCoreAsync(starting, ct); }
        finally
        {
            applyingSar = false; RefreshLanguageControls();
            AudioCard.IsEnabled = true;
            if (!starting && !closing) StartButton.IsEnabled = true;
        }
    }

    async Task<bool> ApplySarCoreAsync(bool starting, CancellationToken ct)
    {
        if(sarQuarantined){Feedback.Text="虚拟设备尚未关闭，请先重启瓦语。";return false;}
        if (!LoadDevices() || playbackFailed) return false;
        string aligned=starting?"":AlignPlayback();
        var choice=(draft??Applied(settings)) with{LocalVolume=Applied(settings).LocalVolume};
        bool listenReady=sarPlayback.Any(x=>x.Id==choice.ListenOutput);
        var old=settings.AudioRouting;
        var current=Applied(settings);
        // Changing a physical device must not undo an explicit disable of retained virtual roles.
        bool keepDisabled=starting&&old is {Mode:SarRouteMode.LocalOnly}&&
            (!choice.WantsRx||current.WantsRx)&&(!choice.WantsTx||current.WantsTx);
        var rxName = SarRxName.Text.Trim();
        var txName = SarTxName.Text.Trim();
        var plan = keepDisabled ? old! with { RxName = rxName, TxName = txName }
            : choice.Prepared(old, rxName, txName, settings.JapanMode, listenReady);
        // A new, incomplete Rx intent is saved as pending; do not fabricate a
        // monitor or build Rx with an unknown device.
        if(!plan.Valid){Feedback.Text="请检查接收、发送设备名称与收听设备。";return false;}
        var next=choice.Apply(settings,plan);
        var actual=plan;
        bool virtualNeeded=actual.Receive(settings.JapanMode)||actual.Send(settings.JapanMode);
        if(virtualNeeded&&!syntheticSar&&sarHost?.Healthy!=true)
        {
            var installed=await InspectSarDriverAsync();
            if (closing || ct.IsCancellationRequested) return false;
            if(installed!=SarProvisionState.Ready&&
                (starting||!await OfferSarInstallationAsync(installed)))
            {
                // Keep selected physical devices and pending roles, without
                // claiming permission to create a virtual device. The session
                // can still start every independent feature; one-click can
                // finish the selected virtual roles after installation.
                if (closing || ct.IsCancellationRequested) return false;
                var pending=choice.Apply(settings,old);
                if(!TrySave(pending))return false;
                Applied(pending).CopyApplied(settings,pending);draft=null;
                LoadDevices();RefreshVoiceDevices();RefreshSarStatus();RefreshCaptionHints();
                Feedback.Text=(aligned.Length>0?aligned+" · ":"")+"SAR 待配置 · 独立功能仍可使用";
                return starting;
            }
        }
        bool change=virtualNeeded&&(choice.WantsRx||choice.WantsTx||sarHost!=null)&&!CoversActual(sarHost,actual,settings.JapanMode);
        if(change && starting && (!IsVisible || WindowState == WindowState.Minimized))
        {
            // BlockStart reports this once through the tray.
            Feedback.Text="请打开瓦语，在翻译设置中确认创建虚拟声卡。";
            return false;
        }
        if(change && !await ConfirmDialogAsync(new(starting?"开始翻译前配置语音设备":"一键配置",
            (sarHost?.Endpoints.Tx!=null?"增补或改名需重建虚拟设备，游戏可能需要重选。":"创建所选虚拟声卡？游戏内须选同名设备。") +
            (actual.Send(settings.JapanMode)?"\n瓦语麦克风会传出本人原声，暂停翻译也不会静音。":"")), ct))
        {
            Feedback.Text="已取消配置，保留待应用的设备选择。";
            return false;
        }
        if (closing || ct.IsCancellationRequested || routeChanging || starting != (running != null)) return false;
        // Commit as one operation. A late stop waits for configuration or compensation.
        next = choice.Apply(settings, plan);
        bool ok = await RebuildSarAsync(plan, true, true, next);
        if(ok)
        {
            ResetSarDraft();
            LoadDevices();RefreshVoiceDevices();RefreshSarStatus();RefreshCaptionHints();
            Confirm(aligned.Length==0?"配置完成。":aligned+"，配置完成。");
            if(choice.WantsGame&&!choice.WantsTx)Feedback.Text=(aligned.Length>0?aligned+" · ":"")+"本机已配置 · 游戏输入待选择";
        }
        return ok;
    }
    bool HasPreparedSar=>sarHost!=null||AudioRouting.ShouldRestore(settings.AudioRouting,false);
    bool CanDisableSar=>!closing&&!routeChanging&&!sarQuarantined&&running==null&&!VoiceBusy&&HasPreparedSar;

    async void DisableSar(object sender,RoutedEventArgs e)
    {
        if(!CanDisableSar)return;
        if(!await ConfirmDialogAsync(new("停用虚拟设备","停用将撤下瓦语声卡，游戏可能回退真实麦克风。需要时重新一键配置。")) || closing || running!=null || routeChanging)return;
        await DisableSarAsync();
    }

    internal async Task<bool> DisableSarAsync()
    {
        if(!CanDisableSar)return false;
        var prior=settings.AudioRouting;
        // Explicit disable withdraws the prepared authority, not the selected
        // game roles, actual physical IDs, destination, or custom names.
        var disabled=prior is {Valid:true}?prior.WithoutVirtualDevices():new AudioRouting{Mode=SarRouteMode.LocalOnly,KeepPaused=true};
        var next=Applied(settings).Apply(settings,disabled);
        WorkspaceHeader.IsEnabled=WorkspaceBody.IsEnabled=false;
        try
        {
            if(!await RebuildSarAsync(disabled,false,true,next))return false;
            ResetSarDraft();
            LoadDevices();RefreshVoiceDevices();RefreshSarStatus();RefreshCaptionHints();Confirm("声卡已停用。");
            return true;
        }
        finally{if(!closing&&running==null)WorkspaceHeader.IsEnabled=WorkspaceBody.IsEnabled=true;}
    }


    internal static (string Badge, string Detail, string Ink) RouteStatus(SarHostStatus s, bool receive, int fault)
    {
        static (string, string, string) Simple(string text, string ink) => (text, text, ink);
        if (receive)
        {
            if (fault != 0) return ("收听播放失败", MonitorFailure, "ErrorInk");
            if (s.RxDefaultConflict)
                return ("系统默认输出冲突", "请将 Windows 默认输出和通信输出改为实体耳机，队友识别将自动恢复", "WarningInk");
            if (s.RxMuted || s.ListenMuted) return Simple("已静音", "WarningInk");
            if (s.RxAudible) return Simple("已收到声音", "SuccessInk");
            return s.RxActive ? Simple("已有播放流", "AccentInk") : Simple("等待游戏语音流", "Muted");
        }
        if (s.TxDefaultConflict)
            return ("系统默认输入冲突", "请将 Windows 默认输入和通信输入改为实体麦克风，发送将自动恢复", "WarningInk");
        if (s.TxMuted || s.MicFaulted) return Simple("静音或麦不可用", "WarningInk");
        if (s.TxAudible) return Simple("虚拟麦克风有信号", "SuccessInk");
        return s.TxFlowReady ? Simple("虚拟麦克风已打开", "SuccessInk") : Simple("等待游戏采集", "Muted");
    }

    void RefreshSarStatus()
    {
        var selection=Applied(settings);var host=sarHost;
        var parts=new List<string>();
        var monitor=ActiveMonitor(settings);
        int fault=monitor?.MonitorError??0;
        bool compat=monitor?.MonitorCompat==true;
        if(compat&&!lastMonitorCompat)appLog.Info("sar.monitor_compat","enabled=True");
        lastMonitorCompat=compat;
        if(fault!=0 && fault!=lastMonitorError)appLog.Warn("sar.monitor_failed",$"hr=0x{fault:X8}");
        lastMonitorError=fault;
        RefreshDriverButton();
        if(driverState==SarProvisionState.Missing)parts.Add("SAR 未安装");
        else if(driverState==SarProvisionState.ExistingUnavailable)parts.Add("SAR 未就绪");
        if(AudioRouting.ShouldRestore(settings.AudioRouting,settings.JapanMode))
            parts.Add(CoversActual(host,settings.AudioRouting!,settings.JapanMode)?"声卡已准备":host?.Healthy==true?"部分声卡已准备":host?.Faulted==true?"音频服务待恢复":"声卡待配置");
        DisableSarButton.IsEnabled=CanDisableSar;
        if(host?.Healthy==true&&host.IsOutdated)parts.Add("音频服务有新版");
        if(host?.Background==true)parts.Add("后台通话");
        CacheGameDevices();
        RefreshRouteExpansion();
        RefreshHomeReadiness();
        ShowRouteChecklist(host?.Healthy == true ? host.Status : null, selection, fault, parts);
        var planned = draft ?? selection;
        SarPassthrough.Text =
            planned.WantsTx && !selection.WantsTx ? "将启用瓦语麦克风（原声直通）" :
            selection.WantsTx && host?.CanSend == true ? SarMicBridge.Device(settings,host.Route)==null
                ? "请选择本人麦克风" : "原声随设备接入直通，暂停翻译时仍有效" :
            planned.WantsGame && (!planned.WantsTx || settings.AudioRouting?.Mode == SarRouteMode.LocalOnly)
                ? "游戏播报需要瓦语麦克风，请手动选择并一键配置。" : "";
        SarPassthrough.Visibility = SarPassthrough.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if(settings.CanVoiceOutput&&selection.WantsLocal)parts.Add(sarPlayback.Any(x=>x.Id==selection.LocalOutput)?"本机设备就绪":"本机待选择");
        SarStatus.Text = HasPendingSarChanges ? DraftStatus(draft ?? selection) : string.Join(" · ", parts);
        RefreshSarModeVisibility();
        VoiceDestinationSummary.Content=DestinationLabel(selection);
    }

    internal void ShowRouteChecklist(SarHostStatus? status, AudioSelections selection, int fault, List<string> parts)
    {
        bool rx = selection.WantsRx && status is { Healthy: true, CanReceive: true, Rx: not null } &&
            MatchingMonitor(settings, status) != null;
        bool tx = selection.WantsTx &&
            status is { Healthy: true, CanSend: true, Tx: not null, Route: { } route } &&
            settings.AudioRouting is { Valid: true } plan && plan.Send(false) &&
            route.Send(false) && route.TxName == plan.TxName;
        bool soundIssue = fault != 0 || status != null &&
            (selection.WantsRx && (status.RxDefaultConflict || status.RxMuted || status.ListenMuted) ||
             selection.WantsTx && (status.TxDefaultConflict || status.TxMuted || status.MicFaulted));
        var replacement=AudioDeviceResolver.Playback(selection.ListenOutput,sarPlayback,false).Switch;
        checklistAction=selection.WantsRx&&status?.RxDefaultConflict==true||selection.WantsTx&&status?.TxDefaultConflict==true?Repair.Defaults:
            selection.WantsRx&&replacement!=null?Repair.Switch:
            selection.WantsRx&&status?.ListenMuted==true?Repair.Listen:
            selection.WantsRx&&status?.RxMuted==true?Repair.Rx:
            selection.WantsTx&&status?.TxMuted==true?Repair.Tx:
            running==null&&sarHost is {Healthy:true,IsOutdated:true}?Repair.UpgradeHost:Repair.None;
        ChecklistRepairButton.Content=checklistAction switch
        {
            Repair.UpgradeHost=>"更新音频服务",
            Repair.Defaults=>"一键修复默认设备",
            Repair.Switch=>"切到当前耳机",
            _=>"一键解除静音"
        };
        ChecklistRepairButton.Visibility=checklistAction==Repair.None?Visibility.Collapsed:Visibility.Visible;
        soundIssue|=checklistAction is not (Repair.None or Repair.UpgradeHost);
        ChecklistSoundButton.Visibility = soundIssue ? Visibility.Visible : Visibility.Collapsed;
        SetVisible(SarGameChecklistCard, rx || tx || soundIssue || checklistAction==Repair.UpgradeHost);
        DiscardSarDraftButton.Visibility = SarDraftHint.Visibility = HasPendingSarChanges ? Visibility.Visible : Visibility.Collapsed;
        SarRxRow.Visibility = rx ? Visibility.Visible : Visibility.Collapsed;
        SarTxRow.Visibility = tx ? Visibility.Visible : Visibility.Collapsed;
        void Display(TextBlock label, bool receive)
        {
            var state = RouteStatus(status!, receive, fault);
            label.Text = state.Badge;
            label.SetResourceReference(TextBlock.ForegroundProperty, state.Ink);
            label.ToolTip = state.Detail;
        }
        if (rx)
        {
            SarRxDevice.Text = "输出设备 → " + cachedRxFriendlyName;
            Display(SarRxState, true);
        }
        else if (settings.TeamVoiceEnabled) parts.Add(fault != 0 ? MonitorFailure : "队友待配置");
        if (tx)
        {
            SarTxDevice.Text = "输入设备 → " + cachedTxFriendlyName;
            Display(SarTxState, false);
        }
        else if (settings.CanVoiceOutput && selection.WantsGame || selection.WantsTx)
            parts.Add(selection.WantsTx ? "游戏麦克风待配置" : "游戏输入待选择");
    }

    string DestinationLabel(AudioSelections s)
    {
        string name=sarPlayback.FirstOrDefault(x=>x.Id==s.LocalOutput)?.Label??"请选择本机设备";
        return s.Destination switch{EnglishDeliveryTarget.Game=>settings.AudioRouting?.TxName??"瓦语麦克风",EnglishDeliveryTarget.Both=>name+" + 游戏",_=>name};
    }

    VoiceDelivery DeliveryFor(Options o,LogScope log)
    {
        var s=Applied(o);var host=sarHost;
        var ptt=o.AutoGamePtt&&s.WantsTx&&s.WantsGame&&VoiceOutputCheck.ValidPtt(o)?PttHolder??host?.Ptt:null;
        VoiceBranchState LocalState()
        {
            var p=OutputDevices().FirstOrDefault(x=>!x.Virtual&&x.Id==s.LocalOutput&&!VoiceOutputCheck.IsVirtualAudioAdapter(x.Adapter));
            return p!=null&&!p.Muted&&p.Volume>=TeamListenCheck.MinVolume?VoiceBranchState.Ready:VoiceBranchState.Unavailable;
        }
        VoiceBranchState GameState()
        {
            bool prepared=s.WantsTx&&ReferenceEquals(sarHost,host)&&
                host?.CanSend==true&&!host.TxMuted&&host.Endpoints.Tx!=null&&o.AudioRouting is {Valid:true} route&&
                route.Send(false)&&host.Route.Send(false)&&host.Route.TxName==route.TxName;
            return VoiceDelivery.GameRouteState(prepared,o.AutoGamePtt,ptt!=null,host?.TxFlowReady==true);
        }
        return new(s,VoicePlayer??VoiceOutputPlayer.Windows,host==null?null:new SarVoicePlayer(host,log),
            LocalState,GameState,ptt,o,TalkKey.Held,host==null?null:()=>host.RouteStamp);
    }

    VoiceOutputReport EvaluateSarVoice(Options o,TtsModelInspection model,IReadOnlyList<VoiceOutputChoice> physical,bool cloudConfigured)
    {
        var s=Applied(o);
        // This report describes the model plus independently chosen local/Tx targets;
        // it does not treat same physical output and monitor as a loopback.
        var choice=physical.FirstOrDefault(x=>!x.Virtual && !VoiceOutputCheck.IsVirtualAudioAdapter(x.Adapter) && x.Id==s.LocalOutput);
        var candidates=new List<VoiceOutputChoice>();
        if(s.WantsLocal&&choice!=null)candidates.Add(choice);
        if(s.WantsGame&&s.WantsTx&&sarHost?.CanSend==true)
            candidates.Add(new(SarVoicePlayer.Target,"瓦语麦克风","SAR",true) { Muted = sarHost.TxMuted });
        return VoiceOutputCheck.Evaluate(o, model, candidates, cloudConfigured);
    }
}
