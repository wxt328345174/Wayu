using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;

namespace Wayu.Tests;

public partial class WindowsTests
{
    [Theory]
    [InlineData(778, 535, true, 1.0)]
    [InlineData(906, 673, false, 1.5)]
    [InlineData(906, 673, true, 1.75)]
    [InlineData(1040, 695, true, 1.25)]
    [InlineData(1040, 695, false, 2.0)]
    public Task StartupKeepsWorkspaceInPlace(int width, int height, bool voice, double scale) => ui.RunAsync(app =>
    {
        var options = new Options { TeamVoiceEnabled = voice, DictationEnabled = voice,
            TeamInput = "team", Microphone = "mic", SupportCollapsed = true };
        var vault = new MemoryVault();
        vault.Values[ModelStore.LegacyTarget] = "mock";
        var window = new MainWindow(options, _ => { }, vault,
            () => [new("team", "CABLE Output", true), new("mic", "麦克风")],
            supportFiles: new("empty", _ => { }), inspectTeamListen: WorkingAudio)
        {
            CaptionKeyHeld = _ => false,
            PrepareSession = _ => new(),
            RunSession = (_, _, ct) => Task.Delay(Timeout.Infinite, ct)
        };
        UseOfflineProbes(window);
        var probe = new TaskCompletionSource<(string, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.TranslationCard.Probe = (_, _) => probe.Task;
        var root = (FrameworkElement)window.Content;
        FrameworkElement[] anchors = [window.StartButton, window.SessionBar, window.Scroller, window.ChatToggle,
            window.DirectSendToggle, window.TeamVoiceToggle, window.IntentBar, window.ServiceSummary,
            window.PreviewColumn, window.CaptionSettings, window.Statistics];
        Rect[] Layout(string stage)
        {
            // The first overlay can reset the detached test tree to the host monitor's DPI.
            if (VisualTreeHelper.GetDpi(root).DpiScaleX != scale)
            {
                VisualTreeHelper.SetRootDpi(root, new DpiScale(scale, scale));
                foreach (var element in VisualChildrenOf<UIElement>(root)) element.InvalidateMeasure();
            }
            RenderPanel(root, width, height, $"Motion-{scale}-{stage}", scale);
            return anchors.Select(el => new Rect(el.TranslatePoint(new Point(), root), el.RenderSize)).ToArray();
        }
        try
        {
            // Resolve templates and responsive columns before measuring the final window size.
            root.Measure(new Size(width + 16, height + 16));
            root.Arrange(new Rect(0, 0, width + 16, height + 16));
            root.UpdateLayout();
            Layout("Initial");
            if (width == 778) window.Scroller.ScrollToVerticalOffset(135);
            var before = Layout("Ready");
            if (width == 778) Assert.True(window.Scroller.VerticalOffset > 0);
            void Check(string stage)
            {
                var current = Layout(stage);
                for (int i = 0; i < anchors.Length; i++)
                    Assert.True(before[i] == current[i], $"{stage} {anchors[i].Name}: {before[i]} -> {current[i]}");
            }
            ClickUi(window.NavHome);
            Check("SamePage");
            window.DictationToggle.IsChecked = !voice;
            ClickUi(window.DictationToggle);
            Check("ChangeSource");
            window.DictationToggle.IsChecked = voice;
            ClickUi(window.DictationToggle);
            Check("RestoreSource");
            ClickUi(window.StartButton);
            Check("Checking");
            WaitFor(() => window.Feedback.Text.Contains("正在检测模型连接"));
            Check("Connecting");
            probe.SetResult(("测试", 5L));
            WaitUntilStarted(window);
            Assert.Single(app.Windows.OfType<Overlay>()).Opacity = 0;
            Check("Started");
            if (voice)
            {
                window.DirectSendToggle.IsChecked = true;
                ClickUi(window.DirectSendToggle);
                Assert.Equal(Visibility.Visible, window.TemporarySend.Visibility);
                Check("TemporaryDirect");
            }
            foreach (var row in CaptionBoard.Sample())
                window.DisplayMessage(row.Message with { Translation = new string('测', 100) });
            Check("LongCaptions");
            Assert.True(window.PreviewScroll.ScrollableHeight > 0);
            window.Feedback.Text = "系统无法从采集画面中排除字幕窗。本次仅在主页显示字幕，暂停后可重试。";
            Check("Warning");
            StopSession(window);
            Check("Paused");
            ClickUi(window.FoldSupport);
            Check("ExpandSupport");
            ClickUi(window.FoldSupport);
            Check("CollapseSupport");
        }
        finally
        {
            probe.TrySetResult(("测试", 5L));
            if (Equals(window.StartButton.Content, "暂停翻译")) StopSession(window);
            window.Close();
        }
    }, 20);

    [Fact]
    public Task StartupCancelAndSuccessPreserveTheSelectedPageAndScrollPosition() => ui.RunAsync(app =>
    {
        var options = new Options();
        var window = new MainWindow(options, _ => { }, TranslationVault(options), () => [], supportFiles: new("empty", _ => { }))
        {
            CaptionKeyHeld = _ => false,
            PrepareSession = _ => new(),
            RunSession = (_, _, ct) => Task.Delay(Timeout.Infinite, ct)
        };
        var root = (FrameworkElement)window.Content;
        var probe = new TaskCompletionSource<(string, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.TranslationCard.Probe = (_, ct) => probe.Task.WaitAsync(ct);
        try
        {
            foreach (var page in new[] { window.NavSettings, window.NavModels, window.NavLogs })
            {
                ClickUi(page);
                RenderPanel(root, 778, 535, page.Name);
                if (page != window.NavLogs) window.Scroller.ScrollToVerticalOffset(80);
                root.UpdateLayout();
                var offset = window.Scroller.VerticalOffset;
                if (page != window.NavLogs) Assert.True(offset > 0);
                void Check()
                {
                    root.UpdateLayout();
                    Assert.True(page.IsChecked);
                    if (page != window.NavLogs) Assert.Equal(offset, window.Scroller.VerticalOffset);
                    else Assert.Equal(Visibility.Visible, window.Logs.Visibility);
                }
                if (page == window.NavSettings)
                {
                    window.ToggleTranslation();
                    WaitFor(() => window.Feedback.Text.Contains("正在检测模型连接"));
                    Check();
                    ClickUi(window.StartButton);
                    AwaitBlocked(window);
                    Check();
                    probe.SetResult(("测试", 5L));
                }
                window.ToggleTranslation();
                WaitUntilStarted(window);
                Assert.Single(app.Windows.OfType<Overlay>()).Opacity = 0;
                Check();
                StopSession(window);
                Check();
            }
        }
        finally
        {
            probe.TrySetResult(("测试", 5L));
            if (Equals(window.StartButton.Content, "暂停翻译")) StopSession(window);
            window.Close();
        }
    }, 20);

    static void AwaitBlocked(MainWindow window)
    {
        WaitFor(() => !Equals(window.StartButton.Content, "取消检测"));
        WaitUntilStopped(window);
        Assert.Equal("已暂停", window.StateText.Text);
        Assert.True(window.ModePicker.IsEnabled && window.TranslationCard.Fields.IsEnabled && window.SpeechCard.Fields.IsEnabled);
    }

    [Fact]
    public Task StartupRequiresSavedTranslationEvenForTextAndNeverProbesADraft() => ui.RunAsync(_ =>
    {
        var options = new Options { ChatChineseFilter = false };
        int prepared = 0, probes = 0;
        var window = new MainWindow(options, _ => { }, new MemoryVault(), () => [], supportFiles: new("empty", _ => { }))
        {
            PrepareSession = _ => { prepared++; return new(); },
            RunSession = (_, _, ct) => Task.Delay(Timeout.Infinite, ct)
        };
        window.TranslationCard.Probe = window.SpeechCard.Probe = (_, _) => { probes++; return Task.FromResult(("测试", 1L)); };
        try
        {
            ClickUi(window.StartButton);
            AwaitBlocked(window);
            Assert.True(window.NavModels.IsChecked);
            Assert.Contains("DeepSeek API 密钥", window.Feedback.Text);
            Assert.DoesNotContain("语音识别", window.Feedback.Text);
            window.TranslationCard.KeyInput.Password = "private-draft";
            window.ToggleTranslation();
            AwaitBlocked(window);
            Assert.Contains("保存或撤销", window.Feedback.Text);
            Assert.True(window.TranslationCard.Changed);
            Assert.Equal((0, 0), (prepared, probes));
        }
        finally { window.Close(); }
    }, 20);

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public Task StartupChecksOnlyEnabledInputsAndRechecksDevicesAfterPause(bool team, bool mic, bool text) => ui.RunAsync(app =>
    {
        var options = new Options { TextEnabled = text, TeamVoiceEnabled = team, DictationEnabled = mic,
            TeamInput = "team", Microphone = "mic" };
        var vault = new MemoryVault();
        vault.Values[ModelStore.LegacyTarget] = "mock";
        int lists = 0, starts = 0, prepared = 0, mt = 0, asr = 0;
        bool denied = false;
        List<(string, bool, string, bool, bool)> checks = [];
        var window = new MainWindow(options, _ => { }, vault, () =>
        {
            Interlocked.Increment(ref lists);
            return [new("team", "CABLE Output", true), new("mic", "麦克风")];
        }, supportFiles: new("empty", _ => { }), inspectTeamListen: (id, found, device, cable, microphone) =>
        {
            checks.Add((id, found, device, cable, microphone));
            return denied ? TeamListenCheck.Evaluate(id, found,
                new(true, false, "", [], null, null, MicrophoneAccessAllowed: false), cable, microphone)
                : WorkingAudio(id, found, device, cable, microphone);
        })
        {
            CaptionKeyHeld = _ => false,
            PrepareSession = session =>
            {
                Interlocked.Increment(ref prepared);
                Assert.Equal((team, mic, text), (session.ReadsCable, session.ReadsMicrophone, session.ReadsChat));
                return new();
            },
            RunSession = (_, _, ct) =>
            {
                Interlocked.Increment(ref starts);
                return Task.Delay(Timeout.Infinite, ct);
            }
        };
        window.TranslationCard.Probe = (_, _) => { mt++; return Task.FromResult(("测试", 1L)); };
        window.SpeechCard.Probe = (_, _) => { asr++; return Task.FromResult(("测试", 1L)); };
        int before = lists;
        void Start(int count)
        {
            ClickUi(window.StartButton);
            WaitUntilStarted(window);
            Assert.Single(app.Windows.OfType<Overlay>()).Opacity = 0;
            WaitFor(() => Volatile.Read(ref starts) == count);
            StopSession(window);
        }
        try
        {
            RenderPanel((FrameworkElement)window.Content, 778, 535, "StartupReady");
            Start(1);
            bool audio = team || mic;
            Assert.Equal((1, audio ? 1 : 0), (mt, asr));
            if (audio)
            {
                denied = true;
                window.ToggleTranslation();
                AwaitBlocked(window);
                Assert.True(window.NavSettings.IsChecked);
                Assert.Equal(Visibility.Visible, window.OpenMicPrivacyButton.Visibility);
                Assert.Contains("麦克风隐私权限", window.Feedback.Text);
                Assert.Equal((1, 1), (prepared, starts));
                var root = (FrameworkElement)window.Content;
                RenderPanel(root, 778, 535, "StartupPermission");
                Assert.InRange(window.TeamListenTitle.TranslatePoint(new Point(), window.Scroller).Y, 0, window.Scroller.ViewportHeight);
                denied = false;
            }
            Start(2);
            Assert.Equal((1, audio ? 1 : 0), (mt, asr));
            Assert.Equal(2, prepared);
            Assert.Equal(audio ? 3 : 0, lists - before);
            Assert.Equal(audio ? 3 : 0, checks.Count);
            Assert.All(checks, flags => Assert.Equal((team ? "team" : "", team, mic ? "mic" : "", team, mic), flags));
        }
        finally
        {
            if (Equals(window.StartButton.Content, "暂停翻译")) StopSession(window);
            window.Close();
        }
    }, 30);

    [Fact]
    public Task StartupCancelDuringLocalCheckIgnoresLateFailuresAndLeavesNoSession() => ui.RunAsync(_ =>
    {
        var options = new Options();
        int probes = 0, starts = 0;
        using var entered = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        var window = new MainWindow(options, _ => { }, TranslationVault(options), () => [], supportFiles: new("empty", _ => { }))
        {
            PrepareSession = _ =>
            {
                entered.Set();
                finish.Wait(TimeSpan.FromSeconds(5));
                throw new LiveSession.InputException(true, "请重新框选。");
            },
            RunSession = (_, _, _) => { starts++; return Task.CompletedTask; }
        };
        window.TranslationCard.Probe = (_, _) => { probes++; return Task.FromResult(("结果", 1L)); };
        try
        {
            window.ToggleTranslation();
            WaitFor(() => entered.IsSet);
            ClickUi(window.StartButton);
            Assert.Equal("正在取消", window.StateText.Text);
            finish.Set();
            AwaitBlocked(window);
            Assert.True(window.NavHome.IsChecked);
            Assert.Empty(window.Feedback.Text);
            Assert.Equal((0, 0), (probes, starts));
        }
        finally { finish.Set(); window.Close(); }
    }, 20);

    [Fact]
    public Task StartupWaitsForBothServicesAndCannotStartFromLateOrFailedChecks() => ui.RunAsync(app =>
    {
        var dir = Directory.CreateTempSubdirectory("WayuStartup-");
        try
        {
            using var writer = new LogWriter(dir.FullName);
            var vault = new MemoryVault();
            vault.Values[ModelStore.LegacyTarget] = "mock";
            var options = new Options { TeamVoiceEnabled = true, TeamInput = "team" };
            int starts = 0, selections = 0, mt = 0, asr = 0;
            bool badRegion = true, listen = false;
            var window = new MainWindow(options, _ => { }, vault, () => [new("team", "CABLE Output", true)],
                new(writer), new("empty", _ => { }), (id, found, device, cable, mic) =>
                {
                    if (listen) return WorkingAudio(id, found, device, cable, mic);
                    var output = new PlaybackEndpoint("out", "耳机", false);
                    return TeamListenCheck.Evaluate(id, found,
                        new(true, false, "", [output, new("cable", "输入", true)], output, output));
                })
            {
                CaptionKeyHeld = _ => false,
                PickChatAreaFromHotkey = (_, _) => { selections++; return null; },
                PrepareSession = _ => badRegion ? throw new LiveSession.InputException(true, "请重新框选。") : new(),
                RunSession = (_, _, ct) =>
                {
                    Interlocked.Increment(ref starts);
                    return Task.Delay(Timeout.Infinite, ct);
                }
            };
            var first = new TaskCompletionSource<(string, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource<(string, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
            window.TranslationCard.Probe = (_, _) => { mt++; return Task.FromResult(("测试", 1L)); };
            window.SpeechCard.Probe = (_, _) => ++asr == 1 ? first.Task : second.Task;
            try
            {
                RenderPanel((FrameworkElement)window.Content, 778, 535, "StartupAllReady");
                window.ToggleTranslation();
                AwaitBlocked(window);
                Assert.Contains("侦听", window.Feedback.Text);
                listen = true;
                window.ToggleTranslation();
                AwaitBlocked(window);
                Assert.Contains("框选", window.Feedback.Text);
                RenderPanel((FrameworkElement)window.Content, 778, 535, "StartupRegion");
                Assert.InRange(window.SelectArea.TranslatePoint(new Point(), window.Scroller).Y, 0, window.Scroller.ViewportHeight);
                Assert.Equal((0, 0, 0), (mt, asr, starts));
                badRegion = false;
                ClickUi(window.StartButton);
                WaitFor(() => asr == 1);
                Assert.Equal("正在检测", window.StateText.Text);
                Assert.Equal("取消检测", window.StartButton.Content);
                Assert.True(window.StartButton.IsEnabled);
                Assert.False(window.ModePicker.IsEnabled || window.TranslationCard.Fields.IsEnabled);
                Assert.Empty(app.Windows.OfType<Overlay>());
                RenderPanel((FrameworkElement)window.Content, 778, 535, "StartupTesting");
                window.TriggerAreaSelection();
                Assert.Equal(0, selections);
                window.ToggleTranslation();
                AwaitBlocked(window);
                first.SetResult(("private-late", 100L));
                window.ToggleTranslation();
                WaitFor(() => asr == 2);
                second.SetException(new HttpRequestException("private-http"));
                AwaitBlocked(window);
                Assert.True(window.NavModels.IsChecked);
                Assert.Contains("语音识别检测失败", window.Feedback.Text);
                Assert.Equal(window.Feedback.Text, window.SpeechCard.Result.Text);
                Assert.Empty(window.TranslationCard.Result.Text);
                Assert.DoesNotContain("private", window.Feedback.Text);
                RenderPanel((FrameworkElement)window.Content, 778, 535, "StartupFailure");
                Assert.InRange(window.SpeechCard.TranslatePoint(new Point(), window.Scroller).Y, 0, window.Scroller.ViewportHeight);
                Assert.Equal((2, 2, 0), (mt, asr, starts));
                Assert.DoesNotContain(writer.Recent(), e => e.Code is "session.start" or "session.stop" or "log.invalid");
                second = new();
                second.SetResult(("private-test", 3L));
                window.ToggleTranslation();
                WaitUntilStarted(window);
                Assert.Single(app.Windows.OfType<Overlay>()).Opacity = 0;
                WaitFor(() => Volatile.Read(ref starts) == 1);
                Assert.Equal((2, 3), (mt, asr));
                StopSession(window);
                var entries = writer.Recent();
                Assert.Equal(4, entries.Count(e => e.Code == "session.blocked"));
                Assert.Single(entries, e => e.Code == "session.start");
                Assert.Single(entries, e => e.Code == "session.stop");
                Assert.Contains(entries, e => e.Code == "connection.reused" && e.Matches("stage=translation"));
                Assert.DoesNotContain(entries, e => e.Code == "log.invalid" || e.ToString().Contains("private"));
            }
            finally
            {
                if (Equals(window.StartButton.Content, "暂停翻译")) StopSession(window);
                window.Close();
            }
        }
        finally
        {
            foreach (var file in dir.GetFiles()) file.Delete();
            dir.Delete();
        }
    }, 35);
}
