using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Wayu;

// Owns a complete SAR generation. No UI/ASR calls on the periodic thread.
// A failed host cannot be reused or silently fall back to any other route.
internal sealed class SarAudioHost : IDisposable
{
    readonly SarControl control;
    volatile AudioRouting route;
    readonly CancellationTokenSource lifetime=new();
    readonly object monitorLock=new();
    readonly MonitorState monitorState=new();
    internal sealed class MonitorState
    {
        internal volatile int Revision,Error;
        internal volatile bool Compat;
        internal void Change(){Revision++;Error=0;Compat=false;}
        internal bool Publish(int revision,int error,bool compat)
        {
            if(revision!=Revision)return false;
            Error=error;Compat=compat;
            return true;
        }
    }
    int monitorFault;
    readonly SarRxQueue monitorQueue=new(19200), speechQueue=new(19200);
    readonly TaskCompletionSource ready=new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Thread clock;
    readonly Task monitor;
    readonly Task supervisor;
    internal bool RxDefaultConflict=>receive&&watch.Defaults.RxBlocked;
    internal bool TxDefaultConflict=>send&&watch.Defaults.TxBlocked;
    readonly SarDefaultWatch watch;
    readonly MMDeviceEnumerator devices;
    readonly bool receive,send;volatile bool transmitEnabled;
    readonly object ownerLock=new();
    volatile bool disposed,healthy,monitorReady,rxActive;
    volatile SarMonitorSamples? monitorSamples;
    long rxFrames,monitorGeneration;
    readonly SarPeak inputPeak=new(),speechPeak=new();
    long rxGeneration,skipped;
    int feedSpeech;

    volatile SendJob? job;
    SarMicStream? microphone;
    readonly SarMicBridge bridge;
    readonly Task micWorker;
    volatile Func<bool>? translating;
    volatile Func<bool>? disconnected;
    long muteUntil;
    internal void DisconnectedMute(int key,int other,bool sending)
    {
        if(sending)Interlocked.Exchange(ref muteUntil,Environment.TickCount64+200);
        int waiting=TalkKey.Held(key)||TalkKey.Held(other)?1:0;
        disconnected=()=>{
            if(Volatile.Read(ref waiting)==0)return false;
            if(TalkKey.Held(key)||TalkKey.Held(other))return true;
            Volatile.Write(ref waiting,0);return false;
        };
        if(sending||waiting!=0)Volatile.Read(ref microphone)?.Close();
    }
    internal void TranslationGuard(Func<bool>? guard)=>translating=guard;
    internal bool MicFaulted=>bridge.Faulted;
    long micFrames,micReports,micLastMs,micErrors;int micPeak;
    internal long MicFrames=>Interlocked.Read(ref micFrames);
    internal long MicReports=>Interlocked.Read(ref micReports);
    internal long MicErrors=>Interlocked.Read(ref micErrors);
    internal long MicLastMs=>Interlocked.Read(ref micLastMs);
    internal int MicPeak=>Volatile.Read(ref micPeak);
    internal void ConfigureMicrophone(string? id, Action<long,int,long>? meter=null,Action<Exception>? error=null)
    {
        preferredMic=id;
        bridge.ConfigureDevice(send&&transmitEnabled&&Healthy?id:null,(samples,peak,ms)=>{
            Interlocked.Add(ref micFrames,samples);Interlocked.Exchange(ref micLastMs,ms);
            Volatile.Write(ref micPeak,peak);Interlocked.Increment(ref micReports);meter?.Invoke(samples,peak,ms);
        },ex=>{Interlocked.Increment(ref micErrors);error?.Invoke(ex);});
        Volatile.Read(ref microphone)?.Close();
    }
    internal void SetTransmit(bool allowed)
    {
        transmitEnabled=allowed&&send;
        if(!transmitEnabled)
        {
            bridge.ConfigureDevice(null);
            Volatile.Read(ref microphone)?.Close();
            Interlocked.Exchange(ref job,null)?.Fail();
        }
    }
    internal bool HasRx=>receive;
    internal bool HasTx=>send;
    internal void ChangeMonitor(string id)
    {
        try
        {
            using var e=new MMDeviceEnumerator();
            using var d=e.GetDevice(id);
            if(!SarWindowsIdentity.Physical(d,DataFlow.Render))throw new IOException();
        }
        catch(Exception ex){throw new SarSetupException("monitor_unavailable",ex);}
        lock(monitorLock)
        {
            if(id==route.PhysicalPlayback)return;
            if(!SarWire.ValidDeviceId(id))throw new ArgumentException("Invalid monitor.");
            monitorReady=false;
            route=route with{PhysicalPlayback=id};
            monitorState.Change();
            monitorSamples=null;
            ListenMuted=false;
            Interlocked.Exchange(ref monitorFault,0);
            Interlocked.Increment(ref monitorGeneration);
            Interlocked.Increment(ref rxGeneration);
            watch.SetMonitor(id);
        }
    }
    bool MicReady()=>TxFlowReady&&!TxMuted&&!SpeechReserved&&Environment.TickCount64>=Interlocked.Read(ref muteUntil)&&disconnected?.Invoke()!=true&&translating?.Invoke()!=true;
    int reserved;
    internal bool SpeechReserved=>Volatile.Read(ref reserved)!=0||job!=null;
    internal void ReserveSpeech()
    {
        Interlocked.Increment(ref reserved);
        Volatile.Read(ref microphone)?.Close();
    }
    internal void ReleaseSpeech()=>Interlocked.Decrement(ref reserved);
    SarMicStream? TryMic(Func<bool> authorized)
    {
        long gen=Interlocked.Read(ref txReadyGeneration);
        if(gen<0||SpeechReserved||!CanSend||!authorized())return null;
        var stream=new SarMicStream((uint)gen,authorized);
        if(Interlocked.CompareExchange(ref microphone,stream,null)!=null)return null;
        if(!SpeechReserved&&CanSend&&gen==Interlocked.Read(ref txReadyGeneration))return stream;
        EndMic(stream);return null;
    }
    void EndMic(SarMicStream stream)
    {
        stream.Close();
        Interlocked.CompareExchange(ref microphone,null,stream);
    }
    uint txGen;
    int txStable;
    long txReadyGeneration=-1;
    long lastRx=-10000,lastTx=-10000;
    internal bool RxActive=>rxActive;
    internal bool RxAudible=>rxActive&&Environment.TickCount64-Interlocked.Read(ref lastRx)<2000;
    internal bool TxAudible=>TxFlowReady&&Environment.TickCount64-Interlocked.Read(ref lastTx)<2000;
    internal volatile bool RxMuted,TxMuted,ListenMuted;
    static bool Muted(MMDeviceEnumerator e,string? id)=>
        SarWindowsIdentity.ReadVolumeState(e,id) is EndpointVolumeState.Muted or EndpointVolumeState.LowVolume;

    readonly SarDefaultRestorer restorer;
    volatile string? preferredMic;
    internal static bool Restore(SarDefaultRestorer restorer,MMDeviceEnumerator e,SarBoundEndpoints endpoints,
        string playback,string? mic,bool bypass=false,bool useOtherRoles=true)
    {
        bool Available(string id,DataFlow flow,bool physical=false)
        {
            try
            {
                using var d=RenderSetup.Endpoint(e,id,flow);
                return physical?SarWindowsIdentity.Physical(d,flow):
                    d.State==DeviceState.Active&&d.DataFlow==flow&&SarWindowsIdentity.LogicalId(d) is not (SarWire.RxId or SarWire.TxId);
            }
            catch{return false;}
        }
        string? Unique(DataFlow flow)
        {
            string? found=null;
            foreach(var d in e.EnumerateAudioEndPoints(flow,DeviceState.Active))
                using(d)if(SarWindowsIdentity.Physical(d,flow))
                {
                    if(found!=null)return null;
                    found=d.ID;
                }
            return found;
        }
        var roles=SarWindowsIdentity.ReadDefaults(e);
        restorer.Observe(roles,endpoints);
        if(!SarWindowsIdentity.OwnsDefault(roles,endpoints))return false;
        return restorer.TryRestoreConflicts(endpoints,()=>SarWindowsIdentity.ReadDefaults(e),
            (id,flow)=>Available(id,flow),Unique,
            playback.Length>0&&Available(playback,DataFlow.Render,true)?playback:null,
            !string.IsNullOrEmpty(mic)&&Available(mic,DataFlow.Capture,true)?mic:null,
            WindowsDefaultAudioPolicy.Instance,Environment.TickCount64,bypass,useOtherRoles);
    }

    void RefreshRoles(MMDeviceEnumerator e,bool bypass=false)
    {
        lock(restorer)
        {
            if(!Healthy)return;
            try{Restore(restorer,e,Endpoints,route.PhysicalPlayback,preferredMic,bypass);}
            catch{ /* Keep the guard authoritative when Windows cannot resolve a target. */ }
            finally{watch.RefreshDefaults(e);}
        }
    }

    internal void RepairDefaults()
    {
        using var e=new MMDeviceEnumerator();
        RefreshRoles(e,true);
    }

    internal bool TxFlowReady=>CanSend&&Interlocked.Read(ref txReadyGeneration)>=0;
    internal SarBoundEndpoints Endpoints{get;}
    internal AudioRouting Route=>route;
    internal bool Healthy=>healthy&&!disposed&&!lifetime.IsCancellationRequested&&!watch.Revoked;
    internal bool SafetyRevoked=>watch.Revoked;
    internal bool CanReceive=>receive&&Healthy&&monitorReady&&!watch.MonitorRevoked&&Volatile.Read(ref monitorFault)==0;
    internal bool CanSend=>send&&transmitEnabled&&Healthy&&!TxDefaultConflict;
    internal long RxGeneration=>Interlocked.Read(ref rxGeneration);
    internal long Skipped=>Interlocked.Read(ref skipped);
    internal long RxFrames=>Interlocked.Read(ref rxFrames);
    internal int MonitorError=>monitorState.Error;
    internal bool MonitorCompat=>monitorState.Compat;
    internal long MonitorDrops=>monitorQueue.Lost;
    internal int MonitorUnderflows=>monitorSamples?.Underflows??0;
    internal int MonitorDepth=>monitorQueue.Depth;
    internal long SpeechDrops=>speechQueue.Lost;
    internal CancellationToken Token=>lifetime.Token;

    // Slow PnP and device operations happen before the clock starts.
    internal static SarAudioHost Open(AudioRouting route,bool japan,string? preferredMicId=null)
    {
        if(!route.Valid||!route.Receive(japan)&&!route.Send(japan))throw new InvalidOperationException("No virtual route.");
        var devices=new MMDeviceEnumerator();
        SarControl? control=null;SarDefaultWatch? watch=null;
        try
        {

            SarWindowsIdentity.CheckNoExisting(devices);

            // Check actual pre-existing names; neither duplicate identity nor unrelated
            // device name collision may be accepted as a new endpoint.
            SarWindowsIdentity.CheckNames(devices,route.Receive(japan)?route.RxName:null,route.Send(japan)?route.TxName:null);
            watch=new(devices);
            var restorer=new SarDefaultRestorer();
            restorer.CaptureBaseline(SarWindowsIdentity.ReadDefaults(devices));
            try{control=new(route.Receive(japan)?route.RxName:null,route.Send(japan)?route.TxName:null);}
            catch(Exception ex){throw new SarSetupException("driver_not_ready",ex);}
            var bound=SarWindowsIdentity.ReadBound(devices,route.Receive(japan)?route.RxName:null,route.Send(japan)?route.TxName:null,control.InstanceId);
            if(bound.Rx!=null)SarWindowsIdentity.TryUnmuteEndpoint(bound.Rx,1f);
            try{Restore(restorer,devices,bound,route.PhysicalPlayback,preferredMicId);}
            catch{ /* Arm still verifies every role and blocks conflicts. */ }
            watch.Arm(bound,devices,route.Receive(japan)?route.PhysicalPlayback:"");
            if(watch.Revoked)throw new IOException("Virtual endpoint changed before arm.");
            var host=new SarAudioHost(route,japan,control,bound,watch,devices,restorer,preferredMicId);
            control=null;watch=null;
            try{host.ready.Task.WaitAsync(TimeSpan.FromSeconds(6)).GetAwaiter().GetResult();return host;}
            catch{host.Dispose();throw;}
        }
        catch {control?.Dispose();watch?.Dispose();devices.Dispose();throw;}
    }

    SarAudioHost(AudioRouting route,bool japan,SarControl control,SarBoundEndpoints bound,SarDefaultWatch watch,MMDeviceEnumerator devices,SarDefaultRestorer restorer,string? preferredMicId)
    {
        this.restorer=restorer;preferredMic=preferredMicId;
        this.route=route;this.control=control;Endpoints=bound;this.watch=watch;this.devices=devices;
        receive=route.Receive(japan);send=route.Send(japan);transmitEnabled=send;
        TxMuted=send&&Muted(devices,bound.Tx);
        RxMuted=receive&&Muted(devices,bound.Rx);
        healthy=true;
        bridge=new(MicReady,TryMic,EndMic,id=>new WasapiInput(id,true,48000));
        micWorker=send?Task.Run(()=>bridge.RunAsync(lifetime.Token)):Task.CompletedTask;
        monitor=receive?Task.Run(MonitorAsync):Task.CompletedTask;
        clock=new Thread(Clock){IsBackground=true,Name="Wayu SAR clock",Priority=ThreadPriority.AboveNormal};
        supervisor=Task.Run(SuperviseAsync);
        clock.Start();
        if(!receive)ready.TrySetResult();
    }

    // The clock owns the virtual endpoints; physical playback is a replaceable
    // independently supervised consumer. No monitor failure withdraws Rx or Tx.
    async Task MonitorAsync()
    {
        while(!lifetime.IsCancellationRequested)
        {
            string id;
            int revision;
            lock(monitorLock)
            {
                id=route.PhysicalPlayback;
                revision=monitorState.Revision;
                watch.SetMonitor(id);
            }
            try
            {
                using var e=new MMDeviceEnumerator();
                using var endpoint=RenderSetup.Endpoint(e,id);
                if(!SarWindowsIdentity.Physical(endpoint,DataFlow.Render))throw new IOException("Physical endpoint unavailable.");
                using var client=endpoint.CreateAudioClient();
                var mix=client.MixFormat;
                var samples=new SarMonitorSamples(monitorQueue,mix.SampleRate,mix.Channels,()=>Interlocked.Read(ref monitorGeneration));
                await using var player=RenderSetup.Open(endpoint,mix,new SampleToWaveProvider(samples),lifetime.Token,out bool compat);
                samples.SetTargetFrames(compat?3840:1920);
                var stopped=new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
                player.PlaybackStopped+=(_,a)=>stopped.TrySetResult(a.Exception);

                lifetime.Token.ThrowIfCancellationRequested();
                if(revision!=monitorState.Revision)continue;
                player.Play();
                if(stopped.Task.IsCompleted)throw StopError(await stopped.Task.ConfigureAwait(false));
                lock(monitorLock)
                {
                    if(lifetime.IsCancellationRequested||!monitorState.Publish(revision,0,compat))continue;
                    monitorSamples=samples;
                    Interlocked.Exchange(ref monitorFault,0);
                    monitorReady=true;
                    ready.TrySetResult();
                }
                while(!lifetime.IsCancellationRequested&&revision==monitorState.Revision&&!watch.MonitorRevoked&&
                    Volatile.Read(ref monitorFault)==0&&!stopped.Task.IsCompleted)
                    await Task.Delay(50,lifetime.Token).ConfigureAwait(false);
                if(stopped.Task.IsCompleted&&!lifetime.IsCancellationRequested)throw StopError(await stopped.Task.ConfigureAwait(false));
            }
            catch(OperationCanceledException)when(lifetime.IsCancellationRequested){}
            catch(Exception ex)
            {
                lock(monitorLock)
                    if(!lifetime.IsCancellationRequested&&monitorState.Publish(revision,ex.HResult,false))
                    {RevokeMonitor();ready.TrySetResult();}
            }
            finally
            {
                lock(monitorLock)
                    if(revision==monitorState.Revision||lifetime.IsCancellationRequested)
                    {
                        monitorReady=false;monitorState.Compat=false;
                        Interlocked.Increment(ref monitorGeneration);
                        monitorQueue.Discard();
                    }
            }
            if(!lifetime.IsCancellationRequested&&revision==monitorState.Revision)
                try{await Task.Delay(1000,lifetime.Token).ConfigureAwait(false);}catch(OperationCanceledException){}
        }
        ready.TrySetResult();
    }
    internal static Exception StopError(Exception? error)=>error??new IOException("Physical playback stopped.");
    internal static int UnderflowDelta(int current,int previous)=>current>=previous?current-previous:current;

    async Task SuperviseAsync()
    {
        try
        {
            using var e=new MMDeviceEnumerator();
            long drops=MonitorDrops;
            int under=MonitorUnderflows,bad=0,check=0;
            var observed=monitorSamples;
            long start=Environment.TickCount64,nextCheck=start,nextDense=start+150;
            while(!lifetime.IsCancellationRequested)
            {
                long now=Environment.TickCount64;
                if(now<nextCheck)
                {
                    long due=now-start<3000?Math.Min(nextCheck,nextDense):nextCheck;
                    if(due>now){await Task.Delay((int)(due-now),lifetime.Token).ConfigureAwait(false);continue;}
                    nextDense=now+150;
                    RefreshRoles(e);
                    continue;
                }
                nextCheck=now+250;
                if(now>=nextDense)nextDense=now+150;
                lock(monitorLock)if(receive&&watch.MonitorRevoked)RevokeMonitor();
                if(++check>=4)
                {
                    check=0;
                    int revision=monitorState.Revision;
                    var samples=monitorSamples;
                    RxMuted=receive&&Muted(e,Endpoints.Rx);
                    bool muted=receive&&Muted(e,route.PhysicalPlayback);
                    TxMuted=send&&Muted(e,Endpoints.Tx);
                    long total=MonitorDrops;
                    int current=samples?.Underflows??0;
                    if(samples!=observed){bad=0;under=0;drops=total;observed=samples;}
                    int underrun=UnderflowDelta(current,under);
                    bad=rxActive&&(total-drops>4800||underrun>=4)?bad+1:0;
                    drops=total;under=current;
                    lock(monitorLock)
                    {
                        if(revision==monitorState.Revision&&samples==monitorSamples)
                        {
                            ListenMuted=muted;
                            if(bad>=3&&monitorReady)RevokeMonitor();
                        }
                    }
                }
                RefreshRoles(e);
                if(watch.Revoked)
                {Revoke();break;}
            }
        }
        catch(OperationCanceledException)when(lifetime.IsCancellationRequested){}
        catch{Revoke();}
    }

    void RevokeMonitor()
    {
        if(Interlocked.Exchange(ref monitorFault,1)!=0)return;
        monitorReady=false;Interlocked.Increment(ref rxGeneration);
        Interlocked.Increment(ref monitorGeneration);
    }

    void Revoke()
    {
        if(!healthy)return;
        healthy=false;Interlocked.Exchange(ref job,null)?.Fail();
        _=lifetime.CancelAsync();
    }

    void Clock()
    {
        nint timer=SarNative.CreateWaitableTimerExW(0,null,2,0x1F0003);
        short[] rx=new short[480],tx=new short[480];
        SarLaneContinuity rlane=new(),tlane=new();
        long next=Stopwatch.GetTimestamp();double ticksPerMs=Stopwatch.Frequency/1000d;
        int lateRun=0;uint previousRx=0;
        try
        {
            SarNative.Check(timer!=0,"SAR timer");
            while(!lifetime.IsCancellationRequested)
            {
                next+=(long)(ticksPerMs*5);
                double delay=(next-Stopwatch.GetTimestamp())/ticksPerMs;
                if(delay>0){long due=-(long)(delay*10000+1);SarNative.Check(SarNative.SetWaitableTimer(timer,due,0,0,0,false),"SAR timer cycle");SarNative.WaitForSingleObject(timer,20);}
                long now=Stopwatch.GetTimestamp();
                double late=(now-next)/ticksPerMs;
                if(lifetime.IsCancellationRequested||watch.Revoked)break;
                if(late>=5)
                {
                    Interlocked.Add(ref skipped,(long)(late/5));next=now;Interlocked.Increment(ref rxGeneration);
                    Interlocked.Exchange(ref job,null)?.Fail();
                    if(++lateRun>=4)throw new IOException("SAR clock repeatedly missed deadline.");
                    Volatile.Read(ref microphone)?.Close();
                    txStable=0;Interlocked.Exchange(ref txReadyGeneration,-1);
                }
                else lateRun=0;
                var r=control.Read(0);var t=control.Read(1);
                if(r.Running&&!r.Valid||t.Running&&!t.Valid||r.Valid&&t.Valid&&!r.Disjoint(t))throw new InvalidDataException("SAR register contract.");
                control.PollNotifications(r,t);rxActive=receive&&r.Valid;
                if(rlane.Observe(r)||r.Gen!=previousRx){Interlocked.Increment(ref rxGeneration);Interlocked.Increment(ref monitorGeneration);previousRx=r.Gen;}
                if(tlane.Observe(t)||!t.Valid||t.Gen!=txGen)
                {
                    // Do not drop a request waiting for its initial client. Never
                    // permit a job already bound to a flow to cross generation.
                    var active=job;
                    if(active!=null&&(active.Bound||active.ExpectedGeneration.HasValue)){Interlocked.CompareExchange(ref job,null,active);active.Fail();}
                    Volatile.Read(ref microphone)?.Close();
                    txStable=0;Interlocked.Exchange(ref txReadyGeneration,-1);txGen=t.Gen;
                }
                if(TxDefaultConflict)
                {
                    Interlocked.Exchange(ref job,null)?.Fail();
                    Volatile.Read(ref microphone)?.Close();
                    txStable=0;Interlocked.Exchange(ref txReadyGeneration,-1);
                }
                if(receive&&r.Valid&&control.Copy(0,r,rx))
                {
                    rlane.Published(r);
                    var packet=rx.AsSpan(0,r.Bytes/2);
                    int peak=SarSignal.Peak(packet);
                    inputPeak.Observe(peak);
                    if(peak>32)Interlocked.Exchange(ref lastRx,Environment.TickCount64);
                    if(r.Channels==2)SarSignal.RepairPhase(packet);
                    if(CanReceive)monitorQueue.Write(rx,SarWire.Frames,r.Channels);
                    if(CanReceive&&!RxDefaultConflict&&Volatile.Read(ref feedSpeech)!=0)
                    {
                        speechQueue.Write(rx,SarWire.Frames,r.Channels);
                    }
                    Interlocked.Add(ref rxFrames,SarWire.Frames);
                }
                if(send&&t.Valid)
                {
                    Array.Clear(tx);
                    var active=job;
                    if(active!=null&&(active.Token.IsCancellationRequested||TxMuted||!CanSend)){Interlocked.CompareExchange(ref job,null,active);active.Fail();active=null;}
                    bool eligible=CanSend&&active!=null&&++txStable>=20;
                    if(eligible)
                    {
                        if(!active!.Bound)active.Bind(t.Gen);
                        if(active.Generation!=t.Gen||active.ExpectedGeneration is uint expected&&expected!=t.Gen||active.Token.IsCancellationRequested){active.Fail();Interlocked.CompareExchange(ref job,null,active);eligible=false;}
                        else active.Fill(tx,t.Channels);
                    }
                    else if(active==null)txStable=Math.Min(20,txStable+1);
                    if(active==null&&!SpeechReserved&&txStable>=20&&CanSend)
                        Volatile.Read(ref microphone)?.Fill(tx,t.Channels,t.Gen);
                    // Zero samples until a valid current request, and after any
                    // canceled/ended request. Generation is verified again by Copy.
                    if(TxDefaultConflict||eligible&&(active!.Done.Task.IsCanceled||active.Token.IsCancellationRequested||TxMuted))
                    {
                        Array.Clear(tx);eligible=false;
                        if(active!=null){active.Fail();Interlocked.CompareExchange(ref job,null,active);}
                    }
                    if(control.Copy(1,t,tx))
                    {
                        tlane.Published(t);
                        if(SarSignal.Peak(tx.AsSpan(0,t.Bytes/2))>32)Interlocked.Exchange(ref lastTx,Environment.TickCount64);
                        if(txStable>=20)Interlocked.Exchange(ref txReadyGeneration,t.Gen);
                        if(eligible&&active!.Commit())
                            Interlocked.CompareExchange(ref job,null,active);
                    }
                    else {Volatile.Read(ref microphone)?.Close();Interlocked.Exchange(ref txReadyGeneration,-1);if(active!=null){active.Fail();Interlocked.CompareExchange(ref job,null,active);}}
                }
            }
        }
        catch{Revoke();}
        finally
        {
            Interlocked.Exchange(ref job,null)?.Fail();
            if(timer!=0)SarNative.CloseHandle(timer);
            if(!lifetime.IsCancellationRequested)Revoke();
        }
    }

    internal sealed record SpeechBlock(byte[] Pcm,bool Gap,long Position);
    internal sealed class SpeechSubscription : IDisposable
    {
        readonly SarAudioHost host;
        readonly SarSpeechResampler resampler=new();
        readonly short[] stereo=new short[960], mono=new short[160];
        long generation=-1,lost=-1,pos;
        bool pendingGap=true,disposed;
        internal SpeechSubscription(SarAudioHost host)
        {
            this.host=host;
            if(!host.CanReceive||Interlocked.CompareExchange(ref host.feedSpeech,1,0)!=0)
                throw new IOException("SAR receive unavailable.");
            host.speechQueue.Discard();
        }
        internal SpeechBlock? Read()
        {
            int samples=ReadInto(mono,out bool gap,out long position,fullFrame:false);
            return samples==0?null:new(MemoryMarshal.AsBytes(mono.AsSpan(0,samples)).ToArray(),gap,position);
        }
        internal long Generation=>generation;
        internal int ReadInto(Span<short> target,out bool gap,out long position,bool fullFrame=true)
        {
            gap=false;position=pos;
            if(disposed||!host.CanReceive)throw new IOException("SAR receive unavailable.");
            if(host.RxDefaultConflict){host.speechQueue.Discard();resampler.Reset();pendingGap=true;return 0;}
            long current=host.RxGeneration,missing=host.speechQueue.Lost;
            if(current!=generation||missing!=lost)
            {
                resampler.Reset();host.speechQueue.Discard();generation=current;lost=missing;pendingGap=true;
            }
            if(fullFrame&&host.speechQueue.Depth<480)return 0;
            int n=host.speechQueue.Read(stereo,480);
            if(n==0)return 0;
            int samples=resampler.Convert(stereo.AsSpan(0,n*2),target);
            if(samples==0)return 0;
            host.speechPeak.Observe(SarSignal.Peak(target[..samples]));
            gap=pendingGap;pos+=samples;pendingGap=false;return samples;
        }
        public void Dispose()
        {
            if(disposed)return;disposed=true;
            Volatile.Write(ref host.feedSpeech,0);host.speechQueue.Discard();
        }
    }
    internal SpeechSubscription Subscribe()=>new(this);
    internal int TakeRxPeak()=>inputPeak.Take();
    internal int TakeListenPeak()=>monitorSamples?.TakePeak()??0;
    internal int TakeSpeechPeak()=>speechPeak.Take();
    internal SendJob BeginSend(short[] samples,CancellationToken ct,bool requireActive=false,SarRings? rings=null,long ticket=0)
    {
        if(!CanSend||TxMuted||rings==null&&(samples.Length is <1 or >720000))throw new IOException("SAR send unavailable.");
        long generation=Interlocked.Read(ref txReadyGeneration);
        if(requireActive&&generation<0)throw new IOException("No active SAR capture stream.");
        var work=new SendJob(samples,ct,rings,ticket){ExpectedGeneration=requireActive?(uint)generation:null};
        if(Interlocked.CompareExchange(ref job,work,null)!=null)throw new IOException("SAR transmit is occupied.");
        return work;
    }
    internal void CancelSend(SendJob work)
    {
        Interlocked.CompareExchange(ref job,null,work);
        work.Fail();
        work.Drain();
    }

    internal sealed class SendJob(short[] samples,CancellationToken ct,SarRings? rings=null,long ticket=0)
    {
        int position,tail,pending,busy;
        bool audible;
        // Only the control thread waits. Once Done is terminal no new clock
        // operation can touch the mapping, even if it previously captured job.
        internal void Drain()=>SpinWait.SpinUntil(()=>Volatile.Read(ref busy)==0);
        internal bool Bound{get;private set;}
        internal uint? ExpectedGeneration{get;init;}
        internal uint Generation{get;private set;}
        internal CancellationToken Token=>ct;
        internal TaskCompletionSource First{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Done{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Bind(uint gen){Bound=true;Generation=gen;}
        internal void Fill(Span<short> dst,int channels)
        {
            if(rings!=null)
            {
                Interlocked.Increment(ref busy);
                try
                {
                    if(Done.Task.IsCompleted)return;
                    pending=rings.Copy(ticket,position,dst,channels,ref audible);
                    if(pending<0){dst.Clear();Fail();}
                }
                finally{Interlocked.Decrement(ref busy);}
                return;
            }
            int n=Math.Min(SarWire.Frames,samples.Length-position);
            for(int i=0;i<n;i++)for(int c=0;c<channels;c++)dst[i*channels+c]=samples[position+i];
        }
        internal bool Commit()
        {
            Interlocked.Increment(ref busy);
            try
            {
                if(Done.Task.IsCompleted)return true;
                if(ct.IsCancellationRequested||rings?.Canceled(ticket)==true){Fail();return true;}
                if(rings!=null)
                {
                    if(pending>0)
                    {
                        position+=pending;
                        rings.Advance(position);
                        First.TrySetResult();
                        return false;
                    }
                    if(++tail<20)return false;
                    if(Done.TrySetResult())rings.End(ticket,true);
                    return true;
                }
                return CommitArray();
            }
            finally{Interlocked.Decrement(ref busy);}
        }
        bool CommitArray()
        {
            if(position<samples.Length)
            {
                First.TrySetResult();
                position=Math.Min(samples.Length,position+SarWire.Frames);
                return false;
            }
            if(++tail<20)return false;
            Done.TrySetResult();return true;
        }
        internal void Fail()
        {
            Interlocked.Increment(ref busy);
            try{First.TrySetCanceled();if(Done.TrySetCanceled())rings?.End(ticket,false);}
            finally{Interlocked.Decrement(ref busy);}
        }
    }

    public void Dispose()
    {
        lock(ownerLock)
        {
            if(disposed)return;
            disposed=true;healthy=false;
            Interlocked.Exchange(ref job,null)?.Fail();lifetime.Cancel();
            // No access to a released map on a late tick. Never close memory
            // beneath an unjoined native thread.
            if(!clock.Join(3000))throw new IOException("SAR clock did not exit; restart required.");
            try{if(!Task.WhenAll(monitor,supervisor,micWorker).Wait(TimeSpan.FromSeconds(3)))throw new IOException("SAR physical monitor shutdown timed out; restart required.");}
            finally
            {
                try{control.Dispose();}
                finally
                {
                    try
                    {
                        Thread.Sleep(250);
                    }
                    finally{watch.Dispose();devices.Dispose();lifetime.Dispose();}
                }
            }
        }
    }
}

// Shared by preview, local delivery and the out-of-process teammate monitor.
// Retry only before Play: a streaming reader must never be consumed twice.
internal static class RenderSetup
{
    internal static bool Retryable(int hr) => (uint)hr is 0x80070057 or 0x88890008 or 0x88890018 or 0x88890019 or 0x88890011 or 0x88890020;

    internal static T Initialize<T>(IWaveProvider source, WaveFormat mix, Func<bool,T> build,
        Action<T,IWaveProvider> init, CancellationToken ct, out bool compat) where T:class,IDisposable
    {
        var native=NativeFloat(source,mix);
        for(int step=0;;step++)
        {
            if((step&1)!=0&&ReferenceEquals(source,native))continue;
            ct.ThrowIfCancellationRequested();
            compat=step>=2;
            T? player=null;
            try
            {
                player=build(compat);
                init(player,(step&1)!=0?source:native);
                return player;
            }
            catch(Exception error)
            {
                error.Data["renderStage"]=compat?"render_compat":"render_init";
                try{player?.Dispose();}catch{}
                if(step==3||(step==2&&ReferenceEquals(source,native))||error is not CoreAudioException||!Retryable(error.HResult))throw;
            }
        }
    }

    internal static MMDevice Endpoint(MMDeviceEnumerator devices,string id,DataFlow flow=DataFlow.Render)
    {
        try { return devices.GetDevice(id); }
        catch(CoreAudioException ex) when ((uint)ex.HResult == 0x80070057)
        {
            using var collection=devices.EnumerateAudioEndPoints(flow,DeviceState.Active);
            foreach(var device in collection)
            {
                bool match=false;
                try
                {
                    match=string.Equals(device.ID,id,StringComparison.OrdinalIgnoreCase);
                    if(match)return device;
                }
                catch(Exception) { /* An unrelated endpoint may have disconnected. */ }
                finally { if(!match)device.Dispose(); }
            }
            throw;
        }
    }

    // Keep the engine's channel mask only when the byte layout really is float32.
    internal static IWaveProvider NativeFloat(IWaveProvider source,WaveFormat mix)
    {
        if(mix is WaveFormatExtensible ext && ext.SubFormat==new Guid("00000003-0000-0010-8000-00aa00389b71")
            && mix.BitsPerSample==32 && mix.BlockAlign==4*mix.Channels
            && source.WaveFormat.Encoding==WaveFormatEncoding.IeeeFloat && source.WaveFormat.BitsPerSample==32
            && source.WaveFormat.BlockAlign==4*source.WaveFormat.Channels
            && mix.SampleRate==source.WaveFormat.SampleRate && mix.Channels==source.WaveFormat.Channels)
            return new NativeProvider(source,mix);
        return source;
    }

    sealed class NativeProvider(IWaveProvider source,WaveFormat mix):IWaveProvider
    {
        public WaveFormat WaveFormat=>mix;
        public int Read(Span<byte> buffer)=>source.Read(buffer);
    }

    internal static WasapiPlayer Open(MMDevice endpoint,WaveFormat mix,IWaveProvider source,CancellationToken ct,out bool compat)
    {
        return Initialize(source,mix,polling=>{
            var builder=new WasapiPlayerBuilder().WithDevice(endpoint).WithSharedMode();
            return (polling?builder.WithPollingSync().WithLatency(100):builder.WithEventSync().WithLatency(30)).Build();
        },(player,input)=>player.Init(input),ct,out compat);
    }
}
