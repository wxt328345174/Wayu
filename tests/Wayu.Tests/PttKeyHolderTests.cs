using System.Collections.Concurrent;

namespace Wayu.Tests;

public class PttKeyHolderTests
{
    readonly ConcurrentQueue<PttKeyHolder.Input> keys = new();
    uint Insert(PttKeyHolder.Input[] inputs) { keys.Enqueue(Assert.Single(inputs)); return 1; }

    [Theory]
    [InlineData(0x56, 0)]
    [InlineData(0xA3, 1)]
    [InlineData(0xA5, 1)]
    public async Task PairsKeysOnceWithScanCode(int key, uint flags)
    {
        List<int> delay = [];
        var holder = new PttKeyHolder(Insert, _ => 47, (ms, _) => { delay.Add(ms); return Task.CompletedTask; });
        var lease = await holder.AcquireAsync(key, 80, 120, default);
        await lease.DisposeAsync();
        await lease.DisposeAsync();
        Assert.Equal([80, 120], delay);
        Assert.Equal([flags, flags + 2], keys.Select(k => k.Flags));
        Assert.All(keys, k => { Assert.Equal(key, k.Key); Assert.Equal(47, k.Scan); });
    }

    [Fact]
    public async Task CancelDuringWarmup()
    {
        using var cts = new CancellationTokenSource();
        var holder = new PttKeyHolder(Insert, _ => 47, (_, ct) => { cts.Cancel(); return Task.FromCanceled(ct); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => holder.AcquireAsync('V', 80, 120, cts.Token));
        Assert.Equal([0u, 2u], keys.Select(k => k.Flags));
    }

    [Fact]
    public async Task WatchdogAndFailedDown()
    {
        foreach (int k in new[] { 0, 4, 5, 6 }) Assert.False(TalkKey.ValidPtt(k));
        var failed = new PttKeyHolder(keys => { Insert(keys); return 0; }, _ => 1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => failed.AcquireAsync('V', 0, 0, default));
        Assert.Single(keys);
        keys.Clear();
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = new PttKeyHolder(inputs =>
        {
            Insert(inputs);
            if (inputs[0].Flags == 2) signal.TrySetResult();
            return 1;
        }, _ => 47, watchdogMs: 15);
        var lease = await holder.AcquireAsync('V', 0, 0, default);
        await signal.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await lease.DisposeAsync();
        Assert.Equal([0u, 2u], keys.Select(k => k.Flags));
    }

    [Fact]
    public async Task PttDownChecksPermissionButUpAlwaysReleases()
    {
        bool permitted=false;
        var holder=new PttKeyHolder(Insert,_=>47,(_,_)=>Task.CompletedTask,allowDown:_=>permitted);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>holder.AcquireAsync('V',0,0,default));
        Assert.Empty(keys);
        permitted=true;
        var lease=await holder.AcquireAsync('V',0,0,default);
        permitted=false;
        await lease.DisposeAsync();
        Assert.Equal(new[]{0u,2u},keys.Select(k=>k.Flags));
    }

    [Fact]
    public async Task ConcurrentCancelDoesNotFinishUntilTheWinningKeyUpActuallyReturns()
    {
        using var cancel=new CancellationTokenSource();
        using var release=new ManualResetEventSlim();
        var upEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder=new PttKeyHolder(inputs=>{
            Insert(inputs);
            if(inputs[0].Flags==2){upEntered.TrySetResult();if(!release.Wait(TimeSpan.FromSeconds(5)))throw new TimeoutException();}
            return 1;
        },_=>47,(_,_)=>Task.CompletedTask);
        var lease=await holder.AcquireAsync('V',0,0,cancel.Token);
        var dispose=Task.Run(async()=>await lease.DisposeAsync());
        await upEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var cancelling=Task.Run(()=>{cancelEntered.TrySetResult();cancel.Cancel();});
        try
        {
            await cancelEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Task.Delay(40);
            Assert.False(cancelling.IsCompleted);
        }
        finally{release.Set();}
        await Task.WhenAll(dispose,cancelling).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(new[]{0u,2u},keys.Select(k=>k.Flags));
    }
}
