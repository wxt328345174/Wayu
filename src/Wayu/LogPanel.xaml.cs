using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Wayu;

public partial class LogPanel : UserControl
{
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    LogWriter? writer;
    Action<string> feedback = _ => { }, warn = _ => { };
    LogEntry[] snapshot = [], results = [];
    LogMarker[] markers = [];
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
        int skipped = writer.TotalSkipped;
        Health.Visibility = writer.Blocked || skipped != 0 ? Visibility.Visible : Visibility.Collapsed;
        Health.Text = writer.Blocked ? $"写入受阻 · 可能缺失 {skipped} 条" : $"本次启动可能缺失 {skipped} 条";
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
        results = snapshot.Where(entry => (Latest.IsChecked != true || entry.Session == session ||
            entry.Session == 0 && LogExport.IsLoss(entry.Code)) &&
            (Issues.IsChecked != true || entry.Level is "WARN" or "ERROR") && terms.All(entry.Matches)).ToArray();
        Events.ItemsSource = results.Reverse().ToArray();
        Count.Text = snapshot.Length == LogWriter.HistoryLimit
            ? $"{results.Length} / 最近 {snapshot.Length} 条" : $"{results.Length} / {snapshot.Length} 条";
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
        if (RangePanel.Visibility == Visibility.Visible) RefreshMarkers();
        if (timer.IsEnabled) Refresh();
    }

    void ToggleMetadata(object sender, RoutedEventArgs e)
    {
        if (MetadataOnly.IsChecked == true) feedback("复制和导出将省略原文和译文。");
        else warn("复制和导出将包含原文和译文，分享前请核对内容。");
    }

    internal string CopyText() => string.Join(Environment.NewLine, results.Select(entry =>
        (MetadataOnly.IsChecked == true ? entry with { Content = "" } : entry).ToString()));

    void ToggleExport(object sender, RoutedEventArgs e)
    {
        bool show = RangePanel.Visibility != Visibility.Visible;
        RangePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Export.Content = show ? "收起区间" : "导出区间";
        if (show) RefreshMarkers();
    }

    void RefreshMarkers()
    {
        markers = writer?.Markers() ?? [];
        var starts = markers.Where((mark, i) =>
            i + 1 < markers.Length && markers[i + 1].Entry.Session == mark.Entry.Session).ToArray();
        FromMarker.ItemsSource = starts;
        FromMarker.SelectedIndex = starts.Length - 1;
        SaveRange.IsEnabled = starts.Length > 0;
        MarkerSelectors.Visibility = SaveRange.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        RangeHint.Visibility = SaveRange.IsEnabled ? Visibility.Collapsed : Visibility.Visible;
    }

    void ChangeStart(object sender, SelectionChangedEventArgs e)
    {
        if (FromMarker.SelectedItem is not LogMarker from) return;
        ToMarker.ItemsSource = markers.Where(m => m.Entry.Session == from.Entry.Session && m.Number > from.Number).ToArray();
        ToMarker.SelectedIndex = 0;
    }

    async void SaveInterval(object sender, RoutedEventArgs e)
    {
        if (writer == null || FromMarker.SelectedItem is not LogMarker first || ToMarker.SelectedItem is not LogMarker last) return;
        bool metadata = MetadataOnly.IsChecked == true;
        var dialog = new SaveFileDialog
        {
            Title = metadata ? "导出日志区间（仅元数据）" : "导出日志区间（含原文和译文）",
            FileName = $"Wayu-{writer.Run}-S{first.Entry.Session}-{first.Number}-{last.Number}.log",
            Filter = "日志文件 (*.log)|*.log", DefaultExt = ".log", OverwritePrompt = false
        };
        try
        {
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            if (File.Exists(dialog.FileName)) { warn("文件已存在，请换一个文件名。"); return; }
            RangePanel.IsEnabled = false;
            SaveRange.Content = "正在导出";
            feedback(writer.FlushedMarker < last.Number ? "正在等待标记写入本机日志…" : "正在读取标记区间…");
            var result = await LogExport.SaveAsync(writer, first, last, metadata, dialog.FileName);
            if (result.Incomplete) warn($"已导出 {result.Count} 条会话记录，区间内有写入异常或日志缺失。");
            else feedback($"已导出 {result.Count} 条日志{(metadata ? "（仅元数据）" : "（含正文）")}。");
        }
        catch (TimeoutException) { warn("标记尚未写入，请稍后重试。若写入受阻，请恢复后重新标记。"); }
        catch (InvalidDataException) { warn("未找到完整的起止标记，日志可能已轮换或丢失，未导出。"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            warn("无法导出，请检查日志与保存目录是否可用，并选择新的文件名。");
        }
        finally
        {
            RangePanel.IsEnabled = true;
            SaveRange.Content = "保存区间";
        }
    }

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
