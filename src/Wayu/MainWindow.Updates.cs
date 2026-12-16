using System.Diagnostics;
using System.Windows;
using System.Windows.Input;

namespace Wayu;

public partial class MainWindow
{
    readonly CancellationTokenSource updateLifetime = new();
    internal Func<CancellationToken, Task<PublicRelease?>> QueryLatest { get; init; } = PublicRelease.LatestAsync;
    internal Action<string> BrowseRelease { get; init; } = url =>
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    PublicRelease? available;
    bool checking;

    async void CheckOnFirstRender(object? sender, EventArgs e)
    {
        ContentRendered -= CheckOnFirstRender;
        await CheckUpdatesAsync(automatic: true);
    }

    async void ShowUpdates(object sender, RoutedEventArgs e)
    {
        UpdateLayer.Visibility = Visibility.Visible;
        Workspace.IsEnabled = false;
        DismissUpdates.Focus();
        if (available == null) await CheckUpdatesAsync(automatic: false);
    }

    async void RetryUpdates(object sender, RoutedEventArgs e) => await CheckUpdatesAsync(automatic: false);

    internal async Task CheckUpdatesAsync(bool automatic)
    {
        var now = DateTimeOffset.UtcNow;
        if (checking || closing || updateLifetime.IsCancellationRequested ||
            automatic && !PublicRelease.Due(settings, now)) return;

        // Count attempts, including offline starts. No network retries or foreground notifications.
        settings.LastUpdateCheck = now;
        try { save(settings); }
        catch (Exception ex)
        {
            appLog.Error("settings.save_failed", ex);
            if (automatic) return;
        }
        checking = true;
        RetryUpdate.IsEnabled = false;
        UpdateButton.Content = "检查中…";
        UpdateTitle.Text = "正在检查更新";
        UpdateSummary.Text = $"当前版本  v{App.DisplayVersion}";
        ShowRelease(null);
        try
        {
            var latest = await QueryLatest(updateLifetime.Token);
            if (closing || updateLifetime.IsCancellationRequested) return;
            ShowRelease(latest is { IsNewer: true } ? latest : null);
            UpdateTitle.Text = latest == null ? "暂未找到公开正式版" :
                available != null ? "发现新版本" : "暂无更新";
            if (latest != null)
                UpdateSummary.Text += $"     公开正式版  v{latest.Version}";
        }
        catch (OperationCanceledException) when (updateLifetime.IsCancellationRequested) { }
        catch (Exception)
        {
            UpdateTitle.Text = "暂时无法检查更新";
            UpdateSummary.Text = $"当前版本  v{App.DisplayVersion}。请稍后重试，翻译功能不受影响。";
        }
        finally
        {
            checking = false;
            RetryUpdate.IsEnabled = true;
            UpdateButton.Content = available == null ? "检查更新" : "发现新版";
        }
    }

    void ShowRelease(PublicRelease? release)
    {
        available = release;
        ReleaseNotes.Text = release?.Notes ?? "";
        OpenDownload.Visibility = ReleaseNotesPanel.Visibility = UpdateAdvice.Visibility =
            release == null ? Visibility.Collapsed : Visibility.Visible;
        DismissUpdates.Content = release == null ? "关闭" : "暂不更新";
    }

    void OpenReleasePage(object sender, RoutedEventArgs e)
    {
        if (available == null) return;
        try { BrowseRelease(available.Page); }
        catch (Exception) { UpdateAdvice.Text = "无法打开浏览器，请访问 " + available.Page; }
    }

    void ChangeUpdatePreference(object sender, RoutedEventArgs e)
    {
        var previous = settings.AutoCheckUpdates;
        settings.AutoCheckUpdates = CheckOnStartup.IsChecked == true;
        if (Persist()) return;
        CheckOnStartup.IsChecked = settings.AutoCheckUpdates = previous;
        UpdateSummary.Text = "无法保存设置，已保留原来的选项。";
    }

    void UpdateKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        HideUpdates();
    }

    void CloseUpdates(object sender, RoutedEventArgs e) => HideUpdates();

    void HideUpdates()
    {
        if (UpdateLayer.Visibility != Visibility.Visible) return;
        UpdateLayer.Visibility = Visibility.Collapsed;
        Workspace.IsEnabled = true;
        UpdateButton.Focus();
    }
}
