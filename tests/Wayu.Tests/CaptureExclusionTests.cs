using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Wayu.Tests;

public sealed class CaptureExclusionTests
{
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

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);

    private static void Pump() =>
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
}
