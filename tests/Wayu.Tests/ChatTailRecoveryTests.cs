using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace Wayu.Tests;

public sealed class ChatTailRecoveryTests(ITestOutputHelper output)
{
    static ChatLine L(string text) => new("Team", "Fixture", text);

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
