using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Wayu.Tests;

public partial class WindowsTests
{
    [DllImport("dwmapi.dll")]
    static extern int DwmFlush();

    // Opt-in desktop integration check. Read only one pixel inside two synthetic
    // windows and change the lower color to rule out a stale pre-overlay frame.
    static void CheckOverlap(Application app)
    {
        var screen = CaptureScreen.Find("")!;
        var backdrop = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            Left = 80, Top = 80, Width = 440, Height = 180, Background = Brushes.Lime,
            Topmost = true, ShowActivated = false, ShowInTaskbar = false
        };
        try
        {
            backdrop.Show();
            foreach (bool exclude in new[] { false, true })
            {
                var overlay = new Overlay(new Options { Left = 90, Top = 90 });
                try
                {
                    overlay.Board.Background = Brushes.Red;
                    Assert.True(overlay.PrepareForCapture(exclude));
                    overlay.Show();
                    overlay.UpdateLayout();
                    app.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(0, DwmFlush());
                    var point = overlay.PointToScreen(new Point(80, 40));
                    var local = backdrop.PointFromScreen(point);
                    Assert.True(new Rect(backdrop.RenderSize).Contains(local));
                    using var feed = new DxgiCapture(screen, new Region((int)point.X - screen.X, (int)point.Y - screen.Y, 1, 1));
                    void Expect(Func<SkiaSharp.SKColor, bool> matches, string expected)
                    {
                        for (int i = 0; i < 12; i++)
                        {
                            using var frame = feed.Read();
                            if (frame != null && matches(frame.GetPixel(0, 0))) return;
                            Thread.Sleep(20);
                        }
                        Assert.Fail(expected);
                    }
                    if (!exclude) Expect(p => p.Red > 150 && p.Green < 60, "Expected red overlay");
                    else
                    {
                        Expect(p => p.Green > 150 && p.Red < 60, "Expected green backdrop");
                        backdrop.Background = Brushes.Blue;
                        app.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                        Assert.Equal(0, DwmFlush());
                        Expect(p => p.Blue > 150 && p.Red < 60 && p.Green < 60, "Expected updated blue backdrop");
                    }
                }
                finally { overlay.Close(); }
            }
        }
        finally { backdrop.Close(); }
    }

    [DllImport("user32.dll")]
    static extern bool GetWindowDisplayAffinity(nint handle, out uint affinity);

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public Task OverlayLeavesDisplayAffinityOff(bool japan, bool text, bool excludeFromDda) =>
        ui.RunAsync(app =>
        {
            var options = new Options { JapanMode = japan, TextEnabled = text };
            var overlay = new Overlay(options) { Opacity = 0 };
            try
            {
                Assert.True(overlay.PrepareForCapture(options.ReadsChat));
                var handle = new WindowInteropHelper(overlay).Handle;
                void Check()
                {
                    Assert.True(GetWindowDisplayAffinity(handle, out uint affinity));
                    Assert.Equal(0u, affinity);
                    Assert.Equal(excludeFromDda, overlay.IsExcludedFromDuplication);
                }
                Check();
                overlay.Show();
                overlay.UpdateLayout();
                Check();
                overlay.Lock(false);
                Check();
                overlay.Lock(true);
                Check();
            }
            finally { overlay.Close(); }
            if (excludeFromDda && Environment.GetEnvironmentVariable("WAYU_DDA_TEST") == "1")
                CheckOverlap(app);
        }, 12);
}
