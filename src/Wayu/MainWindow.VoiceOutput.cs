using System.Windows;
using System.Windows.Controls;

namespace Wayu;

public partial class MainWindow
{
    internal System.Net.Http.HttpClient? VoiceCloudClient { get; init; }
    internal Func<List<VoiceOutputChoice>>? ListVoiceOutputDevices { get; init; }
    internal TtsModelStore? VoiceModelStore { get; init; }
    internal TtsModelDownloader? VoiceModelDownloader { get; init; }
    internal Func<ISpeechSynthesizer>? CreateTts { get; init; }
    internal IVoiceOutputPlayer? VoicePlayer { get; init; }
    internal bool? StreamingVoice { get; init; }
    internal IPttKeyHolder? PttHolder { get; init; }
    readonly VoiceSynthesisCache voiceCache = new();
    readonly LocalVoiceModel localVoiceModel = new(path => new KittenTtsSynthesizer(path));
    CancellationTokenSource? voiceModelDownloading, voicePreview;
    Task voiceDownloadWork = Task.CompletedTask;
    List<VoiceOutputChoice> voiceDevices = [];
    TtsModelInspection voiceModel = new(TtsModelStatus.Missing, null, null);
    bool VoiceOutputOn => live?.VoiceOutputEnabled ?? settings.CanVoiceOutput;
    bool VoiceBusy => voiceModelDownloading != null || voicePreview != null;

    void RefreshVoiceOutputKeyChoices()
    {
        bool wasRefreshing = refreshing;
        refreshing = true;
        try
        {
            TalkKey[] choices = [new(0, $"跟随{settings.DictationLabel}"), .. TalkKey.Choices.Skip(1)];
            VoiceOutputKeyButton.ItemsSource = choices;
            VoiceOutputKeyButton.SelectedItem = choices.FirstOrDefault(k => k.Code == settings.VoiceOutputKey) ?? choices[0];
        }
        finally { refreshing = wasRefreshing; }
    }

    void InitializeVoiceSettings()
    {
        RefreshVoiceOutputKeyChoices();
        VoiceOutputBackendCombo.ItemsSource = VoiceTtsBackends.DisplayChoicesFor(settings.OutgoingJapanese);
        VoiceCloudModelCombo.ItemsSource = VoiceTtsCatalog.CloudModelChoices;
        VoiceCloudWorkspace.Text = models.CurrentVoiceSynthesis.Workspace;
        SyncVoiceControls();
        VoiceOutputVolumeSlider.Value = settings.VoiceOutputVolume;
        VoiceOutputMonitorVolumeSlider.Value = AudioSelections.Resolve(settings,[settings.AudioRouting?.PhysicalPlayback??"",settings.TeamListenOutput]).LocalVolume;
        TalkKey[] gameKeys=[new(0,"手动开麦"),..TalkKey.PttChoices];

        GamePttButton.ItemsSource=gameKeys;
        GamePttButton.SelectedItem=gameKeys.First(k=>k.Code==settings.GamePttKey);
        VoiceLabels();
    }

    bool changingVoice;
    void SyncVoiceControls()
    {
        var view = VoiceView;
        changingVoice = true;
        try
        {
            bool cloud = view.UsesCloudVoiceOutput;
            string model=view.ActiveVoiceOutputModel;
            bool bailian=view.VoiceOutputBackend==VoiceTtsBackends.Bailian;
            VoiceOutputBackendCombo.ItemsSource = VoiceTtsBackends.DisplayChoicesFor(view.OutgoingJapanese);
            VoiceOutputBackendCombo.SelectedValue = view.VoiceOutputBackend;
            VoiceCloudModelCombo.Visibility=bailian?Visibility.Visible:Visibility.Collapsed;
            VoiceCloudModelCombo.SelectedValue = bailian ? (VoiceTtsCatalog.IsQwen3Model(model) ? VoiceTtsCatalog.BailianQwen3Tts : VoiceTtsCatalog.BailianAudio31Tts) : null;
            VoiceExternalModelLabel.Visibility=cloud&&!bailian&&view.HasSupportedVoiceBackend?Visibility.Visible:Visibility.Collapsed;
            VoiceExternalModelLabel.Text=model;
            VoiceCloudWorkspaceRow.Visibility=bailian?Visibility.Visible:Visibility.Collapsed;
            VoiceCloudNotice.Text=$"启动检测、试听和播报会发送{view.TargetLanguageLabel}短句至{VoiceTtsBackends.Name(view.VoiceOutputBackend)}，可能计费。命中本机内存缓存时不重复计费。";
            if(view.VoiceOutputBackend==VoiceTtsBackends.Tencent)
                VoiceCloudNotice.Text+="须在广州 TokenHub 控制台开启此语音模型的后付费并授权 API 密钥。";
            SetVisible(VoiceCloudConfigPanel, cloud && view.HasSupportedVoiceBackend);
            SetVisible(VoiceLocalModelPanel, !cloud);
            var presets = cloud ? VoiceTtsCatalog.CloudVoicesFor(model, view.OutgoingJapanese) : VoiceTtsCatalog.LocalVoices;
            VoiceOutputVoiceCombo.ItemsSource = presets;
            VoiceOutputVoiceCombo.IsEnabled = view.HasSupportedVoiceBackendForMode;
            VoiceOutputVoiceCombo.SelectedItem = presets.FirstOrDefault(v => v.Id == view.ActiveVoiceOutputVoice);
            VoiceOutputSpeedSlider.IsEnabled = view.HasSupportedVoiceBackendForMode && (!cloud || VoiceTtsCatalog.SupportsCloudSpeed(model));
            VoiceOutputSpeedSlider.Minimum = Options.MinVoiceSpeedPercent;
            VoiceOutputSpeedSlider.Maximum = cloud?Options.MaxCloudVoiceSpeedPercent:Options.MaxLocalVoiceSpeedPercent;
            VoiceOutputSpeedSlider.Value = view.VoiceOutputSpeedPercent;
            VoiceLocalModelNote.Text = view.OutgoingJapanese
                ? "本地轻量模型仅支持英语语音输出；日语输出请切换上方云端合成（切回英语输出时保留此配置）。"
                : "免费离线运行，约 61 MB 按需下载。音质略低于云端，延迟低，不占安装包空间。";
            VoiceLocalModelNote.SetResourceReference(ForegroundProperty, view.OutgoingJapanese ? "WarningInk" : "Muted");
            DownloadVoiceModelButton.ToolTip = view.OutgoingJapanese ? "本地轻量模型仅支持英语语音输出，日语输出请切换云端合成" : null;
            TestVoiceOutputButton.ToolTip = view.OutgoingJapanese && !cloud ? "本地轻量模型仅支持英语语音输出，日语输出请切换云端合成" :
                !view.HasSupportedVoiceBackend ? "当前所选语音合成模型暂不支持，请切换为已支持的合成方式" :
                cloud ? $"向{VoiceTtsBackends.Name(view.VoiceOutputBackend)}发送测试短句并播放，可能计费" : "在本机合成并播放";
            FixedSpeedHint.Visibility = !view.HasSupportedVoiceBackendForMode || VoiceOutputSpeedSlider.IsEnabled ? Visibility.Collapsed : Visibility.Visible;
            VoiceOutputSpeedSlider.Visibility = VoiceOutputSpeedSlider.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
            VoiceOutputVoiceCombo.IsEnabled &= voicePreset == null;
            VoiceOutputSpeedSlider.IsEnabled &= voicePreset == null;
            VoiceLabels();
            RefreshVoiceDraft();
        }
        finally { changingVoice = false; }
    }

    void VoiceBackendChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || changingVoice || VoiceOutputBackendCombo.SelectedValue is not string backend ||
            !VoiceTtsBackends.Supported(backend)) return;
        ResetVoiceClear();
        if (VoiceCloudChanged) { SyncVoiceControls(); VoiceError("请先保存或撤销语音合成改动。"); return; }
        VoiceCloudResult.Text = "";
        var next = settings with { VoiceOutputBackend = backend };
        if (!VoiceBusy && running == null && TrySave(next))
        {
            settings.VoiceOutputBackend = next.VoiceOutputBackend;
            RefreshModelStatusCache();
            RefreshHomeReadiness();
            if (settings.UsesCloudVoiceOutput) localVoiceModel.Reset();
            VoiceCloudKeyInput.Clear();
            VoiceCloudWorkspace.Text = models.CurrentVoiceSynthesis.Workspace;
        }
        SyncVoiceControls();
        RefreshVoiceDevices();
        if (!settings.HasSupportedVoiceBackendForMode) PromptUnsupportedVoiceBackend();
    }

    void PromptUnsupportedVoiceBackend()
    {
        if (VoiceOutputCheck.UnsupportedBackendMessage(settings) is not { } msg) return;
        Feedback.Text = msg;
        Motion.Shake(Feedback);
        if (ModelsPanel.Visibility == Visibility.Visible)
        {
            VoiceOutputGuideCard.Visibility = Visibility.Visible;
            Motion.HighlightCard(VoiceOutputGuideCard);
        }
    }

    void VoiceCloudModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || changingVoice || VoiceProvider != VoiceTtsBackends.Bailian ||
            VoiceCloudModelCombo.SelectedValue is not string model ||
            !VoiceTtsCatalog.CloudModelChoices.Any(c => c.Id == model)) return;
        ResetVoiceClear();
        if (VoiceCloudChanged) { SyncVoiceControls(); VoiceError("请先保存或撤销语音合成改动。"); return; }
        VoiceCloudResult.Text = "";
        try
        {
            if (!VoiceBusy && running == null)
                models.SaveVoiceSynthesis(models.CurrentVoiceSynthesis.Workspace,
                    model, "", false);
        }
        catch (HubException ex) { VoiceError(ex.Message); }
        RefreshModelStatusCache();
        SyncVoiceControls();
        ShowVoiceReport();
    }

    System.Windows.Threading.DispatcherTimer? clearTimer;
    Button? armedClear;

    void CancelVoiceClear(object sender, RoutedEventArgs e) => ResetVoiceClear();

    void ResetVoiceClear()
    {
        if (armedClear == null) return;
        clearTimer?.Stop();
        clearTimer = null;
        armedClear = null;
        ClearVoiceCloudButton.Content = "清除密钥";
        ClearVoiceModelButton.Content = "清理模型";
        CancelClearCloud.Visibility = CancelClearModel.Visibility = Visibility.Collapsed;
    }

    bool ConfirmVoiceClear(Button button)
    {
        bool confirmed = armedClear == button;
        ResetVoiceClear();
        if (confirmed) return true;
        armedClear = button;
        bool cloud = button == ClearVoiceCloudButton;
        button.Content = cloud ? "确认清除？" : "确认清理？";
        SetVisible(cloud ? CancelClearCloud : CancelClearModel, true, true);
        if (Motion.Part(button, "Body") is { } body) Motion.PopIn(body);
        clearTimer = new() { Interval = TimeSpan.FromSeconds(5) };
        clearTimer.Tick += (_, _) => ResetVoiceClear();
        clearTimer.Start();
        return false;
    }

    void ReplaceVoiceKey(object sender, RoutedEventArgs e)
    {
        ResetVoiceClear();
        replacingVoice = true;
        RefreshVoiceDraft();
        VoiceCloudSaved.Visibility = ReplaceVoiceCloudButton.Visibility = Visibility.Collapsed;
        VoiceCloudKeyInput.Visibility = Visibility.Visible;
        VoiceCloudKeyInput.Focus();
    }

    string? voicePreset;
    bool replacingVoice;
    string VoiceProvider => voicePreset ?? settings.VoiceOutputBackend;
    Options VoiceView => voicePreset == null ? settings : settings with { VoiceOutputBackend = voicePreset };
    string VoiceWorkspace => Providers.CleanBailianWorkspace(VoiceCloudWorkspace.Text);
    bool HasVoiceInput
    {
        get { using var password = VoiceCloudKeyInput.SecurePassword; return password.Length != 0; }
    }
    bool VoiceCredentialEdited => replacingVoice || HasVoiceInput ||
        VoiceProvider == VoiceTtsBackends.Bailian && VoiceWorkspace != models.CurrentVoiceSynthesis.Workspace;
    internal bool VoiceCloudChanged => voicePreset != null || VoiceCredentialEdited;

    internal Action<string>? OpenVoiceUrl { get; set; }
    void GetVoiceKey(object sender, RoutedEventArgs e)
    {
        try { ModelCard.OpenKeyPage(VoiceProvider, OpenVoiceUrl); }
        catch { VoiceError("无法打开浏览器，请前往厂商官方控制台获取密钥。"); }
    }

    void VoiceDraftEdited(object sender, RoutedEventArgs e)
    {
        if (!ready || changingVoice) return;
        ResetVoiceClear();
        VoiceCloudResult.Text = "";
        if (VoiceCloudChanged) RefreshVoiceDraft();
        else ShowVoiceReport();
    }

    void RefreshVoiceDraft()
    {
        bool dirty = VoiceCloudChanged;
        SetVisible(VoiceCloudDirty, dirty, true);
        CancelVoiceCloudButton.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        SaveVoiceCloudButton.IsEnabled = dirty && !VoiceBusy;
        VoiceCloudActions.Visibility = VoiceProvider == VoiceTtsBackends.Local ? Visibility.Collapsed : Visibility.Visible;
        bool stored = voicePreset == null && ttsCloudConfigured && !VoiceCredentialEdited;
        VoiceCloudSaved.Visibility = ReplaceVoiceCloudButton.Visibility = stored ? Visibility.Visible : Visibility.Collapsed;
        VoiceCloudKeyInput.Visibility = stored ? Visibility.Collapsed : Visibility.Visible;
        ClearVoiceCloudButton.Visibility = stored ? Visibility.Visible : Visibility.Collapsed;
        if (dirty)
        {
            ImportBailianVoiceButton.Visibility = Visibility.Collapsed;
            if (voicePreview == null) TestVoiceOutputButton.IsEnabled = false;
        }
    }

    void VoiceError(string message)
    {
        VoiceCloudResult.SetResourceReference(ForegroundProperty, "ErrorInk");
        VoiceCloudResult.Text = message;
    }

    void CancelVoiceCloud(object sender, RoutedEventArgs e) => ResetVoiceDraft();

    void ResetVoiceDraft()
    {
        ResetVoiceClear();
        voicePreset = null;
        replacingVoice = false;
        VoiceCloudWorkspace.Text = models.CurrentVoiceSynthesis.Workspace;
        VoiceCloudKeyInput.Clear();
        VoiceCloudResult.Text = "";
        SyncVoiceControls();
        ShowVoiceReport();
    }

    bool ValidateVoiceDraft()
    {
        try
        {
            var key = Providers.CleanKeyInput(VoiceCloudKeyInput.Password);
            if (replacingVoice || HasVoiceInput) Providers.ValidateKey(key);
            models.ValidateVoiceDraft(VoiceProvider, VoiceWorkspace, key);
            return true;
        }
        catch (Exception ex) { VoiceError(ModelClient.Explain(ex)); return false; }
    }

    void SaveVoiceCloud(object sender, RoutedEventArgs e) => TrySaveVoiceCloud(sender);

    bool TrySaveVoiceCloud(object sender)
    {
        if (VoiceBusy || running != null) return false;
        bool clear = sender == ClearVoiceCloudButton;
        bool import = sender == ImportBailianVoiceButton;
        if ((clear || import) && VoiceCloudChanged) return false;
        if (clear && !ConfirmVoiceClear(ClearVoiceCloudButton)) return false;
        if (!clear && !import && !ValidateVoiceDraft()) return false;
        ResetVoiceClear();
        try
        {
            var key = clear ? "" : Providers.CleanKeyInput(VoiceCloudKeyInput.Password);
            if (VoiceProvider == VoiceTtsBackends.Bailian)
            {
                if (import) models.ImportBailianVoiceSynthesis((string)ImportBailianVoiceButton.Tag);
                else models.SaveVoiceSynthesis(clear ? models.CurrentVoiceSynthesis.Workspace : VoiceWorkspace,
                    VoiceView.ActiveVoiceOutputModel, key, clear, activate: true);
            }
            else if (VoiceTtsBackends.IsExternal(VoiceProvider))
            {
                if (import) models.ImportExternalVoiceSynthesis(VoiceProvider, (string)ImportBailianVoiceButton.Tag);
                else models.SaveExternalVoiceSynthesis(VoiceProvider, key, clear, activate: true);
            }
            else return false;
            RefreshModelStatusCache();
            ResetVoiceDraft();
            string message = clear ? "语音合成密钥已清除。" : "语音合成配置已保存。";
            VoiceCloudResult.SetResourceReference(ForegroundProperty, "SuccessInk");
            VoiceCloudResult.Text = message;
            Confirm(message);
            confirmation!.Tick += (_, _) => { if (VoiceCloudResult.Text == message) VoiceCloudResult.Text = ""; };
            return true;
        }
        catch (Exception ex) { VoiceError(ModelClient.Explain(ex)); return false; }
    }

    TtsModelStore? LocalStore => VoiceModelStore ?? (syntheticSar ? null : TtsModelStore.Default);

    void ClearVoiceModel(object sender, RoutedEventArgs e)
    {
        if (VoiceBusy || running != null || settings.UsesCloudVoiceOutput) return;
        try
        {
            if (!ConfirmVoiceClear(ClearVoiceModelButton)) return;
            localVoiceModel.Reset();
            LocalStore?.ClearUserModels();
            Confirm("已清理用户目录的轻量语音包。");
        }
        catch (Exception) { Feedback.Text = "清理失败，请检查目录权限和文件占用。"; }
        RefreshVoiceDevices();
    }

    void VoiceLabels()
    {
        var view = VoiceView;
        VoiceOutputSpeedText.Text = view.UsesCloudVoiceOutput&&!VoiceTtsCatalog.SupportsCloudSpeed(view.ActiveVoiceOutputModel) ? "自然语速" : FormattableString.Invariant($"{view.VoiceOutputSpeedPercent / 100d:F2}x");
        VoiceOutputVolumeText.Text = $"{settings.VoiceOutputVolume}%";
        var selection=Applied(settings);
        VoiceDeviceLabel.Text="播报到";
        LocalVolumeLabel.Text="本机音量";GameVolumeLabel.Text="游戏音量";
        LocalVolumeLabel.Visibility=LocalVolumePanel.Visibility=selection.WantsLocal?Visibility.Visible:Visibility.Collapsed;
        GameVolumeLabel.Visibility=GameVolumePanel.Visibility=selection.WantsGame?Visibility.Visible:Visibility.Collapsed;
        VoiceOutputMonitorVolumeText.Text=$"{VoiceOutputMonitorVolumeSlider.Value:F0}%";
        VoiceDestinationSummary.Content=DestinationLabel(selection);
    }

    readonly System.Windows.Threading.DispatcherTimer playbackDelay = new() { Interval = TimeSpan.FromMilliseconds(300) };
    VoicePlaybackParams PlaybackSnapshot(Options o) => new(o.VoiceOutputSpeedPercent, o.VoiceOutputVolume,
        Applied(o).LocalVolume);

    void FlushPlayback()
    {
        if (!playbackDelay.IsEnabled) return;
        playbackDelay.Stop();
        Persist();
    }

    void VoiceSettingsChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || refreshing || changingVoice || voicePreset != null) return;
        if (sender == VoiceOutputSpeedSlider || sender == VoiceOutputVolumeSlider || sender == VoiceOutputMonitorVolumeSlider)
        {
            if (sender == VoiceOutputSpeedSlider && VoiceOutputSpeedSlider.IsEnabled)
                settings.VoiceOutputSpeedPercent = (int)VoiceOutputSpeedSlider.Value;
            if (sender == VoiceOutputVolumeSlider) settings.VoiceOutputVolume = (int)VoiceOutputVolumeSlider.Value;
            if (sender == VoiceOutputMonitorVolumeSlider)
            {
                settings.LocalSpeechVolume = (int)VoiceOutputMonitorVolumeSlider.Value;
            }
            if (live != null) live.Playback = PlaybackSnapshot(settings);
            VoiceLabels();
            playbackDelay.Stop();
            playbackDelay.Start();
            return;
        }
        if (running != null) return;
        if (VoiceOutputVoiceCombo.SelectedItem is VoicePreset voice)
        {
            settings.SetVoiceOutputPreset(voice.Id);
        }


        VoiceLabels();
        RefreshAudioOptions();
        RefreshCaptionHints();
        Persist();
    }

    void ToggleVoiceOutput(object sender, RoutedEventArgs e)
    {
        bool enabled = VoiceOutputToggle.IsChecked == true;
        if (CaptionsActive && live is { VoiceOutputSupported: true }) live.VoiceOutputEnabled = enabled;
        else if (running == null && settings.SupportsVoiceOutput && TrySave(settings with { VoiceOutputEnabled = enabled }))
        {
            settings.VoiceOutputEnabled = enabled;
            if (enabled)
            {
                voiceCardExpanded = sarRouteExpanded = true;
                voiceModel = InspectModel(false);
            }
            if (!enabled) localVoiceModel.Reset();
            if (enabled && !settings.HasSupportedVoiceBackendForMode) PromptUnsupportedVoiceBackend();
            else if (enabled) Confirm($"已开启{settings.VoiceOutputLabel}，可在「模型配置 → {settings.VoiceOutputLabel}」检查配置与试听。");
            else Feedback.Text = "";
        }
        ConfigureCaptionKeys();
        RefreshCaptionHints();
        RefreshAudioOptions();
    }

    string VoiceDirection()
    {
        string dict = DictationKeyLabel;
        string voice = TalkKey.Choices.First(k => k.Code == settings.EffectiveVoiceOutputKey).ShortLabel;
        string lang = settings.TargetLanguageLabel;
        return settings.EffectiveVoiceOutputKey == settings.DictationKey
            ? $"按住 {dict} · 松开语音播报并复制{lang}" : $"按住 {dict} 仅复制\n按住 {voice} 语音播报{lang}";
    }
    List<VoiceOutputChoice> OutputDevices()
    {
        try { return ListVoiceOutputDevices?.Invoke() ?? (syntheticSar?listPlaybackDevices().Select(x=>new VoiceOutputChoice(x.Id,x.Label,x.Adapter,false,x.IsDefault)).ToList():AudioChoice.VoiceOutputDevices()); }
        catch (Exception ex) { appLog.Error("tts.devices_failed", ex); return []; }
    }

    TtsModelInspection InspectModel(bool hashes) =>
        (settings.UsesCloudVoiceOutput ? null : LocalStore?.Inspect(hashes)) ?? new(TtsModelStatus.Missing, null, null);

    void ShowVoiceDevices(List<VoiceOutputChoice> devices)
    {
        voiceDevices = devices;
        VoiceLabels();
    }

    void RefreshVoiceDevices()
    {
        if (VoiceBusy) return;
        ShowVoiceDevices(OutputDevices());
        voiceModel = InspectModel(false);
        ShowVoiceReport();
    }

    VoiceOutputReport ShowVoiceReport()
    {
        bool cloud = settings.UsesCloudVoiceOutput;
        bool configured = cloud && ttsCloudConfigured;
        RefreshHomeReadiness();
        var report = EvaluateSarVoice(settings,voiceModel,voiceDevices,configured);
        VoiceOutputBackendCombo.IsEnabled = VoiceCloudConfigPanel.IsEnabled = running == null && !VoiceBusy;
        ClearVoiceModelButton.Visibility = !cloud && LocalStore?.HasUserFiles() == true ? Visibility.Visible : Visibility.Collapsed;
        ClearVoiceModelButton.IsEnabled = running == null && !VoiceBusy;
        RefreshVoiceDraft();
        ImportBailianVoiceButton.Visibility = Visibility.Collapsed;
        if(!VoiceCloudChanged&&cloud&&settings.HasSupportedVoiceBackend&&!configured){
            string? label=settings.VoiceOutputBackend==VoiceTtsBackends.Bailian
                ?models.FindImportableBailianSource()?.SourceLabel:models.FindImportableExternalVoiceSource(settings.VoiceOutputBackend);
            if(label!=null){
                ImportBailianVoiceButton.Content=$"导入{label}的{VoiceTtsBackends.Name(settings.VoiceOutputBackend)}配置";
                ImportBailianVoiceButton.Tag=label;ImportBailianVoiceButton.Visibility=Visibility.Visible;
            }
        }
        VoiceOutputStatusBadge.Text = voicePreset != null ? "方案待保存" : !settings.HasSupportedVoiceBackend ? "合成方式暂不支持" : settings.OutgoingJapanese && !cloud ? "仅英语输出可用" : cloud ? (configured ? "云端已配置" : "未配置密钥") : voiceModel.Status switch
        {
            TtsModelStatus.Ready => "轻量包已安装",
            TtsModelStatus.Corrupted => "需重新下载",
            _ => "未安装"
        };
        VoiceOutputTitle.Text = report.Title;
        VoiceOutputGuideCard.SetResourceReference(Border.BackgroundProperty, report.IsWarning ? "WarningBg" : "SurfaceSubtle");
        VoiceOutputGuideCard.SetResourceReference(Border.BorderBrushProperty, report.IsWarning ? "WarningBorder" : "Line");
        VoiceOutputTitle.SetResourceReference(TextBlock.ForegroundProperty, report.IsWarning ? "WarningInk" : "Ink");
        VoiceOutputGuide.Text = report.State switch
        {
            VoiceOutputState.ModelMissing or VoiceOutputState.ModelCorrupted => report.Guide +
                @" 离线时将完整语音包放入程序目录的 models\tts\kitten-en-v1\，或 %LocalAppData%\Wayu\models\tts\kitten-en-v1\。",
            VoiceOutputState.Ok => "",
            _ => report.Guide
        };
        TestVoiceOutputButton.IsEnabled = voicePreview != null || running == null && !VoiceCloudChanged &&
            (CachedVoiceModelReady() || !settings.HasSupportedVoiceBackendForMode) && voiceModelDownloading == null;
        RefreshVoiceDownload();
        GamePttHint.Text = settings.VoiceOutputEnabled && Applied(settings).WantsGame ? GameKeyWarning() : "";
        VoiceOutputGuideCard.Visibility=report.Passed?Visibility.Collapsed:Visibility.Visible;
        return report;
    }

    async Task<VoiceOutputReport> CheckVoiceOutputAsync(CancellationToken ct)
    {
        var result = await Task.Run(() => (Devices: OutputDevices(), Model: InspectModel(true)), ct).WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        ShowVoiceDevices(result.Devices);
        voiceModel = result.Model;
        if (voiceModel.Status != TtsModelStatus.Ready) localVoiceModel.Reset();
        return ShowVoiceReport();
    }

    bool PreviewModelReady()=>settings.HasSupportedVoiceBackendForMode&&
        (settings.UsesCloudVoiceOutput?models.VoiceSynthesisConfigured():voiceModel.Status==TtsModelStatus.Ready);

    void RefreshVoiceDownload() =>
        DownloadVoiceModelButton.IsEnabled = running == null && voicePreview == null && downloading == null && languageDownloading == null;

    internal async Task<string?> ChoosePreviewOutputAsync(CancellationToken ct)
    {
        var choices = voiceDevices.Where(d => !d.Virtual && !VoiceOutputCheck.IsVirtualAudioAdapter(d.Adapter) &&
            !d.Muted && d.Volume >= TeamListenCheck.MinVolume).ToArray();
        if (choices.Length == 0 || ct.IsCancellationRequested) return null;
        bool local = !string.IsNullOrEmpty(settings.LocalSpeechOutput);
        var preferred = local ? settings.LocalSpeechOutput : settings.TeamListenOutput;
        if (choices.FirstOrDefault(d => d.Id == preferred) is { } selected) return selected.Id;
        if (!local && choices.Length == 1) return choices[0].Id;
        var answer = await PickChoiceDialogAsync(new ChoicePrompt<VoiceOutputChoice>("选择试听设备",
            local ? "原试听设备不可用，请确认本次播放设备。" : "请选择本次播放设备。", choices,
            choices.FirstOrDefault(d => d.IsDefault) ?? choices[0]), ct);
        return answer != null && choices.Contains(answer) ? answer.Id : null;
    }

    ISpeechSynthesizer OpenVoiceModel()
    {
        if (CreateTts != null) return CreateTts();
        if (settings.UsesCloudVoiceOutput) return models.CreateCloudVoiceSynthesis(VoiceCloudClient) ?? throw new InvalidOperationException();
        if (voiceModel is not { Status: TtsModelStatus.Ready, Directory: { } dir }) throw new InvalidOperationException();
        return localVoiceModel.Rent(dir);
    }

    async void TestVoiceOutput(object sender, RoutedEventArgs e)
    {
        if (BlockedBySelfTest()) return;
        if (voicePreview != null) { voicePreview.Cancel(); return; }
        if (VoiceCloudChanged || running != null || downloading != null || voiceModelDownloading != null) return;
        if (!settings.HasSupportedVoiceBackendForMode)
        {
            PromptUnsupportedVoiceBackend();
            return;
        }
        using var source = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
        voicePreview = source; RefreshLanguageControls();
        var ct = source.Token;
        TestVoiceOutputButton.Content = "停止";
        DownloadVoiceModelButton.IsEnabled = false;
        RefreshUpdateActions();
        try
        {
            var report = await CheckVoiceOutputAsync(ct);
            if (!PreviewModelReady()) { Feedback.Text = report.Summary; return; }
            var o = settings with { };
            var physical=await ChoosePreviewOutputAsync(ct);
            ct.ThrowIfCancellationRequested();
            if(string.IsNullOrEmpty(physical)||!voiceDevices.Any(x=>!x.Virtual&&x.Id==physical))
            {Feedback.Text="请选择已核实的实体耳机后试听。";return;}
            Feedback.Text = "正在合成试听语音…";
            var player = VoicePlayer ?? VoiceOutputPlayer.Windows;
            float previewGain=Applied(settings).LocalVolume/100f;
            await Task.Run(async () =>
            {
                var key = VoiceSynthesisCache.KeyFor(o, TtsTextNormalizer.Normalize(VoiceTtsCatalog.SampleText(o.OutgoingJapanese), o.OutgoingJapanese));
                if (!voiceCache.TryGet(key, out var audio))
                {
                    using var tts = OpenVoiceModel();
                    if(StreamingVoicePlayback.CanUse(StreamingVoice,key,tts,player))
                    {
                        var request=new VoicePlaybackRequest(default,physical,previewGain,null,0){RenderCompat=()=>appLog.Debug("tts.render_compat","enabled=True")};
                        await StreamingVoicePlayback.PlayAsync((IStreamingSpeechSynthesizer)tts,(IStreamingVoiceOutputPlayer)player,
                            request,key,voiceCache,null,0,null,ct,m=>appLog.Info("tts.stream",m.Fields));
                        return;
                    }
                    audio = await tts.SynthesizeAsync(key.NormalizedText, new(key.VoiceId, key.SpeedPercent, key.Japan), ct);
                    ct.ThrowIfCancellationRequested();
                    if (audio.IsEmpty) throw new InvalidOperationException();
                    voiceCache.Put(key, audio);
                }
                await player.PlayAsync(new(audio, physical, previewGain, null, 0){RenderCompat=()=>appLog.Debug("tts.render_compat","enabled=True")}, ct);
            }, ct);
            Confirm("试听完成。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { Feedback.Text = "已停止试听。"; }
        catch (Exception ex)
        {
            appLog.Error("tts.preview_failed", ex, ex.Data["renderStage"] is string stage ? $"stage={stage}" : "");
            Feedback.Text = settings.VoiceOutputBackend==VoiceTtsBackends.Tencent ?
                ExternalCloudTtsSynthesizer.TokenHubUserFailure(ex)??"试听失败，请检查合成配置和输出设备。" :
                "试听失败，请检查合成配置和输出设备。";
        }
        finally
        {
            voicePreview = null; RefreshLanguageControls();
            TestVoiceOutputButton.Content = "试听";
            RefreshUpdateActions();
            ShowVoiceReport();
        }
    }

    async void DownloadVoiceModel(object sender, RoutedEventArgs e) => await DownloadVoiceModelAsync();

    internal Task DownloadVoiceModelAsync()
    {
        if (BlockedBySelfTest()) return Task.CompletedTask;
        if (voiceModelDownloading != null) { voiceModelDownloading.Cancel(); return voiceDownloadWork; }
        return voiceDownloadWork = RunVoiceDownloadAsync();
    }

    async Task RunVoiceDownloadAsync()
    {
        if (closing || running != null || voicePreview != null ||
            downloading != null || languageDownloading != null) return;
        if (settings.OutgoingJapanese)
        {
            PromptUnsupportedVoiceBackend();
            return;
        }
        using var source = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
        voiceModelDownloading = source; RefreshLanguageControls();
        localVoiceModel.Reset();
        ShowVoiceReport();
        long start = Environment.TickCount64;
        string Fields() => $"ttsPack={VoiceTtsCatalog.LocalPackId} files={VoiceTtsCatalog.LocalFiles.Length} ms={Environment.TickCount64 - start}";
        void Progress(int percent)
        {
            if (voiceModelDownloading != source) return;
            VoiceModelProgress.Value = percent;
            VoiceModelProgressText.Text = $"{percent}%";
        }
        Progress(0);
        SetVisible(VoiceModelDownloadPanel, true);
        TestVoiceOutputButton.IsEnabled = false;
        DownloadVoiceModelButton.Content = "取消下载";
        RefreshUpdateActions();
        var progress = new Progress<int>(Progress);
        appLog.Info("tts.download_start", Fields());
        try
        {
            var loader = VoiceModelDownloader ?? new TtsModelDownloader(VoiceModelStore ?? TtsModelStore.Default);
            await Task.Run(() => loader.DownloadAsync(progress, source.Token), source.Token);
            voiceModel = await Task.Run(() => InspectModel(true), source.Token);
            if (voiceModel.Status != TtsModelStatus.Ready) throw new InvalidOperationException();
            appLog.Info("tts.download_ok", Fields());
            Confirm("语音包已安装并通过校验。");
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            appLog.Info("tts.download_canceled", Fields());
            Feedback.Text = "已取消语音包下载。";
        }
        catch (Exception ex)
        {
            appLog.Error("tts.download_failed", ex, Fields());
            Feedback.Text = "语音包下载或校验失败，请检查网络和磁盘后重试。";
        }
        finally
        {
            voiceModelDownloading = null; RefreshLanguageControls();
            VoiceModelDownloadPanel.Visibility = Visibility.Collapsed;
            DownloadVoiceModelButton.Content = "下载轻量语音包";
            RefreshUpdateActions();
            ShowVoiceReport();
        }
    }
}
