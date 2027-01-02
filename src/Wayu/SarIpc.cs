using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Security.Cryptography;

namespace Wayu;

// Same-user, same-session audio-only protocol. No credentials, text or logs.
// The native clock never performs pipe or disk IO.
internal sealed record SarHostIntent(AudioRouting Route,bool Japan,bool EnableTx,string MicId,
    int GameKey,bool Background)
{
    internal bool Valid=>Route is {Valid:true} && MicId!=null &&
        (!EnableTx||Route.Send(false)) &&
        (MicId.Length==0||EnableTx&&SarWire.ValidDeviceId(MicId)) &&
        (GameKey==0||EnableTx&&TalkKey.ValidPtt(GameKey));
}
internal sealed record SarHostStatus(bool Healthy, bool CanReceive,bool CanSend,
    bool RxActive,bool RxAudible,bool TxAudible,bool TxFlowReady,bool RxMuted,
    bool ListenMuted,bool TxMuted,bool MicFaulted,AudioRouting? Route,string? Rx,string? Tx,
    long RxFrames,long Skipped,long MonitorDrops,int MonitorUnderflows,long SpeechDrops,
    bool Background,bool Faulted=false,int RxPeak=0,int ListenPeak=0,int SpeechPeak=0,long Generation=0,long MicFrames=0,long MicReports=0,int MicPeak=0,long MicLastMs=0,long MicErrors=0,
    bool RxDefaultConflict=false,bool TxDefaultConflict=false,int MonitorError=0,bool MonitorCompat=false);
internal sealed record SarRequest(string Op)
{
    internal const string RepairDefaults="repairDefaults";
    public int Protocol {get;init;}=SarIpc.Protocol;
    public SarHostIntent? Intent {get;init;}
    public bool Shared {get;init;}
    public bool Rebuild {get;init;}
    public byte[]? Pcm {get;init;}
    public bool RequireActive {get;init;}
    public int Key {get;init;}
    public int OtherKey {get;init;}
    public bool Force {get;init;}
    public long Ticket {get;init;}
}
internal sealed record SarReply(bool Ok)
{
    public int Protocol {get;init;}=SarIpc.Protocol;
    public string? Mapping {get;init;}
    public long Epoch {get;init;}
    public string? Error {get;init;}
    public SarHostStatus? Status {get;init;}
    public byte[]? Pcm {get;init;}
    public bool Gap {get;init;}
    public long Position {get;init;}
    public long Ticket {get;init;}
    public bool First {get;init;}
    public bool Done {get;init;}
    public bool Failed {get;init;}
}
internal static class SarIpc
{
    internal const int Protocol=1, MaxFrame=2_100_000, MaxPcm=1_440_000;
    internal const string HostExe="Wayu.AudioHost.exe";
    internal static readonly string[] HostFiles=[HostExe,"Wayu.AudioHost.dll","Wayu.AudioHost.deps.json",
        "Wayu.AudioHost.runtimeconfig.json","NAudio.Core.dll","NAudio.Wasapi.dll","System.Numerics.Tensors.dll"];
    internal static string Root=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Wayu","audio-host");
    internal static string Sid=>WindowsIdentity.GetCurrent().User?.Value??throw new UnauthorizedAccessException();
    internal static string Scope(string? fixture=null)=>"Wayu.Audio."+Sid+"."+Process.GetCurrentProcess().SessionId+(fixture==null?"":".test."+fixture);
    internal static string PipeName(string? fixture=null)=>Scope(fixture)+".v"+Protocol;
    internal static string MutexName(string? fixture=null)=>@"Local\"+Scope(fixture);
    internal static bool FixtureName(string? id)=>id is {Length:32}&&id.All(char.IsAsciiHexDigit);
    internal static NamedPipeServerStream Server(string name)
    {
        var security=new PipeSecurity();
        // Explicit user DACL accommodates the existing elevated UI and ordinary
        // login-started host. No broad Everyone or service SID permissions.
        var owner=new SecurityIdentifier(Sid);security.SetOwner(owner);
        security.SetAccessRuleProtection(true,false);
        security.AddAccessRule(new PipeAccessRule(owner,PipeAccessRights.FullControl,AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
            PipeAccessRights.FullControl,AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous|PipeOptions.FirstPipeInstance,4096,4096,security);
    }
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle h,out uint pid);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle h,out uint pid);
    internal static bool PeerSession(PipeStream pipe,bool server,out int pid)
    {
        pid=0;
        if(!(server?GetNamedPipeClientProcessId(pipe.SafePipeHandle,out uint n):GetNamedPipeServerProcessId(pipe.SafePipeHandle,out n))||n==0)return false;
        try{using var p=Process.GetProcessById((int)n);pid=p.Id;return p.SessionId==Process.GetCurrentProcess().SessionId;}
        catch{return false;}
    }
    internal static NamedPipeClientStream Client(string name)=>new(".",name,PipeDirection.InOut,PipeOptions.Asynchronous,
        TokenImpersonationLevel.Identification);
    internal static async Task Write<T>(PipeStream pipe,T message,CancellationToken ct)
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(message);
        if(bytes.Length is <2 or >MaxFrame)throw new InvalidDataException("Audio IPC size");
        byte[] prefix=new byte[4];BinaryPrimitives.WriteInt32LittleEndian(prefix,bytes.Length);
        await pipe.WriteAsync(prefix,ct).ConfigureAwait(false);
        await pipe.WriteAsync(bytes,ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);
    }
    internal static async Task<T> Read<T>(PipeStream pipe,CancellationToken ct)
    {
        byte[] prefix=new byte[4];await pipe.ReadExactlyAsync(prefix,ct).ConfigureAwait(false);
        int n=BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if(n is <2 or >MaxFrame)throw new InvalidDataException("Audio IPC frame");
        byte[] bytes=new byte[n];await pipe.ReadExactlyAsync(bytes,ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(bytes)??throw new InvalidDataException("Audio IPC value");
    }
    static string PackageHash(string source)
    {
        string hash;
        using(var h=IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            foreach(string name in HostFiles)
            {
                string path=Path.Combine(source,name);
                if(!File.Exists(path)||File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Incomplete audio host package.");
                using var f=File.OpenRead(path);h.AppendData(SHA256.HashData(f));
            }
            hash=Convert.ToHexString(h.GetHashAndReset());
        }
        return hash;
    }

    internal static string ExpectedExecutable(string root,string source)
    {
        try{return Path.Combine(root,"bin-"+PackageHash(source),HostExe);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return "";}
    }

    internal static string RuntimeDirectory(string root,string source)
    {
        string dest=Path.Combine(root,"bin-"+PackageHash(source));
        Directory.CreateDirectory(root);
        if(File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))throw new IOException("Audio host profile link.");
        Directory.CreateDirectory(dest);
        if(File.GetAttributes(dest).HasFlag(FileAttributes.ReparsePoint))throw new IOException("Audio host runtime link.");
        foreach(string name in HostFiles)
        {
            string src=Path.Combine(source,name),target=Path.Combine(dest,name);
            if(!File.Exists(target))File.Copy(src,target,false);
            if(File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))throw new IOException("Audio host runtime file link.");
            using var a=File.OpenRead(src);using var b=File.OpenRead(target);
            if(!SHA256.HashData(a).SequenceEqual(SHA256.HashData(b)))throw new IOException("Audio host runtime mismatch.");
        }
        return dest;
    }
    internal static SarHostIntent? ReadIntent(string root)
    {
        try{
            string p=Path.Combine(root,"intent.json");
            var f=new FileInfo(p);
            if(!f.Exists||f.Length is <2 or >16384||f.Attributes.HasFlag(FileAttributes.ReparsePoint))return null;
            var saved=JsonSerializer.Deserialize<SarHostIntent>(File.ReadAllBytes(p));
            return saved is {Valid:true,Background:true}?saved:null;
        }catch{return null;}
    }
    internal static void SaveIntent(string root,SarHostIntent? intent)
    {
        string p=Path.Combine(root,"intent.json");
        if(intent is not {Valid:true,Background:true}){if(File.Exists(p))File.Delete(p);return;}
        Directory.CreateDirectory(root);
        if(File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))throw new IOException("Audio host profile link.");
        string temp=Path.Combine(root,"intent-"+Guid.NewGuid().ToString("N")+".tmp");
        try{
            using(var f=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {JsonSerializer.Serialize(f,intent);f.Flush(true);}
            File.Move(temp,p,true);
        }finally{if(File.Exists(temp))File.Delete(temp);}
    }
}

internal sealed class SarRpcConnection(NamedPipeClientStream pipe) : IDisposable
{
    SarRings? rings;
    internal async Task Negotiate()
    {
        var reply=await Call(new("shm")).ConfigureAwait(false);
        if(reply.Ok)rings=SarRings.Open(reply.Mapping,reply.Epoch);
    }
    internal SarRings? Acquire()=>Volatile.Read(ref rings)?.Retain();
    readonly SemaphoreSlim serial=new(1,1);
    readonly CancellationTokenSource lost=new();
    internal CancellationToken Token=>lost.Token;
    internal bool Connected=>!lost.IsCancellationRequested&&pipe.IsConnected;
    internal async Task<SarReply> Call(SarRequest request,CancellationToken ct=default,int timeoutMs=3500)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct,lost.Token);
        deadline.CancelAfter(timeoutMs);
        bool entered=false;
        try{
            await serial.WaitAsync(deadline.Token).ConfigureAwait(false);entered=true;
            await SarIpc.Write(pipe,request,deadline.Token).ConfigureAwait(false);
            var reply=await SarIpc.Read<SarReply>(pipe,deadline.Token).ConfigureAwait(false);
            if(reply.Protocol!=SarIpc.Protocol)throw new InvalidDataException("Audio host protocol");
            return reply;
        }catch{if(entered)Dispose();throw;}
        finally{if(entered)serial.Release();}
    }
    public void Dispose(){if(!lost.IsCancellationRequested){lost.Cancel();pipe.Dispose();Interlocked.Exchange(ref rings,null)?.Dispose();}}
}
internal enum SarTxState { Idle,Armed,First,Done,Failed }

// One mapping per verified pipe connection. Every cursor is naturally aligned.
// The two extra longs in a slot are independent (position and epoch): 24+320 bytes.
internal sealed unsafe class SarRings : IDisposable
{
    [StructLayout(LayoutKind.Sequential,Size=256)]
    struct Header
    {
        internal int Magic,Version;
        internal long HostEpoch,RxEpoch,RxWriteSeq,RxReadSeq,TxTicket,TxWritePos,TxReadPos;
        internal int TxEof,TxCancel,TxState,RxStopped;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Slot
    {
        internal int Count,Flags;
        internal long Position,Epoch;
        internal fixed short Samples[160];
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Attributes { internal int Length; internal nint Descriptor; internal int Inherit; }
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl,uint revision,out nint descriptor,nint size);
    [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern nint CreateFileMappingW(nint file,ref Attributes sa,uint protect,uint high,uint low,string name);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern nint OpenFileMappingW(uint access,bool inherit,string name);
    [DllImport("advapi32.dll")]
    static extern uint GetSecurityInfo(nint handle,int type,uint info,out nint owner,nint group,nint dacl,nint sacl,out nint sd);
    [DllImport("kernel32.dll")]static extern nint MapViewOfFile(nint handle,uint access,uint high,uint low,nuint bytes);
    [DllImport("kernel32.dll")]static extern bool UnmapViewOfFile(nint view);
    [DllImport("kernel32.dll")]static extern nint LocalFree(nint ptr);
    [DllImport("kernel32.dll")]static extern bool CloseHandle(nint handle);

    const int Magic=0x57594155,Capacity=48000,Slots=128;
    static int Size=>sizeof(Header)+Slots*sizeof(Slot)+Capacity*2;
    Header* h;
    nint mapping;
    Slot* Rx=>(Slot*)(h+1);
    short* Tx=>(short*)(Rx+Slots);
    internal readonly string Id;
    internal readonly EventWaitHandle Received,Space,Changed;
    internal readonly long Epoch;
    int references=1;
    static long RandomId()
    {
        Span<byte> bytes=stackalloc byte[8];
        long value;
        do{RandomNumberGenerator.Fill(bytes);value=BitConverter.ToInt64(bytes);}while(value==0);
        return value;
    }
    internal static SarRings? Create(string? id=null)=>TryOpen(id??Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),0,true);
    internal static SarRings? Open(string? id,long epoch)=>TryOpen(id,epoch,false);
    static SarRings? TryOpen(string? id,long epoch,bool create)
    {
        if(!SarIpc.FixtureName(id))return null;
        try{return new(id!,epoch,create);}catch{return null;}
    }
    static bool Owned(nint handle,SecurityIdentifier user)
    {
        if(GetSecurityInfo(handle,6,1,out var owner,0,0,0,out var sd)!=0)return false;
        try{return owner!=0&&user.Equals(new SecurityIdentifier(owner));}
        finally{LocalFree(sd);}
    }
    SarRings(string id,long epoch,bool create)
    {
        Id=id;
        var prefix=SarIpc.MutexName()+"."+id;
        var user=new SecurityIdentifier(SarIpc.Sid);
        EventWaitHandle Signal(string suffix)
        {
            if(!create)
            {
                var opened=EventWaitHandleAcl.OpenExisting(prefix+suffix,EventWaitHandleRights.Synchronize|
                    EventWaitHandleRights.Modify|EventWaitHandleRights.ReadPermissions);
                try
                {
                    if(!Owned(opened.SafeWaitHandle.DangerousGetHandle(),user))throw new UnauthorizedAccessException();
                    return opened;
                }
                catch{opened.Dispose();throw;}
            }
            var acl=new EventWaitHandleSecurity();
            acl.SetOwner(user);acl.SetAccessRuleProtection(true,false);
            acl.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
                EventWaitHandleRights.FullControl,AccessControlType.Deny));
            acl.AddAccessRule(new EventWaitHandleAccessRule(user,EventWaitHandleRights.FullControl,AccessControlType.Allow));
            var signal=EventWaitHandleAcl.Create(false,EventResetMode.AutoReset,prefix+suffix,out bool fresh,acl);
            if(fresh)return signal;
            signal.Dispose();throw new IOException();
        }
        nint handle=0;
        try
        {
            if(create)
            {
                if(!ConvertStringSecurityDescriptorToSecurityDescriptorW($"O:{user}G:{user}D:P(D;;GA;;;NU)(A;;GA;;;{user})",1,out var sd,0))
                    throw new UnauthorizedAccessException();
                try
                {
                    var sa=new Attributes{Length=sizeof(Attributes),Descriptor=sd};
                    handle=CreateFileMappingW(-1,ref sa,4,0,(uint)Size,prefix+".shm");
                    if(Marshal.GetLastWin32Error()==183)throw new IOException();
                }
                finally{LocalFree(sd);}
            }
            else handle=OpenFileMappingW(0x20006,false,prefix+".shm");
            if(handle==0||!Owned(handle,user))throw new UnauthorizedAccessException();
            h=(Header*)MapViewOfFile(handle,6,0,0,(nuint)Size);
            if(h==null)throw new IOException();
            Received=Signal(".rx");Space=Signal(".tx");Changed=Signal(".txs");
            Epoch=create?RandomId():epoch;
            if(create){h->Magic=Magic;h->Version=1;Volatile.Write(ref h->HostEpoch,Epoch);}
            if(!Valid)throw new InvalidDataException();
            mapping=handle;handle=0;
        }
        catch{Dispose();throw;}
        finally{if(handle!=0)CloseHandle(handle);}
    }
    internal bool Valid=>Epoch!=0&&Volatile.Read(ref h->HostEpoch)==Epoch&&h->Magic==Magic&&h->Version==1;
    // A disconnect can race a reader or playback worker. Unmap only after all leases retire.
    internal SarRings? Retain()
    {
        int n;
        do{n=Volatile.Read(ref references);if(n==0)return null;}
        while(Interlocked.CompareExchange(ref references,n+1,n)!=n);
        return this;
    }
    public void Dispose()
    {
        if(Interlocked.Decrement(ref references)!=0)return;
        Received?.Dispose();Space?.Dispose();Changed?.Dispose();
        if(h!=null)UnmapViewOfFile((nint)h);
        if(mapping!=0)CloseHandle(mapping);
    }

    long lastEpoch,expected;
    bool reset;
    internal bool Stopped=>Volatile.Read(ref h->RxStopped)!=0;
    internal void StopRx(){Volatile.Write(ref h->RxStopped,1);Received.Set();}
    internal long ResetRx()
    {
        Interlocked.Exchange(ref h->RxReadSeq,Volatile.Read(ref h->RxWriteSeq));
        Volatile.Write(ref h->RxStopped,0);reset=true;
        return Interlocked.Increment(ref h->RxEpoch);
    }
    internal long RxEpoch=>Volatile.Read(ref h->RxEpoch);
    internal void Publish(ReadOnlySpan<short> pcm,bool gap,long position)
    {
        if(pcm.Length is <1 or >160)throw new ArgumentException();
        long w=Volatile.Read(ref h->RxWriteSeq),r=Volatile.Read(ref h->RxReadSeq);
        // Invalidate the victim before overwriting. A concurrent copy must win
        // the read cursor CAS to be delivered, otherwise it is discarded.
        if(w-r>=Slots&&Interlocked.CompareExchange(ref h->RxReadSeq,r+1,r)==r)
            Interlocked.Or(ref Rx[(r+1)&127].Flags,1);
        var slot=Rx+(w&127);
        slot->Count=pcm.Length;slot->Position=position;slot->Epoch=RxEpoch;
        slot->Flags=(gap?1:0)|(reset?2:0);reset=false;
        pcm.CopyTo(new Span<short>(slot->Samples,160));
        Volatile.Write(ref h->RxWriteSeq,w+1);
        Received.Set();
    }
    internal int Read(Span<byte> bytes,out bool gap,out long position)
    {
        gap=false;position=0;
        long r=Volatile.Read(ref h->RxReadSeq);
        if(r>=Volatile.Read(ref h->RxWriteSeq))return 0;
        var slot=Rx+(r&127);
        int count=slot->Count,flags=Volatile.Read(ref slot->Flags);
        long epoch=slot->Epoch;
        position=slot->Position;
        if(count is <1 or >160)throw new InvalidDataException();
        new ReadOnlySpan<byte>(slot->Samples,count*2).CopyTo(bytes);
        if(Interlocked.CompareExchange(ref h->RxReadSeq,r+1,r)!=r||epoch!=RxEpoch)return 0;
        gap=flags!=0||epoch!=lastEpoch||expected!=r;
        lastEpoch=epoch;expected=r+1;
        return count*2;
    }

    internal SarTxState State=>(SarTxState)Volatile.Read(ref h->TxState);
    internal long Written=>Volatile.Read(ref h->TxWritePos);
    internal long Consumed=>Volatile.Read(ref h->TxReadPos);
    internal bool Eof=>Volatile.Read(ref h->TxEof)!=0;
    internal bool Canceled(long ticket)=>!Valid||Volatile.Read(ref h->TxTicket)!=ticket||
        Volatile.Read(ref h->TxCancel)!=0||State==SarTxState.Failed;
    internal long Prepare()
    {
        long ticket=RandomId();
        Volatile.Write(ref h->TxTicket,0);
        h->TxReadPos=h->TxWritePos=0;
        h->TxEof=h->TxCancel=h->TxState=0;
        Volatile.Write(ref h->TxTicket,ticket);
        return ticket;
    }
    internal int Write(ReadOnlySpan<short> pcm)
    {
        long w=Written,r=Consumed;
        if(r<0||w<r||w-r>Capacity||w>720000||Eof)throw new InvalidDataException();
        int n=Math.Min(pcm.Length,Capacity-(int)(w-r));
        if(w+n>720000)throw new InvalidDataException();
        int offset=(int)(w%Capacity),first=Math.Min(n,Capacity-offset);
        pcm[..first].CopyTo(new Span<short>(Tx+offset,first));
        pcm[first..n].CopyTo(new Span<short>(Tx,n-first));
        Volatile.Write(ref h->TxWritePos,w+n);
        return n;
    }
    internal void Finish()=>Volatile.Write(ref h->TxEof,1);
    internal bool Arm(long ticket)
    {
        long count=Written;
        if(ticket==0||Canceled(ticket)||Consumed!=0||count is <=0 or >Capacity)return false;
        if(Eof&&!new ReadOnlySpan<short>(Tx,(int)count).ContainsAnyExcept((short)0))return false;
        return Interlocked.CompareExchange(ref h->TxState,(int)SarTxState.Armed,0)==0;
    }
    internal int Copy(long ticket,int position,Span<short> dst,int channels,ref bool audible)
    {
        bool eof=Eof;
        long w=Written;
        if(Canceled(ticket)||Consumed!=position||w<position||w>720000||w-position>Capacity||
            !eof&&w-position<SarWire.Frames)return -1;
        int count=(int)Math.Min(w-position,SarWire.Frames);
        for(int i=0;i<count;i++)
        {
            short sample=Tx[(position+i)%Capacity];
            audible|=sample!=0;
            dst.Slice(i*channels,channels).Fill(sample);
        }
        return eof&&position+count==w&&!audible?-1:count;
    }
    internal void Advance(int position)
    {
        Volatile.Write(ref h->TxReadPos,position);
        Space.Set();
        if(Interlocked.CompareExchange(ref h->TxState,2,1)==1)Changed.Set();
    }
    internal void End(long ticket,bool success)
    {
        if(Volatile.Read(ref h->TxTicket)!=ticket)return;
        if(success)Interlocked.CompareExchange(ref h->TxState,3,2);
        else if(State!=SarTxState.Done)
        {
            Volatile.Write(ref h->TxCancel,1);
            Interlocked.CompareExchange(ref h->TxState,4,1);
            Interlocked.CompareExchange(ref h->TxState,4,2);
        }
        Changed.Set();Space.Set();
    }
}
