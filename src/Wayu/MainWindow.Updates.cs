using System.Diagnostics;
using System.IO;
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
    CancellationTokenSource? downloading;
    internal Func<UpdatePackage, IProgress<DownloadProgress>, CancellationToken, Task> InstallPackage { get; init; } =
        (package, progress, token) => package.InstallAsync(progress, token);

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
        if (checking || downloading != null || closing || updateLifetime.IsCancellationRequested ||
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
        InstallUpdate.Visibility = release?.Package == null ? Visibility.Collapsed : Visibility.Visible;
        UpdateAdvice.Text = release?.Package == null
            ? "暂时无法校验更新包，请重新检查或手动下载。"
            : "下载并校验后将停止翻译，在原目录更新并重启。设置和密钥会保留。";
    }

    async void StartUpdate(object sender, RoutedEventArgs e) => await InstallUpdateAsync();

    internal async Task InstallUpdateAsync()
    {
        if (closing || checking || downloading != null || pickingArea || available?.Package is not { } package) return;
        if (TranslationCard.Changed || SpeechCard.Changed || !PromptInput.IsReadOnly || Terms.Editor.Visibility == Visibility.Visible)
        {
            UpdateAdvice.Text = "请先保存或取消编辑中的模型、提示词或术语，再更新。";
            return;
        }
        if (!Persist())
        {
            UpdateAdvice.Text = "设置保存失败，已暂停更新。";
            return;
        }
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
        downloading = cancel;
        CheckOnStartup.IsEnabled = RetryUpdate.IsEnabled = OpenDownload.IsEnabled = InstallUpdate.IsEnabled = false;
        DismissUpdates.Content = "取消下载";
        UpdateProgress.Value = 0;
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateTitle.Text = "正在下载更新";
        UpdateAdvice.Text = "正在连接 GitHub…";
        var progress = new Progress<DownloadProgress>(value =>
        {
            if (downloading != cancel || cancel.IsCancellationRequested) return;
            UpdateProgress.Value = value.Percent;
            UpdateAdvice.Text = value.ToString();
            if (value.Bytes == value.Size) UpdateTitle.Text = "正在校验更新包";
        });
        try
        {
            await InstallPackage(package, progress, cancel.Token);
            DismissUpdates.IsEnabled = false;
            UpdateTitle.Text = "正在退出并更新";
            await ExitAsync();
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            UpdateTitle.Text = "已取消更新";
            UpdateAdvice.Text = "当前版本未更改，可重新下载。";
        }
        catch (Exception ex)
        {
            UpdateTitle.Text = "更新未完成";
            UpdateAdvice.Text = ex is InvalidDataException ? "更新包校验失败，已停止安装。请重新检查或手动下载。" :
                "无法下载或启动更新包，请检查网络和磁盘空间，或手动下载。";
        }
        finally
        {
            downloading = null;
            CheckOnStartup.IsEnabled = RetryUpdate.IsEnabled = OpenDownload.IsEnabled = InstallUpdate.IsEnabled = true;
            DismissUpdates.Content = "暂不更新";
            UpdateProgress.Visibility = Visibility.Collapsed;
        }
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
        DismissUpdatePanel();
    }

    void CloseUpdates(object sender, RoutedEventArgs e) => DismissUpdatePanel();

    void DismissUpdatePanel()
    {
        if (downloading != null) downloading.Cancel();
        else HideUpdates();
    }

    void HideUpdates()
    {
        downloading?.Cancel();
        if (UpdateLayer.Visibility != Visibility.Visible) return;
        UpdateLayer.Visibility = Visibility.Collapsed;
        Workspace.IsEnabled = true;
        UpdateButton.Focus();
    }
}
