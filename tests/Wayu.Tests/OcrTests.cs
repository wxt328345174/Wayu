using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Json;
using SkiaSharp;
using Xunit.Abstractions;

namespace Wayu.Tests;

public class OcrTests(ITestOutputHelper output)
{
    static readonly SKColor Gold = SKColor.Parse("#FFE185"), Pink = SKColor.Parse("#FF9EF7"),
        Purple = SKColor.Parse("#BAAFFF"), Blue = SKColor.Parse("#9AC6DA"),
        Yellow = SKColor.Parse("#EAEEB2"), Red = SKColor.Parse("#F05C57");

    static SKColor Blend(SKColor ink, SKColor background, double opacity)
    {
        byte Mix(byte a, byte b) => (byte)Math.Round(a * opacity + b * (1 - opacity));
        return new(Mix(ink.Red, background.Red), Mix(ink.Green, background.Green), Mix(ink.Blue, background.Blue));
    }

    static SKBitmap InkFixture(SKColor prefix, SKColor sender, int scale, SKColor background, double opacity)
    {
        var frame = new SKBitmap(155 * scale, 20 * scale, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(frame);
        using var paint = new SKPaint();
        canvas.Clear(background);
        canvas.Scale(scale);
        void Strokes(int start, int glyphs, SKColor color)
        {
            paint.Color = Blend(color, background, opacity);
            for (int glyph = 0; glyph < glyphs; glyph++)
            {
                int x = start + 7 * glyph;
                canvas.DrawRect(x, 5, 2, 10, paint);
                canvas.DrawRect(x + 2, 8, 2, 2, paint);
                canvas.DrawRect(x + 4, 5, 1, 10, paint);
            }
        }
        Strokes(6, 4, prefix);
        Strokes(37, 4, sender);
        Strokes(69, 10, SKColors.White);
        return frame;
    }

    [Theory]
    [InlineData(1, "#172b39", 1.0)]
    [InlineData(2, "#303436", 0.92)]
    public void PrefixInkSeparatesBroadcastSystemTeamAndAllFromSenderInk(int scale,
        string background, double opacity)
    {
        var bg = SKColor.Parse(background);
        ChatInk Read(SKColor prefix, SKColor sender)
        {
            using var frame = InkFixture(prefix, sender, scale, bg, opacity);
            return LocalOcr.AnalyzeInk(frame, new SKRectI(1, 0, frame.Width, frame.Height));
        }
        Assert.Equal(ChatHeader.Broadcast, Read(Gold, Yellow).Header);
        Assert.Equal(ChatHeader.System, Read(Pink, Yellow).Header);
        Assert.Equal(ChatHeader.Party, Read(Purple, Yellow).Header);
        Assert.Equal(ChatHeader.Team, Read(Blue, Blue).Header);
        Assert.Equal(ChatHeader.All, Read(Red, Red).Header);
        Assert.True(Read(Blue, Yellow).Self);
        Assert.False(Read(Gold, Yellow).Self);
        Assert.False(Read(Pink, Yellow).Self);
        Assert.False(Read(Purple, Yellow).Self);
        Assert.False(Read(Red, Red).Self);
    }

    [Fact]
    public void WhiteAndIsolatedColorDoNotEstablishSpeakerOrChannel()
    {
        using var frame = InkFixture(SKColors.White, SKColors.White, 1, SKColor.Parse("#26343a"), 1);
        frame.SetPixel(1, 5, Yellow);
        frame.SetPixel(3, 4, Gold);
        frame.SetPixel(130, 8, Pink);
        var ink = LocalOcr.AnalyzeInk(frame, new SKRectI(0, 0, frame.Width, frame.Height));
        Assert.Equal(ChatHeader.Unknown, ink.Header);
        Assert.False(ink.Self);
    }

    [Fact]
    public void ClippedLeftEdgeAndBrightBackdropAreConservativelyUnclassified()
    {
        using var full = InkFixture(Gold, Yellow, 1, SKColor.Parse("#26343a"), 1);
        using var cropped = new SKBitmap();
        Assert.True(full.ExtractSubset(cropped, new SKRectI(6, 0, full.Width, full.Height)));
        var clipped = LocalOcr.AnalyzeInk(cropped, new SKRectI(0, 0, cropped.Width, cropped.Height));
        Assert.Equal(ChatHeader.Unknown, clipped.Header);
        Assert.False(clipped.Self);
        using var wall = new SKBitmap(120, 20, SKColorType.Bgra8888, SKAlphaType.Opaque);
        wall.Erase(Gold);
        Assert.Equal(default(ChatInk), LocalOcr.AnalyzeInk(wall, new SKRectI(0,0,wall.Width,wall.Height)));
    }

    // Real OCR fixture: render anonymized synthetic chat at a fixed baseline.
    // Only the channel/speaker colors vary; glyphs never come from a capture.
    static SKBitmap ColorChatFrame(bool displaced = false, bool editTail = false, string? tail = null, bool backdrop = false)
    {
        var frame = new SKBitmap(470, 245, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(frame);
        canvas.Clear(SKColor.Parse("#172b39"));
        using var face = SKTypeface.FromFamilyName("Microsoft YaHei UI");
        using var font = new SKFont(face, 22);
        using var paint = new SKPaint { IsAntialias = true };
        if (backdrop)
        {
            paint.Color = SKColor.Parse("#344758");
            canvas.DrawRect(55, 226, 240, 19, paint);
        }
        float y = displaced ? 31 : 25;
        void Text(string text, float x, SKColor color)
        {
            paint.Color = color;
            canvas.DrawText(text, x, y, SKTextAlign.Left, font, paint);
        }
        void Row(string channel, SKColor ink, string speaker, SKColor sender, string body)
        {
            float start = 14;
            Text(channel, start, ink);
            start += font.MeasureText(channel) + 8;
            Text(speaker, start, sender);
            start += font.MeasureText(speaker) + 7;
            Text(body, start, SKColors.White);
            y += 30;
        }
        Row("(廣播)", Gold, "聖祈:", Yellow, "11");
        Row("(群組)", Purple, "玩家:", Yellow, "22");
        Row("(隊伍)", Blue, "蘇法:", Blue, "111");
        Row("(系統)", Pink, "消息:", Yellow, "999");
        Text("999 continuation", 14, SKColors.White);
        y += 30;
        Row("(全體)", Red, "蘇法:", Red, tail ?? (editTail ? "2HP" : "1HP"));
        Row("(廣播)", Gold, "消息:", Yellow, "33");
        return frame;
    }

    [Fact]
    public void ChangingBackdropDoesNotDuplicateAnUnmatchedColoredNickname()
    {
        using var engine = new LocalOcr();
        using var api = new OfflineChatStub();
        List<Message> messages = [];
        var session = new LiveSession(new() { ChatNickname = "測試測試玩家" }, api.Services,
            messages.Add, _ => {}, Assert.Fail, default);
        using var face = SKTypeface.FromFamilyName("Microsoft YaHei UI");
        using var font = new SKFont(face, 22);
        using var paint = new SKPaint { IsAntialias = true };
        var tracker = new ChatTracker();
        LiveSession.PendingChat? pending = null;
        foreach (var (background, self) in new[] { ("#172b39", true), ("#702532", false) })
        {
            using var frame = new SKBitmap(480, 56, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var canvas = new SKCanvas(frame);
            canvas.Clear(SKColor.Parse(background));
            float x = 14;
            foreach (var (text, color) in new[] { ("(隊伍)", Blue), ("測試玩家:", Yellow), ("You can go Sage.", SKColors.White) })
            {
                paint.Color = color.WithAlpha(200);
                canvas.DrawText(text, x, 34, SKTextAlign.Left, font, paint);
                x += font.MeasureText(text) + 8;
            }
            for (int read = 0; read < 2; read++)
            {
                var scan = engine.ReadDetailed(frame, default);
                var rows = ChatParser.Parse(scan.Rows);
                var line = Assert.Single(rows);
                Assert.Equal(self, line.ColorSelf);
                Assert.Equal("測試玩家", line.Speaker);
                Assert.Equal("You can go Sage.", line.Body);
                session.ProcessChatScan(tracker, ref pending, scan, rows, session.Scans * 220L, true);
            }
        }
        Assert.True(Assert.Single(messages).FromSelf);
        Assert.Equal(1, tracker.Count);
        Assert.Single(api.Prompts);
    }

    [Fact]
    public void ColorPreflightReducesRealInferenceWhileKeepingPixelCacheAndBoundaries()
    {
        using var frame = ColorChatFrame();
        using var shifted = ColorChatFrame(displaced: true);
        using var changed = ColorChatFrame(displaced: true, editTail: true);
        using var before = new LocalOcr();
        using var after = new LocalOcr();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var without = before.ReadDetailed(frame, default, useColor: false);
        var beforeTime = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        var with = after.ReadDetailed(frame, default);
        var afterTime = timer.Elapsed.TotalMilliseconds;
        output.WriteLine($"frames=1/1 candidates={without.Candidates}/{with.Candidates} inferred={without.Inferred}/{with.Inferred} " +
            $"filtered={without.Filtered}/{with.Filtered} rejected={without.Rejected}/{with.Rejected} " +
            $"reused={without.Reused}/{with.Reused} ms={beforeTime:F1}/{afterTime:F1}");
        Assert.Equal(without.Candidates, with.Candidates);
        Assert.Equal(0, without.Filtered);
        Assert.Equal(4, with.Filtered);
        Assert.Equal(without.Inferred - with.Filtered, with.Inferred);
        Assert.Equal(2, with.Rows.Count(row => row.Ink.Header == ChatHeader.Broadcast));
        Assert.Single(with.Rows, row => row.Ink.Header == ChatHeader.System);
        Assert.Single(with.Rows, row => row.Ink.Header == ChatHeader.Party);
        Assert.Contains(with.Rows, row => row.Text.Contains("111"));

        Assert.Throws<OperationCanceledException>(() => after.ReadDetailed(changed, new CancellationToken(true)));
        var reusedWithout = before.ReadDetailed(shifted, default, useColor: false);
        var reusedWith = after.ReadDetailed(shifted, default);
        Assert.Equal(0, reusedWith.Inferred);
        Assert.Equal(0, reusedWithout.Inferred);
        Assert.Equal(without.Inferred, reusedWithout.Reused);
        Assert.Equal(with.Inferred, reusedWith.Reused);

        var changedWith = after.ReadDetailed(changed, default);
        var changedWithout = before.ReadDetailed(changed, default, useColor: false);
        output.WriteLine($"frames=3/3 cumulativeInferred={without.Inferred + reusedWithout.Inferred + changedWithout.Inferred}/" +
            $"{with.Inferred + reusedWith.Inferred + changedWith.Inferred}; cumulativeReused=" +
            $"{without.Reused + reusedWithout.Reused + changedWithout.Reused}/{with.Reused + reusedWith.Reused + changedWith.Reused}");
        Assert.Equal(1, changedWith.Inferred);
        Assert.Equal(1, changedWithout.Inferred);
        Assert.Contains(changedWith.Rows, row => Language.Fingerprint(row.Text).Contains("2HP", StringComparison.Ordinal));
        Assert.DoesNotContain(changedWith.Rows, row => Language.Fingerprint(row.Text).Contains("1HP", StringComparison.Ordinal));
    }

    sealed class ColorFixtureTranslation : HttpMessageHandler
    {
        public readonly ConcurrentQueue<string> Requests = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Enqueue(await request.Content!.ReadAsStringAsync(token));
            return new() { Content = JsonContent.Create(new { choices = new[] { new { message = new { content = "模拟译文" } } } }) };
        }
    }

    [Fact]
    public async Task ColorBitmapAnalysisToSubtitlesMatchesTextOnlyOnKnownChannels()
    {
        using var frame = ColorChatFrame();
        using var shifted = ColorChatFrame(displaced: true);
        using var edited = ColorChatFrame(displaced: true, editTail: true);
        using var before = new LocalOcr();
        using var after = new LocalOcr();
        async Task<(string[] Bodies, int Duplicates, int Misses)> Replay(LocalOcr engine, bool useColor)
        {
            using var handler = new ColorFixtureTranslation();
            using var http = new HttpClient(handler);
            ConcurrentQueue<Message> emitted = new();
            using var ready = new SemaphoreSlim(0);
            var session = new LiveSession(new(), new("color-fixture", client: http), message =>
            {
                emitted.Enqueue(message);
                ready.Release();
            }, _ => { }, Assert.Fail, default);
            var tracker = new ChatTracker();
            int duplicate = 0, missed = 0, expected = 0;
            foreach (var frameAndTail in new[] { (frame, "1HP"), (shifted, ""), (edited, "2HP") })
            {
                var scan = engine.ReadDetailed(frameAndTail.Item1, default, useColor);
                var rows = ChatParser.Parse(scan.Rows);
                Assert.DoesNotContain(rows, row => row.Eligible && row.Body.Contains("continuation"));
                session.AcceptScan(tracker, scan.Rows.Length, rows, expected * 1000);
                if (frameAndTail.Item2 == "")
                {
                    // Dispatch decisions are synchronous even when model responses are async.
                    duplicate += session.ChatRows - expected;
                    continue;
                }
                expected++;
                if (session.ChatRows < expected || !await ready.WaitAsync(TimeSpan.FromSeconds(4))) missed++;
            }
            var messages = emitted.ToArray();
            var originals = messages.Select(message => Language.Fingerprint(message.Original)).ToArray();
            Assert.Equal(new[] { "1HP", "2HP" }, originals);
            Assert.All(messages, m => Assert.Equal("模拟译文", m.Translation));
            Assert.Equal(2, handler.Requests.Count);
            if (useColor)
            {
                Assert.All(messages, m => Assert.Equal("全体", ChatLine.NormalizeChannel(m.Channel!)));
                Assert.All(messages, m => Assert.False(m.FromSelf));
            }
            Assert.Equal(0, duplicate);
            Assert.Equal(0, missed);
            return (originals, duplicate, missed);
        }
        var textOnly = await Replay(before, false);
        var useColor = await Replay(after, true);
        output.WriteLine($"frames=3/3, subtitles={textOnly.Bodies.Length}/{useColor.Bodies.Length}, " +
            $"duplicates={textOnly.Duplicates}/{useColor.Duplicates}, missed={textOnly.Misses}/{useColor.Misses}");
    }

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
    public void FrameChangesMustNotBeReplacedByALabelOnlyColorSummary()
    {
        using var a = ColorChatFrame(tail: "A");
        using var aBackground = ColorChatFrame(tail: "A", backdrop: true);
        using var b = ColorChatFrame(tail: "B");
        using var hp1 = ColorChatFrame(tail: "1HP");
        using var hp2 = ColorChatFrame(tail: "2HP");
        var shape = new FrameChanges();
        ChatInk[]? reference = null;
        int changedOutline = 0, changedLabels = 0, outlineMisses = 0, labelMisses = 0;
        foreach (var (frame, contentChanged) in new[] { (a, true), (aBackground, false), (b, true), (hp1, true), (hp2, true) })
        {
            var labels = LocalOcr.Rows(frame).Select(box => LocalOcr.AnalyzeInk(frame, box)).ToArray();
            bool outlineTrigger = shape.Changed(frame);
            bool labelTrigger = reference == null || !labels.SequenceEqual(reference);
            reference = labels;
            if (outlineTrigger) changedOutline++;
            if (labelTrigger) changedLabels++;
            if (contentChanged && !outlineTrigger) outlineMisses++;
            if (contentChanged && !labelTrigger) labelMisses++;
            if (!contentChanged) Assert.False(outlineTrigger);
        }
        output.WriteLine($"5 frames (one dark backdrop-only): existing shape triggers={changedOutline} misses={outlineMisses}; " +
            $"label-only color summary triggers={changedLabels} misses={labelMisses} before timer fallback.");
        Assert.Equal(0, outlineMisses);
        Assert.True(labelMisses >= 2);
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
        Assert.Same(parsed[^1], Assert.Single(tracker.Advance(parsed)));
        Assert.Empty(tracker.Advance(parsed));
        Assert.True(ChatParser.IsSelfLabel(parsed[^1].Speaker));
        Assert.All(parsed[..^1], row => Assert.False(ChatParser.IsSelfLabel(row.Speaker)));
    }

    [Fact]
    public void RealModelReadsSimplifiedTraditionalEnglishAndMixedRowsWithoutLatinDrift()
    {
        using var frame = new SKBitmap(560, 176, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(frame))
        {
            canvas.Clear(SKColor.Parse("#172b39"));
            using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var yahei = SKTypeface.FromFamilyName("Microsoft YaHei UI");
            using var jhenghei = SKTypeface.FromFamilyName("Microsoft JhengHei UI");
            using var segoe = SKTypeface.FromFamilyName("Segoe UI");
            using var scFont = new SKFont(yahei, 20);
            using var tcFont = new SKFont(jhenghei, 20);
            using var enFont = new SKFont(segoe, 20);
            canvas.DrawText("(队伍) 圣祈: 准备进点，中路有两个", 14, 34, SKTextAlign.Left, scFont, paint);
            canvas.DrawText("(隊伍) 蘇法: 繞後小心，剛聽到腳步", 14, 72, SKTextAlign.Left, tcFont, paint);
            canvas.DrawText("(Team) Brim: I'll smoke CT", 14, 110, SKTextAlign.Left, enFont, paint);
            canvas.DrawText("(隊伍) 聖祈: I'll wall mid, 等我", 14, 148, SKTextAlign.Left, tcFont, paint);
        }
        using var engine = new LocalOcr();
        var lines = engine.Read(frame, CancellationToken.None);
        output.WriteLine(string.Join(Environment.NewLine, lines));
        Assert.Equal(4, lines.Length);
        Assert.Contains("准备进点，中路有两个", lines[0], StringComparison.Ordinal);
        Assert.Contains("繞後小心，剛聽到腳步", lines[1], StringComparison.Ordinal);
        var parsed = ChatParser.Parse(lines);
        Assert.Equal(4, parsed.Count);
        Assert.All(parsed, row => Assert.True(row.Eligible));
        Assert.Equal(new[] { "队伍", "队伍", "TEAM", "队伍" },
            parsed.Select(row => ChatLine.NormalizeChannel(row.Channel)));
        Assert.Equal("准备进点,中路有两个", parsed[0].Body);
        Assert.Equal("繞後小心,剛聽到腳步", parsed[1].Body);
        Assert.Equal("I'll smoke CT", parsed[2].Body);
        Assert.Equal(ActionKind.Translate, Language.Classify(parsed[2].Body, Source.Chat));
        Assert.Contains("I'll wall mid", parsed[3].Body, StringComparison.Ordinal);
        Assert.Contains("等我", parsed[3].Body, StringComparison.Ordinal);
    }

    [Fact]
    public void ChannelFilteringStopsWrappedNoticesButLeavesLiteralEnglishLabelsOrdinary()
    {
        var rows = ChatParser.Parse([
            "（隊伍）甲：系统有问题", "请等一下",
            "[ 系統 ] 我：系统通知", "通知续行",
            "（廣播）我：广播通知", "广播续行",
            "( 全體玩家 ) 乙：好了", "(Broadcast) Charlie: ok",
            "(System) Dana: normal", "(Team) Eli: hello", "(All) Fred: all"
        ]).Where(row => row.Eligible).ToArray();
        Assert.Equal(new[] { "系统有问题 请等一下", "好了", "ok", "normal", "hello", "all" },
            rows.Select(row => row.Body));

        var tracker = new ChatTracker();
        Assert.Same(rows[^1], Assert.Single(tracker.Advance(rows, 0, out var first)));
        Assert.Equal(6, first.Retained);
        Assert.Empty(tracker.Advance(rows, 220, out var stable));
        Assert.Equal(6, stable.Retained);
    }

    [Fact]
    public void ScrollingAndEqualTailReusePixelsWithoutRewinding()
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
        Assert.Equal("Watch flank", Assert.Single(tracker.Advance(ChatParser.Parse(initial))).Body);

        // The same two lines moved down and a second copy of line one arrived.
        var next = engine.Read(moved, default, out boxes, out reused);
        Assert.Equal((3, 3), (boxes, reused));
        Assert.Equal(new[] { initial[0], initial[1], initial[0] }, next);
        Assert.Empty(tracker.Advance(ChatParser.Parse(next), 100, out var unchanged));
        Assert.Equal(2, unchanged.Retained);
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

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public void StaticScansKeepTheSamePackedInputsUntilEviction(int lines)
    {
        using var frame = new SKBitmap(480, 360, SKColorType.Bgra8888, SKAlphaType.Opaque);
        frame.Erase(SKColors.Black);
        using (var canvas = new SKCanvas(frame))
        using (var paint = new SKPaint { Color = SKColors.White })
            for (int i = 0; i < lines; i++)
                for (int x = 0; x < 30 + i; x++)
                    canvas.DrawRect(8 + 9 * x, 4 + 22 * i, 3, 12, paint);

        List<SKBitmap> inputs = [];
        using var engine = new LocalOcr((crop, _) => { inputs.Add(crop); return new(""); });
        Assert.Equal(lines, engine.ReadDetailed(frame, default).Inferred);
        int cropBytes = inputs.Sum(crop => crop.ByteCount);
        for (int i = 0; i < 50; i++) engine.ReadDetailed(frame, default);
        const int scans = 256;
        int reused = 0;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < scans; i++) reused += engine.ReadDetailed(frame, default).Reused;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        timer.Stop();
        output.WriteLine($"static scans={scans} reused={reused} packed bytes/scan={cropBytes} " +
            $"managed bytes/scan={allocated / scans} ms/scan={timer.Elapsed.TotalMilliseconds / scans:F4} " +
            $"original inputs retained={inputs.Count(crop => crop.Handle != 0)}");
        Assert.Equal(lines * scans, reused);
        Assert.Equal(lines, inputs.Count);
        Assert.All(inputs, crop => Assert.NotEqual(0, crop.Handle));
        engine.ClearCache();
        Assert.All(inputs, crop => Assert.Equal(0, crop.Handle));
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

    [Fact]
    public void ColoredInputPromptsNeverDispatchEvenInsideCaptureRegion()
    {
        using var engine = new LocalOcr();
        using var face = SKTypeface.FromFamilyName("Microsoft YaHei UI");
        using var paint = new SKPaint { IsAntialias = true };
        using var api = new OfflineChatStub();
        var session = new LiveSession(new(), api.Services, _ => Assert.Fail(), _ => { }, Assert.Fail, default);
        foreach (string label in new[] { "所有玩家", "全体玩家", "全體玩家" })
        foreach (int size in new[] { 16, 18, 20, 22, 24 })
        {
            using var frame = new SKBitmap(560, 60, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var canvas = new SKCanvas(frame);
            using var font = new SKFont(face, size);
            canvas.Clear(SKColor.Parse("#201418"));
            paint.Color = Blue;
            canvas.DrawText(label, 14, 40, SKTextAlign.Left, font, paint);
            paint.Color = SKColors.White;
            canvas.DrawText(": hold flank", 18 + font.MeasureText(label), 40, SKTextAlign.Left, font, paint);
            var tracker = new ChatTracker();
            LiveSession.PendingChat? pending = null;
            for (int i = 0; i < 2; i++)
            {
                var scan = engine.ReadDetailed(frame, default);
                var (checkedScan, rows) = engine.RefineTail(scan, ChatParser.Parse(scan.Rows), null, default);
                Assert.NotEmpty(Assert.Single(checkedScan.Rows).Text);
                Assert.DoesNotContain(rows, row => row.Eligible);
                session.ProcessChatScan(tracker, ref pending, checkedScan, rows, 220L * session.Scans, i == 0, frame);
                Assert.Null(pending);
            }
        }
        Assert.Empty(api.Prompts);
        Assert.Equal(0, session.ChatRows);
    }

    [Fact]
    public void NonDictionaryNicknameRecoversCleanWhiteBodyAndStableInkSpeaker()
    {
        using var engine = new LocalOcr();
        using var face = SKTypeface.FromFamilyName("Microsoft YaHei UI");
        using var font = new SKFont(face, 22);
        using var paint = new SKPaint { IsAntialias = true };

        SKBitmap Render(string background, params (string Channel, SKColor Color, string Speaker, string Body)[] rows)
        {
            var bmp = new SKBitmap(560, 26 + rows.Length * 36, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var canvas = new SKCanvas(bmp);
            canvas.Clear(SKColor.Parse(background));
            float y = 32;
            foreach (var (channel, color, speaker, body) in rows)
            {
                float x = 14;
                paint.Color = color;
                canvas.DrawText(channel, x, y, SKTextAlign.Left, font, paint);
                x += font.MeasureText(channel) + 14;
                canvas.DrawText(speaker, x, y, SKTextAlign.Left, font, paint);
                x += font.MeasureText(speaker) + 8;
                paint.Color = SKColors.White;
                canvas.DrawText(": " + body, x, y, SKTextAlign.Left, font, paint);
                y += 36;
            }
            return bmp;
        }

        using var frame1 = Render("#201418",
            ("(廣播)", Gold, "系統", "ignore this"),
            ("(隊伍)", Blue, "ТестИмя", "smoke"),
            ("(所有玩家)", Red, "ИгрокАбв", "noob clove"));
        var scan1 = engine.ReadDetailed(frame1, default);
        var parsed1 = ChatParser.Parse(scan1.Rows);
        var players1 = parsed1.Where(r => r.Eligible).ToArray();
        Assert.Equal(2, players1.Length);
        Assert.True(players1[0].Segmented);
        Assert.Equal("队伍", ChatLine.NormalizeChannel(players1[0].Channel));
        Assert.Equal("smoke", players1[0].Body.Trim());
        Assert.Equal("全体", ChatLine.NormalizeChannel(players1[1].Channel));
        Assert.Equal("noob clove", players1[1].Body.Trim());

        var tracker = new ChatTracker();
        var emitted1 = tracker.Advance(parsed1).ToArray();
        Assert.Single(emitted1);
        Assert.Equal("noob clove", emitted1[0].Body.Trim());

        // Slightly different backdrop must keep matching the same ink speaker without duplicating.
        using var frame2 = Render("#2a1920",
            ("(隊伍)", Blue, "ТестИмя", "smoke"),
            ("(所有玩家)", Red, "ИгрокАбв", "noob clove"));
        var parsed2 = ChatParser.Parse(engine.ReadDetailed(frame2, default).Rows);
        Assert.Empty(tracker.Advance(parsed2));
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
