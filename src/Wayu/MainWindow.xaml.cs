using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Wayu;

public partial class MainWindow : Window
{
    readonly Options settings;
    readonly Action<Options> save;
    readonly Func<string> readKey;
    readonly Func<List<AudioChoice>> listDevices;
    readonly LogScope appLog;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    bool ready, closing, refreshing, pickingArea;
    PauseShortcut? pauseShortcut;
    SupportWindow? support;
    readonly SupportFiles supportFiles;
    string? sidebarGroup;
    long? lastLatency;
    Caption[] rows = CaptionBoard.Sample();
    Overlay? overlay;
    TrayIcon? tray;
    LiveSession? live;
    CancellationTokenSource? running;
    CancellationTokenSource? testing;
    UsageEstimate estimate;
    Task? worker;
    Task? stopping;
    readonly Timeline timeline = new(Timeline.HistoryCapacity);
    readonly DispatcherTimer captionKeyTimer = new() { Interval = TimeSpan.FromMilliseconds(32) };
    bool historyOpen, lockKeyDown;
    int VisibleCount => historyOpen ? Timeline.HistoryCapacity : Timeline.DefaultCapacity;
    internal Func<int, bool> CaptionKeyHeld { get; init; } = TalkKey.Held;
    internal Func<LiveSession, CancellationToken, Task> RunSession { get; init; } = (session, _) => session.RunAsync();
    internal Func<Window, Options, (Region Box, int Width, int Height, string Device)?> PickChatArea { get; init; } = Calibration.Pick;
    internal Func<TokenHub, bool, CancellationToken, Task<(string Text, long Ms)>> Probe { get; init; } =
        (hub, voice, ct) => ConnectionTest.RunAsync(hub, voice, ct);
    public MainWindow() : this(Options.Load(), options => options.Save(), Vault.Read, log: App.Log)
    {
        Billing.Attach(settings.BillingKeyId, SaveBillingId, Vault.ReadBilling, Vault.WriteBilling, appLog);
        ContentRendered += CheckOnFirstRender;
        SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)!;
            AttachPauseShortcut(PauseShortcut.Attach(source, ToggleTranslation));
        };
    }
    internal MainWindow(Options settings, Action<Options> save, Func<string> readKey,
        Func<List<AudioChoice>>? listDevices = null, LogScope log = default, SupportFiles? supportFiles = null)
    {
        this.settings = settings;
        this.save = save;
        this.readKey = readKey;
        this.listDevices = listDevices ?? AudioChoice.Devices;
        this.supportFiles = supportFiles ?? SupportFiles.Installed;
        appLog = log;
        InitializeComponent();
        RefreshSupport();
        VersionLabel.Text = $"v{App.DisplayVersion}";
        CheckOnStartup.IsChecked = settings.AutoCheckUpdates;
        RecordUsage(default);
        Logs.Attach(appLog.Writer, message => Feedback.Text = message);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width);
        MaxHeight = SystemParameters.WorkArea.Height;
        NavHome.IsChecked = true;
        ChatToggle.IsChecked = settings.TextEnabled;
        ChatNickname.Text = settings.ChatNickname;
        TeamVoiceToggle.IsChecked = settings.TeamVoiceEnabled;
        SelfVoiceToggle.IsChecked = settings.SelfVoiceEnabled;
        Model.SelectedIndex = settings.Model == "hy-mt3-plus" ? 1 : 0;
        RefreshPrompt();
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
        testing?.Cancel();
        Billing.Leave();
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
        pauseShortcut?.Dispose();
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
    void RefreshPauseWarning() => PauseWarning.Visibility =
        Home.Visibility == Visibility.Visible && PauseHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    const string Privacy = "切换窗口后仍会采集。选区内的英文聊天和有效语音可能上传并计费。";

    void SelectPage(RadioButton selected)
    {
        if (selected != NavSettings) testing?.Cancel();
        selected.IsChecked = true;
        bool home = selected == NavHome;
        Home.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
        RefreshPauseWarning();
        PageTitle.Text = home ? "实时翻译" : selected.Content.ToString();
        SettingsPanel.Visibility = selected == NavSettings ? Visibility.Visible : Visibility.Collapsed;
        if (selected == NavBilling)
        {
            if (Billing.Visibility != Visibility.Visible) Billing.Open();
            Billing.Visibility = Visibility.Visible;
        }
        else if (Billing.Visibility == Visibility.Visible)
        {
            Billing.Leave();
            Billing.Visibility = Visibility.Collapsed;
        }
        Logs.Visibility = selected == NavLogs ? Visibility.Visible : Visibility.Collapsed;
        Scroller.Visibility = selected == NavLogs ? Visibility.Collapsed : Visibility.Visible;
        Scroller.ScrollToTop();
        Feedback.Text = selected == NavBilling ? "预估不含优惠，实际费用以腾讯云账单为准。" :
            selected == NavLogs ? "日志仅保存在本机，不含对话、音频或密钥。" :
            selected == NavSettings && running != null ? "暂停后可修改录音键、设备和翻译设置。" : Privacy;
    }
    void Navigate(object sender, RoutedEventArgs e) => SelectPage((RadioButton)sender);
    void OpenSettings(object sender, RoutedEventArgs e) => SelectPage(NavSettings);

    void ArtResized(object sender, SizeChangedEventArgs e) =>
        ((Viewbox)StageArt.Content).Visibility = e.NewSize.Width < 76 ? Visibility.Hidden : Visibility.Visible;

    void HomeResized(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || e.NewSize.Width <= 0) return;
        // Keep the 405 DIP preview at the same width as the floating captions.
        bool compact = e.NewSize.Width < 685;
        foreach (var panel in new[] { Stage, CaptionSettings })
            Grid.SetColumnSpan(panel, compact ? 2 : 1);
        Grid.SetColumn(RunCard, compact ? 0 : 1);
        Grid.SetRow(RunCard, compact ? 2 : 0);
        RunCard.Width = compact ? double.NaN : 211;
        RunCard.Margin = compact ? new Thickness(0, 14, 0, 0) : new Thickness(14, 0, 0, 0);
        Grid.SetRow(ServiceCard, compact ? 2 : 1);
    }
    void RefreshLabels()
    {
        bool key = readKey().Length != 0;
        KeyState.Text = key ? "已保存" : "未设置";
        HomeTranslationModel.Text = settings.Model;
        CloudStatus.Content = key ? "TokenHub  ·  已配置" : "配置 API 密钥";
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

    void RefreshPrompt()
    {
        PromptKind.Text = settings.EnglishPrompt == null ? "当前生效 · 默认" : "当前生效 · 自定义";
        ActivePrompt.Text = SavedPrompt;
    }

    void TogglePromptEditor(object sender, RoutedEventArgs e) =>
        SetPromptEditing(PromptEditor.Visibility != Visibility.Visible);

    void SetPromptEditing(bool open)
    {
        PromptEditor.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        EditPrompt.Content = open ? "取消编辑" : "编辑提示词";
        PromptInput.Text = open ? SavedPrompt : "";
        if (open)
        {
            PromptInput.ScrollToHome();
            PromptInput.Focus();
        }
        PromptCard.UpdateLayout();
        if (open) PromptControls.BringIntoView();
        else PromptCard.BringIntoView();
    }

    void PromptChanged(object sender, TextChangedEventArgs e)
    {
        string draft = PromptDraft;
        bool valid = draft.Length is > 0 and <= Lexicon.MaxEnglishPromptLength;
        SavePromptButton.IsEnabled = valid && draft != SavedPrompt;
        ResetPromptButton.IsEnabled = draft != Lexicon.DefaultEnglishPrompt;
        PromptStatus.Foreground = valid ? (Brush)FindResource("Muted") : Brushes.Firebrick;
        PromptStatus.Text = draft.Length == 0 ? "请填写提示词或恢复默认" :
            $"{draft.Length} / {Lexicon.MaxEnglishPromptLength}  ·  " +
            (!valid ? "内容过长" : draft == SavedPrompt ? "当前使用" : "尚未保存");
    }

    void ResetPrompt(object sender, RoutedEventArgs e)
    {
        PromptInput.Text = Lexicon.DefaultEnglishPrompt;
        PromptInput.ScrollToHome();
    }

    void SavePrompt(object sender, RoutedEventArgs e)
    {
        if (!SavePromptButton.IsEnabled || running != null) return;
        string? previous = settings.EnglishPrompt;
        settings.EnglishPrompt = PromptDraft;
        if (!Persist())
        {
            settings.EnglishPrompt = previous;
            PromptStatus.Foreground = Brushes.Firebrick;
            PromptStatus.Text = "保存失败，请重试";
            return;
        }
        RefreshPrompt();
        SetPromptEditing(false);
        Feedback.Text = "中译英提示词已保存，下次开始翻译时生效。";
    }

    bool SaveBillingId(string id)
    {
        string prior = settings.BillingKeyId;
        settings.BillingKeyId = id;
        if (Persist()) return true;
        settings.BillingKeyId = prior;
        return false;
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
            return devices;
        }
        catch (Exception ex)
        {
            Device.ItemsSource = Mic.ItemsSource = null;
            appLog.Error("audio.devices_failed", ex);
            Feedback.Text = "暂时无法列出录音设备，请稍后刷新。";
            return [];
        }
        finally { refreshing = false; }
    }
    void RefreshDevices(object sender, RoutedEventArgs e)
    {
        var devices = LoadDevices();
        Feedback.Text = AudioChoice.Validate(settings, devices) ?? "设备已刷新。";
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
        DirectionHint.Text = !settings.DictationEnabled ? "跳过中文和中英混合句" :
            TalkKey.CanDictate(settings) ? $"按住 {DictationKeyLabel} · 松开复制英文" : "中译英键与开麦键冲突";
    }
    void OptionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || refreshing) return;
        if (sender == Model) TranslationResult.Visibility = Visibility.Collapsed;
        if (Device.SelectedItem is AudioChoice d) settings.TeamInput = d.Id;
        if (Mic.SelectedItem is AudioChoice mic) settings.Microphone = mic.Id;
        if (TalkButton.SelectedItem is TalkKey key) settings.PushToTalk = key.Code;
        if (DictationButton.SelectedItem is TalkKey dictation) settings.DictationKey = dictation.Code;
        RefreshAudioOptions();
        settings.Model = Model.SelectedIndex == 1 ? "hy-mt3-plus" : "hy-mt3-lite";
        Persist(); RefreshLabels();
    }
    void SaveKey(object sender, RoutedEventArgs e)
    {
        var value = KeyInput.Password.Trim();
        if (value.Length == 0) { Feedback.Text = "请先在输入框中粘贴 TokenHub 密钥。"; return; }
        if (BillingClient.ValidId(value) || value.StartsWith("AKID", StringComparison.Ordinal))
        {
            Feedback.Text = "请填写 TokenHub API 密钥。Key ID 和查账凭据请填在「费用查询」。";
            KeyInput.Clear();
            return;
        }
        Feedback.Text = !Vault.Write(value) ? "无法保存，请检查密钥是否包含空格或全角字符。" :
            settings.BillingKeyId.Length > 0 ? "密钥已保存。若已换用新 Key，请在「费用查询」同步更新 Key ID。" :
            "已保存到 Windows 凭据管理器。";
        TranslationResult.Visibility = VoiceResult.Visibility = Visibility.Collapsed;
        KeyInput.Clear(); RefreshLabels();
    }
    void ClearKey(object sender, RoutedEventArgs e)
    {
        KeyInput.Clear();
        Feedback.Text = Vault.Write("") ? "已清除本机保存的 TokenHub 密钥。" : "未能清除密钥。";
        TranslationResult.Visibility = VoiceResult.Visibility = Visibility.Collapsed;
        RefreshLabels();
    }
    async void TestHub(object sender, RoutedEventArgs e)
    {
        if (testing != null || running != null || closing) return;
        bool voice = sender == TestVoice;
        var result = voice ? VoiceResult : TranslationResult;
        string stage = voice ? "stage=asr" : "stage=translation";
        result.Visibility = Visibility.Visible;
        result.Foreground = (Brush)FindResource("Muted");
        if (KeyInput.Password.Length > 0) { result.Text = "请先保存输入的密钥。"; return; }
        using var request = new CancellationTokenSource();
        testing = request;
        TokenCard.IsEnabled = false;
        try
        {
            result.Text = voice ? "正在合成短句并测试转写…" : "正在测试翻译…";
            appLog.Info("connection.test", stage);
            var hub = new TokenHub(readKey(), settings.Model) { Usage = RecordUsage };
            var (text, ms) = await Probe(hub, voice, request.Token);
            request.Token.ThrowIfCancellationRequested();
            appLog.Info("connection.ok", $"{stage} ms={ms}");
            result.Foreground = (Brush)FindResource("Accent");
            result.Text = $"正常  ·  {ms} ms  ·  {(text.Length > 80 ? text[..80] + "…" : text)}";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            result.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            appLog.Error("connection.failed", ex, stage);
            result.Foreground = Brushes.Firebrick;
            result.Text = TokenHub.Explain(ex);
        }
        finally { testing = null; TokenCard.IsEnabled = true; }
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
    void ShowState(string value, bool active)
    {
        StateText.Text = value;
        Light.Fill = active ? (Brush)FindResource("Accent") : Brushes.LightSlateGray;
        StatePill.Background = active ? Brushes.LightCyan : (Brush)FindResource("Line");
        tray?.Update(value, active ? "暂停翻译" : null);
    }
    internal void RecordUsage(UsageEstimate delta)
    {
        // Serialize receipts on the UI dispatcher, including late responses after the session timer has stopped.
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => RecordUsage(delta));
            return;
        }
        if (closing) return;
        estimate += delta;
        LiveCost.Text = estimate.Display;
        Billing.ShowEstimate(estimate);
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
        pickingArea = true;
        bool visible = IsVisible;
        try
        {
            var selected = PickChatArea(this, settings);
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
        }
    }

    void StartOrStop(object sender, RoutedEventArgs e) => ToggleTranslation();

    internal async void ToggleTranslation()
    {
        if (closing || pickingArea || stopping is { IsCompleted: false }) return;
        if (running != null) { await StopAsync(); return; }
        Persist();
        var log = appLog.NewSession();
        bool audio = settings.AnyVoiceEnabled || settings.DictationEnabled;
        if (!settings.TextEnabled && !audio)
        {
            log.Warn("session.blocked", "reason=no_source");
            SelectPage(NavHome); Feedback.Text = "请至少开启文字聊天、队友语音、本人语音或中译英中的一项。"; return;
        }
        var hub = new TokenHub(readKey(), settings.Model) { Usage = RecordUsage };
        if (audio && !hub.Configured)
        {
            log.Warn("session.blocked", "reason=missing_key");
            SelectPage(NavSettings); Feedback.Text = "请先在 TokenHub 下保存广州地域的 API 密钥，再点「测试翻译」。"; return;
        }

        if (audio && AudioChoice.Validate(settings, LoadDevices()) is { } problem)
        {
            log.Warn("session.blocked", "reason=voice_route");
            SelectPage(NavSettings); Feedback.Text = problem; return;
        }
        var config = settings with { };
        SelectPage(NavHome);
        log.Info("session.start", $"text={config.TextEnabled} voice={config.AnyVoiceEnabled} cloud={hub.Configured}" +
            $" model={(settings.Model == "hy-mt3-plus" ? "plus" : "lite")} teamVoice={config.TeamVoiceEnabled} selfVoice={config.SelfVoiceEnabled}" +
            $" dictation={config.DictationEnabled} microphone={config.NeedsMicrophone} detailed={log.Detailed}");
        running = new();
        var ct = running.Token;
        timeline.Clear(); lastLatency = null;
        Render([]); ShowOverlay(); ShowState("翻译中", true);
        Sources.IsEnabled = false;
        StartButton.Content = "暂停翻译";
        PreviewTitle.Text = "实时字幕";
        Feedback.Text = hub.Configured ? Privacy : "请在「翻译设置」中配置 TokenHub API 密钥。切换窗口后仍会读取选区。";
        if (overlay == null)
        {
            log.Warn("overlay.exclusion_failed");
            Feedback.Text = "系统无法从采集画面中排除字幕窗。本次仅在主页显示字幕，暂停后可重试。";
        }
        else log.Info("overlay.ready", "excluded=True");
        void Update(Action apply) => Dispatcher.BeginInvoke(() => { if (!ct.IsCancellationRequested) apply(); });
        var owner = new WindowInteropHelper(this).Handle;
        live = new(config, hub, m => Dispatcher.BeginInvoke(() =>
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
        StartButton.IsEnabled = true; StartButton.Content = "开始翻译"; PreviewTitle.Text = "字幕预览";
        Feedback.Text = Privacy;
    }
}
