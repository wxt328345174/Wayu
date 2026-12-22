using System.IO;
using System.Windows;

namespace Wayu;

public partial class App : Application
{
    readonly Mutex single = new(false, @"Local\WayuSubtitlesDesktop");
    readonly EventWaitHandle restore = new(false, EventResetMode.AutoReset, @"Local\WayuSubtitlesDesktop.Show");
    RegisteredWaitHandle? registration;
    LogWriter? writer;
    internal static LogScope Log { get; private set; }
    internal static string DisplayVersion { get; } = typeof(App).Assembly.GetName().Version!.ToString(3);
    // Local test builds can share both a version and a commit. Identify the loaded module without reading a file.
    internal static string BuildId { get; } = typeof(App).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..12].ToUpperInvariant();
    bool acquired;
    protected override void OnStartup(StartupEventArgs e)
    {
        try { acquired = single.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired)
        {
            restore.Set();
            Shutdown();
            return;
        }
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local))
        {
            writer = new LogWriter(Path.Combine(local, "Wayu", "logs"));
            Log = new(writer);
            Log.Info("app.start", $"version={DisplayVersion} osBuild={Environment.OSVersion.Version.Build} build={BuildId}");
            AppDomain.CurrentDomain.UnhandledException += OnFatalError;
        }
        registration = ThreadPool.RegisterWaitForSingleObject(restore, (_, _) =>
        {
            if (!Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(() => (MainWindow as Wayu.MainWindow)?.RestoreFromTray());
        }, null, Timeout.Infinite, false);
        base.OnStartup(e);
    }
    void OnFatalError(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception error) Log.Error("app.unhandled", error);
        if (e.IsTerminating) writer?.Dispose();
    }
    protected override void OnExit(ExitEventArgs e)
    {
        registration?.Unregister(null);
        restore.Dispose();
        if (writer != null)
        {
            AppDomain.CurrentDomain.UnhandledException -= OnFatalError;
            Log.Info("app.exit", $"code={e.ApplicationExitCode}");
            writer.Dispose();
            Log = default;
        }
        if (acquired) single.ReleaseMutex();
        single.Dispose();
        base.OnExit(e);
    }
}
