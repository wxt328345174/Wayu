using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Wayu.Tests;

public partial class WindowsTests
{
    // 只覆盖可见性门控，仍由 STA 上的 WPF 时钟和真实控件生命周期驱动。
    static void WithMotion(Action run)
    {
        using var enabled = Motion.SuppressForTest(true);
        var previous = Motion.OverrideVisibleForTest;
        try
        {
            Motion.OverrideVisibleForTest = true;
            run();
        }
        finally
        {
            Motion.OverrideVisibleForTest = previous;
            Motion.CancelAllActive();
        }
    }

    [Fact]
    public Task MotionTests_VisibilityOverrideStaysOnUiThread() => ui.RunAsync(_ => WithMotion(() =>
    {
        // A second thread can build a disconnected caption while this test forces visibility.
        bool? other = null;
        var thread = new Thread(() => other = Motion.OverrideVisibleForTest);
        thread.Start();
        thread.Join();
        Assert.Null(other);
    }), 15);

    static Window MotionHost(FrameworkElement content)
    {
        var host = new Window
        {
            Opacity = 0, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = SystemParameters.VirtualScreenLeft - 1000, Top = SystemParameters.VirtualScreenTop - 800,
            Width = 780, Height = 540, Content = content
        };
        host.Show();
        host.UpdateLayout();
        return host;
    }

    static MainWindow MotionWorkspace() => new(new Options { AutoCheckUpdates = false },
        _ => { }, new MemoryVault(), () => [], supportFiles: new("empty", _ => { }));

    [Fact]
    public Task MotionTests_RetargetOnlyCompletesLatestGeneration() => ui.RunAsync(_ =>
    {
        var box = new Border();
        var host = MotionHost(box);
        try
        {
            WithMotion(() =>
            {
                var offset = Motion.EnsureTransform<TranslateTransform>(box);
                var callbacks = new List<int>();
                for (int i = 0; i < 100; i++)
                {
                    int generation = i;
                    Motion.AnimateDouble(offset, TranslateTransform.XProperty, i % 2 == 0 ? -16 : 16,
                        Motion.Micro, host: box, onCompleted: () => callbacks.Add(generation));
                    Assert.Equal(1, Motion.ActiveCount);
                }
                Assert.Empty(callbacks);
                WaitFor(() => Motion.ActiveCount == 0);
                Assert.Equal([99], callbacks);
                Assert.Equal(16, offset.X);
                Assert.False(offset.HasAnimatedProperties);
            });
        }
        finally { host.Close(); }
    }, 15);

    [Fact]
    public Task MotionTests_ReducedMotionImmediatelyReleasesClocks() => ui.RunAsync(_ => WithMotion(() =>
    {
        var panel = new Border();
        var halo = new Border();
        var icon = new TextBlock();
        var offset = new TranslateTransform();
        void Start()
        {
            Motion.AnimateDouble(offset, TranslateTransform.XProperty, 23, Motion.Snap, host: panel);
            Motion.SetPulse(halo, true);
            Motion.SetContinuousSpin(icon, true);
            Motion.Reveal(panel);
        }
        Start();
        Assert.True(Motion.ActiveCount > 0);
        using var off = Motion.SuppressForTest(false);
        Assert.Equal(0, Motion.ActiveCount);
        Assert.Equal(23, offset.X);
        Assert.False(offset.HasAnimatedProperties);
        Assert.Equal(1, panel.Opacity);
        Assert.Equal(0, panel.RenderTransform.Value.OffsetY);
        Assert.Equal(0, halo.Opacity);
        Assert.True(icon.RenderTransform.Value.IsIdentity);
        offset.X = 0;
        Start();
        Assert.Equal(23, offset.X);
        Assert.Equal(0, Motion.ActiveCount);
        Assert.False(panel.HasAnimatedProperties || halo.HasAnimatedProperties);
    }), 15);

    [Fact]
    public Task MotionTests_OfflineTemplateContractsBeforeLoaded() => ui.RunAsync(_ =>
    {
        using var enabled = Motion.SuppressForTest(true);
        var w = MotionWorkspace();
        try
        {
            w.ChatToggle.IsChecked = w.ChatFilterToggle.IsChecked = true;
            RenderPanel((FrameworkElement)w.Content, 1040, 695, "MotionFirstFrame");
            Assert.False(w.IsLoaded);
            Assert.False(Motion.CanAnimate(w.ChatToggle));
            Assert.Equal(1, Motion.Part(w.ChatToggle, "ActiveTrack")!.Opacity);
            var knob = Motion.Part(w.ChatToggle, "Knob")!;
            var group = Assert.IsType<TransformGroup>(knob.RenderTransform);
            Assert.IsType<ScaleTransform>(group.Children[0]);
            var trackBorder = Assert.IsType<Border>(Motion.Part(w.ChatToggle, "Toggle"));
            double travel = trackBorder.ActualWidth - knob.ActualWidth - trackBorder.BorderThickness.Left -
                trackBorder.BorderThickness.Right - knob.Margin.Left - knob.Margin.Right;
            Assert.True(travel > 0);
            Assert.Equal(travel, Assert.IsType<TranslateTransform>(group.Children[1]).X, 6);
            w.ChatToggle.IsChecked = false;
            Assert.Equal(0, group.Value.OffsetX);
            Assert.Equal(1, Motion.Part(w.ChatFilterToggle, "ActiveBox")!.Opacity);
            Assert.Equal(1, Motion.Part(w.ChatFilterToggle, "Check")!.Opacity);

            var track = Assert.IsType<Track>(Motion.Part(w.FontSlider, "PART_Track"));
            Assert.Equal(new Size(18, 18), new Size(track.Thumb.Width, track.Thumb.Height));
            var core = Motion.Part(track.Thumb, "Core")!;
            Assert.Equal(new Size(10, 10), new Size(core.Width, core.Height));

            var bar = new ProgressBar { Width = 200, Height = 6, Maximum = 100, Value = 75 };
            var expander = new Expander { IsExpanded = true, Header = "test", Content = "details" };
            var combo = new ComboBox();
            var stack = new StackPanel { Children = { bar, expander, combo } };
            RenderPanel(stack, 400, 300, "MotionParts");
            Assert.NotNull(Motion.Part(bar, "PART_Indicator"));
            Assert.Equal(200, Motion.Part(bar, "PART_Track")!.ActualWidth);
            var fill = Motion.Part(bar, "VisualFill")!;
            Assert.Equal(150, fill.Width);
            bar.Value = 40;
            Assert.Equal(40, bar.Value);
            Assert.Equal(80, fill.Width);
            bar.Value = 0;
            Assert.Equal(0, fill.Width);
            var arrow = Motion.Part(expander, "Arrow")!;
            Assert.Equal(180, Motion.EnsureTransform<RotateTransform>(arrow).Angle);
            expander.IsExpanded = false;
            Assert.Equal(0, Motion.EnsureTransform<RotateTransform>(arrow).Angle);
            var popup = Assert.IsType<Popup>(Motion.Part(combo, "PART_Popup"));
            var choices = Assert.IsType<Border>(popup.Child);
            Assert.Same(Motion.Part(combo, "Choices"), choices);
            Assert.Same(Motion.Part(combo, "PopupBody"), choices.Child);
            Assert.IsType<TextBox>(Motion.Part(combo, "PART_EditableTextBox"));
            Assert.IsType<ContentPresenter>(Motion.Part(combo, "Selection"));
            Assert.IsType<DockPanel>(Motion.Part(combo, "ValueRow"));
            Assert.IsType<ContentPresenter>(Motion.Part(combo, "Suffix"));
            Assert.Equal(0, Motion.ActiveCount);
        }
        finally { w.Close(); }
    }, 20);

    static Caption MotionCaption(long id, bool pending) =>
        new(new Message(id, id, Source.Chat, "test", "sample", "示例") { PendingTranslation = pending }, true);

    [Fact]
    public Task MotionTests_CaptionSlotsAndHistoryNeverAnimateRoots() => ui.RunAsync(_ =>
    {
        var board = new CaptionBoard();
        var host = MotionHost(board);
        try { WithMotion(() => CheckMotionFrames(board)); }
        finally { host.Close(); }
    }, 15);

    static void CheckMotionFrames(CaptionBoard board)
    {
        var layout = Assert.IsType<DockPanel>(board.Child);
        Grid[] Frame(Caption[] rows, bool history = false)
        {
            board.Render(rows, 18, history, 220, 180);
            Assert.False(board.HasAnimatedProperties || layout.HasAnimatedProperties);
            return CaptionLines(layout);
        }

        var first = Assert.Single(Frame([MotionCaption(1, true)]));
        Assert.True(first.HasAnimatedProperties);
        Assert.Same(first, Assert.Single(Frame([MotionCaption(1, false)])));
        var text = (TextBlock)((StackPanel)first.Children[1]).Children[0];
        Assert.True(text.HasAnimatedProperties);
        Assert.False(first.HasAnimatedProperties);
        Assert.Equal(0, first.RenderTransform.Value.OffsetY);
        var before = Environment.TickCount64;
        Frame([MotionCaption(2, false)]);
        Frame([MotionCaption(3, false)]);
        if (Environment.TickCount64 - before < 90) Assert.False(first.HasAnimatedProperties);
        Assert.False(text.HasAnimatedProperties);
        Assert.Equal(1, text.Opacity);
        Assert.Equal(0, text.RenderTransform.Value.OffsetY);
        var history = Enumerable.Range(1, 8).Select(i => MotionCaption(i, false)).ToArray();
        Assert.All(Frame(history, true), line => Assert.False(line.HasAnimatedProperties));
        Assert.True(((StackPanel)((ScrollViewer)layout.Children[0]).Content).HasAnimatedProperties);
        Assert.All(Frame(history[^3..]), line => Assert.False(line.HasAnimatedProperties));
        Assert.Empty(Frame([]));
        Assert.Same(first, Assert.Single(Frame([MotionCaption(9, false)])));
        Frame([]);
        WaitFor(() => Motion.ActiveCount == 0);
    }

    [Fact]
    public Task MotionTests_ReplyMidpointIsQuarterOnBothBoards() => ui.RunAsync(app =>
    {
        var options = new Options { AutoCheckUpdates = false };
        var w = new MainWindow(options, _ => { }, TranslationVault(options), () => [], supportFiles: new("empty", _ => { }))
        {
            CaptionKeyHeld = _ => false, PrepareSession = _ => new(),
            RunSession = (_, _, ct) => Task.Delay(Timeout.Infinite, ct)
        };
        try
        {
            UseOfflineProbes(w);
            w.ToggleTranslation();
            WaitUntilStarted(w);
            var overlay = Assert.Single(app.Windows.OfType<Overlay>());
            overlay.Opacity = 0;
            w.ReserveReplyArea(true);
            w.DisplayMessage(new(101, 101, Source.Dictation, "我", "示例", "sample") { Copy = CopyResult.Copied });
            // 直接取本次计时起点，排除慢机布局、调度和 GC 对中点断言的干扰。
            var fade = (long)typeof(MainWindow).GetField("fadeAt",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(w)!;
            w.PollReply(fade + 125);
            Assert.Equal(.25, w.Preview.ReplyLine!.Opacity);
            Assert.Equal(w.Preview.ReplyLine.Opacity, overlay.Board.ReplyLine!.Opacity);
        }
        finally
        {
            if (Equals(w.StartButton.Content, "暂停翻译")) StopSession(w);
            w.Close();
        }
    }, 20);

    [Fact]
    public Task MotionTests_ManualInputTakesOverScrolling() => ui.RunAsync(_ =>
    {
        var viewer = new ScrollViewer { Content = new Border { Height = 2400 } };
        var host = MotionHost(viewer);
        try
        {
            WithMotion(() =>
            {
                Motion.SmoothScrollTo(viewer, 800, true);
                Assert.Equal(1, Motion.ActiveCount);
                viewer.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120)
                    { RoutedEvent = UIElement.PreviewMouseWheelEvent });
                Assert.Equal(0, Motion.ActiveCount);
                Motion.SmoothScrollTo(viewer, 900, true);
                Assert.Equal(1, Motion.ActiveCount);
                viewer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(viewer)!, 0, Key.PageDown)
                    { RoutedEvent = UIElement.PreviewKeyDownEvent });
                Assert.Equal(0, Motion.ActiveCount);
                viewer.ScrollToVerticalOffset(123);
                viewer.UpdateLayout();
                Assert.Equal(123, viewer.VerticalOffset);
                Assert.False(viewer.HasAnimatedProperties);
            });
        }
        finally { host.Close(); }
    }, 15);

    [Fact]
    public Task MotionTests_IndicatorsFollowWidthsThemesAndNavigation() => ui.RunAsync(_ =>
    {
        var w = MotionWorkspace();
        try
        {
            var root = (FrameworkElement)w.Content;
            void Aligned(Border indicator, FrameworkElement target)
            {
                var delta = target.TranslatePoint(default, indicator);
                Assert.Equal(0, delta.X, 5);
                Assert.Equal(0, delta.Y, 5);
                Assert.Equal(target.RenderSize, indicator.RenderSize);
                Assert.Same(w.FindResource("AccentSoft"), indicator.Background);
                Assert.True(Motion.GetInteractive(target));
                Assert.Equal(0, Motion.Part((Control)target, "HoverFill")!.Opacity);
            }
            foreach (var size in new[] { (778, 535), (1040, 695), (778, 535) })
            foreach (var theme in new[] { w.LightMode, w.DarkMode })
            {
                ClickUi(theme);
                foreach (var tab in new[] { w.NavSettings, w.NavModels, w.NavLogs, w.NavHome })
                {
                    ClickUi(tab);
                    RenderPanel(root, size.Item1, size.Item2, "MotionNav");
                    Aligned(w.NavIndicator, tab);
                    Aligned(w.ThemeIndicator, theme);
                }
                foreach (var mode in new[] { w.JapanMode, w.HongKongMode })
                {
                    ClickUi(mode);
                    RenderPanel(root, size.Item1, size.Item2, "MotionMode");
                    Aligned(w.ModeIndicator, mode);
                    Assert.Same(w.FindResource("AccentSoftBorder"), w.ModeIndicator.BorderBrush);
                }
            }
            Assert.Equal(0, Motion.ActiveCount);
        }
        finally { w.Close(); }
    }, 30);

    [Fact]
    public Task MotionTests_TrayAndSecondaryWindowsReleaseClocks() => ui.RunAsync(_ =>
    {
        var w = MotionWorkspace();
        try
        {
            WithMotion(() =>
            {
                w.ShowActivated = w.ShowInTaskbar = false;
                w.Opacity = 0;
                w.Show();
                Motion.SetPulse(w.LightHalo, true, host: w);
                Assert.True(Motion.ActiveCount > 0);
                w.HideToTray(() => { });
                Assert.Equal(0, Motion.ActiveCount);
            });
        }
        finally { w.Close(); }

        for (int i = 0; i < 3; i++)
        {
            var support = new SupportWindow(new("empty", _ => { }), null)
                { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
            var calibration = new Calibration(1280, 720, new())
                { ShowActivated = false, ShowInTaskbar = false, Opacity = 0 };
            try
            {
                support.Show();
                calibration.Show();
                WithMotion(() =>
                {
                    support.ShowAll();
                    Motion.Reveal(calibration.Tools);
                    Assert.True(Motion.ActiveCount > 0);
                    support.Close();
                    calibration.Close();
                    WaitFor(() => Motion.ActiveCount == 0);
                });
            }
            finally
            {
                if (support.IsVisible) support.Close();
                if (calibration.IsVisible) calibration.Close();
            }
        }
    }, 25);

    [Fact]
    public Task MotionTests_ManualChecksShareOneSpinUntilBothFinish() => ui.RunAsync(_ =>
    {
        using var workspace = new LanguagePackUpdaterTests.Workspace();
        var feed = new TaskCompletionSource<System.Net.Http.HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var program = new TaskCompletionSource<PublicRelease?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = workspace.Client((_, ct) => feed.Task.WaitAsync(ct));
        var w = new MainWindow(new() { AutoCheckUpdates = false }, _ => { }, new MemoryVault(),
            () => [], supportFiles: new("empty", _ => { }), languageUpdater: workspace.Service(client))
        {
            QueryLatest = ct => program.Task.WaitAsync(ct), Opacity = 0, ShowInTaskbar = false, ShowActivated = false
        };
        try
        {
            w.Show();
            w.UpdateLayout();
            WithMotion(() =>
            {
                var glyph = Motion.Part(w.UpdateButton, "Glyph")!;
                var rotation = Motion.EnsureTransform<RotateTransform>(glyph);
                var language = w.CheckLanguageUpdatesAsync(false);
                Assert.True(rotation.HasAnimatedProperties);
                var software = w.CheckUpdatesAsync(false);
                program.SetResult(null);
                WaitFor(() => software.IsCompletedSuccessfully);
                Assert.False(language.IsCompleted);
                Assert.True(rotation.HasAnimatedProperties);
                feed.SetResult(LanguagePackUpdaterTests.Manifest(LanguagePackUpdaterTests.Offer(2, workspace.Pack(2))));
                WaitFor(() => language.IsCompletedSuccessfully && !rotation.HasAnimatedProperties);
                Assert.Equal(0, rotation.Angle);
                WaitFor(() => Motion.ActiveCount == 0);
            });
        }
        finally { w.Close(); }
    }, 20);

    [Fact]
    public Task MotionTests_LogFilteringAndRecycledHoverCost() => ui.RunAsync(_ =>
    {
        var folder = Directory.CreateTempSubdirectory("WayuMotion-");
        try
        {
            using var writer = new LogWriter(folder.FullName);
            var log = writer.NewSession();
            for (int i = 1; i <= 500; i++)
                log.Info("caption.render", $"msg={i} source=Chat slot={i % 2} latencyMs=116 overlay=True");
            var panel = new LogPanel();
            panel.AutoRefresh.IsChecked = false;
            panel.Attach(writer, _ => { }, _ => { });
            panel.Refresh();
            var host = MotionHost(panel);
            try
            {
                WaitFor(() => panel.Events.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem { IsLoaded: true });
                Assert.Equal(500, panel.Events.Items.Count);
                Assert.Equal(VirtualizationMode.Recycling, VirtualizingPanel.GetVirtualizationMode(panel.Events));
                WithMotion(() =>
                {
                    var watch = Stopwatch.StartNew();
                    for (int i = 0; i < 200; ++i)
                    {
                        var row = Assert.IsType<ListBoxItem>(panel.Events.ItemContainerGenerator.ContainerFromIndex(0));
                        var fill = Motion.Part(row, "HoverFill")!;
                        Motion.RowHover(row, true, true);
                        Assert.True(fill.HasAnimatedProperties);
                        panel.Query.Text = i % 2 == 0 ? "slot=0" : "slot=1";
                        panel.UpdateLayout();
                        panel.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, () => { });
                        Assert.Equal(250, panel.Events.Items.Count);
                        Assert.False(fill.HasAnimatedProperties);
                        Assert.Equal(0, fill.Opacity);
                    }
                    watch.Stop();
                    Console.WriteLine($"MotionTests logs 500 x 200: total={watch.Elapsed.TotalMilliseconds:F3} ms mean={watch.Elapsed.TotalMilliseconds / 200:F3} ms");
                    Assert.Equal(0, Motion.ActiveCount);
                });
            }
            finally { host.Close(); }
        }
        finally { folder.Delete(true); }
    }, 90);

    [Fact]
    public Task MotionTests_CaptionArrivalAndCompletionCost() => ui.RunAsync(_ =>
    {
        var board = new CaptionBoard();
        var layout = Assert.IsType<DockPanel>(board.Child);
        var host = MotionHost(board);
        try
        {
            WithMotion(() =>
            {
                var watch = Stopwatch.StartNew();
                for (int i = 0; i < 100; ++i)
                {
                    var caption = MotionCaption(1 + i / 2, i % 2 == 0);
                    board.Render([caption], 18);
                    board.UpdateLayout();
                    Assert.False(board.HasAnimatedProperties || layout.HasAnimatedProperties);
                    var line = Assert.Single(CaptionLines(layout));
                    var pair = Assert.IsType<StackPanel>(line.Children[1]);
                    Assert.Equal(caption.Primary, ((TextBlock)pair.Children[0]).Text);
                    Assert.True(line.ActualHeight > 0);
                }
                watch.Stop();
                Console.WriteLine($"MotionTests captions 100: total={watch.Elapsed.TotalMilliseconds:F3} ms mean={watch.Elapsed.TotalMilliseconds / 100:F3} ms");
                board.Render([], 18);
                Assert.Equal(0, Motion.ActiveCount);
            });
        }
        finally { host.Close(); }
    }, 30);
}
