using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SkiaSharp;

namespace Wayu.Tests;

public class WindowsTests
{
    [Fact]
    public void LauncherAndLibraryReportTheSameVersionAsTheApp()
    {
        var assembly = typeof(MainWindow).Assembly;
        var version = assembly.GetName().Version!;
        Assert.Equal(version.ToString(3), App.DisplayVersion);
        foreach (var path in new[] { assembly.Location, Path.ChangeExtension(assembly.Location, ".exe") })
        {
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
            Assert.Equal(version.ToString(), info.FileVersion);
            Assert.Equal(App.DisplayVersion, info.ProductVersion?.Split('+')[0]);
        }
    }

    [Fact]
    public void FirstRunUsesTheCaptionAndShortcutPresetWithoutPersonalData()
    {
        var folder = Directory.CreateTempSubdirectory("WayuSettings-");
        string path = Path.Combine(folder.FullName, "settings.json");
        try
        {
            var preset = Options.Load(path);
            Assert.True(preset.TextEnabled && preset.TeamVoiceEnabled && preset.SelfVoiceEnabled && preset.DictationEnabled);
            Assert.True(preset.AutoCheckUpdates && preset.Locked && preset.HistoryEnabled);
            Assert.False(preset.SupportCollapsed);
            Assert.Equal((0x72, 0x71, 0x70, (int)'V', 5),
                (preset.PauseKey, preset.LockKey, preset.HistoryKey, preset.PushToTalk, preset.DictationKey));
            Assert.Empty(PauseShortcut.Conflict(preset));
            Assert.True(TalkKey.CanDictate(preset));
            Assert.Equal((18d, "#808080", 15), (preset.Font, preset.CaptionBackground, preset.BackgroundOpacity));
            Assert.Equal("hy-mt3-lite", preset.Model);
            Assert.Null(preset.EnglishPrompt);
            Assert.Null(preset.LastUpdateCheck);
            Assert.Null(preset.Chat);
            Assert.All(new[] { preset.ChatNickname, preset.BillingKeyId, preset.Microphone, preset.TeamInput, preset.ChatDisplay },
                item => Assert.Empty(item));
            Assert.False(File.Exists(path));

            var changed = preset with { PauseKey = 0, Left = 125, Top = 240, BackgroundOpacity = 30,
                SelfVoiceEnabled = false, DictationEnabled = false, TeamVoiceEnabled = false };
            File.WriteAllText(path, JsonSerializer.Serialize(changed));
            Assert.Equal(changed, Options.Load(path));
            foreach (string json in new[] { "{}", "{", "null" })
            {
                File.WriteAllText(path, json);
                var old = Options.Load(path);
                Assert.False(old.NeedsMicrophone || old.AnyVoiceEnabled);
            }
        }
        finally { File.Delete(path); folder.Delete(); }
    }

    [Fact]
    public void DefaultCaptionPositionMatchesTheReferenceDisplay()
    {
        var area = CaptionPlacement.Area(new(0, 0, 2560, 1440), 1.25);
        Assert.Equal((5, 5, 2555, 1435), (area.Left, area.Top, area.Right, area.Bottom));
        Assert.Equal(714.4, CaptionPlacement.DefaultTop(1440 / 1.25), 5);
        Assert.Equal(893, CaptionPlacement.DefaultTop(1440));
        Assert.Equal(670, Math.Round(CaptionPlacement.DefaultTop(1080)));
    }

    [Theory]
    [InlineData(1, 4)]
    [InlineData(1.25, 5)]
    [InlineData(1.5, 6)]
    [InlineData(2, 8)]
    public void CaptionBoundsUseOneMonitorAndKeepTheWholeWindowInside(double scale, int gap)
    {
        var area = CaptionPlacement.Area(new(-1920, -300, 1920, 1080), scale);
        var corner = CaptionPlacement.Fit(new(-2000, -450, 500, 160), area);
        Assert.Equal((-1920 + gap, -300 + gap), (corner.Left, corner.Top));
        var opposite = CaptionPlacement.Fit(new(-20, 700, 500, 160), area);
        Assert.Equal((-gap, 780 - gap), (opposite.Right, opposite.Bottom));
        Assert.Equal(corner.Size, opposite.Size);
        Assert.Equal(opposite, CaptionPlacement.Fit(opposite, area));
        Assert.Equal(area, CaptionPlacement.Fit(new(100, 100, 3000, 4000), area));
    }

    [Fact]
    public void LockShortcutDefaultsToF2WithoutChangingTheSavedLockState()
    {
        var previous = JsonSerializer.Deserialize<Options>("""{"Locked":false,"HistoryKey":112}""")!;
        Assert.Equal(0x71, previous.LockKey);
        Assert.False(previous.Locked);
        foreach (var key in new[] { 0, 0x71, 'H', TalkKey.Mouse5 })
        {
            var saved = JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(previous with { LockKey = key }))!;
            Assert.Equal(key, saved.LockKey);
            Assert.False(saved.Locked);
            Assert.Equal(0x70, saved.HistoryKey);
        }
    }

    [Fact]
    public void HistorySwitchAndNicknameRoundTripSeparatelyFromTheChosenKey()
    {
        var defaults = JsonSerializer.Deserialize<Options>("{}")!;
        Assert.True(defaults.HistoryEnabled);
        Assert.Equal("", defaults.ChatNickname);
        var options = defaults with { HistoryEnabled = false, HistoryKey = 'G', ChatNickname = "测试昵称" };
        var saved = JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(options))!;
        Assert.False(saved.HistoryEnabled);
        Assert.Equal((int)'G', saved.HistoryKey);
        Assert.Equal("测试昵称", saved.ChatNickname);
        Assert.Distinct(TalkKey.CaptionChoices.Select(k => k.Code));
        foreach (int key in new[] { 9, 0x70, 0x77, 0x7B, 'G', '7', TalkKey.Mouse4, TalkKey.Mouse5 })
            Assert.Contains(TalkKey.CaptionChoices, k => k.Code == key);
    }

    [Fact]
    public void CaptionBackgroundHasIndependentDefaultsAndPersistsCustomColors()
    {
        var options = JsonSerializer.Deserialize<Options>("""{"CaptionOpacity":100,"Left":24,"Font":20}""")!;
        Assert.Equal("#808080", options.CaptionBackground);
        Assert.Equal(15, options.BackgroundOpacity);
        Assert.Equal(24, options.Left);
        Assert.Equal(20, options.Font);
        Assert.Equal(0x70, options.HistoryKey);
        options.HistoryKey = 0x78;
        options.CaptionBackground = "#1a2b3c";
        options.BackgroundOpacity = 100;
        var saved = JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(options))!;
        Assert.Equal("#1A2B3C", saved.CaptionBackground);
        Assert.Equal(0x78, saved.HistoryKey);
        Assert.Equal(100, saved.BackgroundOpacity);
        var invalid = JsonSerializer.Deserialize<Options>("""{"CaptionBackground":"#GG0000","BackgroundOpacity":-20}""")!;
        Assert.Equal("#808080", invalid.CaptionBackground);
        Assert.Equal(0, invalid.BackgroundOpacity);
    }

    [Fact]
    public void RendersPanelsAndKeepsTextSessionRunningWhenHidden()
    {
        bool waitForIdle = Environment.GetEnvironmentVariable("WAYU_CAPTION_IDLE_TEST") == "1";
        Exception? problem = null;
        var thread = new Thread(() =>
        {
            var logs = Directory.CreateTempSubdirectory("WayuWindowTests-");
            try
            {
                // Use the real styles without starting Wayu's single-instance handler or user log.
                using var writer = new LogWriter(logs.FullName);
                var app = new Application
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown,
                    Resources = new ResourceDictionary { Source = new Uri("/Wayu;component/Theme.xaml", UriKind.Relative) }
                };
                var legacy = new MainWindow(new() { HistoryKey = 0, ChatNickname = "测试昵称", LockKey = -1 },
                    _ => { }, new MemoryVault(), () => []);
                Assert.False(legacy.HistoryToggle.IsChecked);
                Assert.False(legacy.HistoryButton.IsEnabled);
                Assert.Equal("F1", Assert.IsType<TalkKey>(legacy.HistoryButton.SelectedItem).Label);
                Assert.Equal(0, Assert.IsType<TalkKey>(legacy.LockButton.SelectedItem).Code);
                Assert.Equal("测试昵称", legacy.ChatNickname.Text);
                legacy.Close();
                CheckStableNavigation();
                CheckFirstRunAndCaptionBounds(logs.FullName);
                CheckCaptionReset();
                CheckReleasePanel();
                CheckShortcutConflicts();
                var options = new Options { TextEnabled = true };
                Options? saved = null;
                int heldKey = 0;
                var window = new MainWindow(options, o => saved = o with { }, new MemoryVault(), () => [
                    new("team", "CABLE Output (VB-Audio Virtual Cable)", true), new("mic", "测试麦克风")
                ], new(writer))
                {
                    // The tests never touch capture devices or register live shortcuts.
                    RunSession = (_, ct) => Task.Delay(Timeout.Infinite, ct),
                    CaptionKeyHeld = key => key == heldKey
                };
                var frame = Assert.IsAssignableFrom<BitmapFrame>(window.Icon);
                var decoder = Assert.IsType<IconBitmapDecoder>(frame.Decoder);
                Assert.Equal(new[] { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 }, decoder.Frames.Select(f => f.PixelWidth).Order());
                var root = (FrameworkElement)window.Content;
                Assert.Equal($"v{App.DisplayVersion}", window.VersionLabel.Text);
                Assert.Equal("队友语音", window.TeamVoiceToggle.Content);
                Assert.Equal("本人语音", window.SelfVoiceToggle.Content);
                Assert.Contains("跳过中文", window.DirectionHint.Text);
                Assert.False(window.TeamVoiceToggle.IsChecked);
                Assert.False(window.SelfVoiceToggle.IsChecked);
                Assert.Equal("team", options.TeamInput);
                Assert.True(Assert.Single(window.Device.Items.Cast<AudioChoice>()).Cable);
                Assert.DoesNotContain(window.Mic.Items.Cast<AudioChoice>(), x => x.Cable);
                Assert.Equal("V", ((TalkKey)window.TalkButton.SelectedItem).Label);
                Assert.Equal("hy-mt3-lite", window.HomeTranslationModel.Text);
                Assert.Equal("hy-asr-3.0", window.HomeVoiceModel.Text);
                Assert.Equal("hy-mt3-lite", window.TranslationCard.Model.Text);
                Assert.Equal(Providers.HyAsr, window.SpeechCard.Model.Text);
                Assert.False(window.TranslationCard.Changed || window.SpeechCard.Changed);
                Assert.False(window.Mic.IsEnabled);
                void ToggleSource(CheckBox source, bool enabled)
                {
                    source.IsChecked = enabled;
                    source.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                }
                window.TalkButton.SelectedIndex = 0; // Previously unbound.
                ToggleSource(window.TeamVoiceToggle, true);
                Assert.True(saved!.TeamVoiceEnabled);
                Assert.False(saved.SelfVoiceEnabled);
                Assert.False(window.Mic.IsEnabled);
                ToggleSource(window.SelfVoiceToggle, true);
                Assert.True(window.Mic.IsEnabled);
                Assert.True(saved!.TeamVoiceEnabled && saved.SelfVoiceEnabled);
                Assert.Equal('V', saved.PushToTalk);
                Assert.Contains("按下 V", window.SelfVoiceHint.Text);
                Assert.Contains($"{MicrophoneKeys.MinTalkMs} 毫秒", Assert.IsType<string>(window.SelfVoiceToggle.ToolTip));
                ToggleSource(window.TeamVoiceToggle, false);
                Assert.True(saved!.SelfVoiceEnabled);
                Assert.False(saved.TeamVoiceEnabled);
                ToggleSource(window.DictationToggle, true);
                ToggleSource(window.TeamVoiceToggle, true);
                ToggleSource(window.SelfVoiceToggle, false);
                Assert.False(saved!.SelfVoiceEnabled);
                Assert.Equal('V', saved.PushToTalk);
                Assert.True(saved.TeamVoiceEnabled && saved.DictationEnabled && window.Mic.IsEnabled);
                RenderPanel(root, 1040, 695, "VoiceSources");
                ToggleSource(window.TeamVoiceToggle, false);
                ToggleSource(window.DictationToggle, false);
                Assert.False(window.Mic.IsEnabled);
                window.TalkButton.SelectedItem = TalkKey.Choices.Single(k => k.Code == 'G');
                ToggleSource(window.SelfVoiceToggle, true);
                Assert.Equal('G', saved!.PushToTalk);
                Assert.Contains("按下 G", window.SelfVoiceHint.Text);
                ToggleSource(window.SelfVoiceToggle, false);
                window.TalkButton.SelectedItem = TalkKey.Choices.Single(k => k.Code == 'V');
                Assert.Equal(1, window.Preview.Opacity);
                Assert.Equal("15%", window.OpacityText.Text);
                Assert.Equal("#808080", window.BackgroundText.Text);
                var background = Assert.IsType<SolidColorBrush>(window.Preview.Background);
                Assert.Equal(Colors.Gray, background.Color);
                Assert.Equal(0.15, background.Opacity);
                var swatches = window.BackgroundChoices.Children.OfType<RadioButton>().ToArray();
                Assert.True(swatches[0].IsChecked);
                CheckLogs(window, writer);
                foreach (var (width, height) in new[] { (778, 535), (906, 673), (1040, 695) })
                {
                    foreach (var item in new[] { window.NavHome, window.NavLogs, window.NavModels, window.NavSettings })
                    {
                        item.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                        RenderPanel(root, width, height, item.Name);
                        Assert.Equal(item == window.NavHome, window.Home.Visibility == Visibility.Visible);
                        Assert.Equal(item == window.NavLogs, window.Logs.Visibility == Visibility.Visible);
                        Assert.Equal(item == window.NavModels, window.ModelsPanel.Visibility == Visibility.Visible);
                        Assert.Equal(item == window.NavSettings, window.SettingsPanel.Visibility == Visibility.Visible);
                        Assert.Equal(Visibility.Collapsed, window.PauseWarning.Visibility);
                        Assert.Equal(Visibility.Visible, window.StartButton.Visibility);
                        var corner = window.StartButton.TranslatePoint(new Point(window.StartButton.ActualWidth, window.StartButton.ActualHeight), root);
                        Assert.InRange(corner.X, width - 24, width);
                        Assert.InRange(corner.Y, 40, 80);
                        Assert.True(window.SidebarNumber.TranslatePoint(new Point(window.SidebarNumber.ActualWidth, 0), window.CopySidebarGroup).X <= 0);
                        Assert.True(window.SupportButton.TranslatePoint(new Point(window.SupportButton.ActualWidth, 0), window.FoldSupport).X <= 0);
                        Assert.True(window.NavLogs.TranslatePoint(new Point(0, window.NavLogs.ActualHeight), window.SupportButton).Y < 0);
                        Assert.True(window.SidebarWeChat.TranslatePoint(new Point(window.SidebarWeChat.ActualWidth, 0), window.SidebarAlipay).X <= 0.5);
                        Assert.True(window.SidebarAlipay.TranslatePoint(new Point(window.SidebarAlipay.ActualWidth, 0), root).X < 180);
                        if (item == window.NavModels)
                        {
                            Assert.Equal("测试翻译", window.TranslationCard.Test.Content);
                            Assert.Equal("测试语音", window.SpeechCard.Test.Content);
                            foreach (var card in new[] { window.TranslationCard, window.SpeechCard })
                            {
                                Assert.True(card.Model.IsEditable && card.Model.ActualWidth > 115);
                                Assert.True(card.Vendor.ActualWidth >= 180);
                                Assert.True(card.Test.ActualWidth >= 74);
                                Assert.True(card.Save.TranslatePoint(new Point(card.Save.ActualWidth, 0), root).X <= width);
                                Assert.Empty(card.KeyInput.Password);
                                Assert.Equal(Visibility.Collapsed, card.Advanced.Visibility);
                            }
                            Assert.True(window.NavLogs.TranslatePoint(new Point(0, window.NavLogs.ActualHeight), root).Y <= height);
                            Assert.True(window.VersionLabel.TranslatePoint(new Point(0, window.VersionLabel.ActualHeight), root).Y < height - 16);
                        }
                        if (item == window.NavSettings)
                        {
                            Assert.True(window.SettingsPanel.IsAncestorOf(window.SelectArea));
                            Assert.True(window.SelectArea.ActualWidth >= 100);
                            Assert.True(window.ResetArea.TranslatePoint(new Point(window.ResetArea.ActualWidth, 0), root).X < width);
                            Assert.True(window.ChatNickname.ActualWidth >= 200);
                            Assert.True(window.ChatNickname.TranslatePoint(new Point(window.ChatNickname.ActualWidth, 0), root).X <= width);
                            Assert.True(window.SettingsPanel.IsAncestorOf(window.ShortcutCard));
                            Assert.True(window.ShortcutCard.IsAncestorOf(window.HistoryToggle));
                            Assert.True(window.ShortcutCard.TranslatePoint(new Point(0, window.ShortcutCard.ActualHeight), window.ChatCard).Y < 0);
                            foreach (var key in new[] { window.PauseButton, window.LockButton, window.HistoryButton, window.TalkButton, window.DictationButton })
                            {
                                Assert.True(window.ShortcutCard.IsAncestorOf(key));
                                var end = key.TranslatePoint(new Point(key.ActualWidth, key.ActualHeight), window.Scroller);
                                Assert.InRange(end.X, key.ActualWidth, window.Scroller.ViewportWidth);
                                Assert.InRange(end.Y, key.ActualHeight, window.Scroller.ViewportHeight);
                                if (key != window.DictationButton) Assert.InRange(key.ActualWidth, 60, 78);
                            }
                            Assert.InRange(window.DictationButton.ActualWidth, 84, 110);
                            Assert.True(window.HistoryButton.TranslatePoint(new Point(window.HistoryButton.ActualWidth, 0), window.HistoryToggle).X < 0);
                            Assert.True(window.HistoryToggle.TranslatePoint(new Point(window.HistoryToggle.ActualWidth, 0), window.DictationLabel).X <= -16);
                            window.Scroller.ScrollToVerticalOffset(window.Device.TranslatePoint(new Point(), window.SettingsPanel).Y - 62);
                            RenderPanel(root, width, height, "VoiceSettings");
                            Assert.True(window.Mic.TranslatePoint(new Point(window.Mic.ActualWidth, 0), root).X < width);
                            window.Scroller.ScrollToTop();
                        }
                        if (item == window.NavLogs)
                        {
                            Assert.True(window.Logs.Events.ActualHeight > 150);
                            Assert.True(window.Logs.Query.ActualWidth >= 175);
                            Assert.True(window.Logs.Copy.TranslatePoint(new Point(window.Logs.Copy.ActualWidth, 0), root).X <= width);
                        }
                        if (item != window.NavHome) continue;
                        Assert.True(window.CaptionSettings.IsAncestorOf(window.LockToggle));
                        var reset = window.ResetCaptionsButton;
                        Assert.Equal("恢复默认", reset.Content);
                        Assert.Same(window.LockToggle.Parent, reset.Parent);
                        Assert.True(window.LockToggle.TranslatePoint(new Point(window.LockToggle.ActualWidth, 0), reset).X < 0);
                        var edge = reset.TranslatePoint(new Point(reset.ActualWidth, reset.ActualHeight), window.Scroller);
                        Assert.InRange(edge.X, reset.ActualWidth, window.Scroller.ViewportWidth);
                        Assert.InRange(edge.Y, reset.ActualHeight, window.Scroller.ViewportHeight);
                        Assert.Contains("F3", Assert.IsType<string>(window.StartButton.ToolTip));
                        Assert.True(window.HomeTranslationModel.ActualWidth > 50);
                        Assert.True(window.HomeVoiceModel.ActualWidth > 50);
                        Assert.True(window.HomeVoiceModel.TranslatePoint(new Point(0, window.HomeVoiceModel.ActualHeight), window.CloudStatus).Y < 0);
                        // Layout rounding at 125% maps 405 DIPs to 506 physical pixels.
                        Assert.InRange(window.Preview.ActualWidth, 404.5, 405.5);
                        Assert.True(window.CustomBackground.TranslatePoint(new Point(window.CustomBackground.ActualWidth, 0),
                            window.BackgroundText).X < 0);
                        Assert.Equal(width == 778 ? 2 : 0, Grid.GetRow(window.RunCard));
                        var sources = new[] { window.ChatToggle, window.TeamVoiceToggle, window.SelfVoiceToggle, window.DictationToggle };
                        foreach (var source in sources)
                        {
                            Assert.True(source.ActualWidth > 60);
                            var right = source.TranslatePoint(new Point(source.ActualWidth, source.ActualHeight), window.Stage);
                            Assert.True(right.X <= window.Stage.ActualWidth - 18);
                            Assert.True(right.Y <= window.Stage.ActualHeight - 16);
                            Assert.Equal(0, source.TranslatePoint(new Point(), window.ChatToggle).Y, 1);
                            Assert.True(window.StartButton.TranslatePoint(new Point(0, window.StartButton.ActualHeight), source).Y < 0);
                        }
                        if (width == 1040)
                        {
                            var card = window.CaptionSettings;
                            RenderPanel(new Border { Background = new VisualBrush(card) },
                                (int)card.ActualWidth, (int)card.ActualHeight, "CaptionSettings");
                            CheckSidebarLogo(root, window.SidebarLogo);
                            Assert.Equal(0, window.Scroller.ScrollableHeight);
                        }
                    }
                }
                CheckCloudPanels(writer);
                CheckPromptEditor(writer);
                CheckScreenSelection(writer);
                window.ChatNickname.Text = "  private  ";
                window.ChatNickname.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
                Assert.Equal("private", saved!.ChatNickname);
                window.ChatNickname.Clear();
                window.ChatNickname.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
                Assert.Equal("", saved.ChatNickname);
                var longDevice = new AudioChoice("", string.Concat(Enumerable.Repeat("测试录音设备 - ", 15)));
                window.Device.ItemsSource = new[] { longDevice };
                window.Device.SelectedIndex = 0;
                RenderPanel(root, 778, 535, "LongDevice");
                Assert.Equal(longDevice.Label, window.Device.ToolTip);
                Assert.True(window.Device.ActualWidth < window.SettingsPanel.ActualWidth);
                window.NavHome.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                window.FontSlider.Value = 24;
                var longRows = CaptionBoard.Sample().Select(row => new Caption(row.Message with
                {
                    Translation = "等大家都到了以后再一起走，先别着急，注意身后的动静。"
                }, row.Latest)).ToArray();
                window.Preview.Render(longRows, 24);
                RenderPanel(root, 1040, 695, "LongCaptions");
                Assert.True(window.PreviewScroll.ScrollableHeight > 0);
                Assert.True(window.StartButton.TranslatePoint(new Point(0, window.StartButton.ActualHeight), root).Y < 535);
                window.FontSlider.Value = 18;
                Assert.Equal(Visibility.Visible, window.StageArt.Visibility);
                Assert.Equal(Visibility.Visible, window.Sources.Visibility);
                CheckCaptionLayout();
                window.ShowActivated = false;
                window.ShowInTaskbar = false;
                window.Opacity = 0;
                window.Show();
                var closed = false;
                window.Closed += (_, _) => closed = true;
                void Press(int key)
                {
                    heldKey = key;
                    window.PollCaptionKeys();
                    window.UpdateLayout();
                }
                CheckSupport(logs.FullName);
                CheckGlobalShortcut(window, options, () => saved!.PauseKey);
                CheckLockShortcut(window, options, Press);
                CheckHistory(window, options, Press);
                CheckDictation(window, options);
                window.StartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("暂停翻译", window.StartButton.Content);
                Assert.False(window.SelectArea.IsEnabled);
                Assert.Contains(writer.Recent(), entry => entry.Code == "session.start" &&
                    entry.Matches("teamVoice=False") && entry.Matches("selfVoice=False") && entry.Matches("microphone=False"));
                var overlay = Assert.Single(app.Windows.OfType<Overlay>());
                overlay.Opacity = 0; // Exercise the HWND without showing synthetic captions on the desktop.
                overlay.UpdateLayout();
                window.UpdateLayout();
                Assert.True(overlay.IsVisible);
                CheckWaiting(overlay.Board);
                CheckWaiting(window.Preview);
                window.SetDictationRecording(true);
                overlay.UpdateLayout();
                window.UpdateLayout();
                foreach (var board in new[] { window.Preview, overlay.Board })
                {
                    var content = Assert.IsType<DockPanel>(board.Child);
                    var status = Assert.Single(content.Children.OfType<Grid>());
                    var hint = Assert.Single(status.Children.OfType<TextBlock>(), t => t.Text != "瓦语");
                    Assert.Equal("录音中", hint.Text);
                    Assert.True(hint.ActualWidth > 0);
                    Assert.Empty(CaptionLines(content));
                }
                window.SetDictationRecording(false);
                CheckWaiting(overlay.Board);
                CheckWaiting(window.Preview);
                RenderPanel(root, 1040, 695, "Waiting");
                Assert.True(overlay.IsExcludedFromCapture);
                Assert.True(overlay.Locked);
                Press(0);
                // Let the real dispatcher timer observe the simulated F2 press with history off.
                window.HistoryToggle.IsChecked = false;
                window.HistoryToggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                heldKey = 0x71;
                var waitForUnlock = new DispatcherFrame();
                var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                timeout.Tick += (_, _) => waitForUnlock.Continue = false;
                void Unlocked(object sender, RoutedEventArgs e) => waitForUnlock.Continue = false;
                window.LockToggle.Unchecked += Unlocked;
                timeout.Start();
                try { Dispatcher.PushFrame(waitForUnlock); }
                finally
                {
                    timeout.Stop();
                    window.LockToggle.Unchecked -= Unlocked;
                }
                Assert.False(overlay.Locked);
                Assert.False(saved!.Locked);
                Press(0);
                window.HistoryToggle.IsChecked = true;
                window.HistoryToggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                overlay.Left = SystemParameters.WorkArea.Left + 16;
                overlay.Top = SystemParameters.WorkArea.Bottom - 180;
                Assert.True(overlay.IsExcludedFromCapture);
                Press(0x71);
                Assert.True(overlay.Locked);
                Assert.True(saved.Locked);
                Assert.Equal(overlay.Left, saved.Left);
                Assert.Equal(overlay.Top, saved.Top);
                Press(0);
                Assert.True(overlay.IsExcludedFromCapture);
                Assert.Same(window.Preview.Background, overlay.Board.Background);
                swatches[2].IsChecked = true;
                Assert.Equal("#263645", saved!.CaptionBackground);
                Assert.Equal("#263645", window.BackgroundText.Text);
                Assert.Equal(Color.FromRgb(38, 54, 69), Assert.IsType<SolidColorBrush>(overlay.Board.Background).Color);
                window.OpacitySlider.Value = 0;
                Assert.Equal(0, overlay.Board.Background.Opacity);
                Assert.True(overlay.Board.BorderBrush.Opacity > 0);
                Assert.Equal(1, overlay.Board.Opacity);
                window.OpacitySlider.Value = 75;
                Assert.Equal(75, saved.BackgroundOpacity);
                Assert.Equal(0.75, window.Preview.Background.Opacity);
                Assert.Same(window.Preview.Background, overlay.Board.Background);
                Assert.Equal(1, window.Preview.Opacity);
                Assert.Equal(1, overlay.Board.Opacity);
                CheckPersistentCaptions(window, overlay);
                Press(Options.DefaultHistoryKey);
                CheckVisibleCaptions(window, overlay, 5);
                Press(0);
                CheckVisibleCaptions(window, overlay, 3);
                if (waitForIdle) CheckIdleCaptions(window, overlay);
                window.NavLogs.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                var logPanel = window.Logs;
                Assert.True(logPanel.Mark.IsEnabled);
                Assert.Contains("event=overlay.ready", logPanel.CopyText());
                Assert.Contains("event=caption.history expanded=True", logPanel.CopyText());
                Assert.Contains("event=caption.history expanded=False", logPanel.CopyText());
                Assert.Contains("event=caption.lock locked=False", logPanel.CopyText());
                Assert.Contains("event=caption.lock locked=True", logPanel.CopyText());
                Assert.Contains("microphone=False detailed=True", logPanel.CopyText());
                Assert.Contains("duplicate=True", logPanel.CopyText());
                Assert.Contains("event=caption.render msg=4 source=Chat slot=-1", logPanel.CopyText());
                Assert.Contains("self=False", logPanel.CopyText());
                Assert.Contains("self=True", logPanel.CopyText());
                Assert.DoesNotContain("event=caption.faded", logPanel.CopyText());
                logPanel.AutoRefresh.IsChecked = false;
                logPanel.AutoRefresh.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                logPanel.Mark.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.DoesNotContain("event=log.marker number=2", logPanel.CopyText());
                logPanel.AutoRefresh.IsChecked = true;
                logPanel.AutoRefresh.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                Assert.Contains("event=log.marker number=2", logPanel.CopyText());
                window.NavSettings.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                Assert.Equal("暂停翻译", window.StartButton.Content);
                Assert.True(window.StartButton.IsEnabled);
                Assert.True(window.PauseButton.IsEnabled && window.LockButton.IsEnabled && window.HistoryButton.IsEnabled);
                Assert.True(window.HistoryToggle.IsEnabled);
                Assert.False(window.TalkButton.IsEnabled);
                Assert.False(window.DictationButton.IsEnabled);
                Assert.False(window.EditPrompt.IsEnabled);
                Assert.Equal(Lexicon.DefaultEnglishPrompt, window.PromptInput.Text.ReplaceLineEndings("\n"));
                window.NavHome.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                for (int i = 0; i < 2; i++)
                {
                    window.Close();
                    Assert.False(window.IsVisible);
                    Assert.False(closed);
                    Assert.Single(app.Windows.OfType<Overlay>());
                    Press(0x71);
                    Assert.False(overlay.Locked);
                    Press(0);
                    Press(0x71);
                    Assert.True(overlay.Locked);
                    Assert.False(window.IsVisible);
                    Press(0);
                    Press(Options.DefaultHistoryKey);
                    CheckVisibleCaptions(window, overlay, 5);
                    Assert.True(overlay.IsExcludedFromCapture);
                    Press(0);
                    CheckVisibleCaptions(window, overlay, 3);
                    if (waitForIdle && i == 0) CheckIdleCaptions(window, overlay);
                    window.RestoreFromTray();
                    Assert.True(window.IsVisible);
                    Assert.Equal("暂停翻译", window.StartButton.Content);
                }
                window.Close();
                Task quit = window.ExitAsync();
                if (!quit.IsCompleted)
                {
                    var pending = new DispatcherFrame();
                    quit.GetAwaiter().OnCompleted(() => pending.Continue = false);
                    Dispatcher.PushFrame(pending);
                }
                quit.GetAwaiter().GetResult();
                Assert.Contains(writer.Recent(), entry => entry.Code == "session.stop" &&
                    entry.Matches("outside=1") && entry.Matches("duplicates=2") && entry.Matches("rendered=4"));
                Assert.DoesNotContain(writer.Recent(), entry => entry.Code == "log.invalid" || entry.ToString().Contains("private"));
                Assert.Null(App.Log.Writer);
                Assert.True(closed);
                Assert.Empty(app.Windows.OfType<Overlay>());
                app.Shutdown();
            }
            catch (Exception ex) { problem = ex; }
            finally
            {
                var codes = new DirectoryInfo(Path.Combine(logs.FullName, "codes"));
                if (codes.Exists)
                {
                    foreach (var file in codes.GetFiles()) file.Delete();
                    codes.Delete();
                }
                foreach (var file in logs.GetFiles()) file.Delete();
                logs.Delete();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(waitForIdle ? 55000 : 15000));
        Assert.Null(problem);
    }

    static void CheckStableNavigation()
    {
        // Change WPF's layout DPI, not just the resolution of a rendered image.
        foreach (var scale in new[] { 1.0, 1.25, 1.5, 1.75, 2.0 })
        {
            var window = new MainWindow(new(), _ => { }, new MemoryVault(), () => []);
            var root = (FrameworkElement)window.Content;
            VisualTreeHelper.SetRootDpi(root, new DpiScale(scale, scale));
            var pages = new[] { window.NavHome, window.NavSettings, window.NavModels, window.NavLogs };
            foreach (var page in pages) page.ApplyTemplate();
            var labels = pages.Select(p => (TextBlock)p.Template.FindName("MenuLabel", p));
            FrameworkElement[] anchors = [window.Sidebar, window.SidebarLogo, .. pages, .. labels, window.SidebarArt,
                window.SupportButton, window.VersionLabel, window.UpdateButton, window.PageTitle, window.StartButton];
            foreach (bool folded in new[] { false, true })
            {
                if (folded) window.FoldSupport.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                foreach (var (width, height) in new[] { (778, 535), (906, 673), (1040, 695) })
                {
                    Rect[]? reference = null;
                    foreach (var page in pages.Append(window.NavHome))
                    {
                        page.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                        root.Measure(new Size(width, height));
                        root.Arrange(new Rect(0, 0, width, height));
                        root.UpdateLayout();
                        Assert.Equal(scale, VisualTreeHelper.GetDpi(window.NavHome).DpiScaleX);
                        var bounds = anchors.Select(el => new Rect(el.TranslatePoint(new Point(), root), el.RenderSize)).ToArray();
                        reference ??= bounds;
                        for (int i = 0; i < bounds.Length; i++)
                            Assert.True(reference[i] == bounds[i],
                                $"{scale}x {width} folded={folded} {page.Name} {anchors[i].Name}: {reference[i]} -> {bounds[i]}");
                    }
                }
            }
            window.Close();
        }
    }

    static void CheckFirstRunAndCaptionBounds(string folder)
    {
        var preset = Options.Load(Path.Combine(folder, "missing", "settings.json"));
        var main = new MainWindow(preset, _ => { }, new MemoryVault(), () => [])
        {
            RunSession = (_, _) => throw new InvalidOperationException("Unexpected session")
        };
        Assert.Equal("开始翻译", main.StartButton.Content);
        foreach (var toggle in new[] { main.ChatToggle, main.TeamVoiceToggle, main.SelfVoiceToggle,
            main.DictationToggle, main.HistoryToggle, main.LockToggle }) Assert.True(toggle.IsChecked);
        Assert.Equal("15%", main.OpacityText.Text);
        Assert.Equal(18, main.FontSlider.Value);
        Assert.Equal(new[] { "F3", "F2", "F1", "V", "Mouse4" },
            new[] { main.PauseButton, main.LockButton, main.HistoryButton, main.TalkButton, main.DictationButton }
                .Select(key => Assert.IsType<TalkKey>(key.SelectedItem).ShortLabel));
        main.ToggleTranslation();
        Assert.Equal("配置翻译服务", main.CloudStatus.Content);
        Assert.True(main.NavModels.IsChecked);
        Assert.Contains("广州地域的 API 密钥", main.Feedback.Text);
        Assert.Contains("测试翻译", main.Feedback.Text);
        Assert.Equal("开始翻译", main.StartButton.Content);
        main.Close();

        static Overlay Open(Options settings)
        {
            var window = new Overlay(settings) { Opacity = 0 };
            Assert.True(window.TryExcludeFromCapture());
            window.Show();
            window.UpdateLayout();
            return window;
        }
        var overlay = Open(preset);
        double width = SystemParameters.PrimaryScreenWidth, height = SystemParameters.PrimaryScreenHeight;
        var initial = overlay.RestoreBounds;
        Assert.Equal(4, initial.Left, 2);
        Assert.InRange(Math.Abs(initial.Top - CaptionPlacement.DefaultTop(height)), 0, 0.5);
        overlay.Lock(false);
        overlay.Left = width - overlay.ActualWidth + 25;
        overlay.Top = height - overlay.ActualHeight + 25;
        void CheckLowerRight()
        {
            Rect bounds = overlay.RestoreBounds;
            Assert.InRange(width - bounds.Right, 3.99, 4.01);
            Assert.InRange(height - bounds.Bottom, 3.99, 4.01);
            Assert.Equal(bounds.Left, overlay.Left, 3);
            Assert.Equal(bounds.Top, overlay.Top, 3);
        }
        CheckLowerRight();
        overlay.Lock(true);
        var longRows = Enumerable.Range(1, 8).Select(id => new Caption(new(id, id, Source.Voice, "队友",
            "Watch the flank", "等大家都到了以后再一起走，先别着急，注意身后的动静。"), id == 8)).ToArray();
        overlay.Render(longRows[^3..], 24, false);
        overlay.UpdateLayout();
        Assert.True(overlay.ActualHeight > 150);
        CheckLowerRight();
        double normalTop = overlay.Top;
        overlay.Render(longRows, 24, true);
        CheckLowerRight();
        Assert.Equal(normalTop, overlay.NormalTop, 3);
        overlay.Render(longRows[^3..], 24, false);
        CheckLowerRight();
        overlay.Lock(false);
        overlay.Left = -25;
        overlay.Top = -25;
        Assert.Equal(new Point(4, 4), overlay.RestoreBounds.TopLeft);
        overlay.Render(longRows, 24, true);
        Assert.True(overlay.RestoreBounds.Top >= 4);
        Assert.True(overlay.IsExcludedFromCapture);
        overlay.Close();

        var partial = Open(preset with { Left = width - initial.Width + 10, Top = height - initial.Height + 10 });
        Assert.Equal(width - 4, partial.RestoreBounds.Right, 3);
        Assert.Equal(height - 4, partial.RestoreBounds.Bottom, 3);
        partial.Close();
        var detached = Open(preset with { Left = 100000, Top = 100000 });
        Assert.Equal(initial, detached.RestoreBounds);
        detached.Close();
        var saved = Open(preset with { Left = 120, Top = 80 });
        Assert.Equal(new Point(120, 80), saved.RestoreBounds.TopLeft);
        saved.Close();
    }

    static void CheckCaptionReset()
    {
        var options = new Options
        {
            Left = 240, Top = 100, Locked = false, Font = 24, CaptionBackground = "#263645", BackgroundOpacity = 75,
            LockKey = 'H', HistoryKey = 'T', PauseKey = 0, PushToTalk = 'G', DictationKey = TalkKey.Mouse5,
            ChatNickname = "测试昵称", Model = "hy-mt3-plus", SupportCollapsed = true
        };
        options.Apply(ChatFixture.Chat, 1280, 720, "display-two");
        bool fail = true, history = false;
        int saves = 0;
        Options? saved = null;
        var window = new MainWindow(options, o =>
        {
            saves++;
            if (fail) throw new IOException();
            saved = o with { };
        }, new MemoryVault(), () => [])
        {
            RunSession = (_, ct) => Task.Delay(Timeout.Infinite, ct),
            CaptionKeyHeld = key => history && key == 'T'
        };
        void Reset()
        {
            int before = saves;
            Assert.True(window.ResetCaptionsButton.IsEnabled);
            window.ResetCaptionsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(before + 1, saves);
        }
        var initial = options with { };
        Reset();
        Assert.Contains("无法保存", window.Feedback.Text);
        Assert.Equal(initial, options);
        Assert.False(window.LockToggle.IsChecked);
        Assert.Equal(24, window.FontSlider.Value);
        Assert.Equal("#263645", window.BackgroundText.Text);
        fail = false;
        Reset();
        var expected = initial with { Left = null, Top = null, Locked = true, Font = 18,
            CaptionBackground = "#808080", BackgroundOpacity = 15 };
        Assert.Equal(expected, saved);
        Assert.Equal(expected, options);
        Assert.Equal("开始翻译", window.StartButton.Content);
        Assert.Equal(18, window.FontSlider.Value);
        Assert.Equal(15, window.OpacitySlider.Value);
        Assert.Equal("#808080", window.BackgroundText.Text);
        Assert.True(window.LockToggle.IsChecked);
        Assert.Equal(0.15, window.Preview.Background.Opacity);
        Assert.Empty(Application.Current.Windows.OfType<Overlay>());

        window.ToggleTranslation();
        var overlay = Assert.Single(Application.Current.Windows.OfType<Overlay>());
        overlay.Opacity = 0;
        overlay.UpdateLayout();
        var origin = overlay.RestoreBounds.TopLeft;
        for (int id = 1; id <= 8; id++)
            window.DisplayMessage(new(id, id, Source.Chat, "队友", "wait", $"等一下 {id}"));
        foreach (bool expanded in new[] { false, true })
        {
            window.LockToggle.IsChecked = false;
            window.LockToggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            overlay.Left = 240;
            overlay.Top = 80;
            window.FontSlider.Value = 24;
            window.OpacitySlider.Value = 80;
            window.BackgroundChoices.Children.OfType<RadioButton>().ElementAt(2).IsChecked = true;
            overlay.UpdateLayout();
            history = expanded;
            window.PollCaptionKeys();
            Reset();
            Assert.Equal(expected, saved);
            Assert.Same(overlay, Assert.Single(Application.Current.Windows.OfType<Overlay>()));
            Assert.True(overlay.Locked && overlay.IsExcludedFromCapture);
            Assert.False(overlay.IsHitTestVisible);
            Assert.Same(window.Preview.Background, overlay.Board.Background);
            Assert.Equal(0.15, overlay.Board.Background.Opacity);
            CheckVisibleCaptions(window, overlay, expanded ? 8 : 3);
            history = false;
            window.PollCaptionKeys();
            CheckVisibleCaptions(window, overlay, 3);
            Assert.Equal(origin, overlay.RestoreBounds.TopLeft);
        }
        StopSession(window);
        Assert.Equal(origin.X, saved!.Left!.Value, 3);
        Assert.Equal(origin.Y, saved.Top!.Value, 3);
        window.Close();
    }

    static void CheckScreenSelection(LogWriter writer)
    {
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var options = new Options { ChatNickname = "private" };
        Options? saved = null;
        bool fail = false, cancel = false;
        var window = new MainWindow(options, value =>
        {
            if (fail) throw new IOException("private failure");
            saved = value with { };
        }, new MemoryVault(), () => [], new(writer))
        {
            PickChatArea = (_, _) => cancel ? null : (ChatFixture.Chat, 1280, 720, "display-two")
        };
        window.NavSettings.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        Assert.False(window.ResetArea.IsEnabled);
        Assert.Contains("自动缩放", window.ChatLabel.Text);
        fail = true;
        Click(window.SelectArea);
        Assert.Null(options.Chat);
        Assert.Null(saved);
        Assert.Contains("无法保存", window.Feedback.Text);
        fail = false;
        Click(window.SelectArea);
        Assert.Equal(ChatFixture.Chat, saved!.Chat);
        Assert.Equal("display-two", saved.ChatDisplay);
        Assert.Equal("private", saved.ChatNickname);
        Assert.True(window.ResetArea.IsEnabled);
        Assert.Equal("460 × 166 像素", window.ChatLabel.Text);
        Assert.Contains("1280 × 720", Assert.IsType<string>(window.ChatLabel.ToolTip));
        Assert.Equal(ChatFixture.Chat, options.ChatArea(1280, 720));
        Assert.False(options.SizeMatches(1920, 1080));
        Assert.Contains(writer.Recent(), e => e.Code == "calibration.applied" &&
            e.Matches("screen=1280x720") && e.Matches("box=32,500,460,166"));
        cancel = true;
        var before = saved;
        Click(window.SelectArea);
        Assert.Same(before, saved);
        Assert.Equal(ChatFixture.Chat, options.Chat);
        Assert.Contains("取消", window.Feedback.Text);
        fail = true;
        Click(window.ResetArea);
        Assert.Equal(ChatFixture.Chat, options.Chat);
        Assert.Equal((1280, 720), (options.ScreenW, options.ScreenH));
        Assert.True(window.ResetArea.IsEnabled);
        fail = false;
        Click(window.ResetArea);
        Assert.Null(saved!.Chat);
        Assert.Empty(saved.ChatDisplay);
        Assert.Equal((0, 0), (saved.ScreenW, saved.ScreenH));
        Assert.False(window.ResetArea.IsEnabled);
        Assert.Null(window.ChatLabel.ToolTip);
        Assert.True(options.SizeMatches(1920, 1080));
        window.Close();

        var existing = new Options();
        existing.Apply(ChatFixture.Chat, 1280, 720);
        var editor = new Calibration(1280, 720, existing);
        var root = (Grid)editor.Content;
        using var sample = ChatFixture.Screen();
        root.Background = new ImageBrush(BitmapSource.Create(sample.Width, sample.Height, 96, 96, PixelFormats.Bgr32,
            null, sample.GetPixels(), sample.ByteCount, sample.RowBytes));
        foreach (var (width, height) in new[] { (1280, 720), (1024, 576), (853, 480), (640, 360) })
        {
            RenderPanel(root, width, height, "ChatSelection");
            Assert.Equal(ChatFixture.Chat, editor.Selection);
            Assert.True(editor.ApplyButton.IsEnabled);
            Assert.Equal(VerticalAlignment.Top, editor.Tools.VerticalAlignment);
            Assert.Equal((0, 0), editor.Pixel(new(-5, -2)));
            Assert.Equal((640, 360), editor.Pixel(new(width / 2d, height / 2d)));
            Assert.Equal((1280, 720), editor.Pixel(new(width + 2, height + 5)));
            Assert.Equal((32, 500), editor.Pixel(editor.Opening.Rect.TopLeft));
            Assert.Equal((492, 666), editor.Pixel(editor.Opening.Rect.BottomRight));
            Assert.True(editor.Tools.ActualWidth <= width);
        }
        editor.Close();
        var other = new Calibration(1920, 1080, existing);
        Assert.Equal(Options.ChatPreset(1920, 1080), other.Selection);
        Assert.Equal(ChatFixture.Chat, existing.Chat);
        other.Close();

        // Exercise the actual borderless HWND with invisible synthetic controls and local routed keys.
        foreach (bool confirm in new[] { false, true })
        {
            var modal = new Calibration(1280, 720, existing) { ShowActivated = false, Opacity = 0 };
            (Point Start, Point End) actual = default;
            modal.Loaded += (_, _) =>
            {
                actual = (modal.Surface.PointToScreen(new()), modal.Surface.PointToScreen(
                    new(modal.Surface.ActualWidth, modal.Surface.ActualHeight)));
                void Press(Key key) => modal.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(modal), Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                Press(Key.Right);
                if (confirm) Click(modal.ApplyButton);
                else Press(Key.Escape);
            };
            int x = confirm ? 10 : -100;
            Assert.Equal(confirm, modal.ShowAt(x, 20));
            Assert.Equal(new Point(x, 20), actual.Start);
            Assert.Equal(new Point(x + 1280, 740), actual.End);
            Assert.Equal(33, modal.Selection.X);
            Assert.Equal(ChatFixture.Chat, existing.Chat);
        }
    }

    static void CheckPromptEditor(LogWriter writer)
    {
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        bool fail = false;
        var settings = new Options();
        Options? saved = null;
        var window = new MainWindow(settings, value =>
        {
            if (fail) throw new IOException("private failure");
            saved = value with { };
        }, new MemoryVault(), () => [], new(writer));
        var root = (FrameworkElement)window.Content;
        window.NavSettings.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        Assert.Equal(Lexicon.DefaultEnglishPrompt, window.PromptInput.Text.ReplaceLineEndings("\n"));
        Assert.Contains("默认", window.PromptStatus.Text);
        Assert.True(window.PromptInput.IsReadOnly);
        Assert.Equal(Visibility.Collapsed, window.SavePromptButton.Visibility);
        Assert.Equal(Visibility.Collapsed, window.ResetPromptButton.Visibility);
        foreach (var (width, height) in new[] { (778, 535), (906, 673), (1040, 695) })
        {
            RenderPanel(root, width, height, "SettingsTop");
            double offset = window.PromptCard.TranslatePoint(new Point(), window.SettingsPanel).Y;
            window.Scroller.ScrollToVerticalOffset(offset);
            RenderPanel(root, width, height, "PromptActive");
            var area = window.PromptInput;
            Rect Bounds(FrameworkElement el) => new(el.TranslatePoint(new Point(), root), el.RenderSize);
            var before = Bounds(area);
            var card = Bounds(window.PromptCard);
            Assert.True(area.IsReadOnly);
            Assert.True(area.ActualHeight >= 9 * 18 && area.ActualWidth > 360);
            Click(window.EditPrompt);
            RenderPanel(root, width, height, "PromptEditor");
            Assert.False(area.IsReadOnly);
            Assert.Equal(before, Bounds(area));
            Assert.Equal(card, Bounds(window.PromptCard));
            Assert.Equal(Visibility.Visible, window.SavePromptButton.Visibility);
            Assert.Equal(Visibility.Visible, window.ResetPromptButton.Visibility);
            Assert.Contains("腾讯云", window.PromptHint.Text);
            Assert.Equal(Lexicon.DefaultEnglishPrompt, window.PromptInput.Text.ReplaceLineEndings("\n"));
            Assert.False(window.SavePromptButton.IsEnabled);
            Assert.True(Bounds(window.SavePromptButton).Right < width);
            Assert.True(Bounds(window.ResetPromptButton).Left > before.Left + 130);
            area.Clear();
            root.UpdateLayout();
            Assert.Equal(before, Bounds(area));
            Click(window.EditPrompt);
            root.UpdateLayout();
            Assert.True(area.IsReadOnly);
            Assert.Equal(before, Bounds(area));
            Assert.Equal(Lexicon.DefaultEnglishPrompt, area.Text.ReplaceLineEndings("\n"));
            window.Scroller.ScrollToTop();
        }
        Click(window.EditPrompt);
        window.PromptInput.Text = "   ";
        Assert.False(window.SavePromptButton.IsEnabled);
        window.PromptInput.Text = string.Join("\n", Enumerable.Repeat("draft", 60));
        root.UpdateLayout();
        Assert.True(window.PromptInput.ExtentHeight > window.PromptInput.ViewportHeight);
        window.PromptInput.ScrollToEnd();
        root.UpdateLayout();
        Assert.True(window.PromptInput.VerticalOffset > 0);
        window.PromptInput.Text = new string('x', Lexicon.MaxEnglishPromptLength + 1);
        Assert.False(window.SavePromptButton.IsEnabled);
        const string draft = "private draft\n翻译成简短的一行英文";
        window.PromptInput.Text = draft;
        Assert.True(window.SavePromptButton.IsEnabled);
        Assert.Null(settings.EnglishPrompt);
        window.TranslationCard.Model.Text = "hy-mt3-plus";
        window.TranslationCard.KeyInput.Password = "test";
        Click(window.TranslationCard.Save);
        Assert.Null(saved!.EnglishPrompt);
        fail = true;
        Click(window.SavePromptButton);
        Assert.Null(settings.EnglishPrompt);
        Assert.Equal(draft, window.PromptInput.Text.ReplaceLineEndings("\n"));
        Assert.False(window.PromptInput.IsReadOnly);
        Assert.Contains("失败", window.PromptStatus.Text);
        fail = false;
        Click(window.SavePromptButton);
        Assert.Equal(draft, saved.EnglishPrompt);
        Assert.Equal(draft, window.PromptInput.Text.ReplaceLineEndings("\n"));
        Assert.Contains("自定义", window.PromptStatus.Text);
        Assert.True(window.PromptInput.IsReadOnly);
        Assert.Equal(Visibility.Collapsed, window.SavePromptButton.Visibility);
        Assert.Equal(Visibility.Collapsed, window.ResetPromptButton.Visibility);
        window.Close();

        var reopened = new MainWindow(saved, value => saved = value with { }, new MemoryVault(), () => []);
        reopened.NavSettings.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        Assert.Equal(draft, reopened.PromptInput.Text.ReplaceLineEndings("\n"));
        Click(reopened.EditPrompt);
        Assert.False(reopened.PromptInput.CanUndo);
        Click(reopened.ResetPromptButton);
        Assert.Equal(draft, saved.EnglishPrompt);
        Assert.Equal(Lexicon.DefaultEnglishPrompt, reopened.PromptInput.Text.ReplaceLineEndings("\n"));
        Click(reopened.EditPrompt);
        Assert.Equal(draft, saved.EnglishPrompt);
        Click(reopened.EditPrompt);
        Assert.False(reopened.PromptInput.CanUndo);
        Assert.Equal(draft, reopened.PromptInput.Text.ReplaceLineEndings("\n"));
        Click(reopened.ResetPromptButton);
        Click(reopened.SavePromptButton);
        Assert.Null(saved.EnglishPrompt);
        Assert.Equal(Lexicon.DefaultEnglishPrompt, reopened.PromptInput.Text.ReplaceLineEndings("\n"));
        Assert.Equal("hy-mt3-plus", saved.Services!.Translation.Model);
        Click(reopened.EditPrompt);
        reopened.PromptInput.Text = draft;
        Click(reopened.SavePromptButton);
        reopened.TranslationCard.Vendor.SelectedItem = "DeepSeek";
        reopened.TranslationCard.KeyInput.Password = "test";
        Click(reopened.TranslationCard.Save);
        Assert.Equal("deepseek", saved.Services!.Translation.Provider);
        Assert.Equal(draft, saved.EnglishPrompt);
        Click(reopened.EditPrompt);
        Assert.Contains("DeepSeek", reopened.PromptHint.Text);
        Assert.Equal(draft, reopened.PromptInput.Text.ReplaceLineEndings("\n"));
        Assert.DoesNotContain(writer.Recent(), entry => entry.ToString().Contains("private"));
        reopened.Close();
    }

    static void CheckCloudPanels(LogWriter writer)
    {
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var calls = new List<bool>();
        var options = new Options();
        var vault = new MemoryVault();
        var window = new MainWindow(options, _ => { }, vault, () => [], new(writer));
        var root = (FrameworkElement)window.Content;
        var mt = window.TranslationCard;
        var asr = window.SpeechCard;
        mt.Probe = asr.Probe = (service, _) =>
        {
            calls.Add(service.Voice);
            return Task.FromResult((service.Voice ? "Hello, welcome to the team." : "中路两个，B 点一个", 321L));
        };
        window.NavModels.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        RenderPanel(root, 1040, 695, "ModelFresh");
        mt.KeyInput.Password = "private";
        Click(asr.Test);
        Assert.Empty(calls);
        Assert.Contains("密钥", asr.Result.Text);
        Click(mt.Test);
        Assert.Contains("321 ms", mt.Result.Text);
        Assert.Contains("未保存", mt.Result.Text);
        Click(mt.Save);
        Assert.Empty(mt.KeyInput.Password);
        Assert.Equal(Visibility.Visible, asr.Copy.Visibility);
        Click(asr.Copy);
        Click(asr.Save);
        Assert.NotEqual(options.Services!.Translation.Credential, options.Services.Speech.Credential);
        Click(asr.Test);
        Assert.Equal(new[] { false, true }, calls);
        Assert.Contains("Hello", asr.Result.Text);
        Click(mt.Test);
        mt.Model.SelectedIndex = 1;
        Assert.Equal(Visibility.Collapsed, mt.Result.Visibility);
        Assert.Equal(Visibility.Visible, asr.Result.Visibility);
        Click(mt.Save);
        Assert.Equal("hy-mt3-plus", window.HomeTranslationModel.Text);
        RenderPanel(root, 1040, 695, "ModelUpgrade");

        var slow = new TaskCompletionSource<(string, long)>();
        CancellationToken old = default;
        mt.Probe = (_, token) => { old = token; return slow.Task; };
        Click(mt.Test);
        mt.Vendor.SelectedIndex = 1;
        Assert.True(old.IsCancellationRequested);
        slow.SetResult(("private stale result", 50));
        Assert.DoesNotContain("stale", mt.Result.Text);
        Assert.Equal("deepseek-flash", mt.Model.Text);
        Assert.Equal(Visibility.Visible, mt.KeyInput.Visibility);
        Click(mt.Test);
        Assert.Contains("密钥", mt.Result.Text);
        mt.KeyInput.Password = "private-second";
        var late = new TaskCompletionSource<string[]>();
        mt.ListModels = (_, token) => { old = token; return late.Task; };
        Click(mt.Fetch);
        mt.Address.Text = "https://example.invalid/gateway";
        Assert.Empty(mt.KeyInput.Password);
        Assert.True(old.IsCancellationRequested);
        late.SetResult(["wrong-provider-model"]);
        Assert.DoesNotContain("wrong-provider-model", mt.Model.Items.Cast<string>());
        Assert.Equal("获取模型", mt.Fetch.Content);
        mt.KeyInput.Password = "private-third";
        mt.ListModels = (_, _) => Task.FromException<string[]>(new InvalidOperationException("private failure"));
        Click(mt.Fetch);
        Assert.Contains("手动填写", mt.Result.Text);
        Assert.DoesNotContain("private", mt.Result.Text);
        mt.ListModels = (_, _) => Task.FromResult(new[] { "third-party-model" });
        Click(mt.Fetch);
        Assert.Equal("third-party-model", Assert.Single(mt.Model.Items.Cast<string>()));
        Assert.Contains("未保存", mt.Result.Text);
        Assert.True(mt.Vendor.TabIndex < mt.Model.TabIndex && mt.Model.TabIndex < mt.KeyInput.TabIndex &&
            mt.KeyInput.TabIndex < mt.Test.TabIndex && mt.Test.TabIndex < mt.Save.TabIndex);
        Assert.Equal("deepseek-flash", mt.Model.Text);
        mt.Model.IsDropDownOpen = false;
        mt.Model.Text = "third-party-model";
        Click(mt.More);
        RenderPanel(root, 778, 535, "ModelAdvanced");
        Assert.True(mt.Address.ActualWidth > 230);
        Assert.True(mt.Protocol.ActualWidth > 160);
        Assert.True(mt.Save.TranslatePoint(new Point(mt.Save.ActualWidth, 0), root).X <= 778);
        Click(mt.Save);
        Assert.Equal("third-party-model", options.Services.Translation.Model);
        Assert.Equal("third-party-model", window.HomeTranslationModel.Text);
        window.TalkButton.SelectedIndex = 0;
        Assert.Equal("third-party-model", options.Services.Translation.Model);

        asr.Vendor.SelectedIndex = asr.Vendor.Items.Count - 1;
        Assert.Equal(Visibility.Visible, asr.Advanced.Visibility);
        asr.Address.Text = "https://example.invalid/v1/transcribe";
        asr.Model.Text = "demo-asr";
        asr.KeyInput.Password = "private-audio";
        asr.ModelsPath.Text = "/v1/models";
        Assert.Empty(asr.KeyInput.Password);
        asr.KeyInput.Password = "private-audio";
        window.NavHome.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        Assert.Equal(Visibility.Visible, window.DiscardPanel.Visibility);
        Assert.True(window.NavModels.IsChecked);
        Click(asr.Undo);
        Assert.Equal(Visibility.Collapsed, window.DiscardPanel.Visibility);
        window.NavHome.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        Assert.Empty(asr.KeyInput.Password);
        Assert.True(window.NavHome.IsChecked);
        Assert.DoesNotContain(writer.Recent(), entry => entry.ToString().Contains("third-party-model")
            || entry.ToString().Contains("Hello") || entry.ToString().Contains("private"));
        window.Close();
    }

    static void CheckIdleCaptions(MainWindow window, Overlay overlay)
    {
        // Keep the WPF dispatcher running so delayed animations and timers can fire.
        string[] Captions() => new[] { window.Preview, overlay.Board }
            .SelectMany(board => CaptionLines((DockPanel)board.Child))
            .SelectMany(line => line.Children.OfType<StackPanel>())
            .SelectMany(pair => pair.Children.OfType<TextBlock>()).Select(text => text.Text).ToArray();
        var before = Captions();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        timer.Tick += (_, _) => frame.Continue = false;
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        CheckVisibleCaptions(window, overlay, 3);
        Assert.NotEmpty(before);
        Assert.Equal(before, Captions());
    }

    static void CheckLogs(MainWindow window, LogWriter writer)
    {
        var panel = window.Logs;
        writer.NewSession().Warn("message.dropped", "msg=1 source=Chat scan=1 reason=queue_full");
        var log = writer.NewSession();
        log.Info("session.start", "text=True voice=False cloud=True");
        log.Info("ocr.scan", "scan=1 ms=103 lines=3 parsed=2 eligible=2 repeated=0 new=2 align=initial view=0 skip=0 broadcast=0 invalid=0");
        log.Info("message.ready", "msg=1 source=Chat scan=1 route=lexicon queueMs=0 totalMs=1");
        log.Info("caption.render", "msg=1 source=Chat slot=0 latencyMs=116 overlay=True");
        log.Error("message.failed", new HubException("private response", 429), "msg=10 source=Chat scan=5 stage=translation totalMs=123");
        panel.Refresh();
        panel.Query.Text = "msg=1";
        Assert.Equal(3, panel.Events.Items.Count);
        panel.Latest.IsChecked = true;
        panel.Latest.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.Equal(2, panel.Events.Items.Count);
        string copy = panel.CopyText();
        Assert.Contains($"run={writer.Run} session=2 event=message.ready", copy);
        Assert.True(copy.IndexOf("message.ready", StringComparison.Ordinal) < copy.IndexOf("caption.render", StringComparison.Ordinal));
        Assert.DoesNotContain("msg=10", copy);
        panel.Issues.IsChecked = true;
        panel.Issues.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.Empty(panel.Events.Items);
        Assert.False(panel.Copy.IsEnabled);
        panel.Query.Text = "source=Chat http=429";
        Assert.Single(panel.Events.Items.Cast<LogEntry>());
        Assert.DoesNotContain("private", panel.CopyText());
        panel.Query.Text = "private search";
        Assert.Empty(panel.CopyText());
        panel.Issues.IsChecked = panel.Latest.IsChecked = false;
        panel.Query.Clear();
        panel.Detail.IsChecked = true;
        panel.Detail.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.True(log.Detailed);
        panel.Mark.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        panel.Refresh();
        Assert.StartsWith("log.marker", ((LogEntry)panel.Events.Items[0]).Code);
        Assert.Contains("event=log.marker number=1", panel.CopyText());
    }

    static void CheckWaiting(CaptionBoard board)
    {
        Assert.Equal(Visibility.Visible, board.Visibility);
        Assert.InRange(board.ActualHeight, 127, 129);
        Assert.Equal(new Thickness(1), board.BorderThickness);
        Assert.Empty(Assert.IsType<DockPanel>(board.Child).Children);
    }

    static Grid[] CaptionLines(Panel content) =>
        Assert.Single(content.Children.OfType<StackPanel>()).Children.OfType<Grid>().ToArray();

    static void CheckVisibleCaptions(MainWindow window, Overlay overlay, int count)
    {
        Assert.True(overlay.IsVisible);
        foreach (var board in new[] { window.Preview, overlay.Board })
        {
            var content = Assert.IsType<DockPanel>(board.Child);
            // A delayed animation is already attached while the text is still fully opaque.
            Assert.False(board.HasAnimatedProperties);
            Assert.False(content.HasAnimatedProperties);
            Assert.Equal(Visibility.Visible, board.Visibility);
            Assert.Equal(Visibility.Visible, content.Visibility);
            Assert.Equal(1, board.Opacity);
            Assert.Equal(1, content.Opacity);
            Assert.Equal(count, CaptionLines(content).Length);
        }
    }

    static void WaitUntilStopped(MainWindow window)
    {
        if (!window.StartButton.IsEnabled)
        {
            var frame = new DispatcherFrame();
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            timeout.Tick += (_, _) => frame.Continue = false;
            void Changed(object sender, DependencyPropertyChangedEventArgs args) => frame.Continue = false;
            window.StartButton.IsEnabledChanged += Changed;
            timeout.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { timeout.Stop(); window.StartButton.IsEnabledChanged -= Changed; }
        }
        Assert.Equal("开始翻译", window.StartButton.Content);
        Assert.True(window.TalkButton.IsEnabled);
        Assert.True(window.DictationButton.IsEnabled);
        Assert.Empty(Application.Current.Windows.OfType<Overlay>());
    }

    static void StopSession(MainWindow window)
    {
        Assert.Equal("暂停翻译", window.StartButton.Content);
        window.StartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitUntilStopped(window);
    }

    static void CheckShortcutConflicts()
    {
        // Long saved labels and multiple warnings must fit at minimum window width.
        var options = new Options
        {
            PauseKey = 0x100 | 'W', LockKey = 0x14, HistoryKey = 0x14,
            PushToTalk = 0x14, DictationKey = 0x14, DictationEnabled = true
        };
        var window = new MainWindow(options, _ => { }, new MemoryVault(), () => []);
        window.AttachPauseShortcut(new((_, _, _) => false, _ => { }, () => { }));
        var root = (FrameworkElement)window.Content;
        RenderPanel(root, 778, 535, "ShortcutWarning");
        Assert.True(window.PauseWarning.TranslatePoint(new Point(window.PauseWarning.ActualWidth, 0), window.StartButton).X < 0);
        window.PauseWarning.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        RenderPanel(root, 778, 535, "ShortcutConflicts");
        Assert.InRange(window.PauseButton.ActualWidth, 112, 150);
        Assert.True(window.HistoryToggle.TranslatePoint(new Point(window.HistoryToggle.ActualWidth, 0), window.DictationLabel).X <= -16);
        foreach (var hint in new[] { window.PauseHint, window.LockKeyHint, window.HistoryHint, window.DictationKeyHint })
        {
            Assert.Equal(Visibility.Visible, hint.Visibility);
            Assert.InRange(hint.ActualHeight, 12, 24);
            Assert.True(hint.TranslatePoint(new Point(0, hint.ActualHeight), window.ChatCard).Y < 0);
        }
        window.Close();
    }

    static void CheckGlobalShortcut(MainWindow window, Options settings, Func<int> saved)
    {
        int id = 0, registered = 0, modifiers = 0;
        var binding = new PauseShortcut((next, flags, code) =>
        {
            if (code == 0x78) return false;
            (id, registered, modifiers) = (next, code, flags);
            return true;
        }, _ => registered = 0, window.ToggleTranslation);
        window.AttachPauseShortcut(binding);
        Assert.Equal(0x72, registered);
        Assert.Equal(0x4000, modifiers); // MOD_NOREPEAT
        Assert.Equal("开始翻译", window.StartButton.Content);
        int stale = id;
        bool Send(int keyId)
        {
            bool handled = false;
            binding.Receive(0, 0x312, keyId, 0, ref handled);
            return handled;
        }
        void Bind(int key) => window.PauseButton.SelectedItem = PauseShortcut.Choices.Single(k => k.Code == key);
        Bind(0);
        Assert.Equal(0, registered);
        Assert.Null(window.StartButton.ToolTip);
        Assert.False(Send(stale));
        Assert.Equal(0, settings.PauseKey);
        Assert.Equal(0, saved());
        foreach (int conflict in new[] { Options.DefaultHistoryKey, Options.DefaultLockKey, 0x100 | 'V' })
        {
            Bind(conflict);
            Assert.Equal(0, registered);
            Assert.Contains("冲突", window.PauseHint.Text);
        }
        Bind(0x78);
        Assert.Contains("占用", window.PauseHint.Text);
        Assert.Equal(Visibility.Visible, window.PauseWarning.Visibility);
        Assert.Null(window.StartButton.ToolTip);
        window.PauseWarning.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.UpdateLayout();
        Assert.True(window.NavSettings.IsChecked);
        Assert.Equal(Visibility.Collapsed, window.PauseWarning.Visibility);
        Assert.True(window.PauseHint.IsVisible);
        Bind(0x100 | 'W');
        window.UpdateLayout();
        Assert.Equal(Visibility.Collapsed, window.PauseHint.Visibility);
        Assert.InRange(window.PauseButton.ActualWidth, 112, 150);
        Assert.Contains("Ctrl+Shift+W", Assert.IsType<string>(window.StartButton.ToolTip));
        Assert.Equal(0x4006, modifiers);
        Bind(0x77);
        Assert.Equal(0x77, registered);
        Assert.Equal(0x77, saved());
        Assert.Empty(window.PauseHint.Text);
        window.NavHome.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        Assert.Equal(Visibility.Collapsed, window.PauseWarning.Visibility);
        Assert.False(Send(stale));
        window.Close();
        Assert.False(window.IsVisible);
        Assert.True(Send(id));
        Assert.False(window.IsVisible);
        Assert.Equal("暂停翻译", window.StartButton.Content);
        Assert.Single(Application.Current.Windows.OfType<Overlay>()).Opacity = 0;
        Assert.True(Send(id));
        WaitUntilStopped(window);
        Assert.False(window.IsVisible);
        window.RestoreFromTray();
        Bind(Options.DefaultPauseKey);
    }

    static void CheckSupport(string folder)
    {
        static void RenderCodes(FrameworkElement panel, string name)
        {
            panel.Measure(new Size(728, double.PositiveInfinity));
            int height = (int)Math.Ceiling(panel.DesiredSize.Height);
            Assert.InRange(height, 350, 395);
            RenderPanel(panel, 728, height, name);
            RenderAtDpi(panel, 728, height, name);
        }

        static void RenderAtDpi(FrameworkElement panel, int logicalWidth, int height, string name)
        {
            if (Environment.GetEnvironmentVariable("WAYU_UI_TEST_DIR") is not { Length: > 0 } output) return;
            foreach (int dpi in new[] { 120, 144, 192 })
            {
                int width = logicalWidth * dpi / 96;
                var image = new RenderTargetBitmap(width, (int)Math.Ceiling(height * dpi / 96d), dpi, dpi, PixelFormats.Pbgra32);
                image.Render(panel);
                SaveRender(image, Path.Combine(output, $"{name}-{width}.png"));
            }
        }

        string? copied = null;
        var files = new SupportFiles(folder, value => copied = value);
        var dialog = new SupportWindow(files, files.ReadGroup());
        Assert.False(dialog.CopyGroup.IsEnabled);
        Assert.Null(dialog.QQ.Content);
        Assert.Null(dialog.WeChat.Content);
        Assert.Null(dialog.Alipay.Content);
        RenderPanel((FrameworkElement)dialog.Content, 728, 372, "SupportEmpty");
        dialog.Close();
        File.WriteAllText(Path.Combine(folder, "qq-group.txt"), "invalid");
        var codes = Directory.CreateDirectory(Path.Combine(folder, "codes")).FullName;
        File.WriteAllText(Path.Combine(codes, "qq.png"), "invalid");
        dialog = new SupportWindow(files, files.ReadGroup());
        Assert.Null(dialog.QQ.Content);
        Assert.False(dialog.CopyGroup.IsEnabled);
        dialog.Close();
        var sample = new string('1', 8);
        File.WriteAllText(Path.Combine(folder, "qq-group.txt"), sample);
        var rectangular = new PngBitmapEncoder();
        rectangular.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 2, 96, 96, PixelFormats.Bgr32, null, new byte[8], 4)));
        using (var file = File.Create(Path.Combine(codes, "qq.png"))) rectangular.Save(file);
        Assert.Null(files.ReadCode("qq"));
        // A plain pixel tests local image loading without adding payment or contact data.
        foreach (var name in new[] { "wechat.png", "alipay.png", "qq.png" })
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr32, null, new byte[4], 4)));
            using var file = File.Create(Path.Combine(codes, name));
            encoder.Save(file);
        }
        dialog = new SupportWindow(files, files.ReadGroup());
        Assert.True(dialog.CopyGroup.IsEnabled);
        foreach (var code in new[] { dialog.QQ, dialog.WeChat, dialog.Alipay })
            Assert.True(Assert.IsAssignableFrom<BitmapSource>(code.Content).IsFrozen);
        dialog.CopyGroup.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(sample, copied);
        dialog.Close();

        var assets = new SupportFiles(Path.Combine(AppContext.BaseDirectory, "support"), value => copied = value);
        foreach (var (name, side) in new[] { ("wechat", 638), ("alipay", 812), ("qq", 958) })
        {
            var code = Assert.IsAssignableFrom<BitmapSource>(assets.ReadCode(name));
            Assert.Equal((side, side), (code.PixelWidth, code.PixelHeight));
        }
        string? number = assets.ReadGroup();
        Assert.NotNull(number);
        Assert.Equal(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "support", "qq-group.txt")).Trim(), number);
        dialog = new SupportWindow(assets, number);
        var panel = (FrameworkElement)dialog.Content;
        RenderCodes(panel, "Support");
        Assert.Equal("感谢你的支持！", dialog.Thanks.Text);
        Assert.Contains(number, dialog.GroupLabel.Text);
        Assert.Equal(Visibility.Visible, dialog.Cards.Visibility);
        foreach (var button in new[] { dialog.WeChat, dialog.Alipay, dialog.QQ })
        {
            var code = Assert.IsAssignableFrom<BitmapSource>(button.Content);
            Assert.True(code.IsFrozen);
            Assert.InRange(button.ActualWidth, 180, 192);
            Assert.Equal(button.ActualWidth, button.ActualHeight);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Visible, dialog.Zoom.Visibility);
            Assert.Same(code, dialog.ZoomCode.Content);
            RenderCodes(panel, "Zoom" + button.Name);
            dialog.BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Collapsed, dialog.Zoom.Visibility);
            Assert.Equal(Visibility.Visible, dialog.Cards.Visibility);
        }
        dialog.CopyGroup.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(number, copied);
        dialog.Close();

        var options = JsonSerializer.Deserialize<Options>("{}")!;
        string saved = "";
        var sidebar = new MainWindow(options, o => saved = JsonSerializer.Serialize(o), new MemoryVault(), () => [], supportFiles: assets);
        Assert.Empty(Application.Current.Windows.OfType<SupportWindow>());
        Assert.Equal(Visibility.Visible, sidebar.SidebarGroup.Visibility);
        Assert.Equal(number, sidebar.SidebarNumber.Content);
        foreach (var code in new[] { sidebar.SidebarWeChat, sidebar.SidebarAlipay })
            Assert.True(Assert.IsAssignableFrom<BitmapSource>(code.Content).IsFrozen);
        RenderPanel((FrameworkElement)sidebar.Content, 1040, 695, "Sidebar");
        RenderAtDpi((FrameworkElement)sidebar.Content, 1040, 695, "Sidebar");
        copied = null;
        sidebar.CopySidebarGroup.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(number, copied);
        sidebar.FoldSupport.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(options.SupportCollapsed);
        Assert.Equal(Visibility.Collapsed, sidebar.SidebarGroup.Visibility);
        Assert.Null(sidebar.SidebarWeChat.Content);
        Assert.Null(sidebar.SidebarAlipay.Content);
        Assert.Equal(Visibility.Visible, sidebar.SupportButton.Visibility);
        RenderPanel((FrameworkElement)sidebar.Content, 778, 535, "SupportFolded");
        sidebar.Close();
        var restored = new MainWindow(JsonSerializer.Deserialize<Options>(saved)!, o => saved = JsonSerializer.Serialize(o),
            new MemoryVault(), () => [], supportFiles: assets);
        Assert.Equal(Visibility.Collapsed, restored.SidebarGroup.Visibility);
        restored.FoldSupport.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(JsonSerializer.Deserialize<Options>(saved)!.SupportCollapsed);
        Assert.Equal(Visibility.Visible, restored.SidebarGroup.Visibility);
        Assert.NotNull(restored.SidebarWeChat.Content);
        Assert.NotNull(restored.SidebarAlipay.Content);
        restored.Close();

        var failed = new MainWindow(new(), _ => throw new IOException(), new MemoryVault(), () => [],
            supportFiles: new SupportFiles(folder, _ => throw new InvalidOperationException()));
        failed.FoldSupport.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Visibility.Visible, failed.SidebarGroup.Visibility);
        failed.CopySidebarGroup.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Contains("失败", failed.Feedback.Text);
        failed.Close();
    }

    static void CheckLockShortcut(MainWindow window, Options options, Action<int> press)
    {
        const int f1 = 0x70, f2 = 0x71;
        void Bind(int key) => window.LockButton.SelectedItem = window.LockButton.Items.Cast<TalkKey>().Single(k => k.Code == key);
        void Click(CheckBox toggle)
        {
            toggle.IsChecked = !toggle.IsChecked;
            toggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        }
        Assert.Equal("F2", Assert.IsType<TalkKey>(window.LockButton.SelectedItem).Label);
        press(f2);
        Assert.True(options.Locked);
        window.ToggleTranslation();
        var overlay = Assert.Single(Application.Current.Windows.OfType<Overlay>());
        overlay.Opacity = 0;
        void Check(bool locked)
        {
            Assert.Equal(locked, options.Locked);
            Assert.Equal(locked, window.LockToggle.IsChecked);
            Assert.Equal(locked, overlay.Locked);
            Assert.Equal(!locked, overlay.IsHitTestVisible);
            Assert.Equal(locked, overlay.Board.BorderBrush.Opacity < 1);
        }

        press(f2); // Already held when the overlay appeared.
        Check(true);
        press(0);
        press(f2);
        Check(false);
        press(f2);
        press(f2);
        press(0);
        Check(false);
        Click(window.LockToggle);
        Check(true);

        Bind(f1);
        Assert.Contains("回看键冲突", window.LockKeyHint.Text);
        press(f1);
        Check(true);
        Assert.Contains("松开收起", window.PreviewHint.Text);
        Click(window.HistoryToggle);
        Assert.Empty(window.LockKeyHint.Text);
        Check(true);
        press(0);
        press(f1);
        Check(false); // Position locking works independently of history.
        press(0);
        Click(window.HistoryToggle);
        Bind(0);
        Assert.Equal(0, options.LockKey);
        press(f2);
        Check(false);
        press('H');
        Bind('H');
        press('H');
        Check(false);
        press(0);
        press('H');
        Check(true);
        press(0);
        Bind(f2);
        window.TalkButton.SelectedItem = TalkKey.Choices.Single(k => k.Code == f2);
        Assert.Contains("录音键冲突", window.LockKeyHint.Text);
        press(f2);
        Check(true);
        press(0);
        window.TalkButton.SelectedIndex = 0;
        Assert.Empty(window.LockKeyHint.Text);
        StopSession(window);
        Assert.Empty(Application.Current.Windows.OfType<Overlay>());
    }

    static void CheckHistory(MainWindow window, Options options, Action<int> press)
    {
        const int f1 = 0x70, f8 = 0x77, f9 = 0x78;
        Assert.Equal(f1, options.HistoryKey);
        Assert.Contains("按住 F1 回看", window.PreviewHint.Text);
        Assert.Equal("按住回看最近 8 条字幕，默认 F1", window.HistoryButton.ToolTip);
        window.ToggleTranslation();
        window.DisplayMessage(new(1, 1, Source.Chat, "队友", "wait", "等等"));
        var overlay = Assert.Single(Application.Current.Windows.OfType<Overlay>());
        overlay.Opacity = 0;
        var content = (DockPanel)overlay.Board.Child;
        double Bottom() => overlay.PointToScreen(new Point(0, overlay.ActualHeight)).Y;
        double PreviewBottom() => window.Preview.PointToScreen(new Point(0, window.Preview.ActualHeight)).Y;
        void Count(int count) => CheckVisibleCaptions(window, overlay, count);
        press(f1);
        Count(1);
        press(0);
        for (int id = 2; id <= 10; id++)
            window.DisplayMessage(new(id, id, id % 2 == 0 ? Source.Chat : Source.Voice,
                id % 3 == 0 ? "我" : "队友", "wait", $"等一下 {id}"));
        overlay.UpdateLayout();
        Count(3);
        overlay.Top = SystemParameters.WorkArea.Bottom - overlay.ActualHeight - 40;
        var original = overlay.RestoreBounds;
        double bottom = Bottom();
        press(f8);
        Count(3);
        press(f9);
        Count(3);
        double previewBottom = PreviewBottom();
        double previewHeight = window.Preview.ActualHeight;
        press(f1);
        Count(8);
        Assert.True(overlay.Top < original.Top);
        Assert.Equal(bottom, Bottom());
        Assert.Equal(previewBottom, PreviewBottom());
        Assert.True(window.Preview.ActualHeight > previewHeight);
        Assert.Equal(0, window.PreviewScroll.ScrollableHeight);
        Assert.Equal(original.Width, overlay.RestoreBounds.Width);
        Assert.True(overlay.Locked);
        var oldest = CaptionLines(content)[0];
        var first = (StackPanel)oldest.Children[^1];
        Assert.Equal("等一下 3", Assert.IsType<TextBlock>(first.Children[0]).Text);
        press(f1);
        Assert.Same(oldest, CaptionLines(content)[0]);
        window.OpacitySlider.Value = 35;
        Assert.Equal(original.Top, options.Top!.Value, 3);
        window.OpacitySlider.Value = 30;
        RenderPanel((FrameworkElement)window.Content, 1040, 695, "History");
        press(0);
        Count(3);
        Assert.Equal(original, overlay.RestoreBounds);

        window.HistoryButton.SelectedItem = window.HistoryButton.Items.Cast<TalkKey>().Single(k => k.Code == f9);
        Assert.Equal(f9, options.HistoryKey);
        window.TalkButton.SelectedItem = TalkKey.Choices.Single(k => k.Code == f9);
        Assert.Contains("冲突", window.HistoryHint.Text);
        press(f9);
        Count(3);
        window.TalkButton.SelectedIndex = 0;
        press(f9);
        Count(8);
        Assert.Equal(7, window.DisplayMessage(new(11, 11, Source.Chat, "我", "Wait for me",
            "等大家都到了以后再一起走，先别着急，注意身后的动静。")));
        window.FontSlider.Value = 24;
        Assert.Equal(bottom, Bottom());
        Count(8);
        window.FontSlider.Value = 18;
        press(0);
        Count(3);
        Assert.Equal(bottom, Bottom());

        overlay.Top = SystemParameters.WorkArea.Top + 64;
        bottom = Bottom();
        press(f9);
        Count(8);
        Assert.True(overlay.Top >= 0);
        Assert.Equal(bottom, Bottom());
        window.HistoryToggle.IsChecked = false;
        window.HistoryToggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.False(window.HistoryButton.IsEnabled);
        Assert.False(options.HistoryEnabled);
        Assert.Equal(f9, options.HistoryKey);
        Assert.DoesNotContain("F9", window.PreviewHint.Text);
        Count(3);
        press(f9);
        Count(3);
        press(0);
        window.HistoryToggle.IsChecked = true;
        window.HistoryToggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.True(window.HistoryButton.IsEnabled);
        Assert.Contains("F9", window.PreviewHint.Text);
        press(f9);
        Count(8);
        window.HistoryButton.SelectedItem = window.HistoryButton.Items.Cast<TalkKey>().Single(k => k.Code == 'G');
        Count(3);
        press(f1);
        Count(3);
        press('G');
        Count(8);
        press(0);
        Count(3);
        window.HistoryButton.SelectedItem = window.HistoryButton.Items.Cast<TalkKey>().Single(k => k.Code == f8);
        press(f8);
        Count(8);
        press(0);
        window.HistoryButton.SelectedItem = window.HistoryButton.Items.Cast<TalkKey>().Single(k => k.Code == f1);
        overlay.Top = SystemParameters.WorkArea.Top;
        bottom = Bottom();
        press(f1);
        for (int id = 12; id <= 19; id++)
            window.DisplayMessage(new(id, id, Source.Voice, "队友", "wait", "等大家都到了以后再一起走，先别着急，等我一下。"));
        press(0);
        Count(3);
        Assert.Equal(bottom, Bottom());
        Assert.True(overlay.Top >= 0);
        overlay.Top = SystemParameters.WorkArea.Top + 64;
        window.FontSlider.Value = 19;
        window.FontSlider.Value = 18;
        overlay.UpdateLayout();
        var before = overlay.RestoreBounds;
        bottom = Bottom();
        for (int i = 0; i < 5; i++)
        {
            press(f1);
            Assert.InRange(overlay.Top, 0, before.Top);
            Assert.Equal(bottom, Bottom());
            Assert.True(CaptionLines(content)[0].TranslatePoint(new Point(), overlay.Board).Y >= 0);
            press(0);
            Assert.Equal(before, overlay.RestoreBounds);
        }
        press(f1);
        Count(8);
        StopSession(window);
        Assert.Equal(64 + SystemParameters.WorkArea.Top, options.Top!.Value, 3);
        press(0);
        Assert.Empty(Application.Current.Windows.OfType<Overlay>());
    }

    static void CheckDictation(MainWindow window, Options options)
    {
        void Toggle(bool enabled)
        {
            window.DictationToggle.IsChecked = enabled;
            window.DictationToggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        }
        Assert.False(window.DictationToggle.IsChecked);
        Assert.Equal(5, Assert.IsType<TalkKey>(window.DictationButton.SelectedItem).Code);
        Toggle(true);
        Assert.True(window.Mic.IsEnabled);
        Assert.True(options.DictationEnabled);
        Assert.False(options.TeamVoiceEnabled);
        Assert.False(options.SelfVoiceEnabled);
        Assert.Contains("Mouse4", window.DirectionHint.Text);
        window.DictationButton.SelectedItem = TalkKey.Choices.Single(k => k.Code == options.LockKey);
        Assert.Contains("录音键冲突", window.LockKeyHint.Text);
        window.DictationButton.SelectedIndex = 0;
        Assert.Empty(window.LockKeyHint.Text);
        window.TalkButton.SelectedIndex = 1;
        Assert.Contains("冲突", window.DirectionHint.Text);
        Assert.Contains("冲突", window.DictationKeyHint.Text);
        window.TalkButton.SelectedIndex = 0;
        Assert.Empty(window.DictationKeyHint.Text);
        window.DictationButton.SelectedItem = TalkKey.Choices.Single(k => k.Code == options.HistoryKey);
        Assert.Contains("冲突", window.HistoryHint.Text);
        window.DictationButton.SelectedIndex = 1;
        Assert.Equal(6, options.DictationKey);
        Assert.Contains("Mouse5", window.DirectionHint.Text);
        window.DictationButton.SelectedIndex = 0;
        window.Mic.SelectedIndex = 1;
        Assert.Equal("mic", options.Microphone);
        window.StartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Contains("密钥", window.Feedback.Text);
        Assert.Equal("开始翻译", window.StartButton.Content);
        window.NavHome.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        Toggle(false);
        window.ToggleTranslation();
        window.DisplayMessage(new(101, 101, Source.Chat, "队友", "wait", "等等"));
        var overlay = Assert.Single(Application.Current.Windows.OfType<Overlay>());
        overlay.Opacity = 0;
        var reply = new Message(103, 103, Source.Dictation, "我", "先别转点，等我去 B。", "Don't rotate yet. Wait for me to go B.");
        window.DisplayMessage(new(102, 102, Source.Chat, "队友", "Two mid", "中路两个"));
        window.DisplayMessage(reply with { Copy = CopyResult.Copied });
        window.UpdateLayout();
        overlay.UpdateLayout();
        foreach (var board in new[] { window.Preview, overlay.Board })
        {
            var content = (DockPanel)board.Child;
            var row = CaptionLines(content)[^1];
            var label = Assert.Single(row.Children.OfType<TextBlock>());
            Assert.Equal("我", label.Text);
            Assert.Equal("中译英", AutomationProperties.GetHelpText(label));
            var pair = Assert.Single(row.Children.OfType<StackPanel>()).Children.Cast<TextBlock>().ToArray();
            Assert.Equal(new[] { reply.Translation, reply.Original }, pair.Select(t => t.Text));
            Assert.Equal(Ink(label), Ink(pair[0]));
            Assert.NotEqual(Colors.White, Ink(pair[0]));
            Assert.NotEqual(Color.FromRgb(210, 214, 218), Ink(pair[1]));
            Assert.True(pair[1].TranslatePoint(new Point(), pair[0]).Y >= pair[0].ActualHeight);
            Assert.True(pair[0].FontSize > pair[1].FontSize);
            var footer = Assert.Single(content.Children.OfType<Grid>());
            Assert.Contains(footer.Children.OfType<TextBlock>(), t => t.Text == "英文已复制");
        }
        RenderPanel((FrameworkElement)window.Content, 1040, 695, "Dictation");
        window.ClearCopyHint();
        window.SetDictationRecording(true);
        RenderPanel((FrameworkElement)window.Content, 1040, 695, "Recording");
        foreach (var board in new[] { window.Preview, overlay.Board })
        {
            var content = (DockPanel)board.Child;
            Assert.Equal(3, CaptionLines(content).Length);
            var notes = Assert.Single(content.Children.OfType<Grid>()).Children.OfType<TextBlock>();
            Assert.Equal("录音中", Assert.Single(notes, t => t.Text != "瓦语").Text);
        }
        window.SetDictationRecording(false);
        CheckVisibleCaptions(window, overlay, 3);
        foreach (var board in new[] { window.Preview, overlay.Board })
        {
            var content = (DockPanel)board.Child;
            Assert.Empty(content.Children.OfType<Grid>());
            var latest = CaptionLines(content)[^1];
            Assert.Equal(new[] { reply.Translation, reply.Original },
                Assert.Single(latest.Children.OfType<StackPanel>()).Children.OfType<TextBlock>().Select(t => t.Text));
        }
        window.DisplayMessage(reply with { Copy = CopyResult.Changed });
        var status = Assert.Single(((DockPanel)window.Preview.Child).Children.OfType<Grid>());
        Assert.Contains(status.Children.OfType<TextBlock>(), t => t.Text.Contains("未复制"));
        window.DisplayMessage(new(104, 104, Source.Voice, "我", "Wait", "等等"));
        var lines = CaptionLines((DockPanel)window.Preview.Child);
        Assert.Equal(reply.Chinese, Assert.Single(((StackPanel)lines[^2].Children[^1]).Children.OfType<TextBlock>()).Text);
        Assert.Equal(new[] { "等等", "Wait" }, ((StackPanel)lines[^1].Children[^1]).Children.OfType<TextBlock>().Select(t => t.Text));
        StopSession(window);
        Toggle(false);
        Assert.False(window.Mic.IsEnabled);
    }

    static void CheckPersistentCaptions(MainWindow window, Overlay overlay)
    {
        var text = Assert.IsType<DockPanel>(overlay.Board.Child);
        var previewText = Assert.IsType<DockPanel>(window.Preview.Child);
        var background = overlay.Board.Background;
        overlay.Lock(false);
        var first = new Message(1, 10, Source.Chat, "", "wait", "等等");
        Assert.Equal(0, window.DisplayMessage(first));
        overlay.UpdateLayout();
        Assert.InRange(overlay.ActualHeight, 127, 129);
        Assert.True(overlay.IsExcludedFromCapture);
        CheckVisibleCaptions(window, overlay, 1);
        window.FontSlider.Value = 19;
        Assert.Equal(0, window.DisplayMessage(first));
        CheckVisibleCaptions(window, overlay, 1);
        Assert.Equal(1, window.DisplayMessage(first with { Id = 2, At = 30 }));
        CheckVisibleCaptions(window, overlay, 2);

        var voice = new Message(3, 20, Source.Voice, "队友", "wait", "等大家都到了以后再一起走，先别着急，注意身后的动静。");
        Assert.Equal(1, window.DisplayMessage(voice));
        Assert.Equal(-1, window.DisplayMessage(first with { Id = 4, At = 1 }));
        overlay.UpdateLayout();
        Assert.True(overlay.ActualHeight > 135);
        CheckVisibleCaptions(window, overlay, 3);
        Assert.Same(background, overlay.Board.Background);
        Assert.Equal(0.75, overlay.Board.Background.Opacity);
        Assert.True(overlay.IsExcludedFromCapture);
        RenderPanel((FrameworkElement)window.Content, 1040, 695, "LiveCaptions");
        window.FontSlider.Value = 18;
        Assert.Equal(1, window.DisplayMessage(voice));
        CheckVisibleCaptions(window, overlay, 3);
        Assert.Equal(2, window.DisplayMessage(voice with { Id = 5, At = 40, Speaker = "我" }));
        CheckVisibleCaptions(window, overlay, 3);
        Assert.True(overlay.IsExcludedFromCapture);
        foreach (var content in new[] { text, previewText })
        {
            Assert.Equal(new[] { "队友", "队友", "我" },
                CaptionLines(content).Select(line => Assert.Single(line.Children.OfType<TextBlock>()).Text));
            Assert.Equal("瓦语", Assert.Single(content.Children.OfType<TextBlock>()).Text);
        }
        overlay.Lock(true);
    }

    static Color Ink(TextBlock text) => Assert.IsType<SolidColorBrush>(text.Foreground).Color;

    static void CheckCaptionLayout()
    {
        var board = new CaptionBoard();
        var content = Assert.IsType<DockPanel>(board.Child);
        void Layout(Caption[] rows, double font = 18)
        {
            board.Render(rows, font);
            board.Measure(new Size(405, 500));
            board.Arrange(new Rect(0, 0, 405, board.DesiredSize.Height));
            if (rows.Length == 0) return;
            var brand = Assert.Single(content.Children.OfType<TextBlock>());
            Assert.Equal("瓦语", brand.Text);
            var corner = brand.TranslatePoint(new Point(brand.ActualWidth, brand.ActualHeight), content);
            Assert.Equal(content.ActualWidth, corner.X, 1);
            Assert.Equal(content.ActualHeight, corner.Y, 1);
            var last = CaptionLines(content)[^1];
            Assert.True(last.TranslatePoint(new Point(0, last.ActualHeight), brand).Y <= 0);
            var stack = Assert.Single(content.Children.OfType<StackPanel>());
            Assert.Equal(rows.Length - 1, stack.Children.OfType<Border>().Count());
        }
        static TextBlock Label(Grid line) => Assert.Single(line.Children.OfType<TextBlock>());
        static void CheckBilingual(Grid line, string chinese, string english)
        {
            var pair = Assert.IsAssignableFrom<Panel>(line.Children[^1]);
            Assert.Equal(2, pair.Children.Count);
            var translation = Assert.IsType<TextBlock>(pair.Children[0]);
            var original = Assert.IsType<TextBlock>(pair.Children[1]);
            Assert.Equal(chinese, translation.Text);
            Assert.Equal(english, original.Text);
            var offset = original.TranslatePoint(new Point(), translation);
            Assert.Equal(0, offset.X);
            Assert.True(offset.Y >= translation.ActualHeight);
        }
        Layout(CaptionBoard.Sample());
        Assert.InRange(board.ActualHeight, 128, 166);
        var lines = CaptionLines(content);
        Assert.Equal(3, lines.Length);
        var labels = lines.Select(Label).ToArray();
        Assert.Equal(new[] { "队友", "队友", "我" }, labels.Select(l => l.Text));
        Assert.Equal(new[] { "文字", "语音", "文字" }, labels.Select(AutomationProperties.GetHelpText));
        static TextBlock[] Body(Grid line) => Assert.IsType<StackPanel>(line.Children[^1]).Children.Cast<TextBlock>().ToArray();
        Assert.Equal(Ink(labels[0]), Ink(labels[2]));
        Assert.NotEqual(Ink(labels[0]), Ink(labels[1]));
        Assert.Equal(Colors.White, Ink(Body(lines[0])[0]));
        Assert.Equal(Colors.White, Ink(Body(lines[2])[0]));
        Assert.Equal(Color.FromRgb(210, 214, 218), Ink(Body(lines[2])[1]));
        Assert.Equal(Ink(labels[1]), Ink(Body(lines[1])[0]));
        Assert.Single(lines.Select(l => l.Children[^1].TranslatePoint(new Point(), board).X).Distinct());
        Assert.All(lines.Take(2), line => Assert.Single(Assert.IsAssignableFrom<Panel>(line.Children[^1]).Children.Cast<UIElement>()));
        CheckBilingual(lines[2], "小心绕后", "Watch flank");

        // The latest caption used to paint an opaque background over the global one.
        var image = new RenderTargetBitmap(405, (int)Math.Ceiling(board.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        image.Render(board);
        var column = new byte[image.PixelHeight * 4];
        image.CopyPixels(new Int32Rect(300, 0, 1, image.PixelHeight), column, 4, 0);
        int alpha = (int)Math.Round(255 * Options.DefaultBackgroundOpacity / 100d);
        foreach (var line in lines)
        {
            int top = (int)Math.Ceiling(line.TranslatePoint(new Point(), board).Y);
            foreach (int y in Enumerable.Range(top, (int)line.ActualHeight))
                Assert.InRange(column[4 * y + 3], alpha - 1, alpha + 1);
        }

        Layout([]);
        CheckWaiting(board);
        Layout([new(new(1, 1, Source.Voice, "队友", "wait", "等等"), true)]);
        Assert.InRange(board.ActualHeight, 127, 129);
        var voice = Assert.Single(CaptionLines(content));
        Assert.Equal("队友", Label(voice).Text);
        CheckBilingual(voice, "等等", "wait");
        Assert.Equal(Ink(labels[1]), Ink(Body(voice)[0]));
        Assert.NotEqual(Ink(Body(lines[2])[1]), Ink(Body(voice)[1]));
        Layout([new(new(1, 1, Source.Chat, "Young", "Behind you", "在你身后"), false),
            new(new(2, 2, Source.Chat, "You", "wait", "等等"), false),
            new(new(3, 3, Source.Voice, "我", "Please wait for everyone before going B.",
                "等大家都到了以后再一起走，先别着急，注意身后的动静。"), true)], 24);
        Assert.Equal(new[] { "队友", "我", "我" }, CaptionLines(content).Select(l => Label(l).Text));
        Assert.Equal(Body(voice).Select(Ink), Body(CaptionLines(content)[^1]).Select(Ink));
        Layout([new(new(1, 1, Source.Chat, "ME", "wait", "等等"), false),
            new(new(2, 2, Source.Chat, "我 （聖祈）", "Behind you", "在你身后"), true)], 15);
        Assert.All(CaptionLines(content), line => Assert.Equal("我", Label(line).Text));
        CheckBilingual(CaptionLines(content)[^1], "在你身后", "Behind you");
        Layout([]);
        CheckWaiting(board);

        board.Background = CaptionBoard.Color("#191D22", 80);
        board.Render(CaptionBoard.Sample(), 18);
        var backdrop = new Border { Background = CaptionBoard.Color("#755A4B"), Padding = new(16), Child = board };
        RenderPanel(backdrop, image.PixelWidth + 32, image.PixelHeight + 32, "Captions");
    }

    static void CheckReleasePanel()
    {
        int requests = 0;
        string opened = "";
        var options = new Options();
        Options? saved = null;
        var window = new MainWindow(options, value => saved = value with { }, new MemoryVault(), () => [])
        {
            QueryLatest = _ => ++requests switch
            {
                1 => Task.FromResult<PublicRelease?>(new(new Version(99, 1, 0), "模拟更新\n· 改善字幕显示\n· 调整语音设置")),
                2 => Task.FromException<PublicRelease?>(new HttpRequestException("private-test-error")),
                3 => Task.FromException<PublicRelease?>(new TaskCanceledException("timeout")),
                _ => Task.FromResult<PublicRelease?>(null)
            },
            BrowseRelease = url => opened = url
        };
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var root = (FrameworkElement)window.Content;
        var feedback = window.Feedback.Text;
        window.CheckUpdatesAsync(true).GetAwaiter().GetResult();
        window.CheckUpdatesAsync(true).GetAwaiter().GetResult();
        Assert.Equal(1, requests);
        Assert.NotNull(saved!.LastUpdateCheck);
        Assert.Equal(Visibility.Collapsed, window.UpdateLayer.Visibility);
        Assert.Equal("发现新版", window.UpdateButton.Content);
        Assert.Equal(feedback, window.Feedback.Text);
        Assert.Equal("", opened);
        Click(window.UpdateButton);
        Assert.Equal(Visibility.Visible, window.UpdateLayer.Visibility);
        Assert.False(window.Workspace.IsEnabled);
        Assert.Contains("模拟更新", window.ReleaseNotes.Text);
        RenderPanel(root, 778, 535, "Update");
        Assert.True(window.OpenDownload.TranslatePoint(new Point(), root).Y + window.OpenDownload.ActualHeight < 535);
        Click(window.OpenDownload);
        Assert.Equal("https://github.com/wxt328345174/Wayu/releases/tag/v99.1.0", opened);
        window.CheckOnStartup.IsChecked = false;
        window.CheckOnStartup.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.False(saved!.AutoCheckUpdates);
        Click(window.RetryUpdate);
        Assert.Equal(2, requests);
        Assert.Equal(Visibility.Collapsed, window.OpenDownload.Visibility);
        Assert.DoesNotContain("private-test-error", window.UpdateSummary.Text);
        Assert.Contains("重试", window.UpdateSummary.Text);
        Click(window.DismissUpdates);
        Assert.True(window.Workspace.IsEnabled);
        options.LastUpdateCheck = null;
        window.CheckUpdatesAsync(true).GetAwaiter().GetResult();
        Assert.Equal(2, requests);
        Click(window.UpdateButton);
        Assert.Equal(3, requests);
        Assert.Equal("暂时无法检查更新", window.UpdateTitle.Text);
        Click(window.RetryUpdate);
        Assert.Equal(4, requests);
        Assert.Equal("暂未找到公开正式版", window.UpdateTitle.Text);
        Assert.Equal(feedback, window.Feedback.Text);
        window.Close();
    }

    static void RenderPanel(FrameworkElement root, int width, int height, string name)
    {
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        if (Environment.GetEnvironmentVariable("WAYU_UI_TEST_DIR") is not { Length: > 0 } folder) return;
        // Only render this program's own control tree. Never capture the user's screen.
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(root);
        SaveRender(target, Path.Combine(folder, $"{name}-{width}.png"));
    }

    static void SaveRender(BitmapSource target, string path)
    {
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(target));
        using var file = File.Create(path);
        png.Save(file);
    }

    static void CheckSidebarLogo(FrameworkElement root, FrameworkElement logo)
    {
        var origin = logo.TranslatePoint(new Point(), root);
        foreach (int dpi in new[] { 96, 120, 144, 192 })
        {
            double scale = dpi / 96d;
            var target = new RenderTargetBitmap((int)Math.Round(185 * scale), (int)(100 * scale), dpi, dpi, PixelFormats.Pbgra32);
            target.Render(root);
            if (Environment.GetEnvironmentVariable("WAYU_UI_TEST_DIR") is { Length: > 0 } folder)
                SaveRender(target, Path.Combine(folder, $"Logo-{dpi}.png"));

            // Upscaling the 16 px ICO washes out the mint gaps between the five bars.
            var row = new byte[target.PixelWidth * 4];
            target.CopyPixels(new Int32Rect(0, (int)((origin.Y + 20) * scale), target.PixelWidth, 1), row, row.Length, 0);
            int Green(double x) => row[4 * (int)((origin.X + x) * scale) + 1];
            for (int i = 0; i < 5; i++)
            {
                double x = 7.2 + i * 6.4;
                int contrast = Math.Min(Green(x - 3.2), Green(x + 3.2)) - Green(x);
                Assert.True(contrast >= 140, $"Low contrast on logo bar {i + 1} at {dpi} DPI: {contrast}");
            }
        }
    }

    [Theory]
    [InlineData(2560, 1440, 16, 1104)]
    [InlineData(1920, 1080, 12, 828)]
    [InlineData(1280, 720, 8, 552)]
    public void ChatPresetScalesWithinPhysicalClient(int w, int h, int x, int y)
    {
        var options = new Options();
        var chat = options.ChatArea(w, h);
        Assert.Equal((x, y), (chat.X, chat.Y));
        Assert.True(chat.Within(w, h));
    }
}
