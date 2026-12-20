using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Wayu.Tests;

public sealed class ChatTailRecoveryTests(ITestOutputHelper output)
{
    static ChatLine L(string text) => new("Team", "Fixture", text);

    sealed class ChatFrames
    {
        readonly ChatTracker tracker = new();
        LiveSession.PendingChat? pending;
        internal readonly List<Message> Subtitles = [];
        readonly LiveSession session;

        internal ChatFrames(ModelServices? services = null) =>
            session = new(new(), services ?? new(""), Subtitles.Add, _ => { }, Assert.Fail, default);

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
        var session = new LiveSession(new(), new(""), subtitles.Add, _ => { }, Assert.Fail, default);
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
