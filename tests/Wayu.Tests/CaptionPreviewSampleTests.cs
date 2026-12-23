using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Wayu.Tests;

public partial class WindowsTests
{
    [Fact]
    public Task PausedPreviewPlacesDictationAboveThreeCaptionsWithoutDevices() => ui.RunAsync(_ =>
    {
        var settings = new Options { DictationEnabled = true };
        var window = new MainWindow(settings, _ => { }, new MemoryVault(), () => [],
            supportFiles: new SupportFiles("empty", _ => { }));
        var root = (FrameworkElement)window.Content;
        var board = window.Preview;
        void CheckSample(bool japan)
        {
            root.Measure(new Size(1040, 695));
            root.Arrange(new Rect(0, 0, 1040, 695));
            root.UpdateLayout();
            var lines = CaptionLines((DockPanel)board.Child);
            Assert.Equal(3, lines.Length);
            var reply = Assert.IsType<Border>(board.ReplyLine);
            Assert.True(reply.TranslatePoint(new Point(0, reply.ActualHeight), lines[0]).Y < 0);
            Assert.Equal(0, window.PreviewScroll.ScrollableHeight);
            var text = ReplyTexts(board);
            Assert.Equal("转译", text[0].Text);
            Assert.Equal(japan ? "中译日" : "中译英", AutomationProperties.GetHelpText(text[0]));
            Assert.NotEmpty(text[1].Text);
            Assert.Equal(japan ? "ja-jp" : "en-us", text[1].Language.IetfLanguageTag);
            Assert.NotEmpty(text[2].Text);
            Assert.Equal("zh-cn", text[2].Language.IetfLanguageTag);
            Assert.Empty(text[3].Text);
        }
        try
        {
            CheckSample(false);
            window.FontSlider.Value = 24;
            window.PollReply(Environment.TickCount64 + 10000);
            CheckSample(false);
            ClickUi(window.JapanMode);
            CheckSample(true);
            ClickUi(window.ResetCaptionsButton);
            CheckSample(true);
            window.DictationToggle.IsChecked = false;
            ClickUi(window.DictationToggle);
            Assert.Null(board.ReplyViewport);
            Assert.Equal(3, CaptionLines((DockPanel)board.Child).Length);
            ClickUi(window.HongKongMode);
            Assert.Null(board.ReplyLine);
            window.DictationToggle.IsChecked = true;
            ClickUi(window.DictationToggle);
            CheckSample(false);
        }
        finally { window.Close(); }
    }, 20);
}
