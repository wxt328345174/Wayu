using SkiaSharp;

namespace Wayu.Tests;

public sealed class OcrTrimTests
{
    private static readonly SKColor Background = SKColor.Parse("#172B39");
    private static readonly SKColor Team = SKColor.Parse("#9AC6DA");
    private static readonly SKColor Sender = SKColor.Parse("#EAEEB2");

    private static SKBitmap StrokeFixture(int scale)
    {
        var image = new SKBitmap(198 * scale, 54 * scale, SKColorType.Bgra8888, SKAlphaType.Opaque);
        image.Erase(Background);
        using var c = new SKCanvas(image);
        using var p = new SKPaint();
        c.Scale(scale);
        for (int i = 0; i < 11; i++)
        {
            p.Color = i < 4 ? Team : i < 8 ? Sender : SKColors.White;
            int x = 9 + i * 7;
            c.DrawRect(x, 12, 2, 12, p);
            c.DrawRect(x + 2, 16, 2, 2, p);
            c.DrawRect(x + 4, 12, 1, 12, p);
        }
        return image;
    }

    private static void Block(SKBitmap image, int scale, int x, int y, int w, int h, SKColor ink)
    {
        using var canvas = new SKCanvas(image);
        using var paint = new SKPaint { Color = ink };
        canvas.Scale(scale);
        canvas.DrawRect(x, y, w, h, paint);
    }

    [Theory]
    [InlineData(1, 118, 17, 5, 5, false)]
    [InlineData(1, 146, 8, 7, 6, true)]
    [InlineData(1, 160, 17, 3, 8, false)]
    [InlineData(2, 115, 18, 5, 4, false)]
    [InlineData(2, 147, 8, 4, 6, true)]
    public void ADetachedRightHaloDoesNotChangeTheBodyCrop(int scale, int x, int y, int width, int height, bool highlight)
    {
        using var image = StrokeFixture(scale);
        var original = Assert.Single(LocalOcr.Rows(image));
        var initialInk = LocalOcr.AnalyzeInk(image, original);
        Assert.InRange(original.Right, 84 * scale, 89 * scale);

        Block(image, scale, x, y, width, height, highlight ? SKColors.White : SKColor.Parse("#BEC7CA"));
        var withHalo = Assert.Single(LocalOcr.Rows(image));
        Assert.Equal(original, withHalo);
        Assert.Equal(initialInk, LocalOcr.AnalyzeInk(image, withHalo));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ShortWeakBarAndTightlyAttachedMarkAreTreatedDifferently(int scale)
    {
        using var image = StrokeFixture(scale);
        var original = Assert.Single(LocalOcr.Rows(image));
        Block(image, scale, 154, 13, 3, 8, SKColor.Parse("#AEB7BC"));
        Assert.Equal(original, Assert.Single(LocalOcr.Rows(image)));

        // Punctuation can have very little ink; lying close to the real body is not
        // evidence of a detached background artifact.
        Block(image, scale, 88, 20, 3, 3, SKColors.White);
        var punctuated = Assert.Single(LocalOcr.Rows(image));
        Assert.True(punctuated.Right >= 91 * scale);
        Assert.Equal(original.Left, punctuated.Left);
    }

    [Theory]
    [InlineData(30, 32, "I")]
    [InlineData(30, 76, "I")]
    [InlineData(34, 64, "l")]
    public void FadedSlenderLetterAtTheBaselineSurvivesAWordGap(int size, int gap, string tail)
    {
        using var image = new SKBitmap(640, 80, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(image);
        using var type = SKTypeface.FromFamilyName("Microsoft YaHei UI");
        using var font = new SKFont(type, size);
        using var paint = new SKPaint { IsAntialias = true, Color = Team };
        canvas.Clear(Background);
        const string prefix = "(隊伍) 玩家: ", body = "cover me";
        canvas.DrawText(prefix, 12, 49, SKTextAlign.Left, font, paint);
        float x = 12 + font.MeasureText(prefix);
        paint.Color = new SKColor(200, 200, 200);
        canvas.DrawText(body, x, 49, SKTextAlign.Left, font, paint);
        float tailX = x + font.MeasureText(body) + gap;
        canvas.DrawText(tail, tailX, 49, SKTextAlign.Left, font, paint);
        Assert.True(Assert.Single(LocalOcr.Rows(image)).Right > tailX);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ASeparatedButCredibleAlphanumericTailRetainsBothGlyphs(int scale)
    {
        using var image = StrokeFixture(scale);
        var original = Assert.Single(LocalOcr.Rows(image));
        // Uneven profiles at the same baseline, with separate neighboring character
        // columns. The gap from the preceding run is intentionally larger than text spacing.
        Block(image, scale, 119, 12, 1, 12, SKColors.White);
        Block(image, scale, 120, 12, 4, 2, SKColors.White);
        Block(image, scale, 120, 17, 4, 2, SKColors.White);
        Block(image, scale, 124, 12, 1, 12, SKColors.White);
        Block(image, scale, 132, 12, 1, 12, SKColors.White);
        Block(image, scale, 130, 13, 2, 1, SKColors.White);
        Block(image, scale, 130, 23, 5, 1, SKColors.White);
        var withTail = Assert.Single(LocalOcr.Rows(image));
        Assert.True(withTail.Right >= 135 * scale);
        Assert.Equal(original.Left, withTail.Left);
    }

    private static SKBitmap TextFixture()
    {
        var image = new SKBitmap(450, 101, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(image);
        using var type = SKTypeface.FromFamilyName("Microsoft YaHei UI");
        using var font = new SKFont(type, 22);
        using var paint = new SKPaint { IsAntialias = true };
        canvas.Clear(Background);
        float x = 14;
        void Part(string value, SKColor color)
        {
            paint.Color = color;
            canvas.DrawText(value, x, 28, SKTextAlign.Left, font, paint);
            x += font.MeasureText(value) + 7;
        }

        Part("(隊伍)", Team);
        Part("蘇法:", Team);
        Part("Watch flank", SKColors.White);
        paint.Color = SKColors.White;
        canvas.DrawText("B2", 14, 58, SKTextAlign.Left, font, paint);
        return image;
    }

    [Fact]
    public void MovingHaloKeepsRealOcrColorWrapCacheAndDispatchStable()
    {
        using var cleanImage = TextFixture();
        using var engine = new LocalOcr();
        var tracker = new ChatTracker();
        var clean = engine.ReadDetailed(cleanImage, default);
        Assert.Equal(2, clean.Candidates);
        Assert.Equal(2, clean.Inferred);
        Assert.Equal(ChatHeader.Team, clean.Rows[0].Ink.Header);
        var parsed = ChatParser.Parse(clean.Rows);
        Assert.Contains("B2", Assert.Single(parsed).Body);
        Assert.Single(tracker.Advance(parsed));

        foreach (int x in new[] { 340, 382, 411 })
        {
            using var contaminated = TextFixture();
            Block(contaminated, 1, x, 17, 6, 6, SKColor.Parse("#BEC7CA"));
            var scan = engine.ReadDetailed(contaminated, default);
            Assert.Equal(clean.Rows, scan.Rows);
            Assert.Equal(2, scan.Reused);
            Assert.Equal(0, scan.Inferred);
            Assert.Empty(tracker.Advance(ChatParser.Parse(scan.Rows)));
        }

        var cleared = engine.ReadDetailed(cleanImage, default);
        Assert.Equal(clean.Rows, cleared.Rows);
        Assert.Equal(2, cleared.Reused);
        Assert.Empty(tracker.Advance(ChatParser.Parse(cleared.Rows)));
    }

    [Theory]
    [InlineData("好")]
    [InlineData("好1")]
    [InlineData("好的")]
    [InlineData("A1")]
    [InlineData("B2")]
    [InlineData("-120")]
    [InlineData("1HP")]
    [InlineData("Watch flank!")]
    [InlineData("Two mid, one B. Hold the angle and wait for us.")]
    public void DetachedSceneryPreservesLegitimateCleanReading(string message)
    {
        using var image = new SKBitmap(820, 52, SKColorType.Bgra8888, SKAlphaType.Opaque);
        image.Erase(Background);
        using (var canvas = new SKCanvas(image))
        using (var face = SKTypeface.FromFamilyName("Microsoft YaHei UI"))
        using (var font = new SKFont(face, 22))
        using (var paint = new SKPaint { Color = SKColors.White, IsAntialias = true })
            canvas.DrawText("(隊伍) 蘇法: " + message, 14, 29, SKTextAlign.Left, font, paint);
        using var engine = new LocalOcr();
        var clean = engine.ReadDetailed(image, default);
        var original = Assert.Single(ChatParser.Parse(clean.Rows));
        Assert.True(original.Eligible);
        Assert.Equal(Language.Fingerprint(message), Language.Fingerprint(original.Body));
        Block(image, 1, 706, 17, 11, 12, SKColor.Parse("#BEC7CA"));
        var contaminated = engine.ReadDetailed(image, default);
        Assert.Equal(original, Assert.Single(ChatParser.Parse(contaminated.Rows)));
        Assert.Equal(1, contaminated.Reused);
    }

    [Fact]
    public void DetachedOffBaselineTexturedSceneryAndRightSpeckAreTrimmed()
    {
        using var clean = new SKBitmap(520, 60, SKColorType.Bgra8888, SKAlphaType.Opaque);
        clean.Erase(Background);
        using (var canvas = new SKCanvas(clean))
        using (var face = SKTypeface.FromFamilyName("Microsoft YaHei UI"))
        using (var font = new SKFont(face, 20))
        using (var paint = new SKPaint { Color = SKColors.White, IsAntialias = true })
            canvas.DrawText("(隊伍) 玩家: hello", 12, 34, SKTextAlign.Left, font, paint);
        var expected = Assert.Single(LocalOcr.Rows(clean));

        using var contaminated = clean.Copy();
        // Add an off-baseline textured right frame (e.g. an overlapping portrait badge)
        // plus a tiny 2x2 distant bright speck further right.
        for (int y = 2; y <= 24; y++)
        for (int x = 250; x <= 290; x++)
        {
            byte v = (byte)(((x + y) % 2 == 0) ? 230 : 185);
            contaminated.SetPixel(x, y, new SKColor(v, (byte)(v - 10), (byte)(v - 20)));
        }
        Block(contaminated, 1, 330, 14, 2, 2, SKColors.White);
        var actual = Assert.Single(LocalOcr.Rows(contaminated));
        Assert.Equal(expected.Left, actual.Left);
        Assert.Equal(expected.Right, actual.Right);
        Assert.InRange(actual.Top, expected.Top - 1, expected.Top + 1);
        Assert.InRange(actual.Bottom, expected.Bottom - 1, expected.Bottom + 1);
        using var engine = new LocalOcr();
        var cleanScan = engine.ReadDetailed(clean, default);
        var trimmedScan = engine.ReadDetailed(contaminated, default);
        Assert.Equal(
            ChatParser.Parse(cleanScan.Rows).Select(r => r.Body),
            ChatParser.Parse(trimmedScan.Rows).Select(r => r.Body));
    }

}
