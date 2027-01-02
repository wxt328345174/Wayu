using NAudio.CoreAudioApi;
using SkiaSharp;
using static Wayu.SelfTestStepId;
using static Wayu.SelfTestStepStatus;

namespace Wayu;

internal enum SelfTestCategory { Basics, Chat, Models, Audio }
internal enum SelfTestStepId
{
    Configuration,Drafts,Shortcuts,LanguageResources,Screen,Ocr,Exclusion,
    Translation,OutboundTranslation,Speech,Tts,MicPermission,Microphone,ListenDevice,LocalOutput,Rx,Tx
}
internal enum SelfTestStepStatus { Pending,Running,Passed,Warning,Failed,Skipped,NeedsAction,Canceled }
internal enum SelfTestAction { None,OpenMicPrivacy,UnmuteListen,UnmuteLocal,RepairDefaults,RestartAudioHost,UnmuteMic,SwitchMonitor,InstallSar,GoModels,GoSettings,Retry }
internal sealed record SelfTestStepResult(SelfTestStepId Id,SelfTestStepStatus Status,string Message="",
    SelfTestAction ActionKind=SelfTestAction.None);
internal sealed record SelfTestChecklistItem(SelfTestStepId Id,string Message);
internal sealed record SelfTestPlan(IReadOnlyList<SelfTestStepId> Steps,IReadOnlyList<SelfTestChecklistItem> GameChecklist);
internal sealed record SelfTestReport(IReadOnlyList<SelfTestStepResult> Steps,IReadOnlyList<SelfTestChecklistItem> GameChecklist);
internal interface ISelfTestEnvironment
{
    Task<SelfTestStepResult> CheckAsync(SelfTestStepId id,bool force,CancellationToken ct);
}

internal static class SelfTestCoordinator
{
    internal static SelfTestPlan BuildPlan(Options config,AudioSelections selection)
    {
        List<SelfTestStepId> steps=[Configuration,Drafts,Shortcuts,LanguageResources];
        List<SelfTestChecklistItem> game=[];
        string rxName=string.IsNullOrWhiteSpace(config.AudioRouting?.RxName)?"瓦语扬声器":config.AudioRouting.RxName;
        string txName=string.IsNullOrWhiteSpace(config.AudioRouting?.TxName)?"瓦语麦克风":config.AudioRouting.TxName;
        bool team=config.TeamVoiceEnabled,dictate=config.DictationEnabled;
        if(config.ReadsChat)
        {
            steps.AddRange([Screen,Ocr,Exclusion]);
            game.Add(new(Screen,"确认游戏聊天文字位于已框选区域。"));
        }
        if(config.ReadsChat||team)steps.Add(Translation);
        if(dictate)steps.Add(OutboundTranslation);
        if(team||dictate)steps.Add(Speech);
        if(config.CanVoiceOutput)steps.Add(Tts);
        if(dictate||team||selection.WantsTx||selection.WantsRx)steps.Add(MicPermission);
        if(dictate||selection.WantsTx)steps.Add(Microphone);
        if(selection.WantsRx)steps.Add(ListenDevice);
        if(config.CanVoiceOutput&&selection.WantsLocal)steps.Add(LocalOutput);
        if(selection.WantsRx||team)
        {
            steps.Add(Rx);
            game.Add(new(Rx,$"将游戏语音输出设为「{rxName}」"));
        }
        if(selection.WantsTx||config.CanVoiceOutput&&selection.WantsGame)
        {
            steps.Add(Tx);
            game.Add(new(Tx,$"将游戏语音输入设为「{txName}」，核对开麦键。"));
        }
        return new(steps,game);
    }

    internal static async Task<SelfTestReport> RunAsync(SelfTestPlan plan,ISelfTestEnvironment environment,
        CancellationToken ct,Action<SelfTestStepResult>? publish=null,bool force=false)
    {
        List<SelfTestStepResult> results=[];
        bool blocked=false;
        foreach(var id in plan.Steps)
        {
            ct.ThrowIfCancellationRequested();
            SelfTestStepResult result;
            if(blocked)result=new(id,Skipped,"请先完成基础设置。");
            else
            {
                publish?.Invoke(new(id,Running));
                ct.ThrowIfCancellationRequested();
                try
                {
                    var check=environment.CheckAsync(id,force,ct);
                    // Real probes own audio streams and model leases. Drain their finally blocks
                    // before allowing the window to dispose or reuse those resources.
                    result=environment is SelfTestEnvironment ? await check : await check.WaitAsync(ct);
                }
                catch(Exception)
                {
                    ct.ThrowIfCancellationRequested();
                    // A failed route should not suppress independent checks.
                    result=new(id,Failed,$"{Label(id)}检测失败。",id switch{
                        Translation or OutboundTranslation or Speech or Tts=>SelfTestAction.GoModels,
                        MicPermission=>SelfTestAction.OpenMicPrivacy,
                        LocalOutput=>SelfTestAction.GoSettings,
                        ListenDevice=>SelfTestAction.SwitchMonitor,
                        Screen or Microphone or Configuration or Drafts or Shortcuts=>SelfTestAction.GoSettings,
                        _=>SelfTestAction.Retry});
                }
                if(id is (Configuration or Drafts or Shortcuts or LanguageResources) &&
                    result.Status is (Failed or NeedsAction))blocked=true;
            }
            ct.ThrowIfCancellationRequested();
            results.Add(result);
            publish?.Invoke(result);
        }
        ct.ThrowIfCancellationRequested();
        return new(results,plan.GameChecklist);
    }

    internal static SelfTestCategory Category(SelfTestStepId id) => id switch
    {
        Configuration or Drafts or Shortcuts or LanguageResources => SelfTestCategory.Basics,
        Screen or Ocr or Exclusion => SelfTestCategory.Chat,
        Translation or OutboundTranslation or Speech or Tts => SelfTestCategory.Models,
        MicPermission or Microphone or ListenDevice or LocalOutput or Rx or Tx => SelfTestCategory.Audio,
        _ => throw new ArgumentOutOfRangeException(nameof(id))
    };

    static (string Title,string Subtitle,string Glyph) Describe(SelfTestCategory category) => category switch
    {
        SelfTestCategory.Basics => ("基础准备","设置、快捷键与语言包","\uE713"),
        SelfTestCategory.Chat => ("文字聊天与字幕","聊天选区采集与置顶字幕","\uE8BD"),
        SelfTestCategory.Models => ("模型与服务","翻译、语音识别与语音合成","\uE9D9"),
        SelfTestCategory.Audio => ("语音与虚拟声卡","麦克风、耳机与虚拟声卡通路","\uE720"),
        _ => throw new ArgumentOutOfRangeException(nameof(category))
    };

    internal static string CategoryTitle(SelfTestCategory category) => Describe(category).Title;
    internal static string CategorySubtitle(SelfTestCategory category) => Describe(category).Subtitle;
    internal static string CategoryGlyph(SelfTestCategory category) => Describe(category).Glyph;

    internal static string Label(SelfTestStepId id)=>id switch{
        Configuration=>"基础设置",Drafts=>"未保存的修改",Shortcuts=>"快捷键",LanguageResources=>"语言包",
        MicPermission=>"麦克风权限",Screen=>"屏幕抓帧",Ocr=>"文字识别",Exclusion=>"字幕排屏",
        Translation=>"译入中文",OutboundTranslation=>"按键翻译",Speech=>"语音识别",Tts=>"语音合成",
        Microphone=>"实体麦克风",ListenDevice=>"监听耳机",LocalOutput=>"本机输出",Rx=>"队友语音环路",Tx=>"虚拟麦克风环路",
        _=>throw new ArgumentOutOfRangeException(nameof(id))};

    internal static SKBitmap CreateSyntheticOcrBitmap()
    {
        var image=new SKBitmap(264,48,SKColorType.Bgra8888,SKAlphaType.Premul);
        using var canvas=new SKCanvas(image);
        using var paint=new SKPaint{Color=SKColors.White,IsAntialias=true};
        using var face=SKTypeface.FromFamilyName("Arial",SKFontStyle.Bold);
        using var font=new SKFont(face,32);
        canvas.Clear(SKColors.Black);
        canvas.DrawText("Two mid one B",10,36,SKTextAlign.Left,font,paint);
        return image;
    }
}

public partial class MainWindow
{
    internal async Task<SelfTestStepResult> CheckSelfTestSettingsAsync(SelfTestStepId id,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        switch(id)
        {
            case SelfTestStepId.Configuration:
                if(!settings.ReadsChat&&!settings.TeamVoiceEnabled&&!settings.DictationEnabled)
                    return new(id,NeedsAction,"请至少开启一项翻译功能。",SelfTestAction.GoSettings);
                break;
            case SelfTestStepId.Drafts:
                if(HasModelDraft)return new(id,NeedsAction,"请先保存或撤销模型配置。",SelfTestAction.GoModels);
                if(HasPendingSarChanges)return new(id,NeedsAction,"请先应用语音设备设置。",SelfTestAction.GoSettings);
                break;
            case SelfTestStepId.Shortcuts:
                if(recording!=null||PauseHint.Text.Length>0||settings.ReadsChat&&AreaKeyHint.Text.Length>0||
                   settings.DictationEnabled&&(!TalkKey.Valid(settings.DictationKey)||RecordingConflict(settings.DictationKey).Length>0)||
                   settings.CanVoiceOutput&&RecordingConflict(settings.EffectiveVoiceOutputKey).Length>0)
                    return new(id,NeedsAction,"请完成按键录制并检查快捷键占用。",SelfTestAction.GoSettings);
                break;
            case SelfTestStepId.LanguageResources:
                var language=await Task.Run(()=>LanguagePack.ReadLocal(),ct);
                return language.State is "updated" or "builtin" or "older"?
                    new(id,Passed,$"语言包 r{language.Revision}"):
                    new(id,Warning,$"外部语言包不可用，已使用内置 r{language.Revision}。",SelfTestAction.GoSettings);
            default:throw new ArgumentOutOfRangeException(nameof(id));
        }
        return new(id,Passed);
    }
}

internal sealed class SelfTestEnvironment(Options config,AudioSelections selection,
    Func<SelfTestStepId,CancellationToken,Task<SelfTestStepResult>> preflight,
    System.Windows.Threading.Dispatcher dispatcher,ModelServices services,
    StartupConnections connections,ModelScheduler scheduler,ISpeechSynthesizer? synthesizer,
    VoiceSynthesisCache cache,SarHostClient? host,Func<ModelLease<SileroModel>> rentVoice,Func<ModelLease<LocalOcr>> rentOcr,LogScope log)
    : ISelfTestEnvironment
{
    internal static SelfTestStepResult? UpgradeRequired(SelfTestStepId id,bool outdated)=>
        id==Tx&&outdated?new(id,NeedsAction,"当前后台仍为旧版音频服务。请在对局外点「更新音频服务」重启虚拟声卡，通话会短暂中断，游戏内可能需要重选语音设备。也可从托盘退出瓦语后重开。",SelfTestAction.RestartAudioHost):null;

    SynthesizedAudio? sample;

    public async Task<SelfTestStepResult> CheckAsync(SelfTestStepId id,bool force,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SelfTestStepResult Fix(string message,SelfTestAction action=SelfTestAction.GoSettings)=>new(id,NeedsAction,message,action);
        switch(id)
        {
            case Configuration or Drafts or Shortcuts or LanguageResources:return await preflight(id,ct);
            case MicPermission:
                if(!TeamListenCheck.IsMicrophoneAccessAllowed())return Fix("请允许桌面应用使用麦克风。",SelfTestAction.OpenMicPrivacy);
                break;
            case Screen:
                return await Task.Run(()=>CheckScreen(config,ct),ct);
            case Ocr:
                await Task.Run(()=>{
                    using var bitmap=SelfTestCoordinator.CreateSyntheticOcrBitmap();
                    using var ocr=rentOcr();
                    if(!ocr.Value.Infer(bitmap,[bitmap.Info.Rect],ct).Any(row=>row.Text.Contains("mid",StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException();
                },ct);
                break;
            case Exclusion:
                if(!await dispatcher.InvokeAsync(async ()=>{
                    ct.ThrowIfCancellationRequested();
                    var overlay=new Overlay(config);
                    try
                    {
                        if(!overlay.PrepareForCapture(readsChat:true))return false;
                        overlay.Lock(true);
                        overlay.Render([new Caption(new Message(1,0,Source.Chat,"","Test","字幕显示测试"),true)],config.Font,false);
                        overlay.Show();
                        await Task.Delay(900,ct);
                        return overlay.IsExcludedFromDuplication;
                    }
                    finally{overlay.Close();}
                }).Task.Unwrap())return Fix("字幕窗排屏失败，仅可使用主页预览。",SelfTestAction.Retry);
                break;
            case Translation or OutboundTranslation or Speech:
                return await CheckModel(id,force,ct);
            case Tts:
                if(!config.HasSupportedVoiceBackendForMode)
                    return Fix(VoiceOutputCheck.UnsupportedBackendMessage(config)??"当前语音合成方式暂不支持。",SelfTestAction.GoModels);
                sample=null;
                var cloud=synthesizer as ICloudSpeechSynthesizer;
                if(synthesizer==null||config.UsesCloudVoiceOutput!=(cloud!=null))throw new InvalidOperationException();
                bool japan=config.OutgoingJapanese;
                var key=VoiceSynthesisCache.KeyFor(config,TtsTextNormalizer.Normalize(VoiceTtsCatalog.SampleText(japan),japan));
                cloud?.ValidateCredential();
                if(!force&&cloud!=null&&connections.IsTtsPassed(cloud,japan))
                {
                    if(cache.TryGet(key,out var hit))sample=hit;
                    return new(id,Passed,"已复用语音合成检测。");
                }
                var audio=await synthesizer.SynthesizeAsync(key.NormalizedText,new(key.VoiceId,key.SpeedPercent,key.Japan),ct);
                ct.ThrowIfCancellationRequested();
                if(audio.IsEmpty)throw new HubException("没有返回测试音频。");
                if(cloud!=null)connections.RecordTtsPassed(cloud,japan,ct);
                cache.Put(key,audio);
                sample=audio;
                break;
            case Microphone or ListenDevice or LocalOutput:
                bool mic=id==Microphone;
                var device=mic?selection.Microphone:id==ListenDevice?selection.ListenOutput:selection.LocalOutput;
                var flow=mic?DataFlow.Capture:DataFlow.Render;
                using(var devices=new MMDeviceEnumerator())
                {
                    using var endpoint=RenderSetup.Endpoint(devices,device,flow);
                    if(!SarWindowsIdentity.Physical(endpoint,flow))throw new InvalidOperationException();
                    return DeviceResult(id,SarWindowsIdentity.ReadVolumeState(endpoint));
                }
            case Rx or Tx:
                if(host==null)return Fix("请先配置瓦语虚拟音频设备。",SelfTestAction.InstallSar);
                if(UpgradeRequired(id,host.IsOutdated) is { } upgrade)return upgrade;
                if(id==Rx?host.Status.RxDefaultConflict:host.Status.TxDefaultConflict)
                    return Fix("系统默认设备冲突。",SelfTestAction.RepairDefaults);
                if(id==Rx)
                {
                    if(!host.CanReceive)return Fix("请检查队友语音收听设备。",SelfTestAction.SwitchMonitor);
                    var result=await Task.Run(()=>SarLoopbackProbe.ProbeRxAsync(host,config.ListenJapanese,rentVoice,log,ct),ct);
                    return new(id,result.Listening&&result.Segmented?Passed:Failed,result.Message,
                        !result.Listening?SelfTestAction.SwitchMonitor:result.Segmented?SelfTestAction.None:SelfTestAction.Retry);
                }
                if(!host.CanSend)return Fix("请检查虚拟麦克风设置。");
                var tx=await Task.Run(()=>SarLoopbackProbe.ProbeTxAsync(host,sample,ct),ct);
                return tx.Passed?new(id,Passed,$"虚拟麦克风已采集到{(sample==null?"提示音":"播报信号")}，峰值 {tx.Peak*100/32768}%。"):
                    new(id,Failed,"未检测到持续高于底噪的播报信号。",SelfTestAction.Retry);
        }
        return new(id,Passed);
    }

    async Task<SelfTestStepResult> CheckModel(SelfTestStepId id,bool force,CancellationToken ct)
    {
        var service=(id==Speech?services.Speech:services.Translation)??throw new InvalidOperationException();
        service.ValidateCredential();
        bool japan=id switch{Speech=>config.TeamVoiceEnabled&&config.ListenJapanese,
            OutboundTranslation=>config.OutgoingJapanese,_=>config.ListenJapanese};
        if(!force&&(id switch{
            Speech=>connections.IsSpeechPassed(service,japan),
            OutboundTranslation=>connections.IsOutboundTranslationPassed(service,japan),
            _=>connections.IsTranslationPassed(service,japan)}))return new(id,Passed,"已复用连接检测。");
        await scheduler.WaitAsync(id==Speech?Source.Voice:Source.Chat,ct);
        try
        {
            if(id==OutboundTranslation)await ConnectionTest.RunOutboundAsync(service,japan,ct);
            else await ConnectionTest.RunAsync(service,ct,japan:japan);
            if(id==Speech)connections.RecordSpeechPassed(service,japan,ct);
            else if(id==OutboundTranslation)connections.RecordOutboundTranslationPassed(service,japan,ct);
            else connections.RecordTranslationPassed(service,japan,ct);
            return new(id,Passed);
        }
        finally{scheduler.Release();}
    }

    internal static SelfTestStepResult DeviceResult(SelfTestStepId id,EndpointVolumeState state)=>state switch
    {
        EndpointVolumeState.Normal=>new(id,Passed),
        EndpointVolumeState.Unreadable=>new(id,NeedsAction,"无法读取设备音量，请检查连接。",
            id==ListenDevice?SelfTestAction.SwitchMonitor:SelfTestAction.GoSettings),
        _=>new(id,NeedsAction,"设备已静音或音量过低。",id switch{
            Microphone=>SelfTestAction.UnmuteMic,ListenDevice=>SelfTestAction.UnmuteListen,_=>SelfTestAction.UnmuteLocal})
    };

    static async Task<SelfTestStepResult> CheckScreen(Options config,CancellationToken ct)
    {
        try { return await ReadScreen(config,ct); }
        catch(CaptureUnavailableException ex)
        {
            return new(Screen,NeedsAction,ex.DiagnosticReason switch{
                "target_missing"=>"找不到聊天区域所在的显示器。请连接显示器，或在「文字聊天」中重新框选。",
                "size_changed"=>"聊天区域与当前分辨率不符。请在「文字聊天」中重新框选或恢复预设。",
                "unsupported"=>"当前显示器不支持文字采集。请换用横向显示器重新框选，或关闭文字聊天。",
                _=>"暂时无法采集屏幕，请检查显示器后重试。"},SelfTestAction.GoSettings);
        }
    }

    static async Task<SelfTestStepResult> ReadScreen(Options config,CancellationToken ct)
    {
        var screen=CaptureScreen.Find(config.ChatDisplay)??throw new CaptureUnavailableException("target_missing");
        using var capture=new DxgiCapture(screen,screen.Resolve(config)??throw new CaptureUnavailableException("size_changed"));
        for(int i=0;i<15;i++)
        {
            ct.ThrowIfCancellationRequested();
            using var frame=capture.Read();
            if(frame==null){await Task.Delay(30,ct);continue;}
            return frame.Pixels.Any(p=>p.Red>3||p.Green>3||p.Blue>3)?new(Screen,Passed):
                new(Screen,Warning,"选区全黑，请在游戏内确认聊天区域。",SelfTestAction.GoSettings);
        }
        throw new TimeoutException();
    }
}
