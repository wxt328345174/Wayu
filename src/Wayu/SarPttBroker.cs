using System.Diagnostics;
using System.IO;
namespace Wayu;

internal sealed class SarPttBroker : IPttKeyHolder,IDisposable
{
    readonly SemaphoreSlim gate=new(1,1);
    SarRpcConnection? rpc;Process? worker;
    Task? poll;
    sealed record Notice(long Ticket,Action Callback); Notice? forced;
    volatile bool closed;
    async Task<SarRpcConnection> Connect()
    {
        if(rpc?.Connected==true)return rpc;
        rpc?.Dispose();
        var name=SarIpc.Scope()+".ptt."+Guid.NewGuid().ToString("N");
        var si=new ProcessStartInfo(Path.Combine(SarHostClient.PackageSource,SarIpc.HostExe))
        {UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden};
        si.ArgumentList.Add("--ptt");si.ArgumentList.Add(name);si.ArgumentList.Add(Environment.ProcessId.ToString());
        worker?.Dispose();
        var child=Process.Start(si)??throw new IOException();worker=child;
        var pipe=SarIpc.Client(name);
        try
        {
            await pipe.ConnectAsync(5000);
            if(!SarIpc.PeerSession(pipe,false,out int pid)||pid!=child.Id)throw new IOException();
            var connection=new SarRpcConnection(pipe);rpc=connection;
            poll=Task.Run(async()=>{
                try{
                    while(!closed&&connection.Connected){
                        await Task.Delay(200,connection.Token);
                        var r=await connection.Call(new("state"));
                                                if(ReferenceEquals(rpc,connection)&&(!r.Ok||r.Failed))
                        {
                            var n=Volatile.Read(ref forced);
                            if(n!=null&&(!r.Ok||n.Ticket==r.Ticket)&&ReferenceEquals(Interlocked.CompareExchange(ref forced,null,n),n))
                                n.Callback();
                        }
                    }
                }catch{if(ReferenceEquals(rpc,connection))Interlocked.Exchange(ref forced,null)?.Callback();}
            });
            return connection;
        }catch{pipe.Dispose();throw;}
    }
    public async Task<IAsyncDisposable> AcquireAsync(int key,int preDelayMs,int postDelayMs,CancellationToken ct,Action? watchdog=null)
    {
        if(closed||!TalkKey.ValidPtt(key))throw new IOException("Game PTT not authorized.");
        await gate.WaitAsync(ct);
        try
        {
            var c=await Connect();
            if(closed)throw new ObjectDisposedException(nameof(SarPttBroker));
            var r=await c.Call(new("ptt"){Key=key},ct);
            if(!r.Ok||r.Ticket<=0)throw new IOException("PTT broker rejected key.");
            var lease=new Lease(this,c,r.Ticket,ct,watchdog);forced=new(r.Ticket,lease.MarkForced);
            lease.Arm();return lease;
        }
        catch{rpc?.Dispose();gate.Release();throw;}
    }
    sealed class Lease(SarPttBroker owner,SarRpcConnection connection,long ticket,CancellationToken token,Action? watchdog) : IAbortPttLease
    {
        readonly object sync=new();
        int ended;bool force;
        CancellationTokenRegistration registration;
        public bool Forced=>force;
        internal void Arm()=>registration=token.Register(ReleaseNow);
        internal void MarkForced(){force=true;try{watchdog?.Invoke();}catch{}}
        public void ReleaseNow()=>Finish(true);
        void Finish(bool abort)
        {
            lock(sync)
            {
                if(ended!=0)return;
                ended=1;force|=abort;owner.forced=null;
                try{if(connection.Connected&&!connection.Call(new("releasePtt"){Ticket=ticket,Force=force}).GetAwaiter().GetResult().Ok)connection.Dispose();}
                catch{connection.Dispose();}
                finally{owner.gate.Release();}
            }
        }
        public async ValueTask DisposeAsync()
        {
            await registration.DisposeAsync();
            Finish(token.IsCancellationRequested);
        }
    }
    public void Dispose()
    {
        closed=true;rpc?.Dispose();
        // A normal UI exit waits for the separate broker to release the
        // keyboard and exit its package image before the installer proceeds.
        var p=Interlocked.Exchange(ref worker,null);
        if(p!=null){try{p.WaitForExit(1500);}catch{}finally{p.Dispose();}}
    }
}