using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Wayu;

public partial class MainWindow : Window
{
    sealed record SettingChoice(string Value, string Label);
    static readonly SettingChoice[] TeamLanguageChoices =
    [
        new(Lexicon.LanguageAuto, "自动（中英）"),
        new(Lexicon.LanguageEnglish, "主要英文")
    ];
    static readonly SettingChoice[] TermStyleChoices =
    [
        new(Lexicon.TermStyleOfficial, "官方中文（如暮蝶、A大）"),
        new(Lexicon.TermStyleEnglish, "保留英文专名（如 Clove、A main）"),
        new(Lexicon.TermStyleBilingual, "中英对照（如暮蝶(Clove)）")
    ];
    readonly Options settings;
    readonly Action<Options> save;
    readonly ModelStore models;
    RadioButton? afterDiscard;
    readonly Func<List<AudioChoice>> listDevices;
    readonly Func<string, bool, string, bool, bool, TeamListenReport> inspectTeamListen;
    TeamListenReport teamListen = TeamListenCheck.Evaluate("", false, default);
    bool teamInputAvailable;
    readonly LogScope appLog;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    bool ready, closing, refreshing, pickingArea;
    PauseShortcut? pauseShortcut, areaShortcut;
    SupportWindow? support;
    readonly SupportFiles supportFiles;
    string? sidebarGroup;
    long? lastLatency;
    Caption[] rows = CaptionBoard.Sample();
    Overlay? overlay;
    TrayIcon? tray;
    LiveSession? live;
    CancellationTokenSource? running;
    Task? worker;
    Task? stopping;
    readonly Timeline timeline = new(Timeline.HistoryCapacity);
    readonly DispatcherTimer captionKeyTimer = new() { Interval = TimeSpan.FromMilliseconds(32) };
    bool historyOpen, lockKeyDown;
    int VisibleCount => historyOpen ? Timeline.HistoryCapacity : Timeline.DefaultCapacity;
    internal Action OpenSoundSettings { get; init; } = AudioChoice.OpenSoundRecordingSettings;
    internal Action OpenMicPrivacySettings { get; init; } = AudioChoice.OpenMicrophonePrivacySettings;
    internal Func<int, bool> CaptionKeyHeld { get; init; } = TalkKey.Held;
    internal Func<LiveSession, CancellationToken, Task> RunSession { get; init; } = (session, _) => session.RunAsync();
    internal Func<Window, Options, (Region Box, int Width, int Height, string Device)?> PickChatArea { get; init; } = (owner, options) => Calibration.Pick(owner, options);
    internal Func<Window, Options, (Region Box, int Width, int Height, string Device)?>? PickChatAreaFromHotkey { get; init; }
    public MainWindow() : this(Options.Load(), options => options.Save(), new Vault(), log: App.Log)
    {
        ContentRendered += CheckOnFirstRender;
        SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)!;
            AttachPauseShortcut(PauseShortcut.Attach(source, ToggleTranslation));
            AttachAreaShortcut(PauseShortcut.Attach(source, TriggerAreaSelection, PauseShortcut.AreaIdBase));
        };
    }
    internal MainWindow(Options settings, Action<Options> save, IModelVault vault,
        Func<List<AudioChoice>>? listDevices = null, LogScope log = default, SupportFiles? supportFiles = null,
        Func<string, bool, string, bool, bool, TeamListenReport>? inspectTeamListen = null)
    {
        this.settings = settings;
        this.save = save;
        models = new ModelStore(settings, vault, save);
        this.listDevices = listDevices ?? AudioChoice.Devices;
        this.inspectTeamListen = inspectTeamListen ?? (listDevices == null
            ? TeamListenCheck.Inspect
            : (id, available, _, checkTeam, checkMic) => TeamListenCheck.Evaluate(id, available, default, checkTeam, checkMic));
        this.supportFiles = supportFiles ?? SupportFiles.Installed;
        appLog = log;
        InitializeComponent();
        RefreshSupport();
        VersionLabel.Text = $"v{App.DisplayVersion}";
        CheckOnStartup.IsChecked = settings.AutoCheckUpdates;
        TranslationCard.Attach(false, models, () => ModelSaved(speech: false), log);
        SpeechCard.Attach(true, models, () => ModelSaved(speech: true), log);
        Feedback.Text = models.Warning ?? Privacy;
        Logs.Attach(appLog.Writer, message => Feedback.Text = message);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        MaxHeight = SystemParameters.WorkArea.Height;
        NavHome.IsChecked = true;
        ChatToggle.IsChecked = settings.TextEnabled;
        ChatNickname.Text = settings.ChatNickname;
        TeamVoiceToggle.IsChecked = settings.TeamVoiceEnabled;
        TeamLanguageBox.ItemsSource = TeamLanguageChoices;
        TeamLanguageBox.SelectedItem = TeamLanguageChoices.FirstOrDefault(c => c.Value == settings.TeamVoiceLanguage) ?? TeamLanguageChoices[0];
        settings.TeamVoiceLanguage = ((SettingChoice)TeamLanguageBox.SelectedItem).Value;
        TermStyleBox.ItemsSource = TermStyleChoices;
        TermStyleBox.SelectedItem = TermStyleChoices.FirstOrDefault(c => c.Value == settings.TermStyle) ?? TermStyleChoices[0];
        settings.TermStyle = ((SettingChoice)TermStyleBox.SelectedItem).Value;
        SelfVoiceToggle.IsChecked = settings.SelfVoiceEnabled;
        SetPromptEditing(false);
        TalkButton.ItemsSource = TalkKey.Choices;
        TalkButton.SelectedItem = TalkKey.Choices.FirstOrDefault(k => k.Code == settings.PushToTalk) ?? TalkKey.Choices[0];
        settings.PushToTalk = ((TalkKey)TalkButton.SelectedItem).Code;
        if (!TalkKey.Valid(settings.DictationKey))
        {
            settings.DictationEnabled = false;
            settings.DictationKey = TalkKey.Mouse4;
        }
        DictationToggle.IsChecked = settings.DictationEnabled;
        DictationButton.ItemsSource = TalkKey.Choices.Skip(1);
        DictationButton.SelectedItem = TalkKey.Choices.First(k => k.Code == settings.DictationKey);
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
        timer.Tick += Tick;
        captionKeyTimer.Tick += (_, _) => PollCaptionKeys();
        Render(rows);
        ready = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        tray = new TrayIcon(RestoreFromTray, StopAsync, ExitAsync);
        Application.Current.SessionEnding += SessionEnding;
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        HideUpdates();
        TranslationCard.Reset();
        SpeechCard.Reset();
        ClearDiscard();
        if (!closing && tray != null)
        {
            e.Cancel = true;
            support?.Close();
            Persist();
            Hide();
            appLog.Info("window.hidden", $"running={running != null}");
        }
        base.OnClosing(e);
    }

    internal void RestoreFromTray()
    {
        if (closing || pickingArea) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        appLog.Info("window.restored");
    }

    void SessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        closing = true;
        running?.Cancel();
        Persist();
    }

    internal async Task ExitAsync()
    {
        if (closing) return;
        closing = true;
        try
        {
            await StopAsync();
            Persist();
        }
        finally { Close(); }
    }

    protected override void OnClosed(EventArgs e)
    {
        TranslationCard.Detach();
        SpeechCard.Detach();
        pauseShortcut?.Dispose();
        areaShortcut?.Dispose();
        updateLifetime.Cancel();
        updateLifetime.Dispose();
        Application.Current.SessionEnding -= SessionEnding;
        timer.Stop();
        captionKeyTimer.Stop();
        tray?.Dispose();
        tray = null;
        base.OnClosed(e);
    }
    void RefreshSupport()
    {
        sidebarGroup = supportFiles.ReadGroup();
        SidebarNumber.Content = sidebarGroup ?? "暂未提供";
        SidebarNumber.FontSize = sidebarGroup is { Length: > 10 } ? 12 : 14;
        CopySidebarGroup.IsEnabled = sidebarGroup != null;
        bool folded = settings.SupportCollapsed;
        SidebarGroup.Visibility = folded ? Visibility.Collapsed : Visibility.Visible;
        SidebarWeChat.Content = folded ? null : supportFiles.ReadCode("wechat");
        SidebarAlipay.Content = folded ? null : supportFiles.ReadCode("alipay");
        FoldSupport.Content = folded ? "\uE70D" : "\uE70E";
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

    void CopySidebarNumber(object sender, RoutedEventArgs e)
    {
        if (sidebarGroup != null)
            Feedback.Text = supportFiles.TryCopy(sidebarGroup) ? "已复制 QQ 群号。" : "复制失败，请重试。";
    }

    void OpenSupport(object sender, RoutedEventArgs e)
    {
        if (support == null)
        {
            RefreshSupport();
            support = new SupportWindow(supportFiles, sidebarGroup, SidebarWeChat.Content as BitmapSource,
                SidebarAlipay.Content as BitmapSource) { Owner = this };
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
    void RefreshPauseBinding()
    {
        string conflict = PauseShortcut.Conflict(settings);
        if (pauseShortcut?.Bind(conflict == "" ? settings.PauseKey : 0) == false)
            conflict = "已被占用";
        PauseHint.Text = conflict;
        PauseWarning.Content = $"启停键{conflict}";
        RefreshPauseWarning();
        StartButton.ToolTip = conflict == "" && settings.PauseKey != 0
            ? $"全局快捷键  ·  {((TalkKey)PauseButton.SelectedItem).Label}" : null;
    }
    void RefreshAreaBinding()
    {
        string conflict = PauseShortcut.AreaConflict(settings);
        if (areaShortcut?.Bind(conflict == "" ? settings.AreaKey : 0) == false)
            conflict = "已被占用";
        AreaKeyHint.Text = conflict;
        const string guide = "框住频道、昵称和正文，避开右侧滚动条和底部待输入行";
        SelectArea.ToolTip = conflict == "" && settings.AreaKey != 0
            ? $"全局快捷键  ·  {((TalkKey)AreaButton.SelectedItem).Label}（{guide}）" : $"{guide}。";
    }
    void RefreshPauseWarning() => PauseWarning.Visibility =
        Home.Visibility == Visibility.Visible && PauseHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    const string Privacy = "切换窗口后仍会采集。选区内的英文聊天和有效语音可能上传并计费。";

    void SelectPage(RadioButton selected)
    {
        if (selected != NavModels && ModelsPanel.Visibility == Visibility.Visible)
        {
            TranslationCard.Cancel();
            SpeechCard.Cancel();
            if (TranslationCard.Changed || SpeechCard.Changed)
            {
                NavModels.IsChecked = true;
                afterDiscard = selected;
                DiscardPanel.Visibility = Visibility.Visible;
                return;
            }
        }
        ClearDiscard();
        selected.IsChecked = true;
        bool home = selected == NavHome;
        Home.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
        RefreshPauseWarning();
        PageTitle.Text = home ? "翻译工作台" : selected.Content.ToString();
        SettingsPanel.Visibility = selected == NavSettings ? Visibility.Visible : Visibility.Collapsed;
        ModelsPanel.Visibility = selected == NavModels ? Visibility.Visible : Visibility.Collapsed;
        Logs.Visibility = selected == NavLogs ? Visibility.Visible : Visibility.Collapsed;
        Scroller.Visibility = selected == NavLogs ? Visibility.Collapsed : Visibility.Visible;
        Scroller.ScrollToTop();
        Feedback.Text = selected == NavModels ? ModelHint :
            selected == NavLogs ? "日志仅保存在本机，不含对话、音频或密钥。" :
            selected == NavSettings && running != null ? "暂停后可修改录音键、设备和翻译设置。" : Privacy;
    }
    void OpenSystemSoundSettings(object sender, RoutedEventArgs e)
    {
        try
        {
            OpenSoundSettings();
            Feedback.Text = "已打开 Windows 声音面板「录制」页。配置 CABLE Output 侦听后，回到瓦语点「检测」。";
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
            Feedback.Text = "已打开 Windows 麦克风隐私设置。开启「允许桌面应用访问你的麦克风」后，回到瓦语点「检测」。";
        }
        catch (Exception ex)
        {
            appLog.Error("audio.mic_privacy_failed", ex);
            Feedback.Text = "无法打开麦克风隐私设置，请打开 Windows「设置 → 隐私（或隐私和安全性）→ 麦克风」开启桌面应用权限。";
        }
    }
    string ModelHint => running != null ? "暂停后可修改或测试模型。" :
        models.Warning ?? "密钥保存在 Windows 凭据管理器。测试会发送固定短句或合成语音，可能计费。";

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
        SelectPage(afterDiscard ?? NavModels);
    }

    void ModelSaved(bool speech)
    {
        ClearDiscard();
        RefreshLabels();
        if (!speech) SpeechCard.Refresh();
        Feedback.Text = ModelHint;
    }
    void OpenModels(object sender, RoutedEventArgs e)
    {
        SelectPage(NavModels);
        if (models.Configured(false) && !models.Configured(true)) SpeechCard.BringIntoView();
    }
    void Navigate(object sender, RoutedEventArgs e) => SelectPage((RadioButton)sender);
    void OpenSettings(object sender, RoutedEventArgs e) => SelectPage(NavSettings);

    void JumpToSection(object sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: string name } && FindName(name) is FrameworkElement section)
            section.BringIntoView();
    }

    void HomeResized(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || e.NewSize.Width <= 0) return;
        // Reserve room for the scrollbar without shifting between the two modes.
        bool compact = e.NewSize.Width < 850;
        Home.ColumnDefinitions[0].Width = compact ? new GridLength(1, GridUnitType.Star) : new GridLength(460);
        Grid.SetColumnSpan(PreviewColumn, compact ? 2 : 1);
        Grid.SetRow(PreviewColumn, compact ? 1 : 0);
        Grid.SetColumn(SourceCard, compact ? 0 : 1);
        Grid.SetColumnSpan(SourceCard, compact ? 2 : 1);
        SourceCard.Margin = compact ? new Thickness(0, 0, 0, 12) : new Thickness(12, 0, 0, 0);
        Sources.Columns = compact ? 2 : 1;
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
        bool readyForVoice = !(settings.AnyVoiceEnabled || settings.DictationEnabled) || models.Configured(true);
        CloudStatus.Content = !models.Configured(false) ? "配置翻译服务" :
            !readyForVoice ? "配置语音识别" : "模型配置  ·  已就绪";
        RefreshPromptHint();
        RefreshChatArea();
    }
    void RefreshChatArea()
    {
        ChatLabel.Text = settings.Chat is Region c ? $"{c.Width} × {c.Height} 像素" : "主屏左下角 · 自动缩放";
        ChatLabel.ToolTip = settings.Chat is Region box
            ? $"屏幕 {settings.ScreenW} × {settings.ScreenH}    左上角 ({box.X}, {box.Y})" : null;
        ResetArea.IsEnabled = settings.Chat != null;
    }
    void SaveNickname(object sender, RoutedEventArgs e)
    {
        if (settings.ChatNickname != ChatNickname.Text.Trim()) Persist();
    }
    string SavedPrompt => settings.EnglishPrompt ?? Lexicon.DefaultEnglishPrompt;
    string PromptDraft => PromptInput.Text.Trim().ReplaceLineEndings("\n");

    void RefreshPromptHint()
    {
        var profile = models.Current.Translation;
        var provider = Providers.Find(profile.Provider, false)!;
        var recipient = provider.Id == "bailian" || provider.Address != "" && provider.Address == profile.Address
            ? provider.Name : "所选翻译服务";
        PromptHint.Text = PromptInput.IsReadOnly ? "仅用于中译英，发送提示词和原话。" :
            $"提示词会发给{recipient}，请勿填写隐私信息。";
    }

    void TogglePromptEditor(object sender, RoutedEventArgs e) => SetPromptEditing(PromptInput.IsReadOnly);

    void SetPromptEditing(bool edit)
    {
        // Keep the same text surface and scroll position while editing or clearing the entire draft.
        PromptInput.Height = edit && PromptInput.ActualHeight > 0 ? PromptInput.ActualHeight : double.NaN;
        PromptInput.IsReadOnly = !edit;
        PromptInput.IsUndoEnabled = edit;
        SavePromptButton.Visibility = ResetPromptButton.Visibility = edit ? Visibility.Visible : Visibility.Collapsed;
        EditPrompt.Content = edit ? "取消" : "编辑提示词";
        RefreshPromptHint();
        if (edit)
        {
            UpdatePromptStatus();
            PromptInput.Focus();
        }
        else
        {
            PromptInput.Text = SavedPrompt;
            PromptInput.ScrollToHome();
            SetPromptStatus(true, settings.EnglishPrompt == null ? "当前生效 · 默认" : "当前生效 · 自定义");
        }
    }

    void SetPromptStatus(bool ok, string text)
    {
        PromptStatusBadge.Background = (Brush)FindResource(ok ? "SuccessBg" : "ErrorBg");
        PromptStatusBadge.BorderBrush = (Brush)FindResource(ok ? "SuccessBorder" : "ErrorBorder");
        PromptStatus.Foreground = (Brush)FindResource(ok ? "SuccessInk" : "ErrorInk");
        PromptStatus.Text = text;
    }

    void PromptChanged(object sender, TextChangedEventArgs e)
    {
        if (!PromptInput.IsReadOnly) UpdatePromptStatus();
    }

    void UpdatePromptStatus()
    {
        string draft = PromptDraft;
        bool valid = draft.Length is > 0 and <= Lexicon.MaxEnglishPromptLength;
        SavePromptButton.IsEnabled = valid && draft != SavedPrompt;
        ResetPromptButton.IsEnabled = draft != Lexicon.DefaultEnglishPrompt;
        SetPromptStatus(valid, draft.Length == 0 ? "请填写提示词" : $"{draft.Length} / {Lexicon.MaxEnglishPromptLength}");
    }

    void ResetPrompt(object sender, RoutedEventArgs e)
    {
        PromptInput.Text = Lexicon.DefaultEnglishPrompt;
        PromptInput.ScrollToHome();
        PromptInput.Focus();
    }

    void SavePrompt(object sender, RoutedEventArgs e)
    {
        if (PromptInput.IsReadOnly || !SavePromptButton.IsEnabled || running != null) return;
        string? previous = settings.EnglishPrompt;
        settings.EnglishPrompt = PromptDraft;
        if (!Persist())
        {
            settings.EnglishPrompt = previous;
            SetPromptStatus(false, "保存失败，请重试");
            return;
        }
        SetPromptEditing(false);
        Feedback.Text = "中译英提示词已保存，下次开始翻译时生效。";
    }

    bool Persist()
    {
        if (!ready) return false;
        settings.ChatNickname = ChatNickname.Text.Trim();
        RefreshCaptionHints();
        if (overlay != null && double.IsFinite(overlay.Left) && double.IsFinite(overlay.Top))
        {
            settings.Left = overlay.Left; settings.Top = overlay.NormalTop;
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
    IReadOnlyList<AudioChoice> LoadDevices()
    {
        refreshing = true;
        try
        {
            var devices = listDevices();
            var cables = devices.Where(d => d.Cable).ToList();
            if (string.IsNullOrEmpty(settings.TeamInput) && cables.Count == 1) settings.TeamInput = cables[0].Id;
            if (!cables.Any(d => d.Id == settings.TeamInput))
                cables.Insert(0, new(settings.TeamInput, !string.IsNullOrEmpty(settings.TeamInput) ? "上次选择的声道已断开，请重新选择"
                    : cables.Count == 0 ? "未找到 VB-CABLE，请安装后刷新" : "请选择 CABLE Output"));
            Device.ItemsSource = cables;
            Device.SelectedItem = cables.First(d => d.Id == settings.TeamInput);
            var inputs = devices.Where(d => !d.Cable).ToList();
            if (!inputs.Any(d => d.Id == settings.Microphone))
                inputs.Insert(0, new(settings.Microphone, string.IsNullOrEmpty(settings.Microphone) ? "请选择本人麦克风" : "上次使用的麦克风不可用"));
            Mic.ItemsSource = inputs;
            Mic.SelectedItem = inputs.First(d => d.Id == settings.Microphone);
            teamInputAvailable = devices.Any(d => d.Cable && d.Id.Length > 0 && d.Id == settings.TeamInput);
            if (TeamListenCard.Visibility == Visibility.Visible) RunTeamListenCheck(logWarning: false);
            return devices;
        }
        catch (Exception ex)
        {
            Device.ItemsSource = Mic.ItemsSource = null;
            teamInputAvailable = false;
            teamListen = TeamListenCheck.Evaluate("", false, default);
            TeamListenCard.Visibility = Visibility.Collapsed;
            TeamListenPassHint.Visibility = Visibility.Collapsed;
            OpenMicPrivacyButton.Visibility = Visibility.Collapsed;
            appLog.Error("audio.devices_failed", ex);
            Feedback.Text = "暂时无法列出录音设备，请稍后刷新。";
            return [];
        }
        finally { refreshing = false; }
    }
    void RunTeamListenCheck(bool logWarning)
    {
        if (Device.SelectedItem is AudioChoice selected)
            teamInputAvailable = selected.Cable && selected.Id.Length > 0 && selected.Id == settings.TeamInput;
        else
            teamInputAvailable = false;
        bool checkTeam = settings.TeamVoiceEnabled || teamInputAvailable;
        bool checkMic = settings.NeedsMicrophone || !string.IsNullOrEmpty(settings.Microphone);
        try { teamListen = inspectTeamListen(settings.TeamInput, teamInputAvailable, settings.Microphone, checkTeam, checkMic); }
        catch (Exception ex)
        {
            appLog.Error("audio.listen_check_failed", ex);
            teamListen = TeamListenCheck.Evaluate(settings.TeamInput, teamInputAvailable, default, checkTeam, checkMic);
        }
        if (teamListen.Passed)
        {
            TeamListenCard.Visibility = Visibility.Collapsed;
            OpenMicPrivacyButton.Visibility = Visibility.Collapsed;
            TeamListenPassHint.ToolTip = teamListen.Title;
            TeamListenPassHint.Visibility = Visibility.Visible;
            return;
        }
        TeamListenPassHint.Visibility = Visibility.Collapsed;
        bool warn = teamListen.IsWarning;
        string bg = warn ? "WarningBg" : "SurfaceSubtle";
        string border = warn ? "WarningBorder" : "Line";
        string ink = warn ? "WarningInk" : "Muted";
        TeamListenCard.Background = (Brush)FindResource(bg);
        TeamListenCard.BorderBrush = (Brush)FindResource(border);
        TeamListenBadge.Background = (Brush)FindResource("Surface");
        TeamListenBadge.BorderBrush = (Brush)FindResource(border);
        TeamListenBadgeText.Foreground = (Brush)FindResource(ink);
        TeamListenBadgeText.Text = teamListen.Badge;
        TeamListenTitle.Text = teamListen.Title;
        TeamListenTitle.Foreground = (Brush)FindResource(warn ? "WarningInk" : "Ink");
        TeamListenGuide.Text = teamListen.Guide;
        OpenMicPrivacyButton.Visibility = teamListen.State == TeamListenState.MicrophoneAccessDenied
            ? Visibility.Visible : Visibility.Collapsed;
        TeamListenCard.Visibility = Visibility.Visible;
        if (logWarning && teamListen.LogReason != null)
            appLog.Warn("audio.listen_warn", $"reason={teamListen.LogReason}");
    }
    void CheckTeamListen(object sender, RoutedEventArgs e)
    {
        if (running == null)
        {
            LoadDevices();
            Persist();
        }
        RunTeamListenCheck(logWarning: true);
        Feedback.Text = teamListen.Summary;
    }
    void RefreshDevices(object sender, RoutedEventArgs e)
    {
        bool wasVisible = TeamListenCard.Visibility == Visibility.Visible;
        var devices = LoadDevices();
        var problem = AudioChoice.Validate(settings, devices);
        Feedback.Text = problem ?? (wasVisible && teamListen.Passed ? teamListen.Summary : "设备已刷新。");
        Persist();
    }
    string DictationKeyLabel => ((TalkKey)DictationButton.SelectedItem).ShortLabel;
    string TalkKeyLabel => settings.PushToTalk == 0 ? "开麦键" : ((TalkKey)TalkButton.SelectedItem).ShortLabel;
    void RefreshAudioOptions()
    {
        Mic.IsEnabled = settings.NeedsMicrophone;
        SelfVoiceToggle.ToolTip = $"按下 {TalkKeyLabel} 录音，松开停止，不足 {MicrophoneKeys.MinTalkMs} 毫秒丢弃。";
        SelfVoiceHint.Text = $"开启本人语音后，按下 {TalkKeyLabel} 录音。中文也可能上传计费。";
        DictationKeyHint.Text = TalkKey.CanDictate(settings) ? "" : "与开麦键冲突";
        Direction.Text = !settings.DictationEnabled ? "英语  →  简体中文" :
            settings.TextEnabled || settings.AnyVoiceEnabled ? "英语  ↔  简体中文" : "中文  →  英语";
        DirectionHint.Text = !settings.DictationEnabled ? (settings.TextEnabled ? (settings.AnyVoiceEnabled ? "中文聊天和语音显示原文" : "中文聊天显示原文") : "中文语音显示原文") :
            TalkKey.CanDictate(settings) ? $"按住 {DictationKeyLabel} · 松开复制英文" : "中译英键与开麦键冲突";
    }
    void OptionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || refreshing) return;
        if (Device.SelectedItem is AudioChoice d) settings.TeamInput = d.Id;
        if (Mic.SelectedItem is AudioChoice mic) settings.Microphone = mic.Id;
        if (TeamLanguageBox.SelectedItem is SettingChoice lang) settings.TeamVoiceLanguage = lang.Value;
        if (TermStyleBox.SelectedItem is SettingChoice style) settings.TermStyle = style.Value;
        if (TalkButton.SelectedItem is TalkKey key) settings.PushToTalk = key.Code;
        if (DictationButton.SelectedItem is TalkKey dictation) settings.DictationKey = dictation.Code;
        RefreshAudioOptions();
        if (sender == Device || sender == Mic)
        {
            if (TeamListenCard.Visibility == Visibility.Visible) RunTeamListenCheck(logWarning: false);
            else TeamListenPassHint.Visibility = Visibility.Collapsed;
        }
        Persist(); RefreshLabels();
    }
    void SaveToggle(object sender, RoutedEventArgs e)
    {
        settings.TextEnabled = ChatToggle.IsChecked == true;
        settings.TeamVoiceEnabled = TeamVoiceToggle.IsChecked == true;
        settings.SelfVoiceEnabled = SelfVoiceToggle.IsChecked == true;
        settings.DictationEnabled = DictationToggle.IsChecked == true;
        if (sender == SelfVoiceToggle && settings.SelfVoiceEnabled && settings.PushToTalk == 0)
            TalkButton.SelectedItem = TalkKey.Choices.Single(k => k.Code == Options.DefaultTalkKey);
        else
        {
            RefreshAudioOptions();
            Persist();
            RefreshLabels();
        }
        Feedback.Text = settings.DictationEnabled && !TalkKey.CanDictate(settings) ? "中译英键与开麦键冲突。" :
            settings.NeedsMicrophone && settings.Microphone.Length == 0 ? "请在翻译设置中选择麦克风。" :
            settings.TeamVoiceEnabled && settings.TeamInput.Length == 0 ? "请在翻译设置中选择 VB-CABLE 队友声道。" : Privacy;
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
        var restored = settings with { };
        restored.CopyCaptionAppearance(new());
        if (!TrySave(restored)) return;
        settings.CopyCaptionAppearance(restored);
        RefreshCaptionControls();
        overlay?.Lock(settings.Locked);
        Render(rows, resetPosition: true);
        Feedback.Text = "已恢复字幕框的默认位置和外观，并锁定位置。";
    }
    void LockClick(object sender, RoutedEventArgs e) => SetPositionLocked(LockToggle.IsChecked == true);
    void SetPositionLocked(bool locked)
    {
        settings.Locked = locked;
        LockToggle.IsChecked = locked;
        overlay?.Lock(locked);
        Feedback.Text = locked ? "字幕窗已锁定，点击会穿透至下方窗口。" : "可以拖动字幕窗来调整位置，调整后再锁定。";
        Persist();
    }
    void FontChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!ready || e.NewValue == settings.Font) return;
        settings.Font = e.NewValue;
        Render(rows); Persist();
    }
    void OpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!ready || e.NewValue == settings.BackgroundOpacity) return;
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
    bool CaptionsActive => running is { IsCancellationRequested: false };
    bool RecordingKey(int key) => key != 0 && (key == settings.PushToTalk ||
        settings.DictationEnabled && key == settings.DictationKey);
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
    void RefreshCaptionHints()
    {
        LockKeyHint.Text = LockKeyConflict;
        HistoryButton.IsEnabled = settings.HistoryEnabled;
        HistoryHint.Text = HistoryKeyInUse ? "与录音键冲突" : "";
        RefreshPauseBinding();
        RefreshAreaBinding();
        PreviewHint.Text = !settings.HistoryEnabled || HistoryKeyInUse ? "最近 3 条 · 仅最新一条显示英文" :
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
        bool active = CaptionsActive;
        bool down = active && overlay != null && settings.LockKey != 0 && CaptionKeyHeld(settings.LockKey);
        bool pressed = down && !lockKeyDown && LockKeyConflict.Length == 0;
        lockKeyDown = down;
        if (pressed)
        {
            SetPositionLocked(!settings.Locked);
            live?.Log.Debug("caption.lock", $"locked={settings.Locked}");
        }
        bool open = active && settings.HistoryEnabled && !HistoryKeyInUse && CaptionKeyHeld(settings.HistoryKey);
        if (open == historyOpen) return;
        historyOpen = open;
        live?.Log.Debug("caption.history", $"expanded={open}");
        RefreshCaptionHints();
        Render(timeline.Recent(VisibleCount));
    }
    void Render(Caption[] captions, bool resetPosition = false)
    {
        rows = captions;
        FontText.Text = $"{settings.Font:0} px";
        if (!historyOpen) PreviewArea.Height = double.NaN;
        else if (double.IsNaN(PreviewArea.Height))
            PreviewArea.Height = PreviewArea.ActualHeight > 0 ? PreviewArea.ActualHeight : PreviewScroll.MaxHeight;
        Preview.Render(rows, settings.Font, PreviewArea.Height);
        PreviewScroll.ScrollToEnd();
        overlay?.Render(rows, settings.Font, historyOpen, resetPosition);
    }
    internal void ClearCopyHint()
    {
        // A silent or failed second attempt must not look like a successful copy.
        if (rows.LastOrDefault()?.Message is { Copy: not null } last)
            Render(timeline.Add(last with { Copy = null }, VisibleCount));
    }
    internal void SetDictationRecording(bool active)
    {
        if (Preview.Recording == active) return;
        Preview.Recording = active;
        if (overlay != null) overlay.Board.Recording = active;
        Render(rows);
    }
    internal int DisplayMessage(Message message)
    {
        bool known = timeline.Contains(message.Id);
        var captions = timeline.Add(message, VisibleCount);
        int slot = Array.FindIndex(captions, row => row.Message.Id == message.Id);
        if (slot >= 0 || known) Render(captions);
        live?.CaptionRendered(message, slot, overlay != null, known);
        return slot;
    }
    void ShowOverlay()
    {
        var window = new Overlay(settings);
        window.Board.Background = Preview.Background;
        window.Board.Render(rows, settings.Font);
        if (!window.TryExcludeFromCapture())
        {
            window.Close();
        }
        else
        {
            overlay = window;
            window.Show();
        }
        ConfigureCaptionKeys();
    }
    void CloseOverlay()
    {
        captionKeyTimer.Stop();
        lockKeyDown = false;
        Preview.Recording = false;
        historyOpen = false;
        timeline.Clear();
        Persist();
        overlay?.Close(); overlay = null;
    }
    static readonly SolidColorBrush PausedDot = FrozenBrush(0x7A, 0x89, 0x97),
        PausedBg = FrozenBrush(0xEE, 0xF2, 0xF6), PausedInk = FrozenBrush(0x4A, 0x59, 0x66);
    static SolidColorBrush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    void ShowState(string value, bool active)
    {
        StateText.Text = value;
        Light.Fill = active ? (Brush)FindResource("SuccessInk") : PausedDot;
        StatePill.Background = active ? (Brush)FindResource("SuccessBg") : PausedBg;
        StateText.Foreground = active ? (Brush)FindResource("SuccessInk") : PausedInk;
        tray?.Update(value, active ? "暂停翻译" : null);
    }
    void Tick(object? sender, EventArgs e)
    {
        if (live == null) return;
        var n = live.Translator.Stats;
        ChatCount.Text = live.ChatRows.ToString();
        VoiceCount.Text = live.VoiceSegments.ToString();
        ScanCount.Text = $"{live.Scans} 次";
        CloudCount.Text = $"{n.Calls} 次";
        AudioDuration.Text = $"{n.AudioMs / 1000.0:0.0} 秒";
        FailCount.Text = $"{n.Dropped} 次";
        Timings.Visibility = Visibility.Visible;
        Timings.Text = $"耗时（ms）    识别 {live.OcrMs}    排队 {n.LastQueueMs}    转写 {n.LastAsrMs}    翻译 {n.LastMtMs}    语音上屏 {lastLatency?.ToString() ?? "—"}";
    }

    void UsePreset(object sender, RoutedEventArgs e)
    {
        if (closing || running != null || pickingArea) return;
        SaveChatArea(null, 0, 0);
    }

    void SaveChatArea(Region? box, int width, int height, string display = "")
    {
        var previous = (settings.Chat, settings.ScreenW, settings.ScreenH, settings.ChatDisplay);
        if (box == null) settings.ResetAreas();
        else settings.Apply(box, width, height, display);
        if (!Persist())
        {
            (settings.Chat, settings.ScreenW, settings.ScreenH, settings.ChatDisplay) = previous;
            return;
        }
        RefreshChatArea();
        if (box == null)
        {
            appLog.Info("calibration.reset");
            Feedback.Text = "已恢复主屏左下角预设。";
        }
        else
        {
            appLog.Info("calibration.applied", $"screen={width}x{height} box={box.X},{box.Y},{box.Width},{box.Height}");
            Feedback.Text = "聊天区域已保存。";
        }
    }

    void EditChatArea(object sender, RoutedEventArgs e)
    {
        if (closing || running != null || pickingArea) return;
        _ = PickAreaAsync(fromHotkey: false);
    }

    internal void TriggerAreaSelection()
    {
        if (closing || pickingArea || stopping is { IsCompleted: false }) return;
        _ = PickAreaAsync(fromHotkey: true);
    }

    async Task PickAreaAsync(bool fromHotkey)
    {
        pickingArea = true;
        bool wasRunning = fromHotkey && running != null;
        bool visible = IsVisible;
        try
        {
            if (wasRunning)
            {
                await StopAsync();
                if (closing) return;
            }
            var selected = fromHotkey
                ? (PickChatAreaFromHotkey != null
                    ? PickChatAreaFromHotkey(this, settings)
                    : Calibration.Pick(this, settings, fromHotkey: true))
                : PickChatArea(this, settings);
            if (closing) return;
            if (selected is { } area) SaveChatArea(area.Box, area.Width, area.Height, area.Device);
            else Feedback.Text = "已取消框选，聊天区域未更改。";
        }
        catch (Exception ex)
        {
            appLog.Error("calibration.failed", ex);
            Feedback.Text = "无法调整聊天区域，请检查屏幕分辨率后重试。";
        }
        finally
        {
            pickingArea = false;
            if (!closing && visible && !IsVisible) { Show(); Activate(); }
            if (!closing && wasRunning) ToggleTranslation();
        }
    }

    void StartOrStop(object sender, RoutedEventArgs e) => ToggleTranslation();

    internal async void ToggleTranslation()
    {
        if (closing || pickingArea || stopping is { IsCompleted: false }) return;
        if (running != null) { await StopAsync(); return; }
        TranslationCard.Cancel();
        SpeechCard.Cancel();
        if (TranslationCard.Changed || SpeechCard.Changed)
        {
            SelectPage(NavModels);
            Feedback.Text = "请先保存或撤销模型配置改动，再开始翻译。";
            return;
        }
        Persist();
        var log = appLog.NewSession();
        bool audio = settings.AnyVoiceEnabled || settings.DictationEnabled;
        if (!settings.TextEnabled && !audio)
        {
            log.Warn("session.blocked", "reason=no_source");
            SelectPage(NavHome); Feedback.Text = "请至少开启文字聊天、队友语音、本人语音或中译英中的一项。"; return;
        }
        ModelServices services;
        try { services = new(models.Client(false), audio ? models.Client(true) : null); }
        catch (HubException ex) { SelectPage(NavModels); Feedback.Text = ex.Message; return; }
        if (audio && (!services.Translation.Configured || services.Speech?.Configured != true))
        {
            log.Warn("session.blocked", "reason=missing_key");
            SelectPage(NavModels);
            bool voice = services.Translation.Configured;
            var missing = models.Current.For(voice);
            string kind = voice ? "语音识别" : "翻译";
            string key = missing.Provider switch
            {
                "bailian" => "业务空间 ID 和 API 密钥",
                "tencent" => "广州地域的 API 密钥",
                _ => "DeepSeek API 密钥"
            };
            Feedback.Text = $"请在「{kind}」中填写 {key}，点「{(voice ? "测试语音" : "测试翻译")}」，成功后保存。";
            if (voice) SpeechCard.BringIntoView();
            return;
        }

        if (audio && AudioChoice.Validate(settings, LoadDevices()) is { } problem)
        {
            log.Warn("session.blocked", "reason=voice_route");
            SelectPage(NavSettings); Feedback.Text = problem; return;
        }
        var config = settings with { };
        SelectPage(NavHome);
        log.Info("session.start", $"text={config.TextEnabled} voice={config.AnyVoiceEnabled} cloud={services.Translation.Configured}" +
            $" teamVoice={config.TeamVoiceEnabled} selfVoice={config.SelfVoiceEnabled}" +
            $" dictation={config.DictationEnabled} microphone={config.NeedsMicrophone} detailed={log.Detailed}");
        running = new();
        var ct = running.Token;
        timeline.Clear(); lastLatency = null;
        Render([]); ShowOverlay(); ShowState("翻译中", true);
        Sources.IsEnabled = false;
        TranslationCard.Fields.IsEnabled = SpeechCard.Fields.IsEnabled = false;
        StartButton.Content = "暂停翻译";
        PreviewTitle.Text = "实时字幕";
        Feedback.Text = services.Translation.Configured ? Privacy : "无需翻译的文字仍可显示原文，英文翻译需要配置模型。请在「模型配置」中设置翻译服务。切换窗口后仍会读取选区。";
        if (overlay == null)
        {
            log.Warn("overlay.exclusion_failed");
            Feedback.Text = "系统无法从采集画面中排除字幕窗。本次仅在主页显示字幕，暂停后可重试。";
        }
        else log.Info("overlay.ready", "excluded=True");
        void Update(Action apply) => Dispatcher.BeginInvoke(() => { if (!ct.IsCancellationRequested) apply(); });
        var owner = new WindowInteropHelper(this).Handle;
        live = new(config, services, m => Dispatcher.BeginInvoke(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    log.Info("caption.skipped", $"msg={m.Id} reason=canceled");
                    return;
                }
                DisplayMessage(m);
                if (m.SoundEnd is long end)
                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => { if (!ct.IsCancellationRequested) lastLatency = Environment.TickCount64 - end; });
            }), s => Update(() => ShowState(s, true)), s => Update(() => Feedback.Text = s), ct)
        {
            Log = log,
            ReplyClipboard = new WindowsReplyClipboard(owner),
            DictationStarted = () => Update(ClearCopyHint),
            ListenForSideButton = () => Dispatcher.Invoke(() =>
                !ct.IsCancellationRequested && HwndSource.FromHwnd(owner) is { } window
                    ? SideButtonListener.Listen(window, config.DictationKey, log) : null),
            DictationRecording = active => Update(() => SetDictationRecording(active))
        };
        Tick(null, EventArgs.Empty);
        timer.Start();
        worker = Task.Run(() => RunSession(live, ct));
        try { await worker; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            log.Error("session.failed", ex);
            if (!ct.IsCancellationRequested)
            {
                await StopAsync();
                Feedback.Text = "启动失败，请检查所选功能的本地模型和设备。";
            }
        }
    }
    Task StopAsync()
    {
        if (stopping is { IsCompleted: false }) return stopping;
        return stopping = StopCoreAsync();
    }
    async Task StopCoreAsync()
    {
        var session = running;
        if (session == null) return;
        StartButton.IsEnabled = false;
        session.Cancel(); timer.Stop(); Tick(null, EventArgs.Empty);
        if (worker != null) try { await worker; } catch (Exception) { /* The run handler reports failures. */ }
        live?.LogStop();
        running = null; session.Dispose(); worker = null; live = null;
        CloseOverlay(); Render(CaptionBoard.Sample());
        ShowState("已暂停", false);
        Sources.IsEnabled = true;
        TranslationCard.Fields.IsEnabled = SpeechCard.Fields.IsEnabled = true;
        StartButton.IsEnabled = true; StartButton.Content = "开始翻译"; PreviewTitle.Text = "字幕预览 · 示例";
        Feedback.Text = Privacy;
    }
}
