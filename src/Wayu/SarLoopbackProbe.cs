using System.IO;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Wayu;

internal sealed class TxProbeCapture(string id) : SharedCapture(id,16000,
    endpoint=>endpoint.DataFlow==DataFlow.Capture&&SarWindowsIdentity.LogicalId(endpoint)==SarWire.TxId);

internal sealed record SarRxProbeResult(int RxPeak,int ListenPeak,int MonitorError,bool Segmented)
{
    internal bool Listening=>RxPeak>0&&ListenPeak>0&&MonitorError==0;
    internal string Message=>(Listening?"耳机监听通道已输出测试音，请确认刚才听到测试语音。":"未确认耳机监听输出。")+
        (Segmented?"本地已切出语音段。":"本地未切出语音段。");
}

internal static class SarLoopbackProbe
{
    internal static int ToMeterPercent(int peak) => peak < 96 ? 0 :
        Math.Clamp((int)Math.Round(Math.Pow(peak / 32768.0, 0.45) * 100), 1, 100);

    internal static (int Peak,double Rms) ComputeSignalStats(ReadOnlySpan<short> pcm)
    {
        int peak=0;
        double sum=0;
        foreach(int v in pcm){peak=Math.Max(peak,Math.Abs(v));sum+=(double)v*v;}
        return (peak,pcm.IsEmpty?0:Math.Sqrt(sum/pcm.Length));
    }

    internal static bool EvaluateTxCapture(int baselinePeak,double baselineRms,int activePeak,double activeRms,
        int activeFrames,int minActiveFrames)=>
        minActiveFrames>0&&activeFrames>=minActiveFrames&&activePeak>=Math.Max(500,baselinePeak*2)&&
        activeRms>=Math.Max(100,baselineRms*3);

    internal static short[] DecodeWavePcm16(byte[] wav)
    {
        using var stream=new MemoryStream(wav,false);
        using var reader=new WaveFileReader(stream);
        if(reader.WaveFormat is not {Encoding:WaveFormatEncoding.Pcm,SampleRate:16000,BitsPerSample:16,Channels:1}
            ||reader.Length<=0||reader.Length%2!=0||reader.Length>wav.Length)throw new InvalidDataException();
        byte[] data=new byte[reader.Length];
        reader.ReadExactly(data);
        return MemoryMarshal.Cast<byte,short>(data).ToArray();
    }

    internal static async Task<SarRxProbeResult> ProbeRxAsync(SarHostClient host,bool japan,
        Func<ModelLease<SileroModel>> rent,LogScope log,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string epoch=host.RouteStamp;
        if(!host.CanReceive||string.IsNullOrEmpty(host.Endpoints.Rx))throw new InvalidOperationException();
        using var devices=new MMDeviceEnumerator();
        using var endpoint=RenderSetup.Endpoint(devices,host.Endpoints.Rx);
        if(endpoint.DataFlow!=DataFlow.Render||SarWindowsIdentity.LogicalId(endpoint)!=SarWire.RxId)
            throw new InvalidOperationException();
        using var model=rent();
        using var detector=model.Value.CreateDetector();
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct,host.Token);
        var token=limit.Token;
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var segment=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate=new VoiceGate(detector,clip=>{if(clip.Wav.Length>44)segment.TrySetResult();},
            ()=>token.IsCancellationRequested?Permit.Invalid:Permit.Capture);
        var pcm=DecodeWavePcm16(ConnectionTest.VoiceSample(japan));
        var samples=new float[pcm.Length+10400];
        for(int i=0;i<pcm.Length;i++)samples[i]=pcm[i]/32768f;
        using var client=endpoint.CreateAudioClient();
        var mix=client.MixFormat;
        ISampleProvider mono=new CancelFadeSampleProvider(samples,16000,1,token);
        if(mix.SampleRate!=16000)mono=new WdlResamplingSampleProvider(mono,mix.SampleRate);
        var source=new SampleToWaveProvider(VoiceOutputPlayer.AdaptChannels(mono,mix.Channels));
        await using var player=RenderSetup.Open(endpoint,mix,source,token,out _);
        var stopped=new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        player.PlaybackStopped+=(_,e)=>stopped.TrySetResult(e.Exception);
        int rx=0,listen=0,error=0;
        object sync=new();
        void Observe(SarHostStatus s)
        {
            lock(sync)
            {
                rx=Math.Max(rx,s.RxPeak);
                listen=Math.Max(listen,s.ListenPeak);
                if(s.MonitorError!=0&&(error==0||s.MonitorError>error))error=s.MonitorError;
            }
        }
        host.StatusObserved+=Observe;
        var feed=host.FeedSpeechAsync(gate,token,()=>{},log,()=>ready.TrySetResult());
        try
        {
            if(await Task.WhenAny(feed,ready.Task).WaitAsync(TimeSpan.FromSeconds(3),token)==feed)
            {await feed;throw new IOException();}
            token.ThrowIfCancellationRequested();
            if(epoch!=host.RouteStamp)throw new IOException();
            player.Play();
            var failure=await stopped.Task.WaitAsync(TimeSpan.FromMilliseconds(samples.Length/16+3500),token);
            if(failure!=null)throw failure;
            await Task.WhenAny(segment.Task,Task.Delay(1200,token));
            await Task.Delay(150,token);
            if(feed.IsCompleted||epoch!=host.RouteStamp)throw new IOException();
            lock(sync)return new(rx,listen,error,segment.Task.IsCompletedSuccessfully);
        }
        finally
        {
            host.StatusObserved-=Observe;
            limit.Cancel();
            try{await feed;}catch(Exception ex)when(token.IsCancellationRequested&&ex is OperationCanceledException or IOException){}
        }
    }

    // Score complete 10 ms blocks, independent of WASAPI packet boundaries.
    sealed class Window
    {
        readonly short[] block=new short[160];
        int offset,run;
        internal int Peak,Frames,Longest;
        double energy;
        internal double Rms=>Frames==0?0:Math.Sqrt(energy/Frames);
        internal void Add(ReadOnlySpan<short> samples,double threshold,bool silent)
        {
            foreach(short v in samples)
            {
                block[offset++]=silent?(short)0:v;
                if(offset<block.Length)continue;
                offset=0;
                var stats=ComputeSignalStats(block);
                Peak=Math.Max(Peak,stats.Peak);
                energy+=stats.Rms*stats.Rms;
                Frames++;
                run=stats.Rms>=threshold?run+1:0;
                Longest=Math.Max(Longest,run);
            }
        }
    }

    internal static async Task<(bool Passed,int Peak)> ProbeTxAsync(SarHostClient host,SynthesizedAudio? audio,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var epoch=host.RouteStamp;
        if(!host.CanSend||string.IsNullOrEmpty(host.Endpoints.Tx))throw new InvalidOperationException();
        using var reservation=host.ReserveSpeech();
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,reservation.Token);
        ct=linked.Token;
        await Task.Delay(30,ct);
        if(epoch!=host.RouteStamp)throw new IOException("发送设备已变化。");
        try
        {
            await using var capture=new TxProbeCapture(host.Endpoints.Tx);
            var baseline=new Window();
            var active=new Window();
            Window? current=null;
            int stopped=0;
            capture.Start((data,flags,_,_)=>{
                lock(baseline)
                {
                    if(current==null)return;
                    current.Add(MemoryMarshal.Cast<byte,short>(data),Math.Max(100,baseline.Rms*3),
                        (flags&AudioClientBufferFlags.Silent)!=0);
                }
            },_=>Interlocked.Exchange(ref stopped,1));
            try
            {
                long start=Environment.TickCount64;
                while(!host.TxFlowReady)
                {
                    if(Environment.TickCount64-start>=1500)throw new TimeoutException();
                    await Task.Delay(10,ct);
                }
                if(epoch!=host.RouteStamp)throw new IOException("发送设备已变化。");
                lock(baseline)current=baseline;
                await Task.Delay(150,ct);
                var sound=audio??new SynthesizedAudio(Enumerable.Range(0,6400)
                    .Select(i=>(float)(.16*Math.Sin(2*Math.PI*440*i/16000)*Math.Min(1,Math.Min(i,6399-i)/320d))).ToArray(),16000);
                lock(baseline)current=active;
                await new SarVoicePlayer(host).PlayAsync(new(sound,SarVoicePlayer.Target,1,null,0)
                    {StartPrimary=null,RouteEpoch=epoch},ct);
                await Task.Delay(150,ct);
                lock(baseline)
                {
                    current=null;
                    return (baseline.Frames>=5&&Volatile.Read(ref stopped)==0&&epoch==host.RouteStamp&&
                        EvaluateTxCapture(baseline.Peak,baseline.Rms,active.Peak,active.Rms,active.Longest,6),active.Peak);
                }
            }
            finally{capture.Stop();}
        }
        finally{await Task.Delay(30);}
    }
}

internal static class InteractiveMicProbe
{
    internal const int TxUnavailable = -1;
    internal static async Task<short[]> RecordAsync(string micId,SarHostClient? host,Action<int> micLevel,
        Action<int> txLevel,CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        await using var mic=new WasapiInput(micId,microphone:true,rate:16000);
        TxProbeCapture? OpenTx()
        {
            if(host?.CanSend!=true||string.IsNullOrEmpty(host.Endpoints.Tx))return null;
            try{return new TxProbeCapture(host.Endpoints.Tx);}
            catch(Exception){txLevel(TxUnavailable);return null;}
        }
        short[] pcm=new short[80000];
        int count=0;
        var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        static int Level(ReadOnlySpan<short> samples)=>SarLoopbackProbe.ToMeterPercent(SarLoopbackProbe.ComputeSignalStats(samples).Peak);
        void End(bool ok){if(!ok)done.TrySetException(new IOException("录音设备已断开。"));else done.TrySetResult();}
        var tx=OpenTx();
        try
        {
            try
            {
                tx?.Start((data,flags,_,_)=>txLevel(flags.HasFlag(AudioClientBufferFlags.Silent)?0:
                    Level(MemoryMarshal.Cast<byte,short>(data))),ok=>{if(!ok)txLevel(TxUnavailable);});
            }
            catch(Exception){txLevel(TxUnavailable);}
            stop.ThrowIfCancellationRequested();
            mic.Start((data,flags,_,_)=>{
                if(count>=pcm.Length)return;
                var samples=MemoryMarshal.Cast<byte,short>(data);
                var target=pcm.AsSpan(count,Math.Min(samples.Length,pcm.Length-count));
                if(!flags.HasFlag(AudioClientBufferFlags.Silent))samples[..target.Length].CopyTo(target);
                count+=target.Length;
                micLevel(Level(target));
                if(count==pcm.Length)done.TrySetResult();
            },End);
            try{await done.Task.WaitAsync(TimeSpan.FromSeconds(5),stop);}
            catch(TimeoutException){}
            catch(OperationCanceledException)when(stop.IsCancellationRequested){}
        }
        finally
        {
            try { mic.Stop(); }
            finally
            {
                // A disconnected optional monitor must not discard the microphone recording.
                if(tx!=null)
                {
                    try { tx.Stop(); }
                    catch(Exception) { txLevel(TxUnavailable); }
                    try { await tx.DisposeAsync(); }
                    catch(Exception) { txLevel(TxUnavailable); }
                }
            }
        }
        await mic.DisposeAsync();
        return pcm[..count];
    }
}
