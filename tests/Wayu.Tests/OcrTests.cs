using SkiaSharp;
using Xunit.Abstractions;

namespace Wayu.Tests;

public class OcrTests(ITestOutputHelper output)
{
    [Fact]
    public void FrameChangesAccumulateAcrossScansAndResetOnResize()
    {
        var changes = new FrameChanges();
        using var frame = new SKBitmap(33, 2, SKColorType.Bgra8888, SKAlphaType.Opaque);
        frame.Erase(SKColors.Black);
        Assert.True(changes.Changed(frame));
        Assert.False(changes.Changed(frame));
        foreach (int x in new[] { 0, 4, 8, 32 })
        {
            frame.SetPixel(x, 0, SKColors.White);
            Assert.False(changes.Changed(frame));
        }
        frame.SetPixel(31, 1, SKColors.White);
        Assert.True(changes.Changed(frame));
        Assert.False(changes.Changed(frame));
        frame.Erase(SKColors.Black);
        Assert.True(changes.Changed(frame));
        using var resized = new SKBitmap(22, 3, SKColorType.Bgra8888, SKAlphaType.Opaque);
        resized.Erase(SKColors.Black);
        Assert.True(changes.Changed(resized));
        resized.Erase(SKColors.White);
        Assert.True(changes.Changed(resized));
        Assert.False(changes.Changed(resized));
        resized.Erase(SKColors.Black);
        Assert.True(changes.Changed(resized));
        Assert.False(changes.Changed(resized));
    }

    [Fact]
    public void RepeatedCaptureChecksDoNotAllocateAnotherFrame()
    {
        using var frame = new SKBitmap(633, 324, SKColorType.Bgra8888, SKAlphaType.Opaque);
        frame.Erase(SKColors.Black);
        var changes = new FrameChanges();
        changes.Changed(frame);
        LocalOcr.Rows(frame);
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
        {
            changes.Changed(frame);
            LocalOcr.Rows(frame);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.True(allocated < frame.ByteCount, $"Allocated {allocated} bytes for ten scans.");
    }

    [Theory]
    [InlineData(443, 0, 9, 166)]
    [InlineData(392, 47, 7, 111)]
    [InlineData(438, 115, 9, 40)]
    public void ChatScrollbarDoesNotMergeLinesOrChangeTheirWidth(int x, int top, int width, int height)
    {
        using var screen = ChatFixture.Screen();
        var r = ChatFixture.Chat;
        using var chat = new SKBitmap();
        Assert.True(screen.ExtractSubset(chat, new SKRectI(r.X, r.Y, r.Right, r.Bottom)));
        var expected = LocalOcr.Rows(chat);
        Assert.Equal(4, expected.Count);
        using (var canvas = new SKCanvas(chat))
        using (var paint = new SKPaint { Color = SKColors.White, IsAntialias = true })
            canvas.DrawRoundRect(x, top, width, height, 2, 2, paint);
        Assert.Equal(expected, LocalOcr.Rows(chat));
    }

    [Fact]
    public void RealModelReadsSyntheticRows()
    {
        using var screen = ChatFixture.Screen();
        var r = ChatFixture.Chat;
        using var chat = new SKBitmap();
        Assert.True(screen.ExtractSubset(chat, new SKRectI(r.X, r.Y, r.Right, r.Bottom)));
        using var engine = new LocalOcr();
        var lines = engine.Read(chat, CancellationToken.None);
        output.WriteLine(string.Join(Environment.NewLine, lines));
        var parsed = ChatParser.Parse(lines);
        Assert.Equal(new[] { "go B", "Watch flank", "go B", "wait" }, parsed.Select(p => p.Body));
        Assert.All(parsed, p => Assert.True(p.Eligible));
        var tracker = new ChatTracker();
        Assert.Equal(4, tracker.Advance(parsed).Count());
        Assert.Empty(tracker.Advance(parsed));
        Assert.True(ChatParser.IsSelfLabel(parsed[^1].Speaker));
        Assert.All(parsed[..^1], row => Assert.False(ChatParser.IsSelfLabel(row.Speaker)));
    }

    [Fact]
    public void ScrollingAndResendingReusePixelsButStillAdvanceTheChat()
    {
        using var screen = ChatFixture.Screen();
        var r = ChatFixture.Chat;
        using var first = new SKBitmap();
        using var moved = new SKBitmap();
        Assert.True(screen.ExtractSubset(first, new SKRectI(r.X, r.Y + 4, r.Right, r.Y + 85)));
        Assert.True(screen.ExtractSubset(moved, new SKRectI(r.X, r.Y, r.Right, r.Y + 122)));
        using var engine = new LocalOcr();
        var tracker = new ChatTracker();
        var initial = engine.Read(first, default, out int boxes, out int reused);
        Assert.Equal((2, 0), (boxes, reused));
        Assert.Equal(2, tracker.Advance(ChatParser.Parse(initial)).Count());

        // The same two lines moved down and a second copy of line one arrived.
        var next = engine.Read(moved, default, out boxes, out reused);
        Assert.Equal((3, 3), (boxes, reused));
        Assert.Equal(new[] { initial[0], initial[1], initial[0] }, next);
        Assert.Equal("go B", Assert.Single(tracker.Advance(ChatParser.Parse(next))).Body);
        Assert.Empty(tracker.Advance(ChatParser.Parse(engine.Read(moved, default))));
    }

    [Fact]
    public void AnyPixelChangeInsideACropRequiresFreshInference()
    {
        using var screen = ChatFixture.Screen();
        var r = ChatFixture.Chat;
        using var chat = new SKBitmap();
        Assert.True(screen.ExtractSubset(chat, new SKRectI(r.X, r.Y, r.Right, r.Bottom)));
        using var engine = new LocalOcr();
        var expected = engine.Read(chat, default);
        chat.SetPixel(chat.Width - 1, 0, SKColors.Black);
        Assert.Equal(expected, engine.Read(chat, default, out _, out int reused));
        Assert.Equal(4, reused);

        var boxes = LocalOcr.Rows(chat);
        var b = boxes[1];
        var color = chat.GetPixel(b.Left, b.Top);
        chat.SetPixel(b.Left, b.Top, color.WithRed((byte)(color.Red ^ 1)));
        Assert.Equal(boxes, LocalOcr.Rows(chat));
        var changed = engine.Read(chat, default, out _, out reused);
        Assert.Equal(3, reused);
        Assert.Throws<OperationCanceledException>(() => engine.Read(chat, new CancellationToken(true)));
        engine.ClearCache();
        Assert.Equal(changed, engine.Read(chat, default, out _, out reused));
        Assert.Equal(0, reused);
    }

    [Fact]
    public void EmptyScanEvictsAllCropsAndOnlyTheLastSixteenAreTried()
    {
        using var marks = new SKBitmap(100, 360, SKColorType.Bgra8888, SKAlphaType.Opaque);
        marks.Erase(SKColors.Black);
        using (var canvas = new SKCanvas(marks))
        using (var paint = new SKPaint { Color = SKColors.White })
            for (int i = 0; i < 18; i++) canvas.DrawRect(5, 5 + 20 * i, 12 + i, 10, paint);
        using var engine = new LocalOcr();
        var lines = engine.Read(marks, default, out int boxes, out int reused);
        Assert.Equal((18, 0), (boxes, reused));
        Assert.Equal(lines, engine.Read(marks, default, out boxes, out reused));
        Assert.Equal((18, LocalOcr.MaxLines), (boxes, reused));
        using var blank = new SKBitmap(marks.Info);
        blank.Erase(SKColors.Black);
        Assert.Empty(engine.Read(blank, default));
        Assert.Equal(lines, engine.Read(marks, default, out _, out reused));
        Assert.Equal(0, reused);
    }
}

internal static class ChatFixture
{
    internal static readonly Region Chat = new(32, 500, 460, 166);
    internal static SKBitmap Screen()
    {
        var screen = new SKBitmap(1280, 720, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(screen);
        canvas.Clear(SKColor.Parse("#172b39"));
        using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var face = SKTypeface.FromFamilyName("Microsoft YaHei UI");
        using var font = new SKFont(face, 20);
        int y = 534;
        foreach (var text in new[] { "(隊伍) 聖祈: go B", "(隊伍) 蘇法: Watch flank", "(隊伍) 聖祈: go B", "(隊伍) 我 (聖祈): wait" })
        {
            canvas.DrawText(text, 50, y, SKTextAlign.Left, font, paint);
            y += 37;
        }
        return screen;
    }
}
