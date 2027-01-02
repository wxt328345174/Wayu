using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;

namespace Wayu;

// The UI is only a client. Disposing it revokes the business connection, not
// an explicitly approved persistent host or its virtual endpoint handles.
internal sealed class SarHostClient : IDisposable
{
    volatile SarRpcConnection rpc;
    readonly CancellationTokenSource life=new();
    readonly Task polling;
    volatile string executable;
    volatile SarHostIntent? lastIntent;
    int guardKey,guardOther,stopping,connectionVersion;
    readonly SarPttBroker ptt=new();
    // Multiple sessions can briefly share this client. Only one producer
    // may prepare its Tx cursor, including the time before beginSendStream.
    internal readonly SemaphoreSlim PlaybackGate=new(1,1);
    volatile SarHostStatus state=new(false,false,false,false,false,false,false,false,false,false,false,null,null,null,0,0,0,0,0,false);
    int disposed;
    SarHostClient(SarRpcConnection rpc,string executable)
    {this.rpc=rpc;this.executable=executable;polling=Task.Run(Poll);}
    internal string Executable=>executable;
    internal string RouteStamp=>$"{Volatile.Read(ref connectionVersion)}:{state.Generation}";
    internal IPttKeyHolder Ptt=>ptt;
    internal bool Connected=>rpc.Connected;
    internal bool Healthy=>rpc.Connected&&state.Healthy;
    internal bool CanReceive=>Healthy&&state.CanReceive;
    internal bool CanSend=>Healthy&&state.CanSend;
    internal bool TxFlowReady=>Healthy&&state.TxFlowReady;
    internal bool RxActive=>state.RxActive;
    internal bool RxAudible=>state.RxAudible;
    internal bool TxAudible=>state.TxAudible;
    internal bool RxDefaultConflict=>state.RxDefaultConflict;
    internal bool TxDefaultConflict=>state.TxDefaultConflict;
    internal bool RxMuted=>state.RxMuted;
    internal bool ListenMuted=>state.ListenMuted;
    internal bool TxMuted=>state.TxMuted;
    internal bool MicFaulted=>state.MicFaulted;
    internal bool Background=>state.Background;
    internal bool Faulted=>state.Faulted;
    internal AudioRouting Route=>state.Route??new AudioRouting();
    internal SarBoundEndpoints Endpoints=>new(state.Rx,state.Tx);
    internal long RxFrames=>state.RxFrames;
    internal long Skipped=>state.Skipped;
    internal event Action<SarHostStatus>? StatusObserved;
    void Observe(SarHostStatus status)
    {
        try{StatusObserved?.Invoke(status);}catch{ /* Observers cannot fail the audio connection. */ }
    }
    readonly Lazy<string> expected=new(()=>SarIpc.ExpectedExecutable(SarIpc.Root,PackageSource));
    internal static bool IsOutdatedExecutable(string runningExe,string? expectedExe)=>
        !string.IsNullOrWhiteSpace(expectedExe)&&
        !string.Equals(Path.GetFullPath(runningExe),Path.GetFullPath(expectedExe),StringComparison.OrdinalIgnoreCase);
    internal bool IsOutdated=>IsOutdatedExecutable(Executable,expected.Value);

    internal static bool TryRepairDefaultsLocal(SarBoundEndpoints endpoints,string preferredPlayback,string? preferredMic)
    {
        using var devices=new MMDeviceEnumerator();
        return SarAudioHost.Restore(new(),devices,endpoints,preferredPlayback,preferredMic,bypass:true,useOtherRoles:false);
    }

    internal async Task RepairDefaultsAsync(string preferredPlayback="",string? preferredMic=null)
    {
        try{await Call(new(SarRequest.RepairDefaults));}
        catch(IOException ex) when(ex.Data["sarError"] is "unavailable" && IsOutdated)
        {
            await Task.Run(()=>TryRepairDefaultsLocal(Endpoints,preferredPlayback,preferredMic));
            await Refresh();
        }
    }
    internal SarHostStatus Status=>state;
    internal long MonitorDrops=>state.MonitorDrops;
    internal int MonitorUnderflows=>state.MonitorUnderflows;
    internal long SpeechDrops=>state.SpeechDrops;
    internal CancellationToken Token=>rpc.Token;
    internal event Action? Failed;internal LogScope Diagnostics {get;set;}

    internal static string PackageSource=>Path.Combine(AppContext.BaseDirectory,"audio-host");
    internal static async Task<SarHostClient> ConnectAsync(bool launch=true)
    {
        var (connection,exe)=await OpenConnection(launch);
        var client=new SarHostClient(connection,exe);
        try{await client.Refresh();return client;}catch{client.Dispose();throw;}
    }
    static async Task<(SarRpcConnection Connection,string Exe)> OpenConnection(bool launch)
    {
        async Task<(SarRpcConnection,string)> Connect(int timeout)
        {
            var pipe=SarIpc.Client(SarIpc.PipeName());
            try
            {
                await pipe.ConnectAsync(timeout);
                if(!SarIpc.PeerSession(pipe,false,out int pid))throw new IOException("Wrong audio host session.");
                using var p=Process.GetProcessById(pid);
                var exe=p.MainModule?.FileName??throw new IOException("Unknown host image.");
                if(!exe.StartsWith(Path.GetFullPath(SarIpc.Root)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)||
                    !string.Equals(Path.GetFileName(exe),SarIpc.HostExe,StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Unexpected audio host image.");
                var connection=new SarRpcConnection(pipe);
                await connection.Negotiate();
                return(connection,exe);
            }catch{pipe.Dispose();throw;}
        }
        if(AudioHostStartup.Running())return await Connect(6000);
        if(!launch)throw new IOException("Audio service not running.");
        string bin=SarIpc.RuntimeDirectory(SarIpc.Root,PackageSource);
        var si=new ProcessStartInfo(Path.Combine(bin,SarIpc.HostExe))
        {UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,WorkingDirectory=bin};
        si.ArgumentList.Add("--serve");
        using var process=Process.Start(si)??throw new IOException("Audio service launch failed.");
        return await Connect(6000);
    }
    Task<SarReply> Call(SarRequest request,CancellationToken ct=default,int timeout=3500)=>CallOn(rpc,request,ct,timeout);
    async Task<SarReply> CallOn(SarRpcConnection connection,SarRequest request,CancellationToken ct=default,int timeout=3500)
    {
        var r=await connection.Call(request,ct,timeout).ConfigureAwait(false);
        if(r.Status is { } next&&ReferenceEquals(connection,rpc))
        {
            var before=state;state=next;Observe(next);
            if(next.Generation==before.Generation&&next.MicReports>before.MicReports)
                Diagnostics.Info("sar.mic",$"samples={next.MicFrames-before.MicFrames} peak={next.MicPeak} heldMs={next.MicLastMs}");
            if(next.Generation==before.Generation&&next.MicErrors>before.MicErrors)
                Diagnostics.Error("sar.mic_failed",new IOException("Audio host microphone unavailable."));
        }
        if(!r.Ok)throw new IOException("Audio service rejected request."){Data={["sarError"]=r.Error}};
        return r;
    }
    async Task Refresh()=>await Call(new("state"),life.Token).ConfigureAwait(false);
    async Task Poll()
    {
        while(!life.IsCancellationRequested)
        {
            try{await Task.Delay(100,life.Token);if(Volatile.Read(ref stopping)!=0)return;await Refresh();}
            catch(OperationCanceledException)when(life.IsCancellationRequested){return;}
            catch
            {
                if(life.IsCancellationRequested||Volatile.Read(ref stopping)!=0)return;
                // Old calls retain their old cancelled token. A new connection
                // restores only device intent and the current capture guard,
                // never a previous Rx subscription, reservation, PCM or PTT.
                rpc.Dispose();
                bool recovered=false;
                if(lastIntent is {Valid:true,Background:true} desired)
                {
                    for(int attempt=0;attempt<3&&!life.IsCancellationRequested&&Volatile.Read(ref stopping)==0;attempt++)
                    {
                        SarRpcConnection? candidate=null;
                        try
                        {
                            await Task.Delay(1000,life.Token);
                            var opened=await OpenConnection(true);candidate=opened.Connection;
                            var reply=await candidate.Call(new("state"),life.Token);
                            if(!reply.Ok||reply.Status==null)throw new IOException();
                            Observe(reply.Status);
                            if(!reply.Status.Faulted)
                            {
                                reply=await candidate.Call(new("apply"){Intent=desired},life.Token,20000);
                                if(!reply.Ok||reply.Status==null)throw new IOException();
                                Observe(reply.Status);
                                if(reply.Status.CanSend)
                                {
                                    var guard=await candidate.Call(new("guard"){Key=Volatile.Read(ref guardKey),OtherKey=Volatile.Read(ref guardOther)},life.Token);
                                    if(!guard.Ok)throw new IOException();
                                }
                            }
                            if(life.IsCancellationRequested||Volatile.Read(ref stopping)!=0)throw new OperationCanceledException();
                                                        executable=opened.Exe;state=reply.Status;
                            Interlocked.Increment(ref connectionVersion);rpc=candidate;candidate=null;
                            recovered=true;break;
                        }
                        catch{candidate?.Dispose();}
                    }
                }
                if(!recovered){if(!life.IsCancellationRequested&&Volatile.Read(ref stopping)==0)Failed?.Invoke();return;}
            }
        }
    }
    internal async Task Configure(SarHostIntent intent,bool rebuild)
    {
        await Call(new("apply"){Intent=intent,Rebuild=rebuild},timeout:20000);
        lastIntent=intent;
    }
    internal void SetTranslationGuard(int key,int other=0)
    {
        Volatile.Write(ref guardKey,key);Volatile.Write(ref guardOther,other);
        if(Healthy)Call(new("guard"){Key=key,OtherKey=other}).GetAwaiter().GetResult();
    }
    internal sealed class SpeechReservation(SarHostClient owner,SarRpcConnection connection) : IDisposable
    {
        int disposed;
        internal CancellationToken Token=>connection.Token;
        internal async Task<long> BeginSend(short[] pcm,bool requireActive,CancellationToken ct)
        {
            if(Volatile.Read(ref disposed)!=0)throw new ObjectDisposedException(nameof(SpeechReservation));
            var r=await owner.CallOn(connection,new("send"){Pcm=MemoryMarshal.AsBytes(pcm.AsSpan()).ToArray(),RequireActive=requireActive},ct);
            if(r.Ticket<=0)throw new IOException("Invalid speech ticket");
            return r.Ticket;
        }
        internal SarRings? Acquire()=>connection.Acquire();
        internal async Task BeginStream(long ticket,bool requireActive,CancellationToken ct)
        {
            var reply=await owner.CallOn(connection,new("beginSendStream"){Ticket=ticket,RequireActive=requireActive},ct);
            if(reply.Ticket!=ticket)throw new IOException();
        }
        internal Task<SarReply> Status(long ticket)=>owner.CallOn(connection,new("sendStatus"){Ticket=ticket});
        internal async Task Cancel(long ticket)
        {if(connection.Connected)try{await owner.CallOn(connection,new("cancel"){Ticket=ticket});}catch{connection.Dispose();}}
        public void Dispose()
        {
            if(Interlocked.Exchange(ref disposed,1)!=0)return;
            if(connection.Connected)try{owner.CallOn(connection,new("release")).GetAwaiter().GetResult();}catch{connection.Dispose();}
        }
    }
    internal SpeechReservation ReserveSpeech()
    {
        var connection=rpc;
        CallOn(connection,new("reserve")).GetAwaiter().GetResult();
        return new(this,connection);
    }
    internal async Task FeedSpeechAsync(VoiceGate gate,CancellationToken ct,Action observe,LogScope log,Action? onSubscribed=null)
    {
        var connection=rpc;bool subscribed=false;
        long reportAt=Environment.TickCount64+10000,frames=RxFrames,skipped=Skipped;
        void Report()
        {
            var s=state;
            log.Info("sar.receive",$"samples={s.RxFrames-frames} rxMuted={s.RxMuted} listenMuted={s.ListenMuted} txMuted={s.TxMuted} rxPeak={s.RxPeak} listenPeak={s.ListenPeak} speechPeak={s.SpeechPeak} skipped={s.Skipped-skipped} underruns={s.MonitorUnderflows} droppedSamples={s.MonitorDrops}");
            frames=s.RxFrames;skipped=s.Skipped;reportAt=Environment.TickCount64+10000;
        }
        try
        {
            using var shared=connection.Acquire();
            var reply=await CallOn(connection,new("subscribe"){Shared=shared?.Valid==true});subscribed=true;
            onSubscribed?.Invoke();
            if(shared!=null&&reply.Epoch==shared.Epoch)
            {
                await Task.Factory.StartNew(()=>{
                    var buffer=new byte[320];
                    while(gate.Poll()&&!ct.IsCancellationRequested)
                    {
                        connection.Token.ThrowIfCancellationRequested();
                        if(!shared.Valid||shared.Stopped)throw new IOException("SAR receive stopped.");
                        int count=shared.Read(buffer,out bool gap,out long position);
                        if(count>0)
                        {
                            gate.Samples(buffer.AsSpan(0,count),gap?AudioClientBufferFlags.DataDiscontinuity:0,position,0);
                            observe();
                        }
                        else shared.Received.WaitOne(20);
                        if(Environment.TickCount64>=reportAt)Report();
                    }
                    ct.ThrowIfCancellationRequested();
                },ct,TaskCreationOptions.LongRunning,TaskScheduler.Default).ConfigureAwait(false);
                return;
            }
            while(gate.Poll()&&!ct.IsCancellationRequested)
            {
                var r=await CallOn(connection,new("read"));
                if(r.Pcm is {Length:>0 and <=320} data&&data.Length%2==0)
                {gate.Samples(data,r.Gap?AudioClientBufferFlags.DataDiscontinuity:0,r.Position,0);observe();}
                else await Task.Delay(5,ct);
                if(Environment.TickCount64>=reportAt)Report();
            }
            ct.ThrowIfCancellationRequested();
        }
        finally
        {
            if(subscribed&&connection.Connected)try{await CallOn(connection,new("unsubscribe"));}catch{connection.Dispose();}
            Report();
        }
    }
    internal async Task DetachAsync()
    {
        Interlocked.Exchange(ref stopping,1);
        try
        {
            await polling.WaitAsync(TimeSpan.FromSeconds(4));
            var reply=await Call(new("detach"),timeout:2000);
            if(reply.Status?.Background!=true)throw new IOException("Audio host did not confirm background mode.");
        }
        finally{Dispose();}
    }
    internal async Task StopAsync(bool disable)
    {
        Interlocked.Exchange(ref stopping,1);
        try
        {
            await polling.WaitAsync(TimeSpan.FromSeconds(4));
            if(!rpc.Connected)throw new IOException("Audio host disconnected before shutdown.");
            await Call(new(disable?"stop":"exitAll"),timeout:10000);
        }
        finally{Dispose();}
    }
    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        Interlocked.Exchange(ref stopping,1);
        life.Cancel();
        ptt.Dispose();
        // Closing the pipe is itself a revocation; no IO under the UI lock.
        rpc.Dispose();
    }
}