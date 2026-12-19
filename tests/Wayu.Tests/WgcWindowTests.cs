using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SkiaSharp;

namespace Wayu.Tests;

public sealed class WgcWindowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CapturesOnlyTheSyntheticWindowWithCursorDisabledAndDetectsClosure(bool worker) =>
        RunSta(() => VerifyWindow(worker));

    [Fact]
    public void SystemReportsExclusionOnlyForTheSyntheticWindowMarkedExcluded() => RunSta(() =>
    {
        var unmarked = NewWindow(Brushes.Black, 48);
        var marked = NewWindow(Brushes.White, 104);
        try
        {
            unmarked.Show();
            marked.Show();
            Pump();
            nint baseline = new WindowInteropHelper(unmarked).Handle;
            nint target = new WindowInteropHelper(marked).Handle;
            Assert.True(SetWindowDisplayAffinity(target, 0x11), "System refused WDA_EXCLUDEFROMCAPTURE.");
            Assert.True(GetWindowDisplayAffinity(target, out uint excluded));
            Assert.True(GetWindowDisplayAffinity(baseline, out uint baselineValue));
            Assert.Equal(0x11u, excluded);
            Assert.Equal(0u, baselineValue);
            // This checks the OS-reported property. HWND capture cannot prove the
            // production overlay is absent from a separately captured monitor.
        }
        finally { marked.Close(); unmarked.Close(); }
    });

    private static Window NewWindow(Brush background, int left) => new()
    {
        Width = 200, Height = 100, ShowActivated = false, ShowInTaskbar = false,
        WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
        WindowStartupLocation = WindowStartupLocation.Manual,
        Left = left, Top = 48, Background = background
    };

    private static void RunSta(Action run)
    {
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try { run(); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(12)), "Synthetic-window verification timed out.");
        error?.Throw();
    }

    private static void VerifyWindow(bool worker)
    {
        // This test captures only this HWND. It does not capture a monitor, activate the
        // test window, modify pointer state, or persist any pixels.
        var grid = new System.Windows.Controls.Grid { Background = Brushes.Black };
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new());
        var left = new System.Windows.Controls.Border { Background = Brushes.Red };
        var right = new System.Windows.Controls.Border { Background = Brushes.Blue };
        System.Windows.Controls.Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        var window = NewWindow(Brushes.Black, 48);
        window.Content = grid;
        bool closed = false;
        try
        {
            window.Show();
            Pump();
            var hwnd = new WindowInteropHelper(window).Handle;
            Assert.NotEqual(nint.Zero, hwnd);
            int width = checked((int)Math.Round(window.ActualWidth * VisualTreeHelper.GetDpi(window).DpiScaleX));
            int cropWidth = width - 20;
            void CloseWindow()
            {
                window.Close();
                closed = true;
            }

            if (!worker)
                VerifyFeed(hwnd, cropWidth, CloseWindow, Pump);
            else
            {
                var check = Task.Run(() =>
                {
                    Assert.Equal(ApartmentState.MTA, Thread.CurrentThread.GetApartmentState());
                    VerifyFeed(hwnd, cropWidth, () => window.Dispatcher.Invoke(CloseWindow), () => { });
                });
                var wait = Stopwatch.StartNew();
                while (!check.IsCompleted && wait.Elapsed < TimeSpan.FromSeconds(9))
                {
                    Pump();
                    Thread.Sleep(10);
                }
                Assert.True(check.IsCompleted, "MTA worker verification timed out.");
                check.GetAwaiter().GetResult();
            }
        }
        finally { if (!closed) window.Close(); }
    }

    private static void VerifyFeed(nint hwnd, int cropWidth, Action close, Action pump)
    {
        using var feed = WgcCapture.ForSyntheticWindow(hwnd, new Region(10, 10, cropWidth, 40));
        Assert.True(feed.CursorCaptureDisabled);
        using var frame = GetPaintedFrame(feed, cropWidth, pump);
        Assert.Equal(cropWidth, frame.Width);
        Assert.Equal(40, frame.Height);
        Assert.Equal(SKColorType.Bgra8888, frame.ColorType);
        Assert.True(IsRed(frame.GetPixel(12, 16)));
        Assert.True(IsBlue(frame.GetPixel(cropWidth - 15, 16)));

        close();
        var timeout = Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromSeconds(2))
        {
            pump();
            try { using var ignored = feed.Read(); }
            catch (CaptureUnavailableException ex) when (ex.Message == "target_closed") { return; }
            Thread.Sleep(15);
        }
        Assert.Fail("Closing the synthetic HWND did not signal target_closed.");
    }

    private static bool IsRed(SKColor pixel) => pixel.Red > 160 && pixel.Green < 85 && pixel.Blue < 85;
    private static bool IsBlue(SKColor pixel) => pixel.Blue > 160 && pixel.Green < 85 && pixel.Red < 85;

    private static SKBitmap GetPaintedFrame(WgcCapture feed, int cropWidth, Action pump)
    {
        var timeout = Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromSeconds(4))
        {
            pump();
            var frame = feed.Read();
            if (frame != null)
            {
                if (frame.Width == cropWidth && frame.Height == 40 &&
                    IsRed(frame.GetPixel(12, 16)) && IsBlue(frame.GetPixel(cropWidth - 15, 16))) return frame;
                frame.Dispose();
            }
            Thread.Sleep(15);
        }
        throw new TimeoutException("The synthetic red/blue frame was not read.");
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);

    private static void Pump() =>
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
}
