using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace Wayu.Tests;

public partial class WindowsTests
{
    static void WaitUi(Func<bool> done, Dispatcher dispatcher)
    {
        var limit = DateTime.UtcNow.AddSeconds(5);
        while (!done() && DateTime.UtcNow < limit)
        {
            dispatcher.Invoke(DispatcherPriority.ApplicationIdle, () => { });
            Thread.Sleep(2);
        }
        Assert.True(done());
    }

    [Fact]
    public Task LanguageUpdateUiShowsVersionsAndAppliesNewPackWithoutRestartingTheSession() => ui.RunAsync(_ =>
    {
        using var ws = new LanguagePackUpdaterTests.Workspace();
        var r2 = ws.Pack(2);
        var r3 = ws.Pack(3);
        int version = 2, program = 0;
        bool feedFailure = false;
        using var http = ws.Client((asset, _) => Task.FromResult(asset switch
        {
            "manifest.json" when feedFailure => new HttpResponseMessage(HttpStatusCode.NotFound),
            "manifest.json" => LanguagePackUpdaterTests.Manifest(LanguagePackUpdaterTests.Offer(version, version == 2 ? r2 : r3)),
            "Wayu-r2.lang" => LanguagePackUpdaterTests.Download(r2),
            "Wayu-r3.lang" => LanguagePackUpdaterTests.Download(r3),
            _ => throw new InvalidOperationException()
        }));
        var updater = ws.Service(http);
        var options = new Options { AutoCheckUpdates = false, Services = ModelAccounts.Defaults() };
        var window = new MainWindow(options, _ => { }, new MemoryVault(), () => [], supportFiles: new SupportFiles("empty", _ => { }), languageUpdater: updater)
        {
            QueryLatest = _ => ++program == 1 ? Task.FromException<PublicRelease?>(new HttpRequestException()) :
                Task.FromResult<PublicRelease?>(new(new Version(99, 0, 0), "程序更新")),
            InstallPackage = (_, _, _) => throw new InvalidOperationException("No app installer should run")
        };
        static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        var root = (FrameworkElement)window.Content;
        try
        {
            Assert.Equal("语言包 r1", window.LanguageVersionLabel.Text);
            Assert.Contains("内置", Assert.IsType<string>(window.LanguageVersionLabel.ToolTip));
            window.CheckStartupUpdatesAsync().GetAwaiter().GetResult();
            Assert.Equal(0, program);
            Assert.Empty(ws.Requests); // Off means both checks stay off at launch.

            Click(window.UpdateButton);
            Assert.Equal("暂时无法检查更新", window.UpdateTitle.Text);
            Click(window.RetryLanguageUpdate);
            WaitUi(() => window.InstallLanguageUpdate.IsEnabled, window.Dispatcher);
            Assert.Equal(1, program);
            Assert.Equal(["manifest.json"], ws.Requests);
            Assert.Equal("语言包可更新", window.UpdateButton.Content);
            Assert.Contains("可用版本 r2", window.LanguageUpdateVersions.Text);
            Assert.Equal("暂时无法检查更新", window.UpdateTitle.Text);

            RenderPanel(root, 778, 535, "LanguageUpdateNarrow", 1.25);
            Assert.True(window.PageTabs.TranslatePoint(new Point(0, window.PageTabs.ActualHeight), window.LanguageVersionLabel).Y < 0);
            Assert.InRange(window.LanguageVersionLabel.TranslatePoint(new Point(window.LanguageVersionLabel.ActualWidth, 0),
                window.WorkspaceHeader).X, window.LanguageVersionLabel.ActualWidth, window.WorkspaceHeader.ActualWidth);
            Assert.True(window.RetryLanguageUpdate.TranslatePoint(new Point(window.RetryLanguageUpdate.ActualWidth, 0), root).X < 778);
            Assert.True(window.DismissUpdates.TranslatePoint(new Point(0, window.DismissUpdates.ActualHeight), root).Y < 535);

            Click(window.InstallLanguageUpdate);
            WaitUi(() => window.LanguageVersionLabel.Text == "语言包 r2", window.Dispatcher);
            Assert.Contains("安装完成", window.LanguageUpdateStatus.Text);
            Assert.Contains("外置", Assert.IsType<string>(window.LanguageVersionLabel.ToolTip));
            Assert.Equal(["manifest.json", "Wayu-r2.lang"], ws.Requests);
            Assert.Equal("暂时无法检查更新", window.UpdateTitle.Text);

            var active = updater.ReadLocal();
            window.SetLanguageSession(active);
            version = 3;
            Click(window.RetryUpdate);
            Click(window.RetryLanguageUpdate);
            WaitUi(() => window.InstallLanguageUpdate.IsEnabled, window.Dispatcher);
            Assert.Equal("发现新版本", window.UpdateTitle.Text);
            Click(window.InstallLanguageUpdate);
            WaitUi(() => window.LanguageUpdateStatus.Text.Contains("已安装 r3"), window.Dispatcher);
            Assert.Equal(2, active.Revision);
            Assert.Equal("语言包 r2", window.LanguageVersionLabel.Text);
            Assert.Contains("下次开始翻译生效", window.LanguageUpdateStatus.Text);
            window.SetLanguageSession(updater.ReadLocal()); // Simulate the next session's normal verified load.
            Assert.Equal("语言包 r3", window.LanguageVersionLabel.Text);
            Assert.DoesNotContain("下次开始", window.LanguageUpdateStatus.Text);

            File.WriteAllText(ws.FilePath, "invalid resource");
            window.SetLanguageSession(null);
            Assert.Equal("语言包 r1", window.LanguageVersionLabel.Text);
            Assert.Contains("回退到内置 r1", window.LanguageUpdateStatus.Text);
            File.Delete(ws.FilePath);
            window.SetLanguageSession(null);
            Assert.Contains("未找到外置语言包", window.LanguageUpdateStatus.Text);
            feedFailure = true;
            Click(window.RetryLanguageUpdate);
            WaitUi(() => window.LanguageUpdateStatus.Text.Contains("未提供语言包清单"), window.Dispatcher);
            Assert.Contains("可用版本 未取得", window.LanguageUpdateVersions.Text);
            Assert.Equal("发现新版本", window.UpdateTitle.Text);
            Assert.Equal(2, program);
        }
        finally { window.Close(); }
    }, 20);

    [Fact]
    public Task LanguageUpdateProgressCancelsAndMutualExclusionDoesNotLaunchAppInstaller() => ui.RunAsync(_ =>
    {
        using var ws = new LanguagePackUpdaterTests.Workspace();
        var bytes = ws.Pack(2);
        var offer = LanguagePackUpdaterTests.Offer(2, bytes);
        int programChecks = 0, installers = 0;
        using var http = ws.Client((asset, token) => Task.FromResult(asset == "manifest.json" ? LanguagePackUpdaterTests.Manifest(offer) :
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SplitDownload(bytes)) { Headers = { ContentLength = bytes.Length } } }));
        var options = new Options { Services = ModelAccounts.Defaults() };
        var appUpdate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new PublicRelease(new Version(99, 0, 0), "更新") { Package = new(new Version(99, 0, 0), 12, new string('a', 64)) };
        var window = new MainWindow(options, _ => { }, new MemoryVault(), () => [], supportFiles: new SupportFiles("empty", _ => { }), languageUpdater: ws.Service(http))
        {
            QueryLatest = _ => { programChecks++; return Task.FromResult<PublicRelease?>(release); },
            InstallPackage = (_, _, _) => { installers++; return appUpdate.Task; }
        };
        static void Click(Button b) => b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        try
        {
            var check = window.CheckStartupUpdatesAsync();
            WaitUi(() => check.IsCompleted, window.Dispatcher);
            check.GetAwaiter().GetResult();
            window.CheckStartupUpdatesAsync().GetAwaiter().GetResult();
            Assert.Equal(["manifest.json"], ws.Requests);
            Assert.Equal(1, programChecks);
            Assert.NotNull(options.LastUpdateCheck);
            Assert.NotNull(options.LastLanguageUpdateCheck);
            Assert.Equal(Visibility.Collapsed, window.UpdateLayer.Visibility);

            Click(window.UpdateButton);
            Click(window.InstallLanguageUpdate);
            WaitUi(() => window.LanguageUpdateProgress.Value > 0, window.Dispatcher);
            Assert.Equal(Visibility.Visible, window.CancelLanguageUpdate.Visibility);
            Assert.False(window.InstallUpdate.IsEnabled);
            window.InstallUpdateAsync().GetAwaiter().GetResult();
            Assert.Equal(0, installers);
            Click(window.CancelLanguageUpdate);
            WaitUi(() => window.LanguageUpdateProgress.Visibility == Visibility.Collapsed, window.Dispatcher);
            Assert.Contains("已取消", window.LanguageUpdateStatus.Text);
            Assert.Empty(ws.Files);

            var program = window.InstallUpdateAsync();
            Assert.Equal(1, installers); // Only the stub runs, never the actual installer.
            Assert.False(window.InstallLanguageUpdate.IsEnabled);
            int requests = ws.Requests.Count;
            window.InstallLanguageUpdateAsync().GetAwaiter().GetResult();
            Assert.Equal(requests, ws.Requests.Count);
            appUpdate.SetException(new IOException());
            WaitUi(() => program.IsCompleted, window.Dispatcher);
            program.GetAwaiter().GetResult();
            Assert.Contains("未完成", window.UpdateTitle.Text);
            Assert.True(window.InstallLanguageUpdate.IsEnabled);
        }
        finally { window.Close(); }
    }, 20);

    sealed class SplitDownload(byte[] bytes) : Stream
    {
        bool first = true;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (!first) { await Task.Delay(Timeout.InfiniteTimeSpan, token); return 0; }
            first = false;
            int size = Math.Min(buffer.Length, bytes.Length / 2);
            bytes.AsMemory(0, size).CopyTo(buffer);
            return size;
        }
        public override int Read(byte[] b, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long n) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int n) => throw new NotSupportedException();
    }
}
