using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using Wayu;

internal sealed class AudioServer(string? fixture)
{
    internal sealed class SpeechReservations
    {
        internal int Count { get; private set; }
        internal void Reserve(Action reserve)
        {
            // One isolation lease for the capture probe and one for the player.
            if(Count>=2)throw new InvalidOperationException();
            reserve();
            Count++;
        }
        internal void Release(Action release)
        {
            if(Count==0)throw new InvalidOperationException();
            release();
            Count--;
        }
    }

    readonly bool test=fixture!=null;
    readonly string root=SarIpc.Root;
    SarAudioHost? host;
    SarHostIntent? intent;
    bool shutdown,blocked;
    int restoreAttempts;
    long retryAt,generation;
    internal async Task Run(CancellationToken ct)
    {
        if(!test&&SarIpc.ReadIntent(root) is { } saved)
        {
            intent=saved;
            try{Apply(saved,false);}
            catch{blocked=true;}
        }
        try
        {
            await using var pipe=SarIpc.Server(SarIpc.PipeName(fixture));
            while(!shutdown&&!ct.IsCancellationRequested)
            {
                var waiting=pipe.WaitForConnectionAsync(ct);
                long idle=Environment.TickCount64;
                while(!waiting.IsCompleted&&!shutdown&&!ct.IsCancellationRequested)
                {
                    Recover();
                    if(intent?.Background!=true&&Environment.TickCount64-idle>15000)return;
                    await Task.WhenAny(waiting,Task.Delay(250,ct));
                }
                if(shutdown||ct.IsCancellationRequested)return;
                await waiting;
                if(!SarIpc.PeerSession(pipe,true,out _)){pipe.Disconnect();continue;}
                await Session(pipe,ct);
                if(shutdown||intent?.Background!=true){StopHost();return;}
                // Keep the original secured server handle alive across UI sessions.
                pipe.Disconnect();
            }
        }
        finally{StopHost();}
    }
    // Keep a healthy control handle across internal physical-device selection.
    // Actual add/name changes are only allowed by an explicit rebuild command.
    void Apply(SarHostIntent next,bool rebuild)
    {
        if(!next.Valid||test&&next.MicId.Length!=0)throw new InvalidDataException();
        if(next.Route.Mode==SarRouteMode.LocalOnly)
        {
            if(!test)SarIpc.SaveIntent(root,null);
            intent=null;StopHost();return;
        }
        var route=next.Route;var previous=intent;
        if(host?.Healthy==true&&next==intent)return;
        bool wantsRx=route.Receive(false), wantsTx=route.Send(next.Japan);
        bool keep=host?.Healthy==true&&
            (!wantsRx||host.HasRx&&host.Route.RxName==route.RxName)&&
            (!wantsTx||host.HasTx&&host.Route.TxName==route.TxName)&&
            (!host.HasRx||host.Route.RxName==route.RxName)&&(!host.HasTx||host.Route.TxName==route.TxName);
        if(host!=null&&!keep&&!rebuild)throw new IOException("Host needs explicit restart.");
        if(!keep)
        {
            StopHost();
            host=SarAudioHost.Open(route,next.Japan,next.MicId);generation++;
        }
        else if(host!.HasRx&&host.Route.PhysicalPlayback!=route.PhysicalPlayback)
            host.ChangeMonitor(route.PhysicalPlayback);
        var h=host!;
        bool micChange=!keep||previous==null||previous.EnableTx!=next.EnableTx||previous.MicId!=next.MicId;
        if(micChange)h.SetTransmit(false);
        // No new physical microphone samples before committing the non-secret intent.
        if(!test)SarIpc.SaveIntent(root,next);
        intent=next;
        if(micChange)
        {
            h.SetTransmit(next.EnableTx);
            h.ConfigureMicrophone(test||next.MicId.Length==0?null:next.MicId);
        }
        blocked=false;restoreAttempts=0;
    }
    void StopHost()
    {
        var old=host;host=null;
        if(old!=null){old.SetTransmit(false);if(old.Healthy)Thread.Sleep(120);old.Dispose();}
    }
    void Recover()
    {
        if(host!=null&&!host.Healthy)
        {
            bool unsafeDefault=true;
            try{using var e=new MMDeviceEnumerator();unsafeDefault=host.SafetyRevoked||SarWindowsIdentity.OwnsDefault(SarWindowsIdentity.ReadDefaults(e),host.Endpoints);}
            catch{}
            try{StopHost();}catch{blocked=true;}
            if(unsafeDefault)blocked=true;
            retryAt=Environment.TickCount64+1500;
        }
        if(host==null&&!blocked&&intent is {Background:true,Valid:true} desired&&Environment.TickCount64>=retryAt)
        {
            try{Apply(desired,false);}
            catch
            {
                restoreAttempts++;
                if(restoreAttempts>=3)blocked=true;
                retryAt=Environment.TickCount64+2000;
            }
        }
    }
    SarHostStatus State()
    {
        var h=host;
        return new(h?.Healthy==true,h?.CanReceive==true,h?.CanSend==true,
            h?.RxActive==true,h?.RxAudible==true,h?.TxAudible==true,h?.TxFlowReady==true,
            h?.RxMuted==true,h?.ListenMuted==true,h?.TxMuted==true,h?.MicFaulted==true,
            h?.Route,h?.Endpoints.Rx,h?.Endpoints.Tx,h?.RxFrames??0,h?.Skipped??0,h?.MonitorDrops??0,
            h?.MonitorUnderflows??0,h?.SpeechDrops??0,intent?.Background==true,blocked,
            h?.TakeRxPeak()??0,h?.TakeListenPeak()??0,h?.TakeSpeechPeak()??0,generation,h?.MicFrames??0,h?.MicReports??0,h?.MicPeak??0,h?.MicLastMs??0,h?.MicErrors??0,
            h?.RxDefaultConflict==true,h?.TxDefaultConflict==true,h?.MonitorError??0,h?.MonitorCompat==true);
    }
    async Task Session(NamedPipeServerStream pipe,CancellationToken ct)
    {
        SarRings? rings=null;
        SarAudioHost.SpeechSubscription? rx=null;
        Thread? pump=null;
        int stopPump=0;
        void Unsubscribe()
        {
            Volatile.Write(ref stopPump,1);
            pump?.Join();pump=null;
            rx?.Dispose();rx=null;
        }
        void StartPump(SarRings shared,SarAudioHost.SpeechSubscription subscription)
        {
            shared.ResetRx();
            Volatile.Write(ref stopPump,0);
            pump=new Thread(()=>{
                Span<short> pcm=stackalloc short[160];
                long generation=-1;
                try
                {
                    while(Volatile.Read(ref stopPump)==0)
                    {
                        int n=subscription.ReadInto(pcm,out bool gap,out long pos);
                        if(generation!=subscription.Generation)
                        {
                            if(generation!=-1)shared.ResetRx();
                            generation=subscription.Generation;
                        }
                        if(n>0)shared.Publish(pcm[..n],gap,pos);
                        else Thread.Sleep(3);
                    }
                }
                catch{shared.StopRx();}
            }){IsBackground=true,Name="SAR speech IPC"};
            pump.Start();
        }
        SarAudioHost? bound=null;
        SarAudioHost.SendJob? send=null;
        CancellationTokenSource? sendLife=null;
        var reserves=new SpeechReservations();
        int guard=0,other=0;
        long sequence=0,ticket=0;
        void CancelSend()
        {
            sendLife?.Cancel();
            if(send!=null)bound?.CancelSend(send);
            send=null;
            sendLife?.Dispose();sendLife=null;
            ticket=0;
        }
        void Reset()
        {
            bool wasSending=send!=null||reserves.Count>0;
            CancelSend();Unsubscribe();rings?.StopRx();
            if(bound!=null)
            {
                bound.DisconnectedMute(guard,other,wasSending);
                bound.TranslationGuard(null);
                while(reserves.Count>0)reserves.Release(bound.ReleaseSpeech);
            }
            guard=other=0;bound=null;
        }
        SarAudioHost Current()
        {
            if(host is not {Healthy:true} h)throw new IOException();
            if(!ReferenceEquals(h,bound))
            {
                Reset();bound=h;
                h.TranslationGuard(()=>TalkKey.Held(Volatile.Read(ref guard))||TalkKey.Held(Volatile.Read(ref other)));
            }
            return h;
        }
        try
        {
            while(!shutdown&&!ct.IsCancellationRequested)
            {
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(3000);
                var read=SarIpc.Read<SarRequest>(pipe,deadline.Token);
                while(!read.IsCompleted)
                {
                    if(bound!=null&&!bound.Healthy)Reset();
                    Recover();
                    await Task.WhenAny(read,Task.Delay(50,deadline.Token));
                }
                var r=await read;
                if(r.Protocol!=SarIpc.Protocol)break;
                SarReply reply=new(true);
                try
                {
                    switch(r.Op)
                    {
                        case "shm":
                            rings??=SarRings.Create();
                            reply=new(rings!=null){Mapping=rings?.Id,Epoch=rings?.Epoch??0};
                            break;
                        case "state": reply=reply with{Status=State()};break;
                        case SarRequest.RepairDefaults:
                            Current().RepairDefaults();
                            reply=reply with{Status=State()};break;
                        case "apply":
                            if(r.Intent is not {Valid:true} proposed)throw new InvalidDataException();
                            var prior=intent;Reset();
                            try{Apply(proposed,r.Rebuild);}
                            catch
                            {
                                if(host?.Healthy==true&&prior!=null)
                                    try{Apply(prior,false);}catch{host.SetTransmit(false);blocked=true;}
                                else if(prior!=null)
                                    try{Apply(prior,false);}catch{blocked=true;}
                                else if(host!=null){StopHost();blocked=true;}
                                throw;
                            }
                            reply=reply with{Status=State()};break;
                        case "guard":
                            Current();
                            if(r.Key!=0&&!TalkKey.Valid(r.Key)||r.OtherKey!=0&&!TalkKey.Valid(r.OtherKey))throw new InvalidDataException();
                            Volatile.Write(ref guard,r.Key);Volatile.Write(ref other,r.OtherKey);break;
                        case "reserve":
                            var h=Current();
                            reserves.Reserve(h.ReserveSpeech);
                            // Finish the cycle which may have begun before the mute.
                            await Task.Delay(10,ct);break;
                        case "release":
                            reserves.Release(Current().ReleaseSpeech);break;
                        case "subscribe":
                            if(rx!=null)throw new InvalidOperationException();
                            rx=Current().Subscribe();
                            if(r.Shared&&rings!=null)
                            {
                                StartPump(rings,rx);
                                reply=reply with{Epoch=rings.Epoch};
                            }
                            break;
                        case "read":
                            if(rx==null||pump!=null)throw new InvalidOperationException();
                            var block=rx.Read();
                            if(block!=null)reply=reply with{Pcm=block.Pcm,Gap=block.Gap,Position=block.Position};
                            break;
                        case "unsubscribe":Unsubscribe();break;
                        case "beginSendStream":
                        case "send":
                            var b=Current();
                            if(reserves.Count==0||send!=null||!b.CanSend||b.TxMuted||
                                !r.RequireActive&&!test&&(intent?.GameKey??0)==0)throw new InvalidOperationException();
                            bool streaming=r.Op=="beginSendStream";
                            short[] pcm=[];
                            if(streaming)
                            {
                                if(rings==null||!rings.Arm(r.Ticket))throw new InvalidDataException();
                                ticket=r.Ticket;
                            }
                            else
                            {
                                if(r.Pcm is not {Length:>0 and <=SarIpc.MaxPcm} bytes||bytes.Length%2!=0)throw new InvalidDataException();
                                pcm=MemoryMarshal.Cast<byte,short>(bytes).ToArray();
                                if(!pcm.Any(x=>x!=0))throw new InvalidDataException();
                                ticket=++sequence;
                            }
                            sendLife=CancellationTokenSource.CreateLinkedTokenSource(ct,b.Token);
                            sendLife.CancelAfter(16000);
                            try{send=b.BeginSend(pcm,sendLife.Token,r.RequireActive,streaming?rings:null,ticket);}
                            catch{if(streaming)rings!.End(ticket,false);CancelSend();throw;}
                            sendLife.Token.Register(static state=>((SarAudioHost.SendJob)state!).Fail(),send);
                            reply=reply with{Ticket=ticket};break;
                        case "sendStatus":
                            if(r.Ticket!=ticket||send==null)throw new InvalidOperationException();
                            reply=reply with{Ticket=ticket,First=send.First.Task.IsCompletedSuccessfully,
                                Done=send.Done.Task.IsCompletedSuccessfully,
                                Failed=send.First.Task.IsCanceled||send.Done.Task.IsCanceled};
                            break;
                        case "cancel": if(r.Ticket==ticket)CancelSend();break;
                        case "detach":
                            Reset();
                            await SarIpc.Write(pipe,reply with{Status=State()},ct);
                            // Let the UI consume the acknowledgement before Disconnect drops buffered bytes.
                            deadline.CancelAfter(1000);
                            _=await pipe.ReadAsync(new byte[1],deadline.Token);
                            return;
                        case "stop":
                            Reset();if(!test)SarIpc.SaveIntent(root,null);intent=null;StopHost();shutdown=true;break;
                        case "exitAll":
                            Reset();StopHost();shutdown=true;break;
                        default:throw new InvalidDataException();
                    }
                }
                catch(Exception ex)when(ex is not OperationCanceledException)
                {
                    reply=new(false){Error=ex is SarSetupException setup?setup.Code:r.Op=="apply"?"setup_failed":ex is TimeoutException?"timeout":"unavailable",Status=State()};
                }
                await SarIpc.Write(pipe,reply,ct);
            }
        }
        catch(Exception ex)when(ex is IOException or OperationCanceledException or InvalidDataException or System.Text.Json.JsonException){}
        finally{Reset();rings?.Dispose();}
    }
}