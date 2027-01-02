using System.IO;
using System.Net.Http;
using System.Text;

namespace Wayu.Tests;

public class StreamingVoiceTests
{
    static byte[] Pcm(int count, short value = 10000)
    {
        byte[] result=new byte[count*2];
        for (int i=0;i<count;i++) System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(i*2),value);
        return result;
    }
    static string Chunk(byte[] bytes) => "data: {\"output\":{\"audio\":{\"data\":\""+Convert.ToBase64String(bytes)+"\"}}}\r\n\r\n";
    const string Final="data: {\"output\":{\"finish_reason\":\"stop\"},\"usage\":{\"input_tokens\":3,\"output_tokens\":5}}\r\n\r\n";
    sealed class Fragmented(byte[] data):MemoryStream(data)
    {
        public override int Read(byte[] buffer,int offset,int count)=>base.Read(buffer,offset,Math.Min(count,1));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)=>base.ReadAsync(buffer[..Math.Min(buffer.Length,1)],token);
    }
    static BailianTtsSynthesizer Synth(HttpClient client)=>new(new(BailianTtsEndpoint.DefaultProfile() with{Workspace="test"}),"test-key",client);
    static HttpResponseMessage Response(string text)
    {
        var r=new HttpResponseMessage{Content=new StreamContent(new Fragmented(Encoding.UTF8.GetBytes(text)))};
        r.Content.Headers.ContentType=new("text/event-stream");return r;
    }
    [Fact]
    public async Task SseAlignsArbitraryFragmentationAndDoesNotReplayUrl()
    {
        var input=Pcm(1600);
        var handler=new BailianTtsSynthesizerTests.Handler(_=>Response(Chunk(input[..137])+Chunk(input[137..])+Final));
        using var http=new HttpClient(handler);using var synth=Synth(http);
        List<byte> result=[];
        var finish=await synth.ProduceAsync("Two mid",new("",110),(block,ct)=>{
            Assert.Equal(0,block.Length%2);result.AddRange(block.ToArray());return ValueTask.CompletedTask;
        },default);
        Assert.Equal(input,result.ToArray());
        Assert.Equal(input.Length,finish.PcmBytes);Assert.Equal(5,finish.Usage.Output);
        Assert.Equal(1,handler.Calls);
    }
    [Theory]
    [InlineData("truncated")]
    [InlineData("odd")]
    [InlineData("error")]
    [InlineData("badbase64")]
    [InlineData("empty")]
    public async Task RejectsInvalidOrMissingCompletion(string mode)
    {
        var text=mode switch{
            "truncated"=>Chunk(Pcm(2000)),
            "odd"=>Chunk([1,2,3])+Final,
            "error"=>Chunk(Pcm(2000))+"data: {\"code\":\"InvalidParameter\"}\n\n",
            "badbase64"=>"data: {\"output\":{\"audio\":{\"data\":\"!\"}}}\n\n"+Final,
            _=>Final};
        using var http=new HttpClient(new BailianTtsSynthesizerTests.Handler(_=>Response(text)));using var synth=Synth(http);
        await Assert.ThrowsAsync<HubException>(()=>synth.ProduceAsync("Two mid",new("",110),(_,_)=>ValueTask.CompletedTask,default));
    }
    [Fact]
    public async Task StreamingBufferPrerollsDoesNotLoseSamplesAndKeepsTail()
    {
        using var buffer=new StreamingVoiceBuffer(default);
        buffer.Append(Pcm(1000));
        Assert.False(buffer.Ready.IsCompleted);
        buffer.Append(Pcm(2000));
        await buffer.Ready.WaitAsync(TimeSpan.FromSeconds(1));
        var main=buffer.Reader(1,false,default);
        var monitor=buffer.Reader(1,true,default);
        float[] a=new float[1000], b=new float[1000];
        Assert.Equal(1000,main.Read(a));Assert.Equal(1000,monitor.Read(b));Assert.Equal(a,b);
        Assert.Equal(0,a[0]);Assert.True(a[500]>.29f);
        buffer.Append(Pcm(3000));
        buffer.Complete();
        var audio=buffer.ToAudio();
        Assert.Equal(6960,audio.Samples.Length);
        Assert.True(audio.Samples[5400]>.29f);
        Assert.Equal(0,audio.Samples[^1]);
        int read,total=1000;while((read=main.Read(a))>0)total+=read;
        Assert.Equal(audio.Samples.Length,total);
        Assert.Equal(0,main.Read(a));
    }
    [Fact]
    public void ShortCompletedAudioAndLongUnderrunAreDistinct()
    {
        using var tiny=new StreamingVoiceBuffer(default);tiny.Append(Pcm(200));tiny.Complete();
        Assert.True(tiny.Ready.IsCompletedSuccessfully);
        var r=tiny.Reader(1,false,default);Assert.Equal(1160,r.Read(new float[5000]));Assert.Equal(0,r.Read(new float[10]));
        using var stream=new StreamingVoiceBuffer(default);stream.Append(Pcm(3000));var reader=stream.Reader(1,false,default);
        Assert.Equal(2400,reader.Read(new float[2400]));
        var hold=new float[960];Assert.Equal(hold.Length,reader.Read(hold));Assert.True(hold[^1]==0);
        Assert.False(stream.Fault.IsCompleted);
        for(int n=0;n<7;n++)reader.Read(hold);
        Assert.True(stream.Fault.IsCompleted);
        Assert.Equal(0,reader.Read(hold));
    }

    sealed class FakeSynth(Func<Func<ReadOnlyMemory<byte>,CancellationToken,ValueTask>,CancellationToken,Task<StreamCompletion>> work):IStreamingSpeechSynthesizer
    {
        internal int Calls;
        public bool SupportsStreaming=>true;
        public bool IsCloud=>true;
        public Task<StreamCompletion> ProduceAsync(string text,SpeechSynthesisOptions options,Func<ReadOnlyMemory<byte>,CancellationToken,ValueTask> append,CancellationToken ct)
        {Calls++;return work(append,ct);}
        public ValueTask<SynthesizedAudio> SynthesizeAsync(string text,SpeechSynthesisOptions options,CancellationToken ct)=>throw new InvalidOperationException("Unexpected second request");
        public void Dispose(){}
    }

    // Simulates the device after validated endpoint setup; delegates to the
    // same source and PTT lifecycle callbacks as the real output engine.
    internal static async Task Consume(VoicePlaybackRequest request, bool monitor, CancellationToken ct,
        Func<StreamingVoiceBuffer.StreamReader,CancellationToken,Task>? consume=null)
    {
        var reader=request.Stream!.Reader(1,monitor,ct);
        if(consume!=null)await consume(reader,ct);
        else{
            var samples=new float[240];int n;
            while((n=reader.Read(samples))>0)await Task.Delay(1,ct);
            if(reader.Failed)throw new InvalidOperationException();
        }
        ct.ThrowIfCancellationRequested();
    }
    static VoiceSynthesisCache.CacheKey TestKey=>new("bailian",VoiceTtsCatalog.DefaultCloudModel,"Two mid","Andy_v3.1",110);
    static VoicePlaybackRequest Request=>new(default,"virtual",1,null,0);

    [Fact]
    public async Task StartsBeforeCompletionAndCachesOnlyFinishedAudio()
    {
        var first=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var produced=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache=new VoiceSynthesisCache();
        using var synth=new FakeSynth(async(append,ct)=>{
            await append(Pcm(5000),ct);
            await first.Task.WaitAsync(ct);
            Assert.False(cache.TryGet(TestKey,out _));
            await append(Pcm(2000),ct);
            produced.SetResult();
            return new(new(4,8,12),14000);
        });
        var player=new VoiceOutputPlayer(async(r,_,_,m,ct)=>await Consume(r,m,ct,async(reader,token)=>{
            float[] a=new float[1000];Assert.Equal(a.Length,reader.Read(a));
            Assert.Contains(a,x=>x>.2f);Assert.False(produced.Task.IsCompleted);
            first.SetResult();
            await produced.Task.WaitAsync(token);
            // The producer thread confirms completion (not merely last data).
            while(!r.Stream!.CompleteSuccessfully)await Task.Delay(1,token);
            while(reader.Read(a)>0){}
        }));
        var res=await StreamingVoicePlayback.PlayAsync(synth,player,Request,TestKey,cache,null,0,null,default).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1,synth.Calls);Assert.True(cache.TryGet(TestKey,out var audio));Assert.Equal(7960,audio.Samples.Length);
        Assert.True(res.FirstOutputMs>=res.BufferReadyMs);Assert.True(res.SynthDoneMs>=res.FirstOutputMs);
        Assert.Equal(0,res.Underruns);Assert.Equal(8,res.Usage.Output);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("warmup")]
    [InlineData("watchdog")]
    [InlineData("device")]
    [InlineData("disconnect")]
    public async Task CancellationFailureAndWatchdogNeverCachePartialOrStickPtt(string fault)
    {
        using var cancel=new CancellationTokenSource();
        var trace=new System.Collections.Concurrent.ConcurrentQueue<uint>();
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playing=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache=new VoiceSynthesisCache();
        using var synth=new FakeSynth(async(append,ct)=>{
            if(fault=="before"){ready.SetResult();await Task.Delay(Timeout.Infinite,ct);}
            await append(Pcm(4000),ct);ready.TrySetResult();
            if(fault=="disconnect"){await playing.Task.WaitAsync(ct);throw new HubException("disconnected",reason:"invalid_response");}
            await Task.Delay(Timeout.Infinite,ct);
            return default;
        });
        var holder=new PttKeyHolder(inputs=>{trace.Enqueue(inputs[0].Flags);return 1;},_=>1,
            (ms,ct)=>fault=="warmup"&&ms==80?Task.Delay(Timeout.Infinite,ct):Task.CompletedTask,
            watchdogMs:fault=="watchdog"?50:15000);
        var player=new VoiceOutputPlayer(async(r,id,g,m,ct)=>{
            if(fault=="device")throw new InvalidOperationException("device");
            await Consume(r,m,ct,async(reader,token)=>{
                var a=new float[1000];reader.Read(a);playing.TrySetResult();await Task.Delay(Timeout.Infinite,token);
            });
        });
        var task=StreamingVoicePlayback.PlayAsync(synth,player,Request,TestKey,cache,holder,'V',null,cancel.Token);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if(fault=="before")cancel.Cancel();
        if(fault=="after"){await playing.Task.WaitAsync(TimeSpan.FromSeconds(2));cancel.Cancel();}
        if(fault=="warmup"){
            for(int i=0;i<400&&trace.IsEmpty;i++)await Task.Delay(5);
            Assert.False(trace.IsEmpty);cancel.Cancel();
        }
        var ex=await Record.ExceptionAsync(async()=>await task.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.NotNull(ex);Assert.IsNotType<TimeoutException>(ex);
        Assert.False(cache.TryGet(TestKey,out _));Assert.Equal(1,synth.Calls);
        Assert.Equal(fault is "before"?Array.Empty<uint>():new[]{0u,2u},trace.ToArray());
    }

    [Fact]
    public async Task SameDeviceCannotBeReusedWhileCanceledDriverIsStillStopping()
    {
        var enter=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var player=new VoiceOutputPlayer((r,id,g,m,ct)=>{enter.TrySetResult();return stop.Task;});
        using var cancel=new CancellationTokenSource();
        var req=new VoicePlaybackRequest(new([.5f],24000),"wire",1,null,0);
        var first=player.PlayAsync(req,cancel.Token);
        await enter.Task.WaitAsync(TimeSpan.FromSeconds(2));cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>first.WaitAsync(TimeSpan.FromSeconds(2)));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>player.PlayAsync(req,default));
        stop.SetResult();
        for(int i=0;;i++)
        {
            try{await player.PlayAsync(req,default).WaitAsync(TimeSpan.FromSeconds(2));break;}
            catch(InvalidOperationException)when(i<100){await Task.Delay(10);}
        }
    }

    [Fact]
    public async Task MonitorFailureDoesNotInterruptMainOrAcquireSecondPtt()
    {
        using var synth=new FakeSynth(async(append,ct)=>{await append(Pcm(6000),ct);return new(default,12000);});
        int down=0,up=0,faults=0;
        var holder=new PttKeyHolder(keys=>{if(keys[0].Flags==0)Interlocked.Increment(ref down);else Interlocked.Increment(ref up);return 1;},_=>1,(_,_)=>Task.CompletedTask);
        var player=new VoiceOutputPlayer(async(r,id,g,m,ct)=>{
            if(m)throw new InvalidOperationException();
            await Consume(r,m,ct);
        });
        await StreamingVoicePlayback.PlayAsync(synth,player,Request with{MonitorDeviceId="ear",MonitorGain=.5f,MonitorFailed=()=>Interlocked.Increment(ref faults)},
            TestKey,new(),holder,'V',null,default).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal((1,1,1),(down,up,faults));
    }

    [Fact]
    public async Task SseTerminalUrlDoesNotRepeatAnAlreadyReceivedAudio()
    {
        var body=Chunk(Pcm(2200))+"data: {\"output\":{\"finish_reason\":\"stop\",\"audio\":{\"url\":\"https://bucket.aliyuncs.com/a\"}}}\n\n";
        var handler=new BailianTtsSynthesizerTests.Handler(_=>Response(body));
        using var http=new HttpClient(handler);using var synth=Synth(http);
        int bytes=0;await synth.ProduceAsync("Two mid",new("",110),(p,_)=>{bytes+=p.Length;return ValueTask.CompletedTask;},default);
        Assert.Equal(4400,bytes);Assert.Equal(1,handler.Calls);
    }


    [Fact]
    public async Task RejectsWrongFormatOrExcessiveEventWithoutDeliveringContainerBytes()
    {
        byte[] fakeWav="RIFFxxxxWAVE"u8.ToArray();
        foreach(var response in new[]{Chunk(fakeWav)+Final,
            "data: {\"output\":{\"audio\":{\"sample_rate\":16000,\"data\":\"AQI=\"}}}\n\n"+Final}){
            using var http=new HttpClient(new BailianTtsSynthesizerTests.Handler(_=>Response(response)));using var synth=Synth(http);
            int received=0;
            await Assert.ThrowsAsync<HubException>(()=>synth.ProduceAsync("Two mid",new("",110),(p,_)=>{received+=p.Length;return ValueTask.CompletedTask;},default));
            Assert.Equal(0,received);
        }
        const int limit=StreamingVoiceBuffer.MaxRawBytes;
        string huge="data: "+new string('x',(limit+2)/3*4+65537)+"\n";
        using var client=new HttpClient(new BailianTtsSynthesizerTests.Handler(_=>new(){Content=new StringContent(huge,Encoding.UTF8,"text/event-stream")}));
        using var tts=Synth(client);
        var ex=await Assert.ThrowsAsync<HubException>(()=>tts.ProduceAsync("Two mid",new("",110),(_,_)=>ValueTask.CompletedTask,default));
        Assert.Equal("response_too_large",ex.Reason);
    }


    [Fact]
    public void RecoveredUnderrunDoesNotLoseOrRepeatSourceSamples()
    {
        using var buffer=new StreamingVoiceBuffer(default);
        buffer.Append(Pcm(3000,10000));
        var main=buffer.Reader(1,false,default);float[] first=new float[2520];
        Assert.Equal(first.Length,main.Read(first));
        var gap=new float[240];Assert.Equal(gap.Length,main.Read(gap));Assert.All(gap,x=>Assert.Equal(0,x));
        buffer.Append(Pcm(3000,20000));buffer.Complete();
        var audio=buffer.ToAudio();
        List<float> actual=new(first);float[] chunk=new float[240];int n;
        while((n=main.Read(chunk))>0)actual.AddRange(chunk[..n]);
        Assert.Equal(audio.Samples,actual.ToArray());Assert.Equal(1,buffer.Underruns);Assert.Equal(10,buffer.GapMs);
    }
    [Fact]
    public async Task FullAndCachedPlaybackAlsoCancelWhenPttWatchdogReleases()
    {
        var trace=new System.Collections.Concurrent.ConcurrentQueue<uint>();
        var holder=new PttKeyHolder(keys=>{trace.Enqueue(keys[0].Flags);return 1;},_=>1,(_,_)=>Task.CompletedTask,watchdogMs:40);
        var player=new VoiceOutputPlayer((_,_,_,_,ct)=>Task.Delay(Timeout.Infinite,ct));
        var ex=await Assert.ThrowsAsync<HubException>(()=>StreamingVoicePlayback.PlayCompleteAsync(player,
            new(new([.5f],24000),"wire",1,null,0),holder,'V',null,default).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("timeout",ex.Reason);Assert.Equal(new[]{0u,2u},trace.ToArray());
    }
    [Fact]
    public async Task TerminalUrlFallbackUsesOnePostAndOneUnauthenticatedDownload()
    {
        var pcm=Pcm(2000);
        string body="data: {\"output\":{\"finish_reason\":\"stop\",\"audio\":{\"url\":\"https://bucket.aliyuncs.com/a\"}}}\n\n";
        var handler=new BailianTtsSynthesizerTests.Handler(req=>{
            if(req.Method==HttpMethod.Post)return Response(body);
            Assert.Equal(HttpMethod.Get,req.Method);Assert.Null(req.Headers.Authorization);
            return new(){Content=new ByteArrayContent(pcm)};
        });
        using var http=new HttpClient(handler);using var synth=Synth(http);
        int bytes=0;await synth.ProduceAsync("Two mid",new("",110),(p,_)=>{bytes+=p.Length;return ValueTask.CompletedTask;},default);
        Assert.Equal(pcm.Length,bytes);Assert.Equal(2,handler.Calls);
    }




    sealed class StreamOutput(Func<VoicePlaybackRequest,CancellationToken,Task> play):IStreamingVoiceOutputPlayer
    {
        public Task PlayAsync(VoicePlaybackRequest r,CancellationToken token)=>throw new InvalidOperationException();
        public Task PlayStreamAsync(VoicePlaybackRequest r,CancellationToken token)=>play(r,token);
    }

    [Theory]
    [InlineData(EnglishDeliveryTarget.Earphones,"ok")]
    [InlineData(EnglishDeliveryTarget.Game,"ok")]
    [InlineData(EnglishDeliveryTarget.Both,"ok")]
    [InlineData(EnglishDeliveryTarget.Both,"local")]
    [InlineData(EnglishDeliveryTarget.Both,"underrun")]
    [InlineData(EnglishDeliveryTarget.Both,"held")]
    public async Task DeliveryStreamSharesProducerAndIsolatesFailures(EnglishDeliveryTarget target,string fault)
    {
        var mode=new AudioSelections(new(GameDeviceKind.SarRx),new(GameDeviceKind.SarTx),"mic","ear",target,"ear",60);
        using var deadline=new CancellationTokenSource(5000);
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int started=0,held=1;
        var cache=new VoiceSynthesisCache();
        using var synth=new FakeSynth(async(append,ct)=>{
            await append(Pcm(5000),ct);
            await ready.Task.WaitAsync(ct);
            await append(Pcm(2000),ct);
            return new(default,14000);
        });
        StreamOutput Player(bool game)=>new(async(r,ct)=>{
            Assert.Equal(game ? .82f : .67f, r.OutputGain);
            var stream=r.Stream!;
            var reader=stream.Reader(1,false,ct,abortOwnerOnUnderrun:false);
            Assert.True(r.IsolateReader);
            if(game&&fault=="underrun")
            {
                float[] block=new float[240];
                while(reader.Read(block)>0)ct.ThrowIfCancellationRequested();
                Assert.True(reader.Failed);
                Assert.False(stream.Fault.IsCompleted);
            }
            if(Interlocked.Increment(ref started)==(target==EnglishDeliveryTarget.Both?2:1))ready.TrySetResult();
            if(game&&fault=="held")
            {
                Volatile.Write(ref held,0);
                await Task.Delay(Timeout.Infinite,ct);
            }
            if(reader.Failed||!game&&fault=="local")throw new IOException();
            await stream.Terminal.WaitAsync(ct);
            Assert.True(reader.Read(new float[10000])>=7000);
            Assert.True(reader.Finished);
        });
        var delivery=new VoiceDelivery(mode,Player(false),Player(true),()=>VoiceBranchState.Ready,
            ()=>VoiceBranchState.Ready,new PttKeyHolder(_=>throw new Exception(),_=>1),new(){GameVoiceKey=86},_=>Volatile.Read(ref held)!=0);
        Assert.False(StreamingVoicePlayback.ValidatedByDefault(TestKey.ModelId));
        Assert.False(delivery.CanStream(null,TestKey,synth));
        Assert.True(delivery.CanStream(true,TestKey,synth));
        delivery.Playback = new(TestKey.SpeedPercent, 82, 67);
        var result=await delivery.PlayStreamAsync(synth,TestKey,cache,null,deadline.Token);
        Assert.Equal(1,synth.Calls);
        Assert.True(cache.TryGet(TestKey,out _));
        Assert.Equal(mode.WantsLocal&&fault!="local",result.Local.Complete);
        if(fault=="held")Assert.Equal(VoiceBranchState.Canceled,result.Game.State);
        Assert.Equal(mode.WantsGame&&fault is not ("underrun" or "held"),result.Game.Complete);
    }

    [Fact]
    public async Task DeliveryStreamRejectsPartialCacheAndWaitsForBothPlayersToExit()
    {
        using var deadline=new CancellationTokenSource(5000);
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int entered=0,exited=0;
        var player=new StreamOutput(async(r,ct)=>{
            if(Interlocked.Increment(ref entered)==2)ready.TrySetResult();
            try{await Task.Delay(Timeout.Infinite,ct);}
            finally{Interlocked.Increment(ref exited);}
        });
        var mode=new AudioSelections(new(GameDeviceKind.SarRx),new(GameDeviceKind.SarTx),"mic","ear",
            EnglishDeliveryTarget.Both,"ear",60);
        var delivery=new VoiceDelivery(mode,player,player,()=>VoiceBranchState.Ready,()=>VoiceBranchState.Ready,null,new());
        using var synth=new FakeSynth(async(append,ct)=>{
            await append(Pcm(5000),ct);await ready.Task.WaitAsync(ct);
            throw new IOException();
        });
        var cache=new VoiceSynthesisCache();
        await Assert.ThrowsAsync<IOException>(()=>delivery.PlayStreamAsync(synth,TestKey,cache,null,deadline.Token));
        Assert.Equal(2,exited);Assert.False(cache.TryGet(TestKey,out _));
    }
}
