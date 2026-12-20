using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Wayu;

public partial class LogPanel : UserControl
{
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    LogWriter? writer;
    Action<string> feedback = _ => { }, warn = _ => { };
    LogEntry[] snapshot = [], results = [];
    int revision = -1, session;

    public LogPanel()
    {
        InitializeComponent();
        timer.Tick += (_, _) => Refresh();
        IsVisibleChanged += (_, _) => UpdateTimer();
    }

    internal void Attach(LogWriter? log, Action<string> notify, Action<string> warning)
    {
        writer = log;
        feedback = notify;
        warn = warning;
        RunLabel.ToolTip = $"预览本次启动的最近 {LogWriter.HistoryLimit} 条日志。";
        IsEnabled = log != null;
        if (log == null) return;
        Detail.IsChecked = log.Detailed;
        UpdateTimer();
    }

    void UpdateTimer()
    {
        timer.IsEnabled = writer != null && IsVisible && AutoRefresh.IsChecked == true;
        if (timer.IsEnabled) Refresh();
    }

    internal void Refresh()
    {
        if (writer == null) return;
        int skipped = writer.Skipped;
        Health.Visibility = writer.Blocked || skipped != 0 ? Visibility.Visible : Visibility.Collapsed;
        Health.Text = writer.Blocked ? $"写入受阻 · 可能缺失 {skipped} 条" : $"写入积压 · 可能缺失 {skipped} 条";
        Health.Foreground = (System.Windows.Media.Brush)FindResource("ErrorInk");
        if (revision == writer.Revision) return;
        revision = writer.Revision;
        session = writer.LastSession;
        RunLabel.Text = $"运行 {writer.Run}   ·   会话 {session}";
        snapshot = writer.Recent();
        Filter();
    }

    void Filter()
    {
        var terms = Query.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        results = snapshot.Where(entry => (Latest.IsChecked != true || entry.Session == session) &&
            (Issues.IsChecked != true || entry.Level is "WARN" or "ERROR") && terms.All(entry.Matches)).ToArray();
        Events.ItemsSource = results.Reverse().ToArray();
        Count.Text = $"{results.Length} / {snapshot.Length} 条";
        Empty.Visibility = results.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Copy.IsEnabled = results.Length > 0;
    }

    void FilterChanged(object sender, RoutedEventArgs e) { if (writer != null) Filter(); }
    void ToggleRefresh(object sender, RoutedEventArgs e) => UpdateTimer();
    void ToggleDetail(object sender, RoutedEventArgs e)
    {
        if (writer == null) return;
        writer.Detailed = Detail.IsChecked == true;
        feedback(writer.Detailed ? "已开启详细记录，退出瓦语后自动关闭。" : "已恢复常规记录。");
    }

    void AddMarker(object sender, RoutedEventArgs e)
    {
        if (writer == null) return;
        feedback($"已添加标记 {writer.Mark()}。");
        if (timer.IsEnabled) Refresh();
    }

    internal string CopyText() => string.Join(Environment.NewLine, results.AsEnumerable());

    void CopyResults(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(CopyText());
            feedback($"已复制 {results.Length} 条日志。分享前请先核对内容。");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            warn("暂时无法写入剪贴板，请稍后重试。");
        }
    }

    void OpenLogs(object sender, RoutedEventArgs e)
    {
        if (writer == null) return;
        try
        {
            Directory.CreateDirectory(writer.Folder);
            using var process = Process.Start(new ProcessStartInfo(writer.Folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            new LogScope(writer).Error("log.open_failed", ex);
            warn(@"无法打开 %LOCALAPPDATA%\Wayu\logs，请检查本机目录权限。");
        }
    }
}
