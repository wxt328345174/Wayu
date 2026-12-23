namespace Wayu.Tests;

public sealed class ModelSchedulerTests
{
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    static void Fill(ModelScheduler scheduler, ModelScheduler.Usage usage)
    {
        for (int i = 0; i < 4; i++) Assert.True(scheduler.TryEnter(default, usage));
        Assert.False(scheduler.TryEnter(default, usage));
        Assert.Equal(4, scheduler.Active);
        Assert.Equal(4, usage.Active);
    }

    [Fact]
    public async Task FreeSlotsAndZeroWaitProbesCompleteInline()
    {
        var scheduler = new ModelScheduler();
        var usage = new ModelScheduler.Usage();
        for (int i = 0; i < 5; i++)
        {
            var result = scheduler.WaitAsync(Source.Voice, default, 0, usage);
            Assert.True(result.IsCompletedSuccessfully);
            Assert.Equal(i < 4, await result);
        }
        Assert.Equal(4, usage.Peak);
        Assert.Equal(4, usage.TotalPeak);
        Assert.Equal(0, usage.OtherPeak);
        Assert.Throws<InvalidOperationException>(() => scheduler.Release());
        Assert.Throws<InvalidOperationException>(() => scheduler.Release(new ModelScheduler.Usage()));
        for (int i = 0; i < 4; i++) scheduler.Release(usage);
        Assert.Equal(0, usage.Active);
        Assert.Equal(0, scheduler.Active);
        Assert.Throws<InvalidOperationException>(() => scheduler.Release(usage));
    }

    [Fact]
    public async Task HandOffIsFifoWithinLanesAndGivesTextEveryThirdTurn()
    {
        var scheduler = new ModelScheduler();
        for (int i = 0; i < 4; i++) Assert.True(scheduler.TryEnter(default));
        Task<bool> Queue(Source source) => scheduler.WaitAsync(source, default).AsTask();
        var firstChat = Queue(Source.Chat);
        var firstTeam = Queue(Source.Voice);
        var secondChat = Queue(Source.Chat);
        var secondTeam = Queue(Source.Voice);
        var firstPress = Queue(Source.Dictation);
        var secondPress = Queue(Source.Dictation);
        var thirdPress = Queue(Source.Dictation);
        var order = new[] { firstPress, secondPress, firstChat, thirdPress, firstTeam, secondChat, secondTeam };
        for (int i = 0; i < order.Length; i++)
        {
            scheduler.Release();
            Assert.False(scheduler.TryEnter(default));
            Assert.True(await order[i].WaitAsync(Deadline));
            Assert.All(order.Skip(i + 1), task => Assert.False(task.IsCompleted));
        }
        for (int i = 0; i < 4; i++) scheduler.Release();
        Assert.Equal(0, scheduler.Active);
    }

    [Fact]
    public async Task CancelingOldWaitersLeavesLateCallsChargedToTheirOriginalSession()
    {
        var scheduler = new ModelScheduler();
        var old = new ModelScheduler.Usage();
        var current = new ModelScheduler.Usage();
        using var stop = new CancellationTokenSource();
        for (int i = 0; i < 4; i++) Assert.True(scheduler.TryEnter(stop.Token, old));
        var waiting = scheduler.WaitAsync(Source.Dictation, stop.Token, usage: old).AsTask();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Deadline));
        Assert.Equal(4, old.Active);
        Assert.Throws<OperationCanceledException>(() => scheduler.TryEnter(stop.Token, current));
        var next = scheduler.WaitAsync(Source.Chat, default, usage: current).AsTask();
        Assert.False(next.IsCompleted);
        Assert.Equal(4, current.OtherPeak);
        Assert.Equal(0, current.TotalPeak);
        Assert.Equal(0, current.OverlapPeak);
        scheduler.Release(old);
        Assert.True(await next.WaitAsync(Deadline));
        Assert.Equal(3, old.Active);
        Assert.Equal(1, current.Active);
        Assert.Equal(1, current.Peak);
        Assert.Equal(4, current.TotalPeak);
        Assert.Equal(4, current.OverlapPeak);
        Assert.Equal(4, old.OverlapPeak);
        await Task.Delay(15);
        for (int i = 0; i < 3; i++) scheduler.Release(old);
        Assert.True(current.OverlapMs > 0);
        Assert.Equal(old.OverlapMs, current.OverlapMs);
        Assert.Equal(0, old.Active);
        Assert.Equal(1, scheduler.Active);
        scheduler.Release(current);
        Assert.Equal(0, scheduler.Active);
    }

    [Fact]
    public async Task ExpiredOrCanceledAudioDoesNotUseUpTheTwoAudioTurns()
    {
        var scheduler = new ModelScheduler();
        var busy = new ModelScheduler.Usage();
        var withdrawn = new ModelScheduler.Usage();
        Fill(scheduler, busy);
        var text = scheduler.WaitAsync(Source.Chat, default).AsTask();
        using var cancel = new CancellationTokenSource();
        var press = scheduler.WaitAsync(Source.Dictation, cancel.Token, usage: withdrawn).AsTask();
        var clip = scheduler.WaitAsync(Source.Voice, default, 1, withdrawn).AsTask();
        var next = scheduler.WaitAsync(Source.Voice, default).AsTask();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => press.WaitAsync(Deadline));
        Assert.False(await clip.WaitAsync(Deadline));
        Assert.Equal(0, withdrawn.Peak);
        scheduler.Release(busy);
        Assert.True(await next.WaitAsync(Deadline));
        Assert.False(text.IsCompleted);
        scheduler.Release();
        Assert.True(await text.WaitAsync(Deadline));
        scheduler.Release();
        for (int i = 0; i < 3; i++) scheduler.Release(busy);
        Assert.Equal(0, scheduler.Active);
    }

    [Fact]
    public async Task CancellationAndTimeoutRacingHandOffCannotDuplicateOrLoseSlots()
    {
        var scheduler = new ModelScheduler();
        var busy = new ModelScheduler.Usage();
        var racing = new ModelScheduler.Usage();
        for (int round = 0; round < 24; round++)
        {
            Fill(scheduler, busy);
            using var stop = new CancellationTokenSource();
            var attempts = Enumerable.Range(0, 4)
                .Select(_ => scheduler.WaitAsync(Source.Voice, stop.Token, 1, racing).AsTask()).ToArray();
            var turn = scheduler.WaitAsync(Source.Chat, default).AsTask();
            var release = Task.Run(() =>
            {
                for (int i = 0; i < 4; i++) scheduler.Release(busy);
            });
            var cancel = Task.Run(stop.Cancel);
            await Task.WhenAll(release, cancel).WaitAsync(Deadline);
            foreach (var attempt in attempts)
            {
                try
                {
                    if (await attempt.WaitAsync(Deadline)) scheduler.Release(racing);
                }
                catch (OperationCanceledException ex) { Assert.Equal(stop.Token, ex.CancellationToken); }
            }
            Assert.True(await turn.WaitAsync(Deadline));
            Assert.Equal(0, busy.Active);
            Assert.Equal(0, racing.Active);
            Assert.Equal(1, scheduler.Active);
            scheduler.Release();
            Assert.Equal(0, scheduler.Active);
        }
    }
}
