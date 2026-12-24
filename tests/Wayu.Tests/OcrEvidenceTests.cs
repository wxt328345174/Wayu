using System.Text;
using SkiaSharp;

namespace Wayu.Tests;

public class OcrEvidenceTests
{
    static OcrRow Read(string text, params char[] weak)
    {
        var scores = Enumerable.Repeat(.99f, text.Length).ToArray();
        foreach (char c in weak) scores[text.LastIndexOf(c)] = .45f;
        return new(text, Scores: scores);
    }

    [Fact]
    public void DictionaryEntriesMapThroughTrimmingWidthChangesAndSurrogatePairs()
    {
        const string raw = "  （隊伍） Ｎｏｖａ ：   ﬃ𠀀e\u0301ｌｌ０  ";
        var glyphs = raw.EnumerateRunes().Select(r => r.ToString()).ToArray();
        var scores = glyphs.Select(c => c switch { "ｖ" => .35f, "０" => .48f, "𠀀" => .93f, _ => .99f }).ToArray();
        var row = OcrRow.Decode(glyphs, scores) with { Sample = 41 };
        Assert.Equal(raw.Trim(), row.Text);
        Assert.Equal(row.Text.Length, row.Scores!.Length);
        var line = Assert.Single(ChatParser.Parse(new[] { row }));
        Assert.Equal(("Nova", "ffi𠀀éll0", "ﬃ𠀀e\u0301ｌｌ０"), (line.Speaker, line.Body, line.DisplayBody));
        var e = Assert.IsType<ChatEvidence>(line.Evidence);
        Assert.True(e.ExplicitChannel);
        Assert.Equal(line.Speaker.Length, e.Speaker.Length);
        Assert.Equal(.35f, e.Speaker[2]);
        Assert.Equal(line.Body.Length, e.Body.Length);
        Assert.All(e.Body[..3], score => Assert.True(float.IsNaN(score)));
        Assert.Equal(.93f, e.Body[3]);
        Assert.Equal(.93f, e.Body[4]);
        Assert.True(float.IsNaN(e.Body[5]));
        Assert.Equal(.48f, e.Body[^1]);
        Assert.Equal(41L, e.BodySample(e.Body.Length - 1));
    }

    [Fact]
    public void UnmappedScoresNeverAuthorizeAChangeAndColorRecoveryIsMarked()
    {
        Assert.Empty(OcrRow.Decode(["x", "y"], [.60f, .74f]).Text);
        Assert.Empty(OcrRow.Decode(["x"], []).Text);
        var mismatch = OcrRow.Decode(["(队伍) Peer: ", "wait"], [.99f]);
        var plain = Assert.Single(ChatParser.Parse(new[] { mismatch }));
        Assert.Equal("wait", plain.Body);
        Assert.Null(plain.Evidence);
        var ink = new ChatInk(ChatHeader.Team);
        var recovered = Assert.Single(ChatParser.Parse(new[] { Read("Peer: wait") with { Ink = ink } }));
        Assert.Equal("队伍", recovered.Channel);
        Assert.False(recovered.Evidence!.ExplicitChannel);
        var noScores = Assert.Single(ChatParser.Parse(new OcrRow[] { new("Peer: wait", Ink: ink) }));
        Assert.False(noScores.Evidence!.ExplicitChannel);
        var explicitAll = Assert.Single(ChatParser.Parse(new[] { Read("(全体) Peer: wait") with { Ink = ink } }));
        Assert.True(explicitAll.Evidence!.ExplicitChannel);
        Assert.Equal("全体", explicitAll.Channel);
    }

    // Synthetic strokes go through the real row detector and pixel cache. Give
    // each row a different width so a retry on the wrong crop is detectable.
    static SKBitmap Frame(int count = 1)
    {
        var image = new SKBitmap(160, count * 20, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(image);
        canvas.Clear(SKColor.Parse("#172B39"));
        using var paint = new SKPaint { Color = SKColors.White };
        for (int row = 0; row < count; row++)
            for (int i = 0; i < 12 + row; i++)
                canvas.DrawRect(12 + i * 6, 5 + 20 * row, 2, 10, paint);
        return image;
    }

    const string Blue = "#9AC6DA", Red = "#F05C57";

    static void PaintHeader(SKBitmap image, string color, int row = 0, int glyphs = 8, bool self = false)
    {
        using var canvas = new SKCanvas(image);
        using var paint = new SKPaint { Color = SKColor.Parse(color) };
        for (int i = 0; i < glyphs; i++)
        {
            if (self && i == 4) paint.Color = SKColor.Parse("#EAEEB2");
            canvas.DrawRect(12 + i * 6, 5 + 20 * row, 2, 10, paint);
        }
    }

    static (OcrScan Scan, List<ChatLine> Parsed) Scan(LocalOcr engine, SKBitmap frame, string? nickname = null)
    {
        var scan = engine.ReadDetailed(frame, default);
        return engine.RefineTail(scan, ChatParser.Parse(scan.Rows), nickname, default);
    }

    [Theory]
    [InlineData(Blue, "队伍")]
    [InlineData(Blue, "所有玩家")]
    [InlineData(Red, "所有玩家")]
    public void BarSuffixRereadsRequireTheSamePrintedHeader(string color, string channel)
    {
        var tracker = new ChatTracker();
        ChatLine Player(string name, int glyphs)
        {
            using var frame = Frame();
            PaintHeader(frame, color, glyphs: glyphs);
            using var engine = new LocalOcr((_, _) => Read($"({channel}) {name}: ok"));
            var line = Assert.Single(Scan(engine, frame).Parsed);
            Assert.True(line.Evidence!.HeaderInk.Width > 0);
            return line;
        }
        var first = Player("Cometll", 8);
        var reread = Player("Cometllll", 8);
        var other = Player("Cometllll", 9);
        Assert.Equal(first.Evidence!.HeaderInk, reread.Evidence!.HeaderInk);
        Assert.NotEqual(first.Evidence.HeaderInk, other.Evidence!.HeaderInk);
        Assert.Single(tracker.Advance([first]));
        Assert.Empty(tracker.Advance([reread]));
        Assert.Same(other, Assert.Single(tracker.Advance([other])));
    }

    [Fact]
    public void HeaderAtLeftEdgeCanCorroborateAReadingButNeverSupplyAMissingChannel()
    {
        using var frame = Frame();
        PaintHeader(frame, Blue);
        using var edge = new SKBitmap();
        Assert.True(frame.ExtractSubset(edge, new(12, 0, frame.Width, frame.Height)));
        using var engine = new LocalOcr((_, _) => Read("(队伍) Cometll: ok"));
        var original = Assert.Single(Scan(engine, frame).Parsed);
        var scan = engine.ReadDetailed(edge, default);
        var row = Assert.Single(scan.Rows);
        Assert.Equal(ChatHeader.Unknown, row.Ink.Header);
        Assert.True(row.HeaderInk.Width > 0);
        Assert.Equal(original.Evidence!.HeaderInk, row.HeaderInk);
        Assert.Empty(ChatParser.Parse([row with { Text = "Cometll: ok" }]));
    }

    [Fact]
    public void AScrolledSubsetReusesOnlyTheVisiblePixelsInTheSameFormat()
    {
        using var frame = Frame();
        using var wide = new SKBitmap(240, 70, frame.ColorType, frame.AlphaType);
        wide.Erase(SKColors.Black);
        using (var canvas = new SKCanvas(wide)) canvas.DrawBitmap(frame, 25, 22);
        using var view = new SKBitmap();
        Assert.True(wide.ExtractSubset(view, new(9, 13, 220, 60)));
        Assert.NotEqual(frame.RowBytes, view.RowBytes);
        using var engine = new LocalOcr((_, _) => new("row"));
        var first = Assert.Single(engine.ReadDetailed(frame, default).Rows);
        var box = Assert.Single(LocalOcr.Rows(view));
        Assert.NotEqual(first.Bounds, box);
        view.SetPixel(box.Right, box.Top, SKColors.Black);
        var moved = engine.ReadDetailed(view, default);
        Assert.Equal(1, moved.Reused);
        Assert.Equal(first.Sample, Assert.Single(moved.Rows).Sample);
        view.SetPixel(box.Right - 1, box.Bottom - 1, SKColors.Black);
        Assert.Equal(1, engine.ReadDetailed(view, default).Inferred);
        using var converted = view.Copy(SKColorType.Rgba8888);
        Assert.Equal(1, engine.ReadDetailed(converted, default).Inferred);
        Assert.Equal(1, engine.ReadDetailed(converted, default).Reused);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PartialFailureReleasesOnlyFreshCropsAndKeepsPreviousReviewEligibility(bool cancel)
    {
        using var frame = Frame();
        using var extra = Frame(2);
        using var stop = new CancellationTokenSource();
        List<SKBitmap> inputs = [];
        using var engine = new LocalOcr((crop, _) =>
        {
            inputs.Add(crop);
            if (inputs.Count == 1) return Read("(队伍) Peer: hell0", '0');
            if (inputs.Count == 2)
            {
                if (!cancel) throw new InvalidOperationException();
                stop.Cancel();
            }
            return Read("(队伍) Peer: hello");
        });
        var original = engine.ReadDetailed(frame, default);
        if (cancel) Assert.Throws<OperationCanceledException>(() => engine.ReadDetailed(extra, stop.Token));
        else Assert.Throws<InvalidOperationException>(() => engine.ReadDetailed(extra, stop.Token));
        Assert.NotEqual(0, inputs[0].Handle);
        Assert.Equal(0, inputs[1].Handle);
        var (revised, _) = engine.RefineTail(original, ChatParser.Parse(original.Rows), null, default);
        Assert.Equal(OcrReview.Body, revised.Review);
        Assert.Equal(1, engine.ReadDetailed(frame, default).Reused);
        engine.ClearCache();
        Assert.All(inputs, crop => Assert.Equal(0, crop.Handle));
    }

    [Fact]
    public void RepeatedRowsKeepTheirFirstSampleAndCannotGainASecondReview()
    {
        using var single = Frame();
        using var pair = Frame(2);
        using (var canvas = new SKCanvas(pair)) canvas.DrawBitmap(single, 0, 20);
        List<SKBitmap> inputs = [];
        using var engine = new LocalOcr((crop, _) =>
        {
            inputs.Add(crop);
            return Read("(队伍) Peer: hell0", '0');
        });
        var initial = engine.ReadDetailed(pair, default);
        Assert.Equal(2, initial.Inferred);
        var reused = engine.ReadDetailed(pair, default);
        Assert.Equal(2, reused.Reused);
        Assert.All(reused.Rows, row => Assert.Equal(initial.Rows[0].Sample, row.Sample));
        Assert.NotEqual(0, inputs[0].Handle);
        Assert.Equal(0, inputs[1].Handle);
        // A fresh upper row must not make the repeated weak tail eligible again.
        pair.SetPixel(12, 5, SKColors.Yellow);
        var (mixed, _) = Scan(engine, pair);
        Assert.Equal((1, 1, OcrReview.None), (mixed.Reused, mixed.Inferred, mixed.Review));
        Assert.Equal(1, engine.ReadDetailed(single, default).Reused);
        Assert.NotEqual(0, inputs[0].Handle);
        engine.ClearCache();
        Assert.All(inputs, crop => Assert.Equal(0, crop.Handle));
    }

    [Fact]
    public void RealModelProvidesWordAndSpeakerScoresOnSyntheticChat()
    {
        using var screen = ChatFixture.Screen();
        var r = ChatFixture.Chat;
        using var frame = new SKBitmap();
        Assert.True(screen.ExtractSubset(frame, new SKRectI(r.X, r.Y, r.Right, r.Bottom)));
        using var engine = new LocalOcr();
        var first = Scan(engine, frame);
        Assert.Equal(4, first.Parsed.Count);
        Assert.All(first.Parsed, line =>
        {
            var e = Assert.IsType<ChatEvidence>(line.Evidence);
            Assert.Equal(line.Speaker.Length, e.Speaker.Length);
            Assert.Equal(line.Body.Length, e.Body.Length);
            Assert.All(e.Speaker.Concat(e.Body), score => Assert.InRange(score, 0f, 1f));
            Assert.True(e.SpeakerSample > 0);
        });
        var again = Scan(engine, frame);
        Assert.Equal((4, 0), (again.Scan.Reused, again.Scan.Inferred));
        Assert.Equal(first.Parsed[^1], again.Parsed[^1]);
    }

    [Theory]
    [InlineData("(队伍) Peer: hell0", '0', "(队伍) Peer: hello", "Peer", "hello", false)]
    [InlineData("(队伍) Peer: 请等找", '找', "(队伍) Peer: 请等我", "Peer", "请等我", false)]
    [InlineData("(队伍) Noxa: wait", 'x', "(队伍) Nova: wait", "Nova", "wait", true)]
    public void OneContrastPassSelectsAWholeReadingAndReusesIt(string first, char weak, string second,
        string speaker, string body, bool authorChanged)
    {
        using var frame = Frame();
        int calls = 0;
        using var engine = new LocalOcr((crop, _) =>
        {
            if (++calls == 1)
            {
                Assert.Equal(SKColor.Parse("#172B39"), crop.GetPixel(0, 0));
                return Read(first, weak);
            }
            Assert.Equal(SKColors.Black, crop.GetPixel(0, 0));
            return Read(second);
        });
        var (scan, parsed) = Scan(engine, frame, "Nova");
        Assert.Equal(2, scan.Inferred);
        Assert.Equal(authorChanged ? OcrReview.Author : OcrReview.Body, scan.Review);
        Assert.Equal(second, Assert.Single(scan.Rows).Text);
        var line = Assert.Single(parsed);
        Assert.Equal((speaker, body), (line.Speaker, line.Body));
        Assert.Equal(scan.Rows[0].Sample, line.Evidence!.SpeakerSample);
        var again = Scan(engine, frame, "Nova");
        Assert.Equal((1, 0, 2), (again.Scan.Reused, again.Scan.Inferred, calls));
        Assert.Equal(OcrReview.None, again.Scan.Review);
        Assert.Equal(line, Assert.Single(again.Parsed));
        Assert.Same(scan.Rows[0].Scores, again.Scan.Rows[0].Scores);
    }

    [Fact]
    public void OnlyTheUncertainContinuationIsReviewedAndItsSampleSurvivesHeaderChanges()
    {
        using var frame = Frame(2);
        int calls = 0;
        int continuationWidth = 0;
        using var engine = new LocalOcr((crop, _) =>
        {
            switch (++calls)
            {
                case 2: continuationWidth = crop.Width; return Read("hell0", '0');
                case 3: Assert.Equal(continuationWidth, crop.Width); return Read("hello");
                default: return Read("(队伍) Peer: say");
            }
        });
        var (scan, parsed) = Scan(engine, frame);
        Assert.Equal(3, scan.Inferred);
        Assert.Equal(OcrReview.Body, scan.Review);
        var line = Assert.Single(parsed);
        Assert.Equal("say hello", line.Body);
        var e = line.Evidence!;
        Assert.Equal(line.Body.Length, e.Body.Length);
        Assert.True(float.IsNaN(e.Body[3]));
        Assert.Equal(0L, e.BodySample(3));
        Assert.Equal(scan.Rows[0].Sample, e.BodySample(0));
        Assert.Equal(scan.Rows[1].Sample, e.BodySample(8));
        frame.SetPixel(12, 5, SKColor.Parse("#FEFEFE"));
        var next = Scan(engine, frame);
        Assert.Equal((1, 1, 4), (next.Scan.Reused, next.Scan.Inferred, calls));
        var newer = Assert.Single(next.Parsed).Evidence!;
        Assert.NotEqual(e.SpeakerSample, newer.SpeakerSample);
        Assert.Equal(e.BodySample(8), newer.BodySample(8));
    }

    [Theory]
    [InlineData("(队伍) Peer: hello", "")]
    [InlineData("(队伍) Peer: he1l0", "10")]
    [InlineData("队伍：hell0", "0")]
    [InlineData("(队伍) Peer:", "r")]
    [InlineData("(群組) Peer: hell0", "0")]
    [InlineData("(广播) Peer: hell0", "0")]
    [InlineData("(系統) Peer: hell0", "0")]
    [InlineData("hell0", "0")]
    public void NoReviewForUncertainBoundariesNoticesDraftsOrHighConfidence(string raw, string weak)
    {
        using var frame = Frame();
        int calls = 0;
        using var engine = new LocalOcr((_, _) => { calls++; return Read(raw, weak.ToCharArray()); });
        var scan = Scan(engine, frame, "Peer").Scan;
        Assert.Equal((1, OcrReview.None), (scan.Inferred, scan.Review));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void HistoryAndNonTailRowsNeverTriggerASecondPass()
    {
        foreach (bool history in new[] { false, true })
        {
            using var frame = Frame(3);
            int calls = 0;
            using var engine = new LocalOcr((_, _) => ++calls switch
            {
                1 => Read("(队伍) Peer: hell0", '0'),
                2 => Read("(广播) done"),
                _ => Read(history ? "(系统) done" : "(全体) Peer: wait")
            });
            var scan = Scan(engine, frame).Scan;
            Assert.Equal((3, OcrReview.None), (scan.Inferred, scan.Review));
            Assert.Equal(3, calls);
        }
    }

    [Theory]
    [InlineData("hell0", '0', "(队伍) Peer: hell0")]
    [InlineData("hell0", '0', "(全体) Peer: hello")]
    [InlineData("hell0", '0', "(队伍) Other: hello")]
    [InlineData("hell0", '0', "队伍：hello")]
    [InlineData("hell0", '0', "(系统) Peer: hello")]
    [InlineData("hell0", '0', "(队伍) Peer: hallo")]
    [InlineData("go A", 'A', "(队伍) Peer: go B")]
    [InlineData("120 HP", '2', "(队伍) Peer: 150 HP")]
    public void UnsafeRereadCannotChangeTheMessageOrRepeatOnAStaticFrame(string body, char weak, string retry)
    {
        using var frame = Frame();
        int calls = 0;
        using var engine = new LocalOcr((_, _) => ++calls == 1 ? Read("(队伍) Peer: " + body, weak) : Read(retry));
        var (scan, parsed) = Scan(engine, frame);
        Assert.Equal(2, scan.Inferred);
        Assert.Equal(OcrReview.Kept, scan.Review);
        Assert.Equal("(队伍) Peer: " + body, Assert.Single(scan.Rows).Text);
        Assert.Equal(body, Assert.Single(parsed).Body);
        var again = Scan(engine, frame);
        Assert.Equal(OcrReview.None, again.Scan.Review);
        Assert.Equal(body, Assert.Single(again.Parsed).Body);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void RejectedContrastReadingReportsFailureAndPreservesTheFirstReading()
    {
        using var frame = Frame();
        int calls = 0;
        using var engine = new LocalOcr((_, _) => ++calls == 1
            ? Read("(队伍) Peer: hell0", '0')
            : OcrRow.Decode(["a", "b"], [.31f, .42f]));
        var (scan, parsed) = Scan(engine, frame);
        Assert.Equal((2, OcrReview.Failed), (scan.Inferred, scan.Review));
        Assert.Equal("hell0", Assert.Single(parsed).Body);
        var again = Scan(engine, frame);
        Assert.Equal((0, OcrReview.None), (again.Scan.Inferred, again.Scan.Review));
        Assert.Equal(scan.Rows, again.Scan.Rows);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("", Blue, "(队伍) Peer: hi", "hi", false)]
    [InlineData("", Red, "(所有玩家) Peer: sage", "sage", false)]
    [InlineData("", Blue, "(全体) 我: hi", "hi", true)]
    [InlineData("(隊伍) Peer sage", Blue, "(隊伍) Peer：sage", "sage", false)]
    [InlineData("(全体) Peer:", Red, "(全体) Peer: hi", "hi", false)]
    public void OnlyACompleteSecondReadingCanRecoverTheBottomPlayer(string initial, string ink, string second,
        string body, bool self)
    {
        using var frame = Frame();
        PaintHeader(frame, ink, self: self);
        int calls = 0;
        using var engine = new LocalOcr((crop, _) =>
        {
            if (++calls == 1) return Read(initial);
            Assert.Equal(SKColors.Black, crop.GetPixel(0, 0));
            return Read(second);
        });
        var first = engine.ReadDetailed(frame, default);
        Assert.Equal(initial.Length == 0 ? 1 : 0, first.Rejected);
        var (scan, parsed) = engine.RefineTail(first, ChatParser.Parse(first.Rows), null, default);
        Assert.Equal((2, 0, OcrReview.Body), (scan.Inferred, scan.Rejected, scan.Review));
        Assert.Equal(second, Assert.Single(scan.Rows).Text);
        var player = Assert.Single(parsed);
        Assert.Equal(body, player.Body);
        Assert.Equal(self, player.ColorSelf);
        Assert.Equal(scan.Rows[0].Sample, player.Evidence!.SpeakerSample);
        if (!self) Assert.True(player.Evidence.HeaderInk.Width > 0);
        var again = Scan(engine, frame);
        Assert.Equal((1, 0, 0, 2), (again.Scan.Reused, again.Scan.Inferred, again.Scan.Rejected, calls));
        Assert.Equal(player, Assert.Single(again.Parsed));
    }

    [Fact]
    public void FailedBottomPlayerTakesTheOnlyReviewBeforeAnEarlierWeakGlyph()
    {
        using var frame = Frame(2);
        PaintHeader(frame, Red, row: 1);
        int calls = 0, width = 0;
        using var engine = new LocalOcr((crop, _) =>
        {
            if (++calls == 1) return Read("(队伍) Peer: hell0", '0');
            if (calls == 2) { width = crop.Width; return new(""); }
            Assert.Equal(width, crop.Width);
            return Read("(所有玩家) Other: hi");
        });
        var first = engine.ReadDetailed(frame, default);
        var before = ChatParser.Parse(first.Rows);
        var (scan, parsed) = engine.RefineTail(first, before, null, default);
        Assert.Equal((3, 0, OcrReview.Body), (scan.Inferred, scan.Rejected, scan.Review));
        Assert.Equal(Assert.Single(before), parsed[0]);
        Assert.Equal("hi", parsed[1].Body);
        Assert.Equal(first.Rows[0], scan.Rows[0]);
        engine.RefineTail(scan, parsed, null, default);
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData("(队伍)", true)]
    [InlineData("(所有玩家)", true)]
    [InlineData("队伍", false)]
    [InlineData("群组", false)]
    [InlineData("(广播)", false)]
    [InlineData("(系统)", false)]
    [InlineData("(群組)", false)]
    [InlineData("(新标签)", false)]
    public void EmptyRowRequiresSeparateNameAndConfirmedChannel(string label, bool accepted)
    {
        using var frame = Frame();
        PaintHeader(frame, Blue);
        using var canvas = new SKCanvas(frame);
        using var paint = new SKPaint { Color = SKColor.Parse("#172B39") };
        canvas.DrawRect(36, 5, 2, 10, paint);
        int calls = 0;
        using var engine = new LocalOcr((_, _) => ++calls switch
        {
            1 => new(""),
            2 => Read("hold flank"),
            3 => Read(label),
            _ => new("")
        });
        var scan = engine.ReadDetailed(frame, default);
        Assert.Equal(3, calls);
        var rows = ChatParser.Parse(scan.Rows);
        if (accepted)
        {
            var player = Assert.Single(rows);
            Assert.True(player.Segmented && player.Eligible);
            Assert.Equal("hold flank", player.Body);
            Assert.All(player.Evidence!.Speaker, s => Assert.True(float.IsNaN(s)));
        }
        else Assert.DoesNotContain(rows, r => r.Eligible);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WeakNameAndClearNameMatchOnlyOnSameStrokes(bool clearFirst)
    {
        using var frame = Frame();
        PaintHeader(frame, Blue);
        int calls = 0;
        using var weak = new LocalOcr((_, _) => ++calls == 1
            ? Read("(队伍) Pxr: hold flank", 'P', 'x', 'r') : Read("hold flank"));
        using var clear = new LocalOcr((_, _) => Read("(队伍) Peer: hold flank"));
        var a = Assert.Single(Scan(weak, frame).Parsed);
        var b = Assert.Single(Scan(clear, frame).Parsed);
        Assert.True(a.Segmented);
        Assert.Equal("Pxr", a.Speaker);
        Assert.Equal("Peer", b.Speaker);
        Assert.Equal(2, calls);
        var tracker = new ChatTracker();
        Assert.Single(tracker.Advance([clearFirst ? b : a]));
        Assert.Empty(tracker.Advance([clearFirst ? a : b]));
        Assert.Equal(1, tracker.Count);
    }

    [Theory]
    [InlineData("队伍：draft", 8)]
    [InlineData("所有玩家：draft", 8)]
    [InlineData("全体：draft", 8)]
    [InlineData("(队伍): draft", 8)]
    [InlineData("(广播) notice", 8)]
    [InlineData("(群組) Peer: hello", 8)]
    [InlineData("(系統) Peer: hello", 8)]
    [InlineData("(新频道) Peer: hello", 8)]
    [InlineData("(队伍) Peer: hello", 8)]
    [InlineData("hello", 0)]
    [InlineData("", 0)]
    [InlineData("", 4)]
    [InlineData("", 12)]
    public void DraftNoticeUnknownLabelShortPromptOrWhiteLineCannotBecomeAPlayer(string raw, int colored)
    {
        using var frame = Frame();
        PaintHeader(frame, Blue, glyphs: colored);
        int calls = 0;
        using var engine = new LocalOcr((_, _) => ++calls == 1 ? Read(raw) : Read("(队伍) Peer: fabricated"));
        var (scan, parsed) = Scan(engine, frame);
        Assert.Equal((1, OcrReview.None), (calls, scan.Review));
        Assert.DoesNotContain(parsed, line => line.Body == "fabricated");
    }

    [Theory]
    [InlineData("", "Peer: hi", false)]
    [InlineData("", "全体：draft", false)]
    [InlineData("", "(群组) Peer: hi", false)]
    [InlineData("", "(新频道) Peer: hi", false)]
    [InlineData("", "(队伍) Peer: hi", false)]
    [InlineData("", "(全体) Peer: hi", true)]
    [InlineData("(全体) Peer hi", "(全体) Peer: bye", false)]
    [InlineData("(全体) Peer:", "(全体) Other: hi", false)]
    public void ConflictingOrWeakRecoveryKeepsTheFailureCached(string raw, string retry, bool weak)
    {
        using var frame = Frame();
        PaintHeader(frame, Red);
        int calls = 0;
        using var engine = new LocalOcr((_, _) => ++calls == 1 ? Read(raw) : weak ? Read(retry, 'i') : Read(retry));
        var (scan, parsed) = Scan(engine, frame);
        Assert.Equal((2, OcrReview.Kept), (calls, scan.Review));
        Assert.Equal(raw.Length == 0 ? 1 : 0, scan.Rejected);
        Assert.Equal(raw, Assert.Single(scan.Rows).Text);
        Assert.DoesNotContain(parsed, line => line.Eligible);
        var next = Scan(engine, frame);
        Assert.Equal((1, 0, 2), (next.Scan.Reused, next.Scan.Inferred, calls));
        Assert.DoesNotContain(next.Parsed, line => line.Eligible);
    }

    [Fact]
    public void AFailedPlayerAboveNoticesIsNeverRecoveredAsTheTail()
    {
        using var frame = Frame(3);
        PaintHeader(frame, Blue);
        PaintHeader(frame, "#FFE185", row: 1);
        PaintHeader(frame, "#BAAFFF", row: 2);
        int calls = 0;
        using var engine = new LocalOcr((_, _) => ++calls == 1 ? new("") : Read("(队伍) Peer: hi"));
        var (scan, parsed) = Scan(engine, frame);
        Assert.Equal((1, 2, 1, OcrReview.None), (calls, scan.Filtered, scan.Rejected, scan.Review));
        Assert.DoesNotContain(parsed, line => line.Eligible);
    }

    [Theory]
    [InlineData(Red, "所有玩甲", "(所有玩家) Peer: gg", "所有玩家", true)]
    [InlineData(Blue, "所有玩冢", "(所有玩家) Peer: gg", "所有玩家", true)]
    [InlineData(Blue, "所有玩冢", "(队伍) Peer: gg", "所有玩冢", false)]
    [InlineData(Red, "所有玩甲", "(所有玩家) Other: gg", "所有玩甲", false)]
    [InlineData(Red, "所有玩甲", "(所有玩家) Peer: gl", "所有玩甲", false)]
    public void ChannelReviewMustConfirmTheLabelWithoutChangingTheMessage(string ink, string label,
        string retry, string expected, bool accepted)
    {
        using var frame = Frame();
        PaintHeader(frame, ink);
        int calls = 0;
        using var engine = new LocalOcr((_, _) => ++calls == 1 ? Read($"({label}) Peer: gg") : Read(retry));
        var (scan, parsed) = Scan(engine, frame);
        Assert.Equal(accepted ? OcrReview.Author : OcrReview.Kept, scan.Review);
        var player = Assert.Single(parsed);
        Assert.Equal((expected, "Peer", "gg"), (player.Channel, player.Speaker, player.Body));
        Assert.Equal(player, Assert.Single(Scan(engine, frame).Parsed));
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("(伍) ：", ": SMOKE", "(隊伍)", true, "SMOKE")]
    [InlineData("(隊伍) ：n le", ": noob clove", "(隊伍)", true, "noob clove")]
    [InlineData("(伍) ：", ": SMOKE", "(群組)", false, "")]
    [InlineData("所有玩家：hold", ": hold", "(所有玩家)", false, "")]
    public void TruncatedBracketedNonDictionaryLineRecoversViaChannelAndBodyCrops(string raw, string bodyCrop,
        string channelCrop, bool expectedRecovered, string expectedBody)
    {
        using var frame = new SKBitmap(220, 24, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(frame))
        using (var paint = new SKPaint())
        {
            canvas.Clear(SKColor.Parse("#172B39"));
            paint.Color = SKColor.Parse(Blue);
            for (int i = 0; i < 4; i++) canvas.DrawRect(12 + i * 6, 6, 2, 10, paint);
            for (int i = 0; i < 6; i++) canvas.DrawRect(44 + i * 6, 6, 2, 10, paint);
            paint.Color = SKColors.White;
            for (int i = 0; i < 6; i++) canvas.DrawRect(88 + i * 6, 6, 2, 10, paint);
        }

        int calls = 0;
        using var engine = new LocalOcr((_, _) => ++calls switch
        {
            1 => Read(raw),
            2 => Read(bodyCrop),
            _ => Read(channelCrop)
        });
        var scan = engine.ReadDetailed(frame, default);
        var parsed = ChatParser.Parse(scan.Rows);
        if (expectedRecovered)
        {
            var player = Assert.Single(parsed);
            Assert.True(player.Eligible);
            Assert.True(player.Segmented);
            Assert.Equal("队伍", ChatLine.NormalizeChannel(player.Channel));
            Assert.Equal(expectedBody, player.Body);
            Assert.Equal(3, calls);
        }
        else
        {
            Assert.DoesNotContain(parsed, line => line.Eligible);
            if (!raw.StartsWith('(')) Assert.Equal(1, calls);
        }
    }
}
