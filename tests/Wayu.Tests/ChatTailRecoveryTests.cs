using System.Diagnostics;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace Wayu.Tests;

public sealed class ChatTailRecoveryTests(ITestOutputHelper output)
{
    // Moving crops model a chat box that scrolls up as new lines arrive. The
    // separate paint ID lets a failed and a readable OCR sample share strokes.
    readonly record struct Crop(string Text, int Paint, ChatHeader Header = ChatHeader.All);
    static readonly Crop First = new("(所有玩家) Alpha: ready", 1);
    static readonly Crop Lost = new("", 2);
    static readonly Crop Short = new("(所有玩家) Bravo: hi", 2);
    static readonly Crop Next = new("(所有玩家) Charlie: hold", 3);

    sealed class VisualFrames : IDisposable
    {
        internal readonly ChatTracker Tracker = new();
        internal readonly List<Message> Captions = [];
        internal readonly OfflineChatStub Api = new();
        readonly LiveSession session;
        LiveSession.PendingChat? pending;
        long sample;

        internal VisualFrames() => session = new(new(), Api.Services, Captions.Add, _ => { }, Assert.Fail, default);

        internal void Scan(long now, params Crop[] crops)
        {
            using var image = new SKBitmap(200, 160, SKColorType.Bgra8888, SKAlphaType.Opaque);
            image.Erase(SKColors.Black);
            var rows = new OcrRow[crops.Length];
            for (int i = 0; i < crops.Length; i++)
            {
                var crop = crops[i];
                int top = 155 - (crops.Length - i) * 26;
                var rect = new SKRectI(6, top, 150, top + 20);
                for (int y = 3; y < 16; y++)
                for (int x = 3; x < rect.Width - 3; x++)
                {
                    if ((x + y + (x > 121 ? crop.Paint : 0)) % 5 > 1) continue;
                    image.SetPixel(x + rect.Left, y + top, x < 106 ? SKColors.Red : SKColors.White);
                }
                rows[i] = new(crop.Text, rect, new(crop.Header), Enumerable.Repeat(.98f, crop.Text.Length).ToArray(), ++sample);
            }
            session.TrackFrame(image, now);
            var scan = new OcrScan(rows, rows.Length, 0, rows.Length, 0, rows.Count(r => r.Text.Length == 0));
            session.ProcessChatScan(Tracker, ref pending, scan, ChatParser.Parse(rows), now, true, image);
        }

        internal void Start()
        {
            Scan(0, First);
            Scan(220, First);
            Assert.Equal("ready", Assert.Single(Captions).Original);
        }

        public void Dispose() => Api.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedTailNeedsBothTheSameStrokesAndItsConfirmedPredecessor(bool unreadableAnchor)
    {
        using var frames = new VisualFrames();
        frames.Start();
        var anchor = unreadableAnchor ? First with { Text = "" } : First;
        frames.Scan(440, anchor, Lost);
        frames.Scan(2000, anchor, Lost);
        Assert.Single(frames.Api.Prompts);
        frames.Scan(7600, anchor, Short, Next);
        Assert.Equal(new[] { "ready", "hi" }, frames.Captions.Select(c => c.Original));
        Assert.Equal(440, frames.Captions[1].At);
        Assert.Equal(2, frames.Tracker.Count);
        frames.Scan(7820, anchor, Short, Next);
        frames.Scan(8040, First, Short, Next);
        frames.Scan(8260, Short);
        Assert.Equal(new[] { "ready", "hi", "hold" }, frames.Captions.Select(c => c.Original));
        Assert.Equal(3, frames.Captions.Select(c => c.Id).Distinct().Count());
        Assert.Equal(3, frames.Tracker.Count);
        Assert.Equal(3, frames.Api.Prompts.Count);
    }

    [Theory]
    [InlineData("without-failure")]
    [InlineData("different-text")]
    [InlineData("different-anchor")]
    [InlineData("conflicting-label")]
    [InlineData("same-outline")]
    [InlineData("no-anchor")]
    [InlineData("notice")]
    [InlineData("draft")]
    [InlineData("different-color")]
    [InlineData("expired")]
    [InlineData("black")]
    [InlineData("ambiguous")]
    public void UnprovenMiddleRowsStaySilent(string scenario)
    {
        using var frames = new VisualFrames();
        frames.Start();
        var lost = scenario switch
        {
            "different-text" => Lost with { Paint = 4 },
            "notice" => Lost with { Header = ChatHeader.Broadcast },
            "draft" => Lost with { Text = "队伍: typing" },
            "different-color" => Lost with { Header = ChatHeader.Team },
            _ => Lost
        };
        if (scenario == "no-anchor") frames.Scan(440, lost);
        else if (scenario != "without-failure") frames.Scan(440, First, lost);
        if (scenario == "black") frames.Scan(660);
        if (scenario == "expired") frames.Scan(9000, First, lost);
        long when = scenario == "expired" ? 10441 : 1100;
        Crop[] rows = scenario switch
        {
            "ambiguous" => [First, Short, new("(所有玩家) Third: wait", 2), Next],
            "different-anchor" => [First with { Paint = 4 }, Short, Next],
            "conflicting-label" => [First, Short with { Text = "(队伍) Bravo: hi" }, Next],
            "same-outline" => [First, Short, Next with { Paint = 2 }],
            _ => [First, Short, Next]
        };
        frames.Scan(when, rows);
        frames.Scan(when + 220, rows);
        Assert.Equal(new[] { "ready", "hold" }, frames.Captions.Select(c => c.Original));
        Assert.Equal(2, frames.Api.Prompts.Count);
    }

    [Fact]
    public void SuccessfulNextReadOfJustTheMissingLineUsesNormalConfirmation()
    {
        using var frames = new VisualFrames();
        frames.Start();
        frames.Scan(440, First, Lost);
        frames.Scan(660, First, Short);
        Assert.Single(frames.Api.Prompts);
        frames.Scan(880, First, Short);
        frames.Scan(1100, First, Short, Next);
        frames.Scan(1320, First, Short, Next);
        Assert.Equal(new[] { "ready", "hi", "hold" }, frames.Captions.Select(c => c.Original));
        Assert.Equal(3, frames.Api.Prompts.Count);
    }

    static ChatLine L(string text) => new("Team", "Fixture", text);

    sealed class ChatFrames
    {
        readonly ChatTracker tracker = new();
        LiveSession.PendingChat? pending;
        internal readonly List<Message> Subtitles = [];
        readonly LiveSession session;

        internal ChatFrames(ModelServices? services = null) =>
            session = new(new() { ChatChineseFilter = false }, services ?? new(""), Subtitles.Add, _ => { }, Assert.Fail, default);

        internal void Scan(params ChatLine[] rows)
        {
            OcrScan scan = new(rows.Select(r => new OcrRow(r.Body)).ToArray(), rows.Length, 0, rows.Length, 0, 0);
            session.ProcessChatScan(tracker, ref pending, scan, rows, session.Scans * 220L, changed: true);
        }

        internal int Registered => tracker.Count;
    }

    [Fact]
    public void RapidAppendConfirmsPreviousTailAndKeepsNewTailPending()
    {
        using var api = new OfflineChatStub();
        var frames = new ChatFrames(api.Services);
        var first = new ChatLine("所有玩家", "Alpha", "watch flank");
        var second = new ChatLine("所有玩家", "Bravo", "gg");
        frames.Scan(first);
        Assert.Empty(api.Prompts);
        frames.Scan(first, second);
        Assert.Equal(first.Body, Assert.Single(frames.Subtitles).Original);
        Assert.Equal(0, frames.Subtitles[0].At);
        Assert.Single(api.Prompts);
        frames.Scan(first, second);
        frames.Scan(first, second);
        frames.Scan(first);
        frames.Scan();
        frames.Scan(first, second);
        Assert.Equal(new[] { first.Body, second.Body }, frames.Subtitles.Select(m => m.Original));
        Assert.Equal(2, frames.Registered);
        Assert.Equal(2, api.Prompts.Count);
    }

    [Fact]
    public void ScrollingBurstConfirmsOnlyPriorTailsEvenWhenRowCountStaysFlat()
    {
        var frames = new ChatFrames();
        var a = L("甲");
        var b = L("甲") with { Speaker = "Other" };
        var c = L("丙");
        frames.Scan(L("旧前缀"), a);
        frames.Scan(a, b);
        frames.Scan(b, c);
        frames.Scan(b, c);
        frames.Scan(c);
        Assert.Equal(new[] { "甲", "甲", "丙" }, frames.Subtitles.Select(m => m.Original));
        Assert.Equal(new[] { "Fixture", "Other", "Fixture" }, frames.Subtitles.Select(m => m.Speaker));
        Assert.Equal(4, frames.Registered);
    }

    [Theory]
    [InlineData("Team", "Other")]
    [InlineData("All", "Fixture")]
    [InlineData("广播", "Fixture")]
    public void UnrelatedOrExcludedMatchCannotConfirmPreviousTail(string channel, string speaker)
    {
        var frames = new ChatFrames();
        var a = L("甲");
        var b = L("乙");
        var other = new ChatLine(channel, speaker, a.Body);
        frames.Scan(a);
        frames.Scan(other, b);
        Assert.Empty(frames.Subtitles);
        frames.Scan(other, b);
        Assert.Equal(b.Body, Assert.Single(frames.Subtitles).Original);
    }

    [Fact]
    public void OldMatchingPrefixCannotConfirmClippedPendingRow()
    {
        var frames = new ChatFrames();
        ChatLine[] history = [L("甲"), L("乙"), L("丙"), L("丁")];
        foreach (var line in history)
        {
            frames.Scan(line);
            frames.Scan(line);
        }
        // Outside the recent three, a lone row is ambiguous until history returns.
        frames.Scan(history[0]);
        var fresh = L("戊");
        frames.Scan([.. history, fresh]);
        frames.Scan([.. history, fresh]);
        Assert.Equal(5, frames.Registered);
        Assert.Equal(new[] { "甲", "乙", "丙", "丁", "戊" }, frames.Subtitles.Select(m => m.Original));
    }

    [Fact]
    public void ExpandingHistoryAboveSameTailAndRepeatedBodyDoNotBackfill()
    {
        var frames = new ChatFrames();
        var a = L("甲");
        var b = L("乙");
        frames.Scan(a, b);
        frames.Scan(L("旧前缀"), a, b);
        Assert.Equal(b.Body, Assert.Single(frames.Subtitles).Original);
        frames.Scan(a, b, b);
        frames.Scan(a, b);
        frames.Scan(b);
        Assert.Equal(b.Body, Assert.Single(frames.Subtitles).Original);
        Assert.Equal(2, frames.Registered);
    }

    [Fact]
    public void OnlyPreviousTailIsRecoveredWhenSeveralNewLinesArriveTogether()
    {
        var frames = new ChatFrames();
        var a = L("甲");
        var b = L("乙");
        var c = L("丙");
        frames.Scan(a);
        frames.Scan(a, b, c);
        frames.Scan(a, b, c);
        frames.Scan(b);
        Assert.Equal(new[] { a.Body, c.Body }, frames.Subtitles.Select(m => m.Original));
        Assert.Equal(3, frames.Registered);
    }

    [Fact]
    public void LiveChatDoesNotRepublishClippedOrEqualTail()
    {
        List<Message> subtitles = [];
        var session = new LiveSession(new() { ChatChineseFilter = false }, new(""), subtitles.Add, _ => { }, Assert.Fail, default);
        var tracker = new ChatTracker();
        ChatLine a=L("第一条"), b=L("第二条"), c=L("同文");
        session.AcceptScan(tracker,1,[a],0);
        session.AcceptScan(tracker,2,[a,b],0);
        session.AcceptScan(tracker,3,[a,b,c],0);
        session.AcceptScan(tracker,2,[a,b],220);
        session.AcceptScan(tracker,4,[a,b,c,c with {}],440);
        session.AcceptScan(tracker,4,[a,b,c,c],660);
        Assert.Equal(new[] {a.Body,b.Body,c.Body},subtitles.Select(m=>m.Original));
        Assert.Equal(new long[] {0,0,0},subtitles.Select(m=>m.At));
        Assert.Equal(3,subtitles.Select(m=>m.Id).Distinct().Count());
        Assert.Equal(0,session.Translator.Stats.Calls);
    }

    [Fact]
    public void DoesNotBackfillAnUnseenRowAboveTheRememberedTail()
    {
        var tracker = new ChatTracker();
        ChatLine a=L("go B"), b=L("wait"), c=L("cover me"), d=L("rotate"), x=L("hold mid");
        tracker.Advance([a,b,c,d],0,out _);
        Assert.Empty(tracker.Advance([a,b,c],220,out _));
        Assert.Empty(tracker.Advance([a,b,c,x,d],440,out _));
    }

    [Fact]
    public void TailRecoveryMatrix()
    {
        string[] groups = ["head","middle","tail","same-tail","blank-tail","scroll-tail","no-new"];
        int[] cases = new int[groups.Length], failed = new int[groups.Length];
        long ticks = 0, allocated = 0;
        List<string> mismatches = [];
        for (int g = 0; g < groups.Length; g++)
        for (int n = g == 1 ? 3 : 2; n <= 15; n++)
        {
            cases[g]++;

            var current = new ChatTracker();
            var full = Enumerable.Range(1,n).Select(i => L($"message {i}")).ToArray();
            int absent = g == 0 ? 0 : g == 1 ? n / 2 : n - 1;
            var clip = full.Where((_,i) => i != absent).ToArray();
            var next = g == 3 ? full[^1] with {} : L("new tail");
            ChatLine[] final = g == 6 ? full : g == 5 ? [.. full.Skip(1), next] : [..full,next];

            ChatLine[] Scan(long at, ChatLine[] rows)
            {
                long b = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                ChatLine[] result = current.Advance(rows,at,out _);
                ticks += Stopwatch.GetTimestamp()-start;
                allocated += GC.GetAllocatedBytesForCurrentThread()-b;
                return result;
            }
            Assert.Same(full[0], Assert.Single(Scan(0,[full[0]])));
            Assert.Same(full[^1], Assert.Single(Scan(1,full)));
            Assert.Empty(Scan(220,clip));
            if(g == 4) Assert.Empty(Scan(440,[]));
            var actual = Scan(660,final);
            if (g is 3 or 6 ? actual.Length != 0 : actual.Length != 1 || !ReferenceEquals(actual[0],next))
            {
                failed[g]++;
                mismatches.Add($"{groups[g]} n={n}: [{string.Join(',',actual.Select(row => Array.FindIndex(final,r=>ReferenceEquals(r,row))))}]");
            }
            Assert.Empty(Scan(880,final));
        }
        for (int i=0;i<groups.Length;i++) output.WriteLine($"{groups[i]} failed={failed[i]}/{cases[i]}");
        output.WriteLine($"tail-first failed={failed.Sum()}/{cases.Sum()} matcherMs={TimeSpan.FromSeconds((double)ticks/Stopwatch.Frequency).TotalMilliseconds:F2} allocatedBytes={allocated}");
        Assert.True(mismatches.Count == 0,string.Join("; ",mismatches));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrderedCropsRemainSuppressedAcrossBlankFrames(bool middle)
    {
        var tracker = new ChatTracker();
        ChatLine a=L("go B"), b=L("wait"), c=L("cover me"), d=L("rotate"), x=L("hold mid");
        ChatLine[] initial = middle ? [a,b,c] : [a,b,c,d];
        Assert.Same(initial[^1], Assert.Single(tracker.Advance(initial,0,out _)));
        var crop = tracker.Advance(middle ? [a,c] : [a,b],220,out _);
        Assert.Empty(crop);
        Assert.Empty(tracker.Advance([],440,out _));
        Assert.Same(middle ? d : x, Assert.Single(tracker.Advance(middle ? [a,b,c,d] : [a,b,c,d,x],660,out _)));
        if (middle)
        {
            tracker = new();
            tracker.Advance([a,c],0,out _);
            Assert.Same(d, Assert.Single(tracker.Advance([a,b,c,d],220,out _)));
        }
    }

}
