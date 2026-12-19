using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;

namespace Wayu.Tests;

public sealed class CaptionFooterTests
{
    [Fact]
    public void LongCopyFailureWrapsBesideTheBrandInsteadOfOnTopOfIt()
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var board = new CaptionBoard();
                var caption = new Caption(new Message(1, 1, Source.Dictation, "我",
                    "掩护我", "Cover me") { Copy = CopyResult.Changed }, true);
                board.Render([caption], 18);
                const double width = 150;
                board.Measure(new Size(width, double.PositiveInfinity));
                board.Arrange(new Rect(0, 0, width, board.DesiredSize.Height));

                var content = Assert.IsType<DockPanel>(board.Child);
                var footer = Assert.Single(content.Children.OfType<Grid>());
                var text = footer.Children.OfType<TextBlock>().ToArray();
                Assert.Equal(2, text.Length);
                var brand = text[0];
                var status = text[1];
                Assert.Equal("瓦语", brand.Text);
                Assert.Equal("未复制 · 已保留新的剪贴板内容", status.Text);
                Assert.Equal(TextAlignment.Right, status.TextAlignment);
                Assert.Equal(TextWrapping.Wrap, status.TextWrapping);
                Assert.Equal(TextTrimming.None, status.TextTrimming);
                Assert.True(status.ActualHeight > brand.ActualHeight);
                Assert.Equal(new CornerRadius(0), board.CornerRadius);

                var brandBottom = brand.TranslatePoint(new Point(0, brand.ActualHeight), content);
                Assert.Equal(0, brandBottom.X, 1);
                Assert.Equal(content.ActualHeight, brandBottom.Y, 1);
                var statusRight = status.TranslatePoint(new Point(status.ActualWidth, 0), content);
                Assert.Equal(content.ActualWidth, statusRight.X, 1);
                Assert.True(status.TranslatePoint(new Point(), footer).X >=
                    brand.TranslatePoint(new Point(brand.ActualWidth, 0), footer).X);
                var lines = Assert.Single(content.Children.OfType<StackPanel>());
                Assert.True(lines.TranslatePoint(new Point(0, lines.ActualHeight), footer).Y <= 0.5);
            }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(8)), "Synthetic caption layout timed out.");
        failure?.Throw();
    }
}
