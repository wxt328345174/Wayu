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
    readonly LanguagePackUpdater languageUpdater;
    LanguageOffer? languageOffer;
    LanguageSnapshot localLanguage;
    LanguageSnapshot? sessionLanguage;
    int sessionLanguageRevision;
    bool checkingLanguage;
    bool hadExternalLanguage;
    string? languageUpdateMessage;
    CancellationTokenSource? languageDownloading;
    internal Func<UpdatePackage, IProgress<DownloadProgress>, CancellationToken, Task> InstallPackage { get; init; } =
        (package, progress, token) => package.InstallAsync(progress, token);

    async void CheckOnFirstRender(object? sender, EventArgs e)
    {
        ContentRendered -= CheckOnFirstRender;
        await CheckStartupUpdatesAsync();
    }

    internal Task CheckStartupUpdatesAsync() => Task.WhenAll(CheckUpdatesAsync(automatic: true), CheckLanguageUpdatesAsync(automatic: true));

    async void ShowUpdates(object sender, RoutedEventArgs e)
    {
        if (pendingDialog != null || BlockedBySelfTest()) return;
        Motion.ShowDialog(UpdateLayer, UpdateCard);
        Workspace.IsEnabled = false;
        DismissUpdates.Focus();
        RefreshLanguageVersion();
        await Task.WhenAll(available == null ? CheckUpdatesAsync(false) : Task.CompletedTask,
            LanguageCanInstall ? Task.CompletedTask : CheckLanguageUpdatesAsync(false));
    }

    async void RetryUpdates(object sender, RoutedEventArgs e) => await CheckUpdatesAsync(automatic: false);

    bool manualProgramCheck, manualLanguageCheck, updateSpinning;
    void SyncUpdateSpin()
    {
        bool active = manualProgramCheck || manualLanguageCheck;
        if (active == updateSpinning || Motion.Part(UpdateButton, "Glyph") is not { } glyph) return;
        updateSpinning = active;
        Motion.SetContinuousSpin(glyph, active, UpdateButton);
    }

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
        manualProgramCheck = !automatic;
        SyncUpdateSpin();
        RetryUpdate.IsEnabled = false;
        RefreshUpdateActions();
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
            manualProgramCheck = false;
            SyncUpdateSpin();
            checking = false;
            RetryUpdate.IsEnabled = true;
            RefreshUpdateActions();
        }
    }

    void ShowRelease(PublicRelease? release)
    {
        available = release;
        ReleaseNotes.Text = release?.Notes ?? "";
        SetVisible(ReleaseNotesPanel, release != null);
        OpenDownload.Visibility = UpdateAdvice.Visibility =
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
        if (BlockedBySelfTest()) return;
        if (closing || checking || VoiceBusy || downloading != null || languageDownloading != null || pickingArea || available?.Package is not { } package) return;
        if (TranslationCard.Changed || SpeechCard.Changed)
        {
            UpdateAdvice.Text = "请先保存或放弃模型配置改动再更新";
            return;
        }
        if (!Persist())
        {
            UpdateAdvice.Text = "设置保存失败，已暂停更新。";
            return;
        }
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
        downloading = cancel;
        RefreshVoiceDownload();
        CheckOnStartup.IsEnabled = RetryUpdate.IsEnabled = OpenDownload.IsEnabled = InstallUpdate.IsEnabled = false;
        RefreshUpdateActions();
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
            await ExitCoreAsync(updating: true);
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
            RefreshVoiceDownload();
            CheckOnStartup.IsEnabled = RetryUpdate.IsEnabled = OpenDownload.IsEnabled = InstallUpdate.IsEnabled = true;
            DismissUpdates.Content = "暂不更新";
            UpdateProgress.Visibility = Visibility.Collapsed;
            RefreshUpdateActions();
        }
    }

    bool LanguageCanInstall => languageOffer is { } offer &&
        offer.Revision > Math.Max(localLanguage.Revision, Volatile.Read(ref sessionLanguageRevision));

    internal void SetLanguageSession(LanguageSnapshot? active)
    {
        sessionLanguage = active;
        Volatile.Write(ref sessionLanguageRevision, active?.Revision ?? 0);
        RefreshLanguageVersion();
    }

    void RefreshLanguageVersion()
    {
        localLanguage = languageUpdater.ReadLocal();
        hadExternalLanguage |= localLanguage.External;
        var shown = sessionLanguage ?? localLanguage;
        LanguageVersionLabel.Text = $"语言包 r{shown.Revision}";
        LanguageVersionLabel.ToolTip = $"{(sessionLanguage.HasValue ? "会话使用" : "本机可用")} r{shown.Revision}（{(shown.External ? "外置" : "内置")}）" +
            (LanguageActivationNote() is { Length: > 0 } info ? $"。{info}" : "");
        LanguageUpdateVersions.Text = $"当前使用 r{shown.Revision}（{(shown.External ? "外置" : "内置")}） · 可用版本 " +
            (languageOffer is { } offer ? $"r{offer.Revision}" : "未取得");
        RefreshLanguageStatus();
        RefreshUpdateActions();
    }

    string LanguageActivationNote()
    {
        string fallback = localLanguage.State switch
        {
            "older" => $"本机使用内置 r{localLanguage.Revision}：外置包未更新。",
            "signature" => $"本机回退到内置 r{localLanguage.Revision}：外置包签名不通过。",
            "invalid" => $"本机回退到内置 r{localLanguage.Revision}：外置包无效或不兼容。",
            "oversize" => $"本机回退到内置 r{localLanguage.Revision}：外置包过大。",
            "unreadable" => $"本机回退到内置 r{localLanguage.Revision}：外置包无法读取。",
            "builtin" when hadExternalLanguage => $"本机回退到内置 r{localLanguage.Revision}：未找到外置语言包。",
            _ => ""
        };
        if (sessionLanguage is { } session && (session.Revision != localLanguage.Revision || session.External != localLanguage.External))
            return $"当前使用 r{session.Revision}，{(localLanguage.External ? "已安装" : "本机可用")} r{localLanguage.Revision}，下次开始翻译生效。" +
                (fallback.Length == 0 ? "" : $" {fallback}");
        return fallback;
    }

    void RefreshLanguageStatus()
    {
        string message = languageUpdateMessage ?? (!languageUpdater.IsConfigured ? "语言包在线源尚未部署；可离线使用本机资源。" : "尚未检查语言包更新。");
        var note = LanguageActivationNote();
        LanguageUpdateStatus.Text = note.Length == 0 ? message : $"{message}\n{note}";
    }

    void RefreshUpdateActions()
    {
        RefreshSelfTest();
        InstallUpdate.IsEnabled = !VoiceBusy && downloading == null && languageDownloading == null && !checking;
        RetryLanguageUpdate.IsEnabled = !checkingLanguage && languageDownloading == null;
        InstallLanguageUpdate.IsEnabled = !VoiceBusy && LanguageCanInstall && !checkingLanguage && languageDownloading == null && downloading == null;
        InstallLanguageUpdate.Visibility = LanguageCanInstall ? Visibility.Visible : Visibility.Collapsed;
        if (languageDownloading != null)
        {
            DismissUpdates.Content = "后台下载";
            UpdateButton.Content = $"语言包 {LanguageUpdateProgress.Value:0}%";
            return;
        }
        if (downloading == null) DismissUpdates.Content = available == null ? "关闭" : "暂不更新";
        UpdateButton.Content = available != null ? "发现新版" : LanguageCanInstall ? "语言包可更新" :
            checking || checkingLanguage ? "检查中…" : "检查更新";
    }

    async void RetryLanguageUpdates(object sender, RoutedEventArgs e) => await CheckLanguageUpdatesAsync(automatic: false);

    internal async Task CheckLanguageUpdatesAsync(bool automatic)
    {
        if (closing || updateLifetime.IsCancellationRequested || checkingLanguage || languageDownloading != null) return;
        var now = DateTimeOffset.UtcNow;
        if (automatic && (!languageUpdater.IsConfigured || !LanguagePackUpdater.Due(settings, now))) return;
        if (!languageUpdater.IsConfigured)
        {
            RefreshLanguageVersion();
            return;
        }
        settings.LastLanguageUpdateCheck = now;
        try { save(settings); }
        catch (Exception ex)
        {
            appLog.Error("settings.save_failed", ex);
            if (automatic) return;
        }
        checkingLanguage = true;
        manualLanguageCheck = !automatic;
        SyncUpdateSpin();
        languageOffer = null;
        languageUpdateMessage = "正在检查语言包更新…";
        RefreshLanguageVersion();
        try
        {
            languageOffer = await languageUpdater.CheckAsync(updateLifetime.Token);
            if (closing) return;
            localLanguage = languageUpdater.ReadLocal();
            languageUpdateMessage = LanguageCanInstall ? "有新语言包，可以单独更新。" :
                languageOffer?.Revision == localLanguage.Revision ? "没有更新的语言包。" : "在线语言包不高于本机或当前会话，不会降级。";
        }
        catch (OperationCanceledException) when (updateLifetime.IsCancellationRequested) { }
        catch (LanguageUpdateException ex) { languageUpdateMessage = ExplainLanguageUpdate(ex.Issue); }
        finally
        {
            checkingLanguage = false;
            manualLanguageCheck = false;
            SyncUpdateSpin();
            if (!closing) RefreshLanguageVersion();
        }
    }

    async void StartLanguageUpdate(object sender, RoutedEventArgs e) => await InstallLanguageUpdateAsync();
    void CancelLanguageDownload(object sender, RoutedEventArgs e) => languageDownloading?.Cancel();

    internal async Task InstallLanguageUpdateAsync()
    {
        if (BlockedBySelfTest()) return;
        if (closing || VoiceBusy || checkingLanguage || languageDownloading != null || downloading != null ||
            !LanguageCanInstall || languageOffer is not { } offer) return;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
        languageDownloading = cancel;
        RefreshVoiceDownload();
        LanguageUpdateProgress.Value = 0;
        LanguageUpdateProgress.Visibility = CancelLanguageUpdate.Visibility = Visibility.Visible;
        languageUpdateMessage = "正在连接语言包更新源…";
        RefreshLanguageVersion();
        var progress = new Progress<DownloadProgress>(value =>
        {
            if (languageDownloading != cancel || cancel.IsCancellationRequested || closing) return;
            LanguageUpdateProgress.Value = value.Percent;
            RefreshUpdateActions();
            languageUpdateMessage = value.Bytes == value.Size ? "正在校验并安装语言包…" : value.ToString();
            RefreshLanguageStatus();
        });
        try
        {
            var installed = await languageUpdater.InstallAsync(offer, () => Volatile.Read(ref sessionLanguageRevision), progress, cancel.Token);
            languageUpdateMessage = $"语言包 r{installed.Revision} 安装完成，无需重启。";
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { languageUpdateMessage = "已取消下载，语言包未更改。"; }
        catch (LanguageUpdateException ex) { languageUpdateMessage = ExplainLanguageUpdate(ex.Issue); }
        finally
        {
            languageDownloading = null;
            RefreshVoiceDownload();
            if (!closing)
            {
                LanguageUpdateProgress.Visibility = CancelLanguageUpdate.Visibility = Visibility.Collapsed;
                RefreshLanguageVersion();
            }
        }
    }

    static string ExplainLanguageUpdate(LanguageUpdateIssue issue) => issue switch
    {
        LanguageUpdateIssue.NotDeployed => "语言包在线源尚未部署。",
        LanguageUpdateIssue.Missing => "更新源未提供语言包清单，无法判断是否有新版。",
        LanguageUpdateIssue.Manifest => "语言包更新清单无效或不兼容。",
        LanguageUpdateIssue.Timeout => "连接语言包更新源超时，可单独重试。",
        LanguageUpdateIssue.Integrity => "语言包校验失败，未安装。",
        LanguageUpdateIssue.NotNewer => "本机或会话已有相同或更高修订，已停止更新。",
        LanguageUpdateIssue.Busy => "另一项语言包安装正在进行，请稍后重试。",
        LanguageUpdateIssue.Storage => "程序目录不可写或文件被占用，无法安装语言包。",
        LanguageUpdateIssue.Rollback => "自动恢复失败。当前会话不受影响，请检查程序目录中的语言包备份。",
        _ => "无法连接语言包更新源，可单独重试。"
    };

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
        RefreshSelfTest();
        Workspace.IsEnabled = true;
        UpdateButton.Focus();
    }
}
