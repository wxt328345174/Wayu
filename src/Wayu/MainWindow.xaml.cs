using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Wayu;

public partial class MainWindow : Window
{
    readonly Options settings;
    readonly Action<Options> save;
    readonly ModelStore models;
    RadioButton? afterDiscard;
    readonly Func<List<AudioChoice>> listDevices;
    readonly Func<List<PlaybackChoice>> listPlaybackDevices;
    TeamListenReport teamListen = SarReport(null);
    readonly LogScope appLog;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    bool ready, closing, refreshing, pickingArea;
    PauseShortcut? pauseShortcut, areaShortcut;
    SupportWindow? support;
    readonly SupportFiles supportFiles;
    string? sidebarGroup;
    long? lastLatency;
    Caption[] rows = [];
    Overlay? overlay;
    TrayIcon? tray;
    readonly TranslationMemory translationMemory = new();
    readonly ModelScheduler modelScheduler = new();
    readonly ModelPool<LocalOcr> ocrPool = new(() => new(), ocr => ocr.ClearCache());
    readonly ModelPool<SileroModel> vadPool = new(() => new());
    LiveSession? live;
    CancellationTokenSource? running;
    Task? worker;
    readonly Timeline timeline = new(Timeline.HistoryCapacity);
    readonly DispatcherTimer replyTimer = new();
    long fadeAt;
    double replyOpacity = 1;
    readonly DispatcherTimer captionKeyTimer = new() { Interval = TimeSpan.FromMilliseconds(32) };
    bool historyOpen, lockKeyDown;
    int VisibleCount => historyOpen ? Timeline.HistoryCapacity : Timeline.DefaultCapacity;
    internal Action OpenSoundSettings { get; init; } = AudioChoice.OpenSoundRecordingSettings;
    internal Action OpenMicPrivacySettings { get; init; } = AudioChoice.OpenMicrophonePrivacySettings;
    internal Func<int, bool> CaptionKeyHeld { get; init; } = TalkKey.Held;
    internal Func<Window, Options, (Region Box, int Width, int Height, string Device)?> PickChatArea { get; init; } = (owner, options) => Calibration.Pick(owner, options);
    internal Func<Window, Options, (Region Box, int Width, int Height, string Device)?>? PickChatAreaFromHotkey { get; init; }
    public MainWindow() : this(Options.Load(), options => options.Save(), new Vault(), log: App.Log, languageUpdater: LanguagePackUpdater.Production())
    {
        try { deviceWatcher = new(NotifyDeviceChange); }
        catch (Exception ex) { appLog.Error("audio.devices_failed", ex); }
        ContentRendered += CheckOnFirstRender;
        ContentRendered += GuideSarAfterFirstRender;
        SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)!;
            AttachPauseShortcut(PauseShortcut.Attach(source, ToggleTranslation));
            AttachAreaShortcut(PauseShortcut.Attach(source, TriggerAreaSelection, PauseShortcut.AreaIdBase));
        };
    }
    internal MainWindow(Options settings, Action<Options> save, IModelVault vault,
        Func<List<AudioChoice>>? listDevices = null, LogScope log = default, SupportFiles? supportFiles = null,
        LanguagePackUpdater? languageUpdater = null, Func<List<PlaybackChoice>>? listPlaybackDevices = null)
    {
        this.settings = settings;
        this.save = save;
        models = new ModelStore(settings, vault, save);
        syntheticSar = listDevices != null || listPlaybackDevices != null;
        this.listDevices = listDevices ?? (syntheticSar ? static () => [] : AudioChoice.Devices);
        this.listPlaybackDevices = listPlaybackDevices ?? (syntheticSar ? static () => [] : AudioChoice.PlaybackDevices);
        this.supportFiles = supportFiles ?? SupportFiles.Installed;
        this.languageUpdater = languageUpdater ?? new LanguagePackUpdater(LanguagePack.LocalPath);
        appLog = log;
        InitializeComponent();
        Deactivated += (_, _) => EndRecording();
        IsVisibleChanged += (_, _) => { if (!IsVisible) { CloseSelfTest(); EndRecording(); EndDialog(null); } };
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) EndDialog(null); };
        InitializeSarUi();
        WorkspaceTheme.Apply(this, settings.LightTheme);
        SelectTheme();
        RefreshSupport();
        VersionLabel.Text = $"v{App.DisplayVersion}";
        UpdateSummary.Text = $"当前版本  v{App.DisplayVersion}";
        RefreshLanguageVersion();
        CheckOnStartup.IsChecked = settings.AutoCheckUpdates;
        TranslationCard.Attach(false, models, () => ModelSaved(speech: false), log);
        SpeechCard.Attach(true, models, () => ModelSaved(speech: true), log);
        TranslationCard.Sibling = SpeechCard;
        SpeechCard.Sibling = TranslationCard;
        SpeechCard.DraftChanged = RefreshSpeechCard;
        Feedback.Text = models.Warning ?? settings.ProfileNotice ?? "";
        Logs.Attach(appLog.Writer, Confirm, error => Feedback.Text = error);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        MaxHeight = SystemParameters.WorkArea.Height;
        NavHome.IsChecked = true;
        ChatToggle.IsChecked = settings.TextEnabled;
        ChatNickname.Text = settings.ChatNickname;
        TeamVoiceToggle.IsChecked = settings.TeamVoiceEnabled;
        if (!TalkKey.Valid(settings.DictationKey))
        {
            settings.DictationEnabled = false;
            settings.DictationKey = TalkKey.Mouse4;
        }
        DictationToggle.IsChecked = settings.DictationEnabled;
        DictationButton.ItemsSource = TalkKey.Choices.Skip(1);
        DictationButton.SelectedItem = TalkKey.Choices.First(k => k.Code == settings.DictationKey);
        RefreshModelStatusCache();
        if (settings.CanVoiceOutput) voiceModel = InspectModel(false);
        InitializeVoiceSettings();
        PauseButton.ItemsSource = PauseShortcut.Choices;
        PauseButton.SelectedItem = PauseShortcut.Choices.FirstOrDefault(k => k.Code == settings.PauseKey) ?? PauseShortcut.Choices[0];
        settings.PauseKey = ((TalkKey)PauseButton.SelectedItem).Code;
        AreaButton.ItemsSource = PauseShortcut.Choices;
        AreaButton.SelectedItem = PauseShortcut.Choices.FirstOrDefault(k => k.Code == settings.AreaKey) ?? PauseShortcut.Choices[0];
        settings.AreaKey = ((TalkKey)AreaButton.SelectedItem).Code;
        TalkKey[] lockKeys = [new(0, "不绑定"), .. TalkKey.CaptionChoices];
        LockButton.ItemsSource = lockKeys;
        var defaultLockKey = lockKeys.Single(k => k.Code == Options.DefaultLockKey);
        LockButton.ToolTip = $"按一次切换锁定位置，默认 {defaultLockKey.Label}";
        LockButton.SelectedItem = lockKeys.FirstOrDefault(k => k.Code == settings.LockKey) ?? lockKeys[0];
        settings.LockKey = ((TalkKey)LockButton.SelectedItem).Code;
        HistoryButton.ItemsSource = TalkKey.CaptionChoices;
        var defaultHistoryKey = TalkKey.CaptionChoices.Single(k => k.Code == Options.DefaultHistoryKey);
        HistoryButton.ToolTip = $"按住回看最近 8 条字幕，默认 {defaultHistoryKey.Label}";
        var historyKey = TalkKey.CaptionChoices.FirstOrDefault(k => k.Code == settings.HistoryKey);
        if (historyKey == null) settings.HistoryEnabled = false; // Older settings used 0 for off.
        HistoryToggle.IsChecked = settings.HistoryEnabled;
        HistoryButton.SelectedItem = historyKey ?? defaultHistoryKey;
        settings.HistoryKey = ((TalkKey)HistoryButton.SelectedItem).Code;
        RefreshCaptionHints();
        RefreshAudioOptions();
        RefreshCaptionControls();
        LoadDevices();
        RefreshLabels();
        playbackDelay.Tick += (_, _) => FlushPlayback();
        deviceDelay.Tick += RefreshChangedDevices;
        timer.Tick += Tick;
        replyTimer.Tick += (_, _) => PollReply(Environment.TickCount64);
        captionKeyTimer.Tick += (_, _) => PollCaptionKeys();
        ApplyMode();
        sidebarCopyTimer.Tick += (_, _) => ShowCopyIcon(false);
        FoldSupport.SizeChanged += (_, _) => Motion.RotateGlyph(FoldSupport, !settings.SupportCollapsed, false, "ButtonText");
        var text = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
        Loaded += (_, _) =>
        {
            text.RemoveValueChanged(Feedback, FeedbackChanged);
            text.AddValueChanged(Feedback, FeedbackChanged);
        };
        Unloaded += (_, _) => text.RemoveValueChanged(Feedback, FeedbackChanged);
        ready = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WorkspaceTheme.UpdateTitleBar(this, settings.LightTheme);
        tray = new TrayIcon(RestoreFromTray, ToggleTranslation, ExitAsync);
        Application.Current.SessionEnding += SessionEnding;
    }

    void SetVisible(FrameworkElement el, bool show, bool pop = false)
    {
        if (ready) Motion.SetVisible(el, show, pop);
        else el.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    void IndicatorsLoaded(object sender, RoutedEventArgs e) => SyncIndicators();
    void IndicatorsResized(object sender, SizeChangedEventArgs e) => SyncIndicators();
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        SyncIndicators();
    }

    void SyncIndicators()
    {
        if (ModePicker == null || PageTabs == null || ThemePickerItems == null) return;
        SyncNavIndicator(false);
        SyncThemeIndicator(false);
        SyncModeIndicator(false);
    }

    void SyncNavIndicator(bool animate)
    {
        var tab = SettingsPanel.Visibility == Visibility.Visible ? NavSettings :
            ModelsPanel.Visibility == Visibility.Visible ? NavModels :
            Logs.Visibility == Visibility.Visible ? NavLogs : NavHome;
        Motion.SyncPill(NavIndicator, tab, PageTabs, false, animate);
    }

    void SyncThemeIndicator(bool animate) =>
        Motion.SyncPill(ThemeIndicator, LightMode.IsChecked == true ? LightMode : DarkMode, ThemePickerItems, true, animate);

    void SyncModeIndicator(bool animate) =>
        Motion.SyncPill(ModeIndicator, JapanMode.IsChecked == true ? JapanMode : HongKongMode, ModePicker, true, animate);

    void SelectTheme()
    {
        LightMode.IsChecked = settings.LightTheme;
        DarkMode.IsChecked = !settings.LightTheme;
        SyncThemeIndicator(ready);
    }

    void SwitchTheme(object sender, RoutedEventArgs e)
    {
        bool light = sender == LightMode;
        SyncThemeIndicator(true);
        if (light != settings.LightTheme && TrySave(settings with { LightTheme = light }))
        {
            settings.LightTheme = light;
            WorkspaceTheme.Apply(this, light);
            if (support != null) WorkspaceTheme.Apply(support, light);
        }
        SelectTheme();
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        CloseSelfTest();
        FlushPlayback();
        EndDialog(null);
        HideUpdates();
        if (closing)
        {
            TranslationCard.Reset();
            SpeechCard.Reset();
            VoiceCloudKeyInput.Clear();
            ClearDiscard();
        }
        if (!closing && tray != null)
        {
            e.Cancel = true;
            HideToTray(tray.NotifyHidden);
        }
        base.OnClosing(e);
    }

    internal void HideToTray(Action notify)
    {
        CloseSelfTest();
        Motion.SetPulse(LightHalo, false);
        FlushPlayback();
        ResetVoiceClear();
        support?.Close();
        if (!settings.TrayHideNoticeSeen)
        {
            notify();
            settings.TrayHideNoticeSeen = true;
        }
        Persist();
        hiddenToTray = true;
        Hide();
        appLog.Info("window.hidden", $"running={live != null}");
    }

    bool hiddenToTray, previewDirty;

    internal void RestoreFromTray()
    {
        if (closing || pickingArea) return;
        hiddenToTray = false;
        if (previewDirty) RenderPreview();
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (StateText.Text == "正在检测" && running != null && live == null)
            Motion.SetPulse(LightHalo, true, host: this);
        appLog.Info("window.restored");
    }

    void SessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        CloseSelfTest();
        closing = true;
        confirmation?.Stop();
        running?.Cancel();
        Persist();
    }

    internal Task ExitAsync() => ExitCoreAsync(updating: false);

    async Task ExitCoreAsync(bool updating)
    {
        if (closing) return;
        FlushPlayback();
        closing = true;
        CloseSelfTest();
        await selfWork;
        languageDownloading?.Cancel();
        StopDeviceWatcher();
        EndDialog(null);
        try
        {
            voicePreview?.Cancel();
            voiceModelDownloading?.Cancel();
            await StopAsync();
            await CloseSarHostAsync(updating);
            await voiceDownloadWork;
            Persist();
        }
        finally { Close(); }
    }

    protected override void OnClosed(EventArgs e)
    {
        sidebarCopyTimer.Stop();
        feedbackFade.Stop();
        FlushPlayback();
        StopDeviceWatcher();
        if(sarHost!=null){try{sarHost.Dispose();}catch(Exception ex){appLog.Error("audio.setup_failed",ex);}sarHost=null;}
        ResetVoiceClear();
        ClearUndo();
        TranslationCard.Detach();
        SpeechCard.Detach();
        pauseShortcut?.Dispose();
        areaShortcut?.Dispose();
        updateLifetime.Cancel();
        localVoiceModel.Reset();
        updateLifetime.Dispose();
        Application.Current.SessionEnding -= SessionEnding;
        confirmation?.Stop();
        timer.Stop();
        captionKeyTimer.Stop();
        replyTimer.Stop();
        tray?.Dispose();
        tray = null;
        ocrPool.Dispose();
        vadPool.Dispose();
        base.OnClosed(e);
    }
    void RefreshSupport()
    {
        sidebarGroup = supportFiles.ReadGroup();
        SidebarNumber.Content = sidebarGroup ?? "暂未提供";
        SidebarNumber.FontSize = sidebarGroup is { Length: > 10 } ? 12 : 14;
        CopySidebarGroup.IsEnabled = sidebarGroup != null;
        bool folded = settings.SupportCollapsed;
        SetVisible(SidebarGroup, !folded);
        SidebarWeChat.Content = folded ? null : supportFiles.ReadCode("wechat");
        SidebarAlipay.Content = folded ? null : supportFiles.ReadCode("alipay");
        Motion.RotateGlyph(FoldSupport, !folded, ready, "ButtonText");
        string action = folded ? "展开赞赏码和群号" : "收起赞赏码和群号";
        FoldSupport.ToolTip = action + "，下次启动保持此状态";
        System.Windows.Automation.AutomationProperties.SetName(FoldSupport, action);
    }

    void ToggleSupport(object sender, RoutedEventArgs e)
    {
        settings.SupportCollapsed = !settings.SupportCollapsed;
        if (!Persist()) settings.SupportCollapsed = !settings.SupportCollapsed;
        RefreshSupport();
    }

    // Expire only the confirmation we posted. Never clear a later error or warning.
    DispatcherTimer? confirmation;
    readonly DispatcherTimer feedbackFade = new();
    string? fadingMessage;

    void FeedbackChanged(object? sender, EventArgs e)
    {
        feedbackFade.Stop();
        Motion.Stop(Feedback, OpacityProperty);
        Feedback.Opacity = 1;
        if (Feedback.Text.Length > 0 && Motion.CanAnimate(Feedback)) Motion.CrossfadeText(Feedback);
    }

    void FadeConfirmation(object? sender, EventArgs e)
    {
        feedbackFade.Stop();
        if (confirmation != null && Feedback.Text == fadingMessage && Motion.CanAnimate(Feedback)) Motion.FadeOut(Feedback);
    }
    DispatcherTimer? sessionWarningTimer;
    string? sessionWarningText;
    string? previousFeedback;
    internal TimeSpan SessionWarningDuration { get; set; } = TimeSpan.FromSeconds(8);

    Action? undoAction;

    void ClearUndo()
    {
        undoAction = null;
        UndoFeedbackButton.Visibility = Visibility.Collapsed;
    }

    void ConfirmWithUndo(string message, Action undo)
    {
        ShowConfirmation(message, 6);
        undoAction = undo;
        SetVisible(UndoFeedbackButton, true, true);
    }

    void UndoFeedback(object sender, RoutedEventArgs e)
    {
        var action = undoAction;
        ClearUndo();
        action?.Invoke();
    }

    void Confirm(string message) => ShowConfirmation(message, 3);

    void ShowConfirmation(string message, int seconds)
    {
        ClearUndo();
        ClearSessionWarning(clearText: false);
        if (Feedback.Text == message) FeedbackChanged(null, EventArgs.Empty);
        Feedback.Text = message;
        confirmation?.Stop();
        var delay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        confirmation = delay;
        feedbackFade.Stop();
        fadingMessage = message;
        feedbackFade.Tick -= FadeConfirmation;
        feedbackFade.Tick += FadeConfirmation;
        feedbackFade.Interval = delay.Interval - Motion.Release;
        feedbackFade.Start();
        delay.Tick += (_, _) =>
        {
            delay.Stop();
            if (confirmation != delay) return;
            confirmation = null;
            ClearUndo();
            if (Feedback.Text == message) Feedback.Text = "";
        };
        delay.Start();
    }

    internal void ShowSessionWarning(string message)
    {
        ClearUndo();
        if (sessionWarningText == null || Feedback.Text != sessionWarningText)
            previousFeedback = confirmation == null ? Feedback.Text : "";
        confirmation?.Stop();
        confirmation = null;
        sessionWarningTimer?.Stop();
        sessionWarningText = message;
        Feedback.Text = message;
        var delay = new DispatcherTimer { Interval = SessionWarningDuration };
        sessionWarningTimer = delay;
        delay.Tick += (_, _) =>
        {
            delay.Stop();
            if (sessionWarningTimer != delay) return;
            ClearSessionWarning();
        };
        delay.Start();
    }

    void ClearSessionWarning(bool clearText = true)
    {
        sessionWarningTimer?.Stop();
        sessionWarningTimer = null;
        var previous = sessionWarningText;
        sessionWarningText = null;
        if (clearText && previous != null && Feedback.Text == previous) Feedback.Text = previousFeedback ?? "";
        previousFeedback = null;
    }

    internal void ShowPersistentWarning(string message)
    {
        ClearUndo();
        ClearSessionWarning(clearText: false);
        confirmation?.Stop();
        confirmation = null;
        Feedback.Text = message;
    }

    readonly DispatcherTimer sidebarCopyTimer = new() { Interval = TimeSpan.FromMilliseconds(1600) };
    void ShowCopyIcon(bool copied)
    {
        sidebarCopyTimer.Stop();
        CopySidebarGroup.Content = copied ? "\uE73E" : "\uE8C8";
        CopySidebarGroup.SetResourceReference(ForegroundProperty, copied ? "SuccessInk" : "Accent");
        if (Motion.Part(CopySidebarGroup, "ButtonText") is { } icon) Motion.PopIn(icon);
        if (copied) sidebarCopyTimer.Start();
    }

    void CopySidebarNumber(object sender, RoutedEventArgs e)
    {
        if (sidebarGroup == null) return;
        if (supportFiles.TryCopy(sidebarGroup)) { ShowCopyIcon(true); Confirm("已复制 QQ 群号。"); }
        else Feedback.Text = "复制失败，请重试。";
    }

    void OpenSupport(object sender, RoutedEventArgs e)
    {
        if (support == null)
        {
            RefreshSupport();
            support = new SupportWindow(supportFiles, sidebarGroup, SidebarWeChat.Content as BitmapSource,
                SidebarAlipay.Content as BitmapSource) { Owner = this };
            WorkspaceTheme.Apply(support, settings.LightTheme);
            support.SourceInitialized += (sender, _) => WorkspaceTheme.UpdateTitleBar((Window)sender!, settings.LightTheme);
            support.Closed += (_, _) => support = null;
            support.Show();
        }
        else support.Activate();
        if (sender == SidebarWeChat) support.ShowCode(support.WeChat);
        else if (sender == SidebarAlipay) support.ShowCode(support.Alipay);
        else support.ShowAll();
    }

    internal void AttachPauseShortcut(PauseShortcut shortcut)
    {
        pauseShortcut = shortcut;
        RefreshPauseBinding();
    }
    internal void AttachAreaShortcut(PauseShortcut shortcut)
    {
        areaShortcut = shortcut;
        RefreshAreaBinding();
    }
    ComboBox? recording;

    void RecordShortcut(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ComboBox picker } || !picker.IsEnabled) return;
        ClearUndo();
        recording = picker;
        pauseShortcut?.Bind(0);
        areaShortcut?.Bind(0);
        Feedback.Text = "请按下按键… / Esc 取消";
    }

    void EndRecording()
    {
        if (recording == null) return;
        recording = null;
        Feedback.Text = "";
        RefreshPauseBinding();
        RefreshAreaBinding();
    }

    internal void CaptureShortcut(int code)
    {
        if (recording is not { } picker) return;
        if (code == 27 || !picker.IsEnabled) { EndRecording(); return; }
        if (picker.Items.Cast<TalkKey>().FirstOrDefault(k => k.Code == code && code != 0) is not { } choice)
        {
            Feedback.Text = "此按键不可用，请重新按键或按 Esc 取消";
            Motion.Shake(Feedback);
            return;
        }
        EndRecording();
        picker.SelectedItem = choice;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (recording == null) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftShift or Key.RightShift || e.IsRepeat) return;
        int code = KeyInterop.VirtualKeyFromKey(key);
        if (recording == PauseButton || recording == AreaButton)
        {
            if (key is Key.LeftCtrl or Key.RightCtrl) return;
            if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) code |= 0x100;
        }
        CaptureShortcut(key == Key.Escape ? 27 : code);
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);
        if (recording == null) return;
        int code = e.ChangedButton switch { MouseButton.Middle => 4, MouseButton.XButton1 => 5, MouseButton.XButton2 => 6, _ => 0 };
        if (code == 0) { EndRecording(); return; }
        e.Handled = true;
        CaptureShortcut(code);
    }

    void ChangePauseKey(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || PauseButton.SelectedItem is not TalkKey key) return;
        int previous = settings.PauseKey;
        settings.PauseKey = key.Code;
        if (Persist()) return;
        settings.PauseKey = previous;
        ready = false;
        PauseButton.SelectedItem = PauseShortcut.Choices.Single(k => k.Code == previous);
        ready = true;
        RefreshPauseBinding();
    }
    void ChangeAreaKey(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || AreaButton.SelectedItem is not TalkKey key) return;
        int previous = settings.AreaKey;
        settings.AreaKey = key.Code;
        if (Persist()) return;
        settings.AreaKey = previous;
        ready = false;
        AreaButton.SelectedItem = PauseShortcut.Choices.Single(k => k.Code == previous);
        ready = true;
        RefreshAreaBinding();
    }
    // A session can temporarily disable voice output.
    bool GamePttTarget=>Applied(settings).WantsGame&&Applied(settings).WantsTx;
    internal Options ShortcutSettings => settings with {
        VoiceOutputEnabled=VoiceOutputOn,GameVoiceKey=GamePttTarget?settings.GameVoiceKey:0};
    void RefreshPauseBinding()
    {
        string conflict = PauseShortcut.Conflict(ShortcutSettings);
        if (pauseShortcut?.Bind(recording == null && conflict == "" ? settings.PauseKey : 0) == false)
            conflict = "已被占用";
        PauseHint.Text = conflict;
        PauseWarning.Content = $"启停键{conflict}";
        RefreshPauseWarning();
        string shortcut = conflict == "" && settings.PauseKey != 0 ? ((TalkKey)PauseButton.SelectedItem).Label : "";
        if (connections.HasPassed)
            IdleHint.Text = shortcut.Length > 0 ? $"按 {shortcut} 快速开始或暂停" : "点击右侧按钮开始翻译";
        AutomationProperties.SetHelpText(StartButton, shortcut);
        StartButton.ToolTip = shortcut.Length > 0 ? $"全局快捷键  ·  {shortcut}\n{Privacy}" : Privacy;
    }
    void RefreshAreaBinding()
    {
        string conflict = PauseShortcut.AreaConflict(ShortcutSettings);
        if (areaShortcut?.Bind(recording == null && conflict == "" ? settings.AreaKey : 0) == false)
            conflict = "已被占用";
        AreaKeyHint.Text = conflict;
        const string guide = "框住频道、昵称和正文，避开右侧滚动条和底部待输入行";
        SelectArea.ToolTip = conflict == "" && settings.AreaKey != 0
            ? $"全局快捷键  ·  {((TalkKey)AreaButton.SelectedItem).Label}（{guide}）" : $"{guide}。";
    }
    void RefreshPauseWarning() => SetVisible(PauseWarning, Home.Visibility == Visibility.Visible && PauseHint.Text.Length > 0, true);

    string Privacy => "首次使用或更改配置后会自动测试所需接口，可能计费。\n" + (settings.ListenJapanese
        ? "切换窗口后仍会采集\n选区内日语或英语占一半或以上的聊天和有效语音可能上传并计费"
        : "切换窗口后仍会采集\n选区内英语占一半或以上的聊天和有效语音可能上传并计费");

    void SelectPage(RadioButton selected)
    {
        int previous = Home.Visibility == Visibility.Visible ? 0 : SettingsPanel.Visibility == Visibility.Visible ? 1 :
            ModelsPanel.Visibility == Visibility.Visible ? 2 : 3;
        EndRecording();
        ResetVoiceClear();
        if (selected != NavModels && ModelsPanel.Visibility == Visibility.Visible)
        {
            TranslationCard.Cancel();
            SpeechCard.Cancel();
            if (HasModelDraft)
            {
                NavModels.IsChecked = true;
                afterDiscard = selected;
                DraftNotice.Text = "模型配置尚未保存。";
                SyncNavIndicator(true);
                if (DiscardPanel.Visibility == Visibility.Visible) Motion.Shake(DiscardPanel);
                else
                {
                    DiscardPanel.Visibility = Visibility.Visible;
                    Motion.Reveal(DiscardPanel, 6, Motion.Snap);
                }
                return;
            }
        }
        ClearDiscard();
        selected.IsChecked = true;
        bool home = selected == NavHome;
        Home.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
        RefreshPauseWarning();
        PageTitle.Text = home ? "翻译工作台" : selected.Content.ToString();
        if (selected == NavSettings && running == null && !applyingSar) LoadDevices();
        SettingsPanel.Visibility = selected == NavSettings ? Visibility.Visible : Visibility.Collapsed;
        if ((selected == NavSettings || selected == NavModels) && running == null) RefreshVoiceDevices();
        if (selected == NavModels && ModelsPanel.Visibility != Visibility.Visible)
        {
            TranslationCard.OnPageOpened();
            SpeechCard.OnPageOpened();
        }
        ModelsPanel.Visibility = selected == NavModels ? Visibility.Visible : Visibility.Collapsed;
        Logs.Visibility = selected == NavLogs ? Visibility.Visible : Visibility.Collapsed;
        Scroller.Visibility = selected == NavLogs ? Visibility.Collapsed : Visibility.Visible;
        Motion.SmoothScrollTo(Scroller, 0, false);
        int page = PageTabs.Children.IndexOf(selected);
        SyncNavIndicator(previous != page);
        if (ready && previous != page)
        {
            FrameworkElement panel = home ? Home : selected == NavSettings ? SettingsPanel : selected == NavModels ? ModelsPanel : Logs;
            Motion.Reveal(panel, page > previous ? 8 : -8);
            Motion.Enter(PageTitle, .45, 3, 150);
            if (page != 3) Motion.Enter(home ? ModeNav : page == 1 ? SettingsNav : ModelsNav, .45, 3, 150);
        }
        Feedback.Text = selected == NavModels ? ModelHint :
            selected == NavSettings && running != null ? "暂停后可修改录音键、设备和翻译设置。" : "";
    }
    void OpenSystemSoundSettings(object sender, RoutedEventArgs e)
    {
        try
        {
            OpenSoundSettings();
            Feedback.Text = "检查瓦语虚拟端点与实体设备后，请重新检测。";
        }
        catch (Exception ex)
        {
            appLog.Error("audio.sound_panel_failed", ex);
            Feedback.Text = "无法打开系统声音面板，请按 Win + R 输入 mmsys.cpl 后回车，打开「录制」页。";
        }
    }
    void OpenMicrophonePrivacySettings(object sender, RoutedEventArgs e)
    {
        try
        {
            OpenMicPrivacySettings();
            Feedback.Text = "允许桌面应用访问麦克风后，请重新检测。";
        }
        catch (Exception ex)
        {
            appLog.Error("audio.mic_privacy_failed", ex);
            Feedback.Text = "无法打开麦克风隐私设置，请打开 Windows「设置 → 隐私（或隐私和安全性）→ 麦克风」开启桌面应用权限。";
        }
    }
    string ModelHint => running != null ? "暂停后可修改或测试模型。" :
        models.Warning ?? "";

    void PresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || running != null || ModelPresetPicker.SelectedIndex <= 0) return;
        int index = ModelPresetPicker.SelectedIndex;
        ModelPresetPicker.SelectedIndex = 0;
        if (VoiceBusy || VoiceCredentialEdited)
        {
            Feedback.Text = "请先结束试听或下载，并保存或撤销语音合成改动。";
            return;
        }
        ExpandSpeech(sender, e);
        TranslationCard.SelectPresetVendor(index switch { 2 => "bailian", 3 => "silicon", _ => "deepseek" });
        string provider = index switch { 3 => "silicon", 4 => "deepseek", _ => "bailian" };
        SpeechCard.SelectPresetVendor(provider);
        if (settings.CanVoiceOutput)
        {
            ResetVoiceClear();
            voicePreset = provider == settings.VoiceOutputBackend ? null : provider;
            voiceCardExpanded = true;
            RefreshVoiceCard();
            SyncVoiceControls();
            ShowVoiceReport();
        }
    }

    bool speechExpanded;
    void ExpandSpeech(object sender, RoutedEventArgs e)
    {
        speechExpanded = true;
        RefreshSpeechCard();
    }

    void RefreshSpeechCard()
    {
        bool expand = speechExpanded || settings.TeamVoiceEnabled || settings.DictationEnabled ||
            speechConfigured || SpeechCard.Changed;
        SpeechSummary.Visibility = expand ? Visibility.Collapsed : Visibility.Visible;
        SetVisible(SpeechCard, expand);
    }

    bool HasModelDraft => TranslationCard.Changed || SpeechCard.Changed || VoiceCloudChanged;
    FrameworkElement FirstDraft => TranslationCard.Changed ? TranslationCard : SpeechCard.Changed ? SpeechCard : VoiceOutputCard;
    bool savingDraft;
    void SaveDraft(object sender, RoutedEventArgs e)
    {
        var target = afterDiscard ?? NavModels;
        if (SaveDrafts(out var failed)) SelectPage(target);
        else ScrollToCard(failed);
    }

    bool SaveDrafts(out FrameworkElement failed)
    {
        failed = FirstDraft;
        var cards = new[] { TranslationCard, SpeechCard }.Where(c => c.Changed).ToArray();
        if (cards.Length == 2 && cards.Any(c => c.Copying))
        {
            DraftNotice.Text = "请先单独保存复制来源，再重新复制密钥。";
            return false;
        }
        foreach (var card in cards)
            if (!card.ValidateDraft(out var error))
            {
                card.Report(error, true);
                DraftNotice.Text = "请检查" + card.Title.Text + "配置。";
                failed = card;
                return false;
            }
        if (VoiceCloudChanged && !ValidateVoiceDraft())
        {
            failed = VoiceOutputCard;
            DraftNotice.Text = $"请检查{settings.VoiceOutputLabel}配置。";
            return false;
        }
        savingDraft = true;
        try
        {
            foreach (var card in cards)
                if (!card.TrySave())
                {
                    DraftNotice.Text = (card != cards[0] ? "翻译已保存，" : "") + card.Title.Text + "保存失败。";
                    failed = card;
                    return false;
                }
            if (VoiceCloudChanged && !TrySaveVoiceCloud(SaveVoiceCloudButton))
            {
                failed = VoiceOutputCard;
                DraftNotice.Text = $"{settings.VoiceOutputLabel}保存失败。";
                return false;
            }
        }
        finally { savingDraft = false; }
        ClearDiscard();
        return true;
    }

    void ClearDiscard()
    {
        afterDiscard = null;
        DiscardPanel.Visibility = Visibility.Collapsed;
    }
    void KeepDraft(object sender, RoutedEventArgs e) => ClearDiscard();
    void DiscardDraft(object sender, RoutedEventArgs e)
    {
        TranslationCard.Reset();
        SpeechCard.Reset();
        ResetVoiceDraft();
        RefreshModelStatusCache();
        RefreshLabels();
        SelectPage(afterDiscard ?? NavModels);
    }

    void ModelSaved(bool speech)
    {
        if (!savingDraft) ClearDiscard();
        RefreshModelStatusCache();
        RefreshAudioOptions();
        RefreshLabels();
        if (!speech)
        {
            translationMemory.CheckModel(models.Current.Translation);
            SpeechCard.Refresh();
        }
        else TranslationCard.Refresh();
        if (models.Warning == null) Confirm(speech ? "语音识别配置已保存。" : "翻译配置已保存。");
        else Feedback.Text = models.Warning;
    }
    int lastFailCount;
    internal void UpdateFailures(int count)
    {
        if (count > lastFailCount) Motion.Emphasize(FailCount);
        lastFailCount = count;
        FailCount.Text = $"{count} 次";
        FailureLink.IsEnabled = count > 0;
    }

    void OpenFailures(object sender, RoutedEventArgs e)
    {
        SelectPage(NavLogs);
        Logs.ShowIssues();
    }

    void OpenService(object sender, RoutedEventArgs e)
    {
        SelectPage(NavModels);
        ScrollToCard(sender == TranslationLink ? TranslationCard : SpeechCard, animate: true);
    }

    void OpenModels(object sender, RoutedEventArgs e)
    {
        SelectPage(NavModels);
        if (translationConfigured && !speechConfigured && (settings.TeamVoiceEnabled || settings.DictationEnabled)) ScrollToCard(SpeechCard, animate: true);
    }
    void Navigate(object sender, RoutedEventArgs e)
    {
        var page = (RadioButton)sender;
        if (page == NavHome && Home.Visibility == Visibility.Visible ||
            page == NavSettings && SettingsPanel.Visibility == Visibility.Visible ||
            page == NavModels && ModelsPanel.Visibility == Visibility.Visible ||
            page == NavLogs && Logs.Visibility == Visibility.Visible) return;
        SelectPage(page);
    }
    void OpenSettings(object sender, RoutedEventArgs e) => SelectPage(NavSettings);

    void JumpToSection(object sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: string name } && FindName(name) is FrameworkElement section)
        {
            if (section == AudioCard && ModelsPanel.Visibility == Visibility.Visible)
                SelectPage(NavSettings);
            ScrollToCard(section, animate: true);
        }
    }

    void ScrollToCard(FrameworkElement section, bool animate = false)
    {
        if (section == SpeechCard) ExpandSpeech(this, new());
        if (section == VoiceOutputCard)
        {
            voiceCardExpanded = true;
            RefreshVoiceCard();
            UpdateLayout();
        }
        var panel = ModelsPanel.IsAncestorOf(section) ? ModelsPanel : SettingsPanel;
        if (panel.Visibility != Visibility.Visible || !panel.IsAncestorOf(section)) return;
        Scroller.UpdateLayout();
        Motion.SmoothScrollTo(Scroller, section.TranslatePoint(new Point(), panel).Y, animate);
        if (animate) Motion.HighlightCard(section);
    }

    void WorkspaceResized(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        bool compact = e.NewSize.Width < 980;
        WorkspaceHeader.Width = compact ? 88 : 148;
        SetVisible(BrandName, !compact);
        SyncIndicators();
    }

    void SourceCardResized(object sender, SizeChangedEventArgs e)
    {
        bool narrow = Sources.Columns == 1 && e.NewSize.Width < 350;
        DictationIcon.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        int inset = narrow ? 6 : 16;
        SourceCard.Padding = new Thickness(inset, 12, inset, 12);
    }

    void HomeResized(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || e.NewSize.Width <= 0) return;
        // Reserve 405 DIP for the unscaled caption board plus its padding and the column gap.
        // Use the scroller width, independent of whether the vertical scrollbar is visible.
        bool compact = e.NewSize.Width < 780;
        Home.ColumnDefinitions[1].MinWidth = compact ? 0 : 468;
        Grid.SetColumnSpan(ControlColumn, compact ? 2 : 1);
        Sources.Columns = compact ? 3 : 1;
        Grid.SetColumn(PreviewColumn, compact ? 0 : 1);
        Grid.SetColumnSpan(PreviewColumn, compact ? 2 : 1);
        Grid.SetRow(PreviewColumn, compact ? 1 : 0);
        PreviewColumn.Margin = compact ? new Thickness(0, 12, 0, 0) : new Thickness(12, 0, 0, 0);
        DockPanel.SetDock(ServiceHeader, compact ? Dock.Right : Dock.Top);
        ServiceTitle.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        ServiceDetails.Columns = compact ? 2 : 1;
        RefreshHomeReadiness();
        TranslationSummary.Margin = compact ? new Thickness(0, 0, 24, 0) : new Thickness(0);
        ServiceDetails.Margin = compact ? new Thickness(0, 0, 12, 0) : new Thickness(0, 4, 0, 0);
    }

    void RefreshLabels()
    {
        var services = models.Current;
        var mt = Providers.Find(services.Translation.Provider, false)!;
        var asr = Providers.Find(services.Speech.Provider, true)!;
        HomeTranslationModel.Text = services.Translation.Model;
        HomeVoiceModel.Text = services.Speech.Model;
        HomeTranslationModel.ToolTip = $"{mt.Name}  ·  {services.Translation.Model}";
        HomeVoiceModel.ToolTip = $"{asr.Name}  ·  {services.Speech.Model}";
        bool readyForVoice = !(settings.TeamVoiceEnabled || settings.DictationEnabled) || speechConfigured;
        CloudStatus.Content = !translationConfigured ? "配置翻译服务" :
            !readyForVoice ? "配置语音识别" : "模型配置  ·  已保存";
        RefreshHomeReadiness();
        RefreshChatArea();
    }
    void RefreshChatArea()
    {
        ChatLabel.Text = settings.Chat is Region c ? $"{c.Width} × {c.Height} 像素" : "主屏左下角 · 自动缩放";
        ChatToggleDetail.Text = settings.Chat == null ? "主屏左下角" : ChatLabel.Text;
        ChatLabel.ToolTip = settings.Chat is Region box
            ? $"屏幕 {settings.ScreenW} × {settings.ScreenH}    左上角 ({box.X}, {box.Y})" : null;
        ResetArea.IsEnabled = running == null && settings.Chat != null;
    }
    void SaveNickname(object sender, RoutedEventArgs e)
    {
        if (settings.ChatNickname != ChatNickname.Text.Trim()) Persist();
    }

    bool Persist()
    {
        if (!ready) return false;
        settings.ChatNickname = ChatNickname.Text.Trim();
        RefreshCaptionHints();
        if (overlay?.CaptionPosition is { } position && double.IsFinite(position.X) && double.IsFinite(position.Y))
        {
            settings.Left = position.X; settings.Top = position.Y;
        }
        return TrySave(settings);
    }
    bool TrySave(Options value)
    {
        try { save(value); return true; }
        catch (Exception ex)
        {
            appLog.Error("settings.save_failed", ex);
            Feedback.Text = "无法保存设置，请检查本机目录权限。";
            return false;
        }
    }
    bool LoadDevices()
    {
        try
        {
            ShowSarDevices(listDevices());
            return true;
        }
        catch (Exception ex)
        {
            DeviceListFailed(ex, appLog);
            return false;
        }
    }
    void DeviceListFailed(Exception ex, LogScope log)
    {
        refreshing = true;
        try
        {
            Device.ItemsSource=Mic.ItemsSource=ListenOutput.ItemsSource=null;
            sarCapture=[];sarPlayback=[];GameVoiceInput.ItemsSource=EnglishDestination.ItemsSource=null;
            GameOutputHint.Text=GameInputHint.Text=MicHint.Text=ListenHint.Text=EnglishHint.Text="设备不可用";
        }
        finally { refreshing = false; }
        RefreshHomeReadiness();
        teamListen = SarReport(null);
        TeamListenCard.Visibility = TeamListenPassHint.Visibility = OpenMicPrivacyButton.Visibility = Visibility.Collapsed;
        log.Error("audio.devices_failed", ex);
        Feedback.Text = "暂时无法列出录音设备，请稍后刷新。";
    }
    internal void ShowListenReport(TeamListenReport report, LogScope log)
    {
        teamListen = report;
        ListenRepairButton.Visibility = report.Title == MicMuted ? Visibility.Visible : Visibility.Collapsed;
        ListenSoundButton.Visibility = (report.State == TeamListenState.EndpointMuted || report.Title == MonitorFailure) ? Visibility.Visible : Visibility.Collapsed;
        if (teamListen.Passed)
        {
            TeamListenCard.Visibility = Visibility.Collapsed;
            OpenMicPrivacyButton.Visibility = Visibility.Collapsed;
            TeamListenPassHint.ToolTip = teamListen.Title;
            SetVisible(TeamListenPassHint, true, true);
            return;
        }
        TeamListenPassHint.Visibility = Visibility.Collapsed;
        bool warn = teamListen.IsWarning;
        string bg = warn ? "WarningBg" : "SurfaceSubtle";
        string border = warn ? "WarningBorder" : "Line";
        string ink = warn ? "WarningInk" : "Muted";
        TeamListenCard.SetResourceReference(Border.BackgroundProperty, bg);
        TeamListenCard.SetResourceReference(Border.BorderBrushProperty, border);
        TeamListenBadge.SetResourceReference(Border.BorderBrushProperty, border);
        TeamListenBadgeText.SetResourceReference(TextBlock.ForegroundProperty, ink);
        TeamListenBadgeText.Text = teamListen.Badge;
        TeamListenTitle.Text = teamListen.Title;
        TeamListenTitle.SetResourceReference(TextBlock.ForegroundProperty, warn ? "WarningInk" : "Ink");
        TeamListenGuide.Text = teamListen.Guide;
        OpenMicPrivacyButton.Visibility = teamListen.State == TeamListenState.MicrophoneAccessDenied
            ? Visibility.Visible : Visibility.Collapsed;
        SetVisible(TeamListenCard, true);
        if (teamListen.LogReason != null)
            log.Warn("audio.listen_warn", $"reason={teamListen.LogReason}");
    }
    void AutoConfigureAudio(object sender, RoutedEventArgs e) => ConfigureSar();
    void RefreshDevices(object sender, RoutedEventArgs e)
    {
        if (Motion.Part(RefreshDevicesButton, "Glyph") is { } glyph) Motion.SpinOnce(glyph, TimeSpan.FromMilliseconds(340));
        bool loaded = LoadDevices() && !playbackFailed;
        RefreshVoiceDevices();
        RefreshSarStatus();
        if (loaded) Confirm("设备已刷新。");
    }
    string DictationKeyLabel => ((TalkKey)DictationButton.SelectedItem).ShortLabel;
    void ToggleChineseFilter(object sender, RoutedEventArgs e)
    {
        bool chat = sender == ChatFilterToggle;
        var next = settings with { };
        if (chat) next.ChatChineseFilter = ChatFilterToggle.IsChecked == true;
        else next.TeamVoiceChineseFilter = TeamVoiceFilterToggle.IsChecked == true;
        if ((chat ? settings.ReadsChat : settings.TeamVoiceEnabled) && TrySave(next))
        {
            settings.ChatChineseFilter = next.ChatChineseFilter;
            settings.TeamVoiceChineseFilter = next.TeamVoiceChineseFilter;
            if (live?.Translator.Plan is { } plan)
            {
                plan.ChatChineseFilter = next.ChatChineseFilter;
                plan.TeamVoiceChineseFilter = next.TeamVoiceChineseFilter;
            }
        }
        RefreshAudioOptions();
    }
    string IncomingHint()
    {
        if (!settings.ReadsChat && !settings.TeamVoiceEnabled) return "请至少开启一项采集功能";
        if (settings.ReadsChat && settings.TeamVoiceEnabled &&
            settings.ChatChineseFilter != settings.TeamVoiceChineseFilter)
            return settings.ChatChineseFilter ? "仅队友语音保留未翻译的原文" : "仅文字聊天保留未翻译的原文";
        bool filter = settings.ReadsChat ? settings.ChatChineseFilter : settings.TeamVoiceChineseFilter;
        return filter ? "隐藏未翻译的原文" : "未翻译的内容显示原文";
    }
    void RefreshAudioOptions()
    {
        ChatFilterToggle.IsEnabled = settings.ReadsChat;
        ChatFilterToggle.IsChecked = settings.ChatChineseFilter;
        TeamVoiceFilterToggle.IsEnabled = settings.TeamVoiceEnabled;
        TeamVoiceFilterToggle.IsChecked = settings.TeamVoiceChineseFilter;
        bool idle = running == null;
        Mic.IsEnabled = idle;
        Device.IsEnabled = GameVoiceInput.IsEnabled = EnglishDestination.IsEnabled = ListenOutput.IsEnabled =
            AutoConfigureAudioButton.IsEnabled = RefreshDevicesButton.IsEnabled =
            SarRxName.IsEnabled = SarTxName.IsEnabled = KeepAudioHost.IsEnabled = LoginAudioHost.IsEnabled =
            DiscardSarDraftButton.IsEnabled = idle && !routeChanging;
        ChatNickname.IsEnabled = SelectArea.IsEnabled = idle;
        ResetArea.IsEnabled = idle && settings.Chat != null;
        VoiceLocalModelPanel.IsEnabled =
            VoiceCloudActions.IsEnabled = VoiceCloudConfigPanel.IsEnabled = VoiceOutputBackendCombo.IsEnabled = idle;
        VoiceOutputVoiceCombo.IsEnabled = idle && settings.HasSupportedVoiceBackendForMode && voicePreset == null;
        if (!idle) TestVoiceOutputButton.IsEnabled = false;
        RefreshVoiceDownload();
        RefreshDriverButton();
        DisableSarButton.IsEnabled = CanDisableSar;
        RefreshSpeechCard();
        bool voice = VoiceOutputOn;
        VoiceOutputToggle.IsChecked = live?.VoiceOutputSupported==true?voice:settings.VoiceOutputEnabled;
        ModelPresetBar.IsEnabled = idle;
        RefreshVoiceCard();
        RefreshRouteExpansion();
        VoiceOutputToggle.IsEnabled = settings.SupportsVoiceOutput &&
            (running == null || CaptionsActive && live?.VoiceOutputSupported == true);
        VoiceOutputToggle.ToolTip = !settings.DictationEnabled ? $"请先开启{settings.DictationLabel}。" :
            running != null && live?.VoiceOutputSupported != true ? $"暂停后可开启{settings.VoiceOutputLabel}。" :
            $"合成{settings.TargetLanguageLabel}并播到所选设备。翻译时可临时关闭。";
        if (ready && ModelsPanel.Visibility == Visibility.Visible) ShowVoiceReport();
        TemporaryVoiceHint.Visibility = live != null && voice != settings.CanVoiceOutput
            ? Visibility.Visible : Visibility.Collapsed;
        DictationButton.ToolTip = settings.OutgoingJapanese ? "开启中译日后，按住说中文，松开复制日文。" :
            "开启中译英后，按住说中文，松开复制英文。";
        RefreshHomeReadiness();
    }

    bool? voiceCardExpanded;
    void ToggleVoiceCard(object sender, RoutedEventArgs e)
    {
        voiceCardExpanded = VoiceOutputBody.Visibility != Visibility.Visible;
        RefreshVoiceCard();
    }
    void RefreshVoiceCard()
    {
        bool expanded = voiceCardExpanded ?? settings.VoiceOutputEnabled;
        SetVisible(VoiceOutputBody, expanded);
        ToggleVoiceCardButton.Content = expanded ? "收起" : "展开配置";
    }

    bool translationConfigured, speechConfigured, ttsCloudConfigured;
    void RefreshModelStatusCache()
    {
        translationConfigured = models.Configured(false);
        speechConfigured = models.Configured(true);
        ttsCloudConfigured = settings.UsesCloudVoiceOutput && models.VoiceSynthesisConfigured();
    }

    bool CachedVoiceModelReady() => settings.HasSupportedVoiceBackendForMode &&
        (settings.UsesCloudVoiceOutput ? ttsCloudConfigured : voiceModel.Status == TtsModelStatus.Ready);

    void QuickSetup(object sender, RoutedEventArgs e)
    {
        if (QuickSetupButton.CommandParameter is not FrameworkElement card) return;
        SelectPage(card == AudioCard ? NavSettings : NavModels);
        ScrollToCard(card, animate: true);
    }

    void RefreshHomeReadiness()
    {
        bool audio = settings.TeamVoiceEnabled || settings.DictationEnabled;
        HomeTranslationStatus.Text = "待填密钥";
        HomeTranslationStatus.Visibility = translationConfigured ? Visibility.Collapsed : Visibility.Visible;
        HomeVoiceStatus.Visibility = speechConfigured ? Visibility.Collapsed : Visibility.Visible;
        HomeVoiceStatus.Text = audio ? "待填密钥" : ServiceDetails.Columns == 2 ? "未启用" : "未启用（可跳过）";
        HomeVoiceStatus.SetResourceReference(TextBlock.ForegroundProperty, audio ? "WarningInk" : "Muted");
        RefreshDirection();
        QuickSetupButton.CommandParameter = null;
        if (running != null || !(settings.ReadsChat || audio))
        {
            HomeInstallSar.Visibility = QuickSetupButton.Visibility = Visibility.Collapsed;
            return;
        }
        var steps = new List<(string Text, string Button, FrameworkElement Card)>();
        if (!translationConfigured) steps.Add(("填写翻译 API 密钥", "去填写", TranslationCard));
        if (audio && !speechConfigured) steps.Add(("填写语音识别密钥", "去填写", SpeechCard));
        if (audio && JapaneseAsrUnavailable) steps.Add(("切换语音模型", "切换语音模型", SpeechCard));
        bool needsDriver = driverState == SarProvisionState.Missing &&
            (settings.TeamVoiceEnabled || settings.CanVoiceOutput && Applied(settings).WantsGame);
        bool installFirst = needsDriver && steps.Count == 0;
        if (needsDriver) steps.Add(("安装 SAR 虚拟声卡", "去配置", AudioCard));
        bool apply = HasPendingSarChanges;
        if (settings.TeamVoiceEnabled && !ReceiveReady(settings))
        {
            if (!needsDriver && (draft?.WantsRx != true || ListenOutput.SelectedItem == null)) steps.Add(("配置队友声道", "去配置", AudioCard));
        }
        if (settings.DictationEnabled)
        {
            if (Mic.SelectedItem is not AudioChoice mic || mic.Id.Length == 0)
                steps.Add(("选择本人麦克风", "去选择", AudioCard));
        }
        if (settings.CanVoiceOutput && !CachedVoiceModelReady()) steps.Add(($"配置{settings.VoiceOutputLabel}", "去配置", VoiceOutputCard));
        SetVisible(HomeInstallSar, installFirst, true);
        SetVisible(QuickSetupButton, !installFirst && (steps.Count > 0 || apply), true);
        if (steps.Count == 0 && apply)
        {
            DirectionHint.Text = "设备更改将在开始翻译时应用";
            QuickSetupButton.Content = "查看设备";
            QuickSetupButton.CommandParameter = AudioCard;
            return;
        }
        if (steps.Count == 0) return;
        var first = steps[0];
        DirectionHint.Text = (steps.Count == 1 ? "还差一步：" : $"还差 {steps.Count} 步：先") + first.Text;
        if (installFirst) return;
        QuickSetupButton.Content = first.Button;
        QuickSetupButton.CommandParameter = first.Card;
    }

    void RefreshDirection()
    {
        bool voice = VoiceOutputOn;
        bool incoming = settings.ReadsChat || settings.TeamVoiceEnabled;
        string source = settings.ListenJapanese ? "日/英" : "英语";
        string target = settings.OutgoingJapanese ? "日语" : "英语";
        Direction.Text = !incoming ? (settings.DictationEnabled ? $"中文 → {target}" : $"{target}输出") :
            !settings.DictationEnabled ? $"{source} → 简体中文" :
            settings.ListenJapanese ? $"日/英 → 简中 · 中 → {target[0]}" : "英语  ↔  简体中文";
        DirectionHint.Text = JapaneseAsrUnavailable ? "腾讯语音未列出日语支持，建议切换模型" :
            !settings.DictationEnabled ? IncomingHint() :
            voice ? VoiceDirection() : $"按住 {DictationKeyLabel} · 松开复制{settings.TargetLanguageLabel}";
    }
    void OptionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || refreshing) return;
        if(sender==Device||sender==Mic||sender==ListenOutput){DeviceSelectionChanged(sender,e);return;}
        if (DictationButton.SelectedItem is TalkKey dictation) settings.DictationKey = dictation.Code;
        if (VoiceOutputKeyButton.SelectedItem is TalkKey voice) settings.VoiceOutputKey = voice.Code;
        if (sender==GamePttButton&&GamePttButton.SelectedItem is TalkKey ptt) settings.GameVoiceKey=ptt.Code;
        RefreshAudioOptions();
        Persist(); RefreshLabels();
    }
    void SaveToggle(object sender, RoutedEventArgs e)
    {
        settings.TextEnabled = ChatToggle.IsChecked == true;
        if (!settings.TeamVoiceEnabled && TeamVoiceToggle.IsChecked == true) sarRouteExpanded = true;
        settings.TeamVoiceEnabled = TeamVoiceToggle.IsChecked == true;
        RefreshIncomingLanguage();
        if (sender == TeamVoiceToggle && settings.TeamVoiceEnabled)
            InferVirtualRole(receive: true);
        settings.DictationEnabled = DictationToggle.IsChecked == true;
        if (settings.CanVoiceOutput && !settings.UsesCloudVoiceOutput && voiceModel.Status == TtsModelStatus.Missing)
            voiceModel = InspectModel(false);
        if (sender == DictationToggle || sender == TeamVoiceToggle)
            TeamListenCard.Visibility = TeamListenPassHint.Visibility = Visibility.Collapsed;
        RefreshAudioOptions();
        if (sender == DictationToggle && running == null) RenderSample();
        if (!Persist()) return;
        RefreshLabels();
        Feedback.Text = settings.NeedsMicrophone && settings.Microphone.Length == 0 ? "请在翻译设置中选择麦克风。" :
            settings.TeamVoiceEnabled && (sarHost?.CanReceive!=true) ? "请在翻译设置中配置瓦语队友声道。" : "";
    }
    void RefreshCaptionControls()
    {
        LockToggle.IsChecked = settings.Locked;
        FontSlider.Value = settings.Font;
        OpacitySlider.Value = settings.BackgroundOpacity;
        ApplyBackground();
    }
    void ResetCaptions(object sender, RoutedEventArgs e)
    {
        if (!ready || closing) return;
        // Save once before moving the live window. Persist would capture its old coordinates.
        var previous = settings with { };
        var restored = settings with { };
        restored.CopyCaptionAppearance(new());
        if (!TrySave(restored)) return;
        settings.CopyCaptionAppearance(restored);
        RefreshCaptionControls();
        overlay?.Lock(settings.Locked);
        Render(rows, resetPosition: true);
        ConfirmWithUndo("字幕已恢复默认并锁定。", () =>
        {
            var next = settings with { };
            next.CopyCaptionAppearance(previous);
            if (!TrySave(next)) return;
            settings.CopyCaptionAppearance(next);
            RefreshCaptionControls();
            overlay?.Lock(settings.Locked);
            if (previous.Left is double left && previous.Top is double top)
                overlay?.RestorePosition(new(left, top));
            Render(rows, resetPosition: previous.Left == null || previous.Top == null);
            Confirm("已撤销字幕重置。");
        });
    }
    void LockClick(object sender, RoutedEventArgs e) => SetPositionLocked(LockToggle.IsChecked == true);
    void SetPositionLocked(bool locked)
    {
        ClearUndo();
        settings.Locked = locked;
        LockToggle.IsChecked = locked;
        overlay?.Lock(locked);
        if (overlay?.Board.ReserveReply == true) overlay.Render(rows, settings.Font, historyOpen);
        live?.Log.Info("caption.lock", $"locked={locked}");
        Confirm(locked ? "字幕已锁定。" : "可拖动字幕调整位置。");
        Persist();
    }
    void FontChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!ready || e.NewValue == settings.Font) return;
        ClearUndo();
        settings.Font = e.NewValue;
        Render(rows); Persist();
    }
    void OpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!ready || e.NewValue == settings.BackgroundOpacity) return;
        ClearUndo();
        settings.BackgroundOpacity = (int)e.NewValue;
        ApplyBackground();
        Persist();
    }
    void PickBackground(object sender, RoutedEventArgs e)
    {
        if (!ready || sender is not RadioButton { Background: SolidColorBrush brush }) return;
        var color = brush.Color;
        SetBackgroundColor($"#{color.R:X2}{color.G:X2}{color.B:X2}");
    }
    void ChooseBackground(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true,
            Color = System.Drawing.ColorTranslator.FromHtml(settings.CaptionBackground)
        };
        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        var color = dialog.Color;
        SetBackgroundColor($"#{color.R:X2}{color.G:X2}{color.B:X2}");
    }
    void SetBackgroundColor(string hex)
    {
        if (hex == settings.CaptionBackground) return;
        ClearUndo();
        settings.CaptionBackground = hex;
        ApplyBackground();
        Persist();
    }
    void ApplyBackground()
    {
        var brush = CaptionBoard.Color(settings.CaptionBackground, settings.BackgroundOpacity);
        BackgroundText.Text = settings.CaptionBackground;
        OpacityText.Text = $"{settings.BackgroundOpacity}%";
        foreach (var choice in BackgroundChoices.Children.OfType<RadioButton>())
            choice.IsChecked = choice.Background is SolidColorBrush swatch && swatch.Color == brush.Color;
        Preview.Background = brush;
        if (overlay != null) overlay.Board.Background = brush;
    }
    bool CaptionsActive => live != null && running is { IsCancellationRequested: false };
    bool RecordingKey(int key) => key != 0 && settings.DictationEnabled &&
        (key == settings.DictationKey ||
         VoiceOutputOn && (key == settings.EffectiveVoiceOutputKey || GamePttTarget && settings.AutoGamePtt && key == settings.GamePttKey));
    bool HistoryKeyInUse => settings.HistoryEnabled && RecordingKey(settings.HistoryKey);
    string LockKeyConflict => RecordingKey(settings.LockKey) ? "与录音键冲突" :
        settings.HistoryEnabled && settings.LockKey == settings.HistoryKey ? "与回看键冲突" : "";

    void ToggleHistory(object sender, RoutedEventArgs e)
    {
        settings.HistoryEnabled = HistoryToggle.IsChecked == true;
        ConfigureCaptionKeys();
        Persist();
    }
    void HistoryKeyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || HistoryButton.SelectedItem is not TalkKey key) return;
        settings.HistoryKey = key.Code;
        ConfigureCaptionKeys();
        Persist();
    }
    void LockKeyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || LockButton.SelectedItem is not TalkKey key) return;
        settings.LockKey = key.Code;
        ConfigureCaptionKeys();
        Persist();
    }
    string GameKeyWarning()=>GamePttTarget&&settings.AutoGamePtt&&!VoiceOutputCheck.ValidPtt(settings)?"开麦键冲突":"";
    string GlobalConflict(int key)
    {
        if (key == 0) return "";
        bool Matches(int global) => (global & 255) == key || global > 255 && key is 0xA2 or 0xA3;
        if (Matches(settings.PauseKey)) return "与启停键冲突";
        if (Matches(settings.AreaKey)) return "与框选键冲突";
        return "";
    }

    string RecordingConflict(int key)
    {
        if (GlobalConflict(key) is { Length: > 0 } conflict) return conflict;
        if (!settings.DictationEnabled) return "";
        if (settings.HistoryEnabled && key == settings.HistoryKey) return "与回看键冲突";
        if (key == settings.LockKey) return "与锁定键冲突";
        return VoiceOutputOn && GamePttTarget && settings.AutoGamePtt && key == settings.GamePttKey ? "与开麦键冲突" : "";
    }

    void RefreshCaptionHints()
    {
        bool voice = settings.VoiceOutputEnabled;
        bool game = voice && Applied(settings).WantsGame;
        VoiceOutputKeyLabel.Visibility = VoiceOutputKeyButton.Visibility = voice ? Visibility.Visible : Visibility.Collapsed;
        GamePttLabel.Visibility = GamePttButton.Visibility = Visibility.Visible;
        DictationHint.Text = RecordingConflict(settings.DictationKey);
        VoiceOutputKeyHint.Text = voice ? RecordingConflict(settings.EffectiveVoiceOutputKey) : "";
        GamePttHint.Text = game ? GameKeyWarning() : "";
        IntentBar.Tag=GamePttTarget&&settings.AutoGamePtt;
        LockKeyHint.Text = LockKeyConflict is { Length: > 0 } warning ? warning : GlobalConflict(settings.LockKey);
        HistoryButton.IsEnabled = settings.HistoryEnabled;
        HistoryHint.Text = !settings.HistoryEnabled ? "" : HistoryKeyInUse ? "与录音键冲突" :
            settings.LockKey == settings.HistoryKey ? "与锁定键冲突" : GlobalConflict(settings.HistoryKey);
        RefreshPauseBinding();
        RefreshAreaBinding();
        PreviewHint.Text = !settings.HistoryEnabled || HistoryKeyInUse ? "最近 3 条 · 仅最新一条显示原文" :
            historyOpen ? "最近 8 条 · 松开收起" : $"最近 3 条 · 按住 {((TalkKey)HistoryButton.SelectedItem).Label} 回看 8 条";
    }
    void ConfigureCaptionKeys()
    {
        captionKeyTimer.IsEnabled = CaptionsActive && (settings.HistoryEnabled || overlay != null && settings.LockKey != 0);
        // A key already held when the window appears or the binding changes is not a new press.
        lockKeyDown = true;
        PollCaptionKeys();
    }
    internal void PollCaptionKeys()
    {
        bool active = CaptionsActive && recording == null;
        bool down = active && overlay != null && settings.LockKey != 0 && CaptionKeyHeld(settings.LockKey);
        bool pressed = down && !lockKeyDown && LockKeyConflict.Length == 0;
        lockKeyDown = down;
        if (pressed) SetPositionLocked(!settings.Locked);
        bool open = active && settings.HistoryEnabled && !HistoryKeyInUse && CaptionKeyHeld(settings.HistoryKey);
        if (open == historyOpen) return;
        historyOpen = open;
        if (open) SetReply(null);
        live?.Log.Debug("caption.history", $"expanded={open}");
        RefreshCaptionHints();
        Render(timeline.Recent(VisibleCount));
    }
    void RenderSample()
    {
        // The sample belongs only to the paused preview. It has no clipboard or send status.
        bool japan = settings.OutgoingJapanese;
        Preview.Reply = settings.DictationEnabled
            ? new Message(0, 0, Source.Dictation, "我", "我来下包，帮我架枪", japan ? "設置するからカバーして" : "Cover me, I'm planting")
            {
                JapaneseOutput = japan,
                OriginalLanguage = CaptionLanguage.Chinese,
                TranslationLanguage = japan ? CaptionLanguage.Japanese : CaptionLanguage.Neutral
            }
            : null;
        Render(CaptionBoard.Sample(settings.ListenJapanese));
    }
    void Render(Caption[] captions, bool resetPosition = false)
    {
        rows = captions;
        if (hiddenToTray && overlay != null) previewDirty = true;
        else RenderPreview();
        overlay?.Render(rows, settings.Font, historyOpen, resetPosition);
        SetReplyOpacity(replyOpacity);
    }

    void RenderPreview()
    {
        previewDirty = false;
        FontText.Text = $"{settings.Font:0} px";
        bool hasReplyArea = Preview.ReserveReply || Preview.HasReplyLine;
        // Size the viewport for three sample rows and a reply, independent of the
        // current messages. Longer captions and history scroll inside it.
        PreviewArea.Height = Math.Max(224, 12 * settings.Font + 8);
        Preview.Render(rows, settings.Font, hideReply: historyOpen);
        if (hasReplyArea && !historyOpen) PreviewScroll.ScrollToTop();
        else PreviewScroll.ScrollToEnd();
    }
    internal void ReserveReplyArea(bool enabled)
    {
        Preview.ReserveReply = enabled;
        if (overlay != null) overlay.Board.ReserveReply = enabled;
        Render(rows);
    }
    void UpdateReply()
    {
        if (historyOpen) return;
        Preview.UpdateReply();
        overlay?.UpdateReply();
        SetReplyOpacity(replyOpacity);
    }
    void SetReplyOpacity(double value)
    {
        replyOpacity = value;
        Preview.SetReplyOpacity(value);
        overlay?.Board.SetReplyOpacity(value);
    }
    void SetReply(Message? message)
    {
        Preview.Reply = message;
        if (overlay != null) overlay.Board.Reply = message;
        replyOpacity = 1;
        replyTimer.Stop();
    }
    internal void ShowVoiceOutputResult(long id, VoiceOutputResult result)
    {
        if (Preview.Reply is not { } reply || reply.Id != id) return;
        Preview.Reply = reply with { VoiceOutput = result };
        if (overlay != null) overlay.Board.Reply = Preview.Reply;
        UpdateReply();
    }
    void ShowVoiceUnavailablePrompt(string message)
    {
        if (running == null || Preview.Phase != ReplyPhase.Idle || historyOpen) return;
        var notice = new Message(0, Environment.TickCount64, Source.Dictation, "转译", message, message)
        {
            OriginalOnly = true,
            OriginalLanguage = CaptionLanguage.Chinese,
            TranslationLanguage = CaptionLanguage.Chinese,
            VoiceOutput = VoiceOutputResult.UnsupportedBackend
        };
        Preview.Reply = notice;
        if (overlay != null) overlay.Board.Reply = notice;
        UpdateReply();
        StartReplyTimer();
    }
    void StartReplyTimer()
    {
        const int displayMs = 5000;
        fadeAt = Environment.TickCount64 + displayMs;
        replyTimer.Interval = TimeSpan.FromMilliseconds(displayMs);
        replyTimer.Start();
    }
    internal void PollReply(long now)
    {
        if (running == null || Preview.Reply == null || Preview.Phase == ReplyPhase.Speaking) return;
        if (now < fadeAt)
        {
            replyTimer.Interval = TimeSpan.FromMilliseconds(fadeAt - now);
            return;
        }
        replyTimer.Interval = TimeSpan.FromMilliseconds(16);
        const int fadeMs = 250;
        if (now - fadeAt < fadeMs)
        {
            double u = 1 - (now - fadeAt) / (double)fadeMs;
            SetReplyOpacity(u * u);
            return;
        }
        SetReply(null);
        UpdateReply();
    }
    internal void SetReplyPhase(ReplyPhase phase, bool render = true)
    {
        if (phase == ReplyPhase.Speaking) replyTimer.Stop();
        if (phase == ReplyPhase.Idle && Preview.Reply is { PendingTranslation: false } && !historyOpen &&
            !replyTimer.IsEnabled) StartReplyTimer();
        if (Preview.Phase == phase)
        {
            if (phase == ReplyPhase.Idle && Preview.Reply?.PendingTranslation == true)
            {
                SetReply(null);
                if (render) UpdateReply();
            }
            return;
        }
        if (phase is ReplyPhase.Preparing or ReplyPhase.Recording ||
            phase == ReplyPhase.Idle && Preview.Reply?.PendingTranslation == true)
            SetReply(null);
        Preview.Phase = phase;
        if (overlay != null) overlay.Board.Phase = phase;
        if (render) UpdateReply();
    }
    internal void RefreshChatAuthor(ChatAuthor author)
    {
        int slot = Array.FindIndex(rows, row => row.Message.Author == author);
        if (slot >= 0) Render(timeline.Recent(VisibleCount));
        live?.Log.Info("caption.refresh", $"msg={author.Id} source=Chat slot={slot} overlay={overlay?.IsVisible == true}" +
            $" self={author.Name == "我"} channel={LogScope.Channel(author.CurrentRoute?.Channel)} previewVisible={Preview.IsVisible}" +
            (slot >= 0 ? "" : timeline.Contains(author.Id) ? " reason=history" : " reason=not_listed"));
    }
    internal int DisplayMessage(Message message, bool preview = false)
    {
        if (!preview) ClearSessionWarning();
        if (message.Source == Source.Dictation)
        {
            if (message.PendingTranslation)
            {
                if (historyOpen || Preview.Phase != ReplyPhase.Translating) return -1;
                SetReply(message);
                UpdateReply();
                live?.CaptionRendered(message, 0, overlay?.IsVisible == true, previewVisible: Preview.IsVisible, partial: true);
                return 0;
            }
            if (historyOpen)
            {
                live?.CaptionRendered(message, -1, overlay?.IsVisible == true, previewVisible: Preview.IsVisible);
                return -1;
            }
            bool duplicate = Preview.Reply?.Id == message.Id && !Preview.Reply.PendingTranslation;
            SetReplyPhase(message.ExpectsVoiceOutput ? ReplyPhase.Speaking : ReplyPhase.Idle, render: false);
            SetReply(message);
            UpdateReply();
            if (!message.ExpectsVoiceOutput) StartReplyTimer();
            live?.CaptionRendered(message, 0, overlay?.IsVisible == true, duplicate, Preview.IsVisible);
            return 0;
        }
        bool pendingBefore = timeline.IsPending(message.Id);
        bool known = timeline.Contains(message.Id);
        bool duplicateRow = known && !pendingBefore;
        var captions = timeline.Add(message, VisibleCount);
        int slot = Array.FindIndex(captions, row => row.Message.Id == message.Id);
        if (slot >= 0 || known) Render(captions);
        live?.CaptionRendered(message, slot, overlay?.IsVisible == true, duplicateRow, Preview.IsVisible,
            inHistory: slot < 0 && timeline.Contains(message.Id), partial: preview);
        return slot;
    }
    void ShowOverlay(bool readsChat)
    {
        if (settings.DictationEnabled) ReserveReplyArea(true);
        var window = new Overlay(settings);
        window.Board.Background = Preview.Background;
        window.Board.ReserveReply = settings.DictationEnabled;
        if (!window.PrepareForCapture(readsChat))
        {
            window.Close();
        }
        else
        {
            overlay = window;
            // Layout and position the HWND before Show so a reserved reply area does not flash at the top-left.
            window.Render(rows, settings.Font, historyOpen);
            window.Show();
            window.DragCompleted += () =>
            {
                ClearUndo();
                live?.Log.Info("caption.drag");
                window.Render(rows, settings.Font, historyOpen);
                Persist();
            };
            window.DisplayChanged += () =>
            {
                live?.Log.Info("overlay.display");
                window.Render(rows, settings.Font, historyOpen);
            };
        }
        ConfigureCaptionKeys();
    }
    void CloseOverlay()
    {
        captionKeyTimer.Stop();
        lockKeyDown = false;
        SetReply(null);
        SetReplyPhase(ReplyPhase.Idle, render: false);
        historyOpen = false;
        Preview.ReserveReply = false;
        timeline.Clear();
        Persist();
        overlay?.Close(); overlay = null;
    }
    internal string TrayAction => live != null ? "暂停翻译" : running != null ? "取消检测" : "开始翻译";

    void ShowState(string value, bool active)
    {
        if (StateText.Text != value)
        {
            StateText.Text = value;
            if (value.Length > 0) Motion.CrossfadeText(StateText);
        }
        Motion.SetPulse(LightHalo, value == "正在检测" && running != null && live == null, host: this);
        Light.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, active ? "SuccessInk" : "Muted");
        StatePill.SetResourceReference(Border.BackgroundProperty, active ? "SuccessBg" : "SurfacePressed");
        StateText.SetResourceReference(TextBlock.ForegroundProperty, active ? "SuccessInk" : "InkSecondary");
        tray?.Update(value, TrayAction);
    }
    void Tick(object? sender, EventArgs e)
    {
        if(IsVisible&&SettingsPanel.Visibility==Visibility.Visible)RefreshSarStatus();
        if (live == null) return;
        var n = live.Translator.Stats;
        ChatCount.Text = live.ChatRows.ToString();
        VoiceCount.Text = live.VoiceSegments.ToString();
        ScanCount.Text = $"{live.Scans} 次";
        CloudCount.Text = $"{n.Calls} 次";
        AudioDuration.Text = $"{n.AudioMs / 1000.0:0.0} 秒";
        UpdateFailures(n.Dropped);
        Logs.UpdateTimings($"耗时（ms）    识别 {live.OcrMs}    排队 {n.LastQueueMs}    转写 {n.LastAsrMs}    翻译 {n.LastMtMs}    语音上屏 {lastLatency?.ToString() ?? "—"}");
    }

    void UsePreset(object sender, RoutedEventArgs e)
    {
        if (closing || running != null || pickingArea) return;
        SaveChatArea(null, 0, 0);
    }

    bool SaveChatArea(Region? box, int width, int height, string display = "")
    {
        var previous = (settings.Chat, settings.ScreenW, settings.ScreenH, settings.ChatDisplay);
        if (box == null) settings.ResetAreas();
        else settings.Apply(box, width, height, display);
        if (!Persist())
        {
            (settings.Chat, settings.ScreenW, settings.ScreenH, settings.ChatDisplay) = previous;
            return false;
        }
        RefreshChatArea();
        if (box == null)
        {
            appLog.Info("calibration.reset");
            ConfirmWithUndo("已恢复主屏左下角预设。", () =>
            {
                if (running != null || pickingArea) return;
                var next = settings with { };
                (next.Chat, next.ScreenW, next.ScreenH, next.ChatDisplay) = previous;
                if (!TrySave(next)) return;
                (settings.Chat, settings.ScreenW, settings.ScreenH, settings.ChatDisplay) = previous;
                RefreshChatArea();
                Confirm("已撤销选区重置。");
            });
        }
        else
        {
            appLog.Info("calibration.applied", $"screen={width}x{height} box={box.X},{box.Y},{box.Width},{box.Height}");
            Confirm("聊天区域已保存。");
        }
        return true;
    }

    void EditChatArea(object sender, RoutedEventArgs e)
    {
        if (closing || running != null || pickingArea) return;
        _ = PickAreaAsync(fromHotkey: false);
    }

    internal void TriggerAreaSelection()
    {
        if (BlockedBySelfTest() || downloading != null) return;
        if (closing || pickingArea || pendingDialog != null || running != null && !CaptionsActive) return;
        _ = PickAreaAsync(fromHotkey: true);
    }

    async Task PickAreaAsync(bool fromHotkey)
    {
        pickingArea = true; RefreshLanguageControls();
        var session = fromHotkey && CaptionsActive ? live : null;
        var token = running?.Token ?? default;
        bool visible = IsVisible;
        ChatGeometry? updated = null;
        try
        {
            if (session?.ReadsChat == true) await session.PauseChatCaptureAsync(token);
            if (closing || token.IsCancellationRequested) return;
            var selected = fromHotkey
                ? (PickChatAreaFromHotkey != null
                    ? PickChatAreaFromHotkey(this, settings)
                    : Calibration.Pick(this, settings, fromHotkey: true))
                : PickChatArea(this, settings);
            if (closing || token.IsCancellationRequested) return;
            if (selected is { } area)
            {
                if (SaveChatArea(area.Box, area.Width, area.Height, area.Device))
                    updated = ChatGeometry.From(settings);
            }
            else Confirm("已取消框选。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            appLog.Error("calibration.failed", ex);
            Feedback.Text = "无法调整聊天区域，请检查屏幕分辨率后重试。";
        }
        finally
        {
            pickingArea = false; RefreshLanguageControls();
            if (!closing && visible && !IsVisible) { Show(); Activate(); }
            if (!closing && !token.IsCancellationRequested && session?.ReadsChat == true && session == live)
            {
                if (updated != null && overlay is { IsExcludedFromDuplication: false })
                {
                    overlay.Close();
                    overlay = null;
                    session.Log.Warn("overlay.exclusion_failed");
                    Feedback.Text = "系统无法从采集画面中排除字幕窗。本次仅在主页显示字幕，暂停后可重试。";
                }
                session.ResumeChatCapture(updated);
            }
        }
    }

    LiveSession CreateSession(Options config, ModelServices services, LogScope log, CancellationToken ct, string? voiceUnavailableReason = null)
    {
        void Update(Action apply) => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => { if (!ct.IsCancellationRequested) apply(); });
        SessionDiagnostics? diagnostics = null;
        void PostCaption(long id, Source source, Action apply)
        {
            var work = diagnostics?.Track();
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
            {
                using (work)
                {
                    if (ct.IsCancellationRequested)
                    {
                        if (diagnostics != null) diagnostics[source].Skipped++;
                        log.Info("caption.skipped", $"msg={id} reason=canceled source={source}");
                    }
                    else apply();
                }
            });
        }
        var owner = new WindowInteropHelper(this).Handle;
        var session = new LiveSession(config, services, m => PostCaption(m.Id, m.Source, () =>
            {
                DisplayMessage(m);
                if (m.SoundEnd is long end)
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { if (!ct.IsCancellationRequested) lastLatency = Environment.TickCount64 - end; });
            }), s => Update(() => ShowState(s, true)), s => Update(() => ShowPersistentWarning(s)), ct)
        {
            Log = log,
            ChatAuthorChanged = author => PostCaption(author.Id, Source.Chat, () => RefreshChatAuthor(author)),
            RentOcr = ocrPool.Rent,
            RentVoice = vadPool.Rent,
            ReplyClipboard = new WindowsReplyClipboard(owner),
            CreateTts = config.CanVoiceOutput ? OpenVoiceModel : null,
            VoiceCache = voiceCache,
            VoiceUnavailableReason = voiceUnavailableReason,
            VoiceUnavailableNotice = msg => Update(() => ShowVoiceUnavailablePrompt(msg)),
            StreamingVoice = StreamingVoice,
            SarHost = sarHost,
            Delivery = config.CanVoiceOutput?DeliveryFor(config,log):null,
            Playback = PlaybackSnapshot(config),
            ReplyVoiceFinished = (id, result) => Update(() => ShowVoiceOutputResult(id, result)),
            ListenForSideButton = () => Dispatcher.Invoke(() =>
                !ct.IsCancellationRequested && HwndSource.FromHwnd(owner) is { } window
                    ? SideButtonListener.Listen(window, config, log) : null),
            ReplyPhaseChanged = (request, phase) => Update(() =>
            {
                if (request.Current) SetReplyPhase(phase);
            })
        };
        session.Translator.TransientWarning = s => Update(() => ShowSessionWarning(s));
        session.Translator.ShowPending = m => PostCaption(m.Id, m.Source, () => DisplayMessage(m, preview: true));
        diagnostics = session.Translator.Diagnostics;
        return session;
    }

    void BeginTranslation(LiveSession session, Options config, LogScope log, CancellationToken ct, string audioNotice)
    {
        live = session;
        live.Translator.UseMemory(translationMemory, modelScheduler);
        {var targets=Applied(config);log.Info("audio.selection",$"englishTarget={targets.Destination} gameVoiceOutputKind={targets.GameOutput.Kind} gameVoiceInputKind={targets.GameInput.Kind}");}
        log.Info("session.start", $"text={config.TextEnabled} voice={config.TeamVoiceEnabled} cloud=True" +
            $" teamVoice={config.TeamVoiceEnabled}" +
            $" dictation={config.DictationEnabled} microphone={config.NeedsMicrophone} detailed={log.Detailed}" +
            $" voiceOutput={config.CanVoiceOutput} ttsBackend={config.VoiceOutputBackend} ttsModel={config.ActiveVoiceOutputModel} voiceOutputAutoPtt={config.CanVoiceOutput && config.AutoGamePtt&&(Applied(config).WantsGame&&Applied(config).WantsTx)}" +
            $" voiceOutputMonitor={config.CanVoiceOutput && (Applied(config).WantsLocal&&Applied(config).WantsGame)}");
        timeline.Clear(); lastLatency = null;
        Preview.Reply = null;
        Render([]); ShowOverlay(config.ReadsChat); ShowState("翻译中", true);
        StartButton.Content = "暂停翻译";
        PreviewTitle.Text = "实时字幕";
        ClearSessionWarning(clearText: false);
        Feedback.Text = audioNotice;
        if (overlay == null)
        {
            log.Warn("overlay.exclusion_failed");
            Feedback.Text = "系统无法从采集画面中排除字幕窗。本次仅在主页显示字幕，暂停后可重试。";
        }
        else
        {
            log.Info("overlay.ready", $"excluded={config.ReadsChat} visible={overlay.IsVisible} locked={overlay.Locked}");
            overlay.IsVisibleChanged += (_, args) =>
            {
                if (!ct.IsCancellationRequested) log.Info("overlay.visibility", $"visible={args.NewValue}");
            };
        }
        RefreshAudioOptions();
        RefreshCaptionHints();
        SetLanguageSession(live.Translator.Plan.Snapshot);
        Tick(null, EventArgs.Empty);
        timer.Start();
    }
}
