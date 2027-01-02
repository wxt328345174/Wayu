using System.IO;
using System.IO.Pipes;
using Wayu;

// The keyboard lease lives outside the UI process. A medium-integrity login
// host cannot inject into an elevated game, so this short-lived companion
// inherits the explicitly opened UI's token; it never runs at startup.
internal static class PttWorker
{
    internal static async Task Run(string name,int parent,IPttKeyHolder? holder=null,Func<bool>? keepAlive=null)
    {
        using var life=new CancellationTokenSource();
        var keys=holder??PttKeyHolder.Windows;
        await using var pipe=SarIpc.Server(name);
        using(var start=new CancellationTokenSource(5000))await pipe.WaitForConnectionAsync(start.Token);
        if(!SarIpc.PeerSession(pipe,true,out int peer)||peer!=parent)return;
        IAsyncDisposable? lease=null;
        CancellationTokenSource? keyLife=null;
        long ticket=0;
        void Revoke(){if(lease is IAbortPttLease abort)abort.ReleaseNow();keyLife?.Cancel();}
        try
        {
            while(true)
            {
                using var wait=new CancellationTokenSource(3000);
                var read=SarIpc.Read<SarRequest>(pipe,wait.Token);
                while(keepAlive!=null&&lease!=null&&!read.IsCompleted)
                {
                    if(lease!=null&&keepAlive?.Invoke()==false)Revoke();
                    await Task.WhenAny(read,Task.Delay(20,wait.Token));
                }
                var r=await read;
                if(r.Protocol!=SarIpc.Protocol)break;
                SarReply reply=new(true);
                try
                {
                    switch(r.Op)
                    {
                        case "state":reply=reply with{Ticket=ticket,Failed=(lease as IAbortPttLease)?.Forced==true};break;
                        case "ptt":
                            if(lease!=null||!TalkKey.ValidPtt(r.Key)||keepAlive?.Invoke()==false)throw new IOException();
                            keyLife=new CancellationTokenSource();
                            lease=await keys.AcquireAsync(r.Key,80,120,keyLife.Token);
                            reply=reply with{Ticket=++ticket};break;
                        case "releasePtt":
                            if(r.Ticket!=ticket||lease==null)throw new IOException();
                            if(r.Force)Revoke();
                            await lease.DisposeAsync();lease=null;
                            keyLife?.Dispose();keyLife=null;break;
                        case "detach":return;
                        default:throw new IOException();
                    }
                }
                catch{Revoke();reply=new(false){Error="ptt_unavailable"};}
                await SarIpc.Write(pipe,reply,life.Token);
            }
        }
        finally
        {
            Revoke();if(lease!=null)try{await lease.DisposeAsync();}catch{}
            keyLife?.Dispose();
        }
    }
}