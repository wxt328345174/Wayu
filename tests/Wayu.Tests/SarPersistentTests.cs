using System.IO;
using System.IO.Pipes;
using System.Xml.Linq;
using Wayu;
namespace Wayu.Tests;

public class SarPersistentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BranchFailuresStayIndependentEvenWhenLoggingThrows(bool both)
    {
        var mode=new AudioSelections(new(GameDeviceKind.SarRx),new(GameDeviceKind.SarTx),"mic","ear",
            EnglishDeliveryTarget.Both,"ear",60);
        var error=new NAudio.CoreAudioApi.CoreAudioException(unchecked((int)0x80070057));
        error.Data["renderStage"]="render_init";
        var delivery=new VoiceDelivery(mode,new MockPlayer(_=>throw error),new MockPlayer(_=>{}),
            ()=>VoiceBranchState.Ready,()=>both?throw new InvalidOperationException():VoiceBranchState.Ready,null,new());
        var failures=new System.Collections.Concurrent.ConcurrentDictionary<bool,Exception>();
        var result=await delivery.PlayAsync(new([.1f,.2f],24000),null,default,onBranchFailed:(tx,ex)=>{
            failures[tx]=ex;throw new InvalidOperationException();
        });
        Assert.Equal(VoiceBranchState.Failed,result.Local.State);
        Assert.Equal(both?VoiceBranchState.Failed:VoiceBranchState.Completed,result.Game.State);
        Assert.Same(error,failures[false]);
        Assert.Equal("render_init",failures[false].Data["renderStage"]);
        Assert.Equal(both,failures.ContainsKey(true));
    }

    [Fact]
    public async Task PlaybackAndCancellationDoNotReportBranchFailures()
    {
        var mode=new AudioSelections(new(GameDeviceKind.SarRx),new(GameDeviceKind.SarTx),"mic","ear",
            EnglishDeliveryTarget.Both,"ear",60);
        var delivery=new VoiceDelivery(mode,new MockPlayer(_=>{}),new MockPlayer(_=>{}),
            ()=>VoiceBranchState.Ready,()=>VoiceBranchState.Ready,null,new());
        int failures=0;
        Task<VoiceDeliveryResult> Play(CancellationToken ct)=>delivery.PlayAsync(new([.1f,.2f],24000),null,ct,
            onBranchFailed:(_,_)=>Interlocked.Increment(ref failures));
        Assert.Equal(VoiceBranchState.Completed,(await Play(default)).Game.State);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>Play(new CancellationToken(true)));
        Assert.Equal(0,failures);
    }

    [Fact]
    public async Task DetachedAndDisconnectedClientsCanReconnectToSameBackgroundServer()
    {
        var scope=Guid.NewGuid().ToString("N");
        var server=new AudioServer(scope);
        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        // No hardware. Use the real session loop with recovery blocked and an approved intent.
        typeof(AudioServer).GetField("blocked",flags)!.SetValue(server,true);
        typeof(AudioServer).GetField("intent",flags)!.SetValue(server,new SarHostIntent(Route(),false,false,"",0,true));
        using var stop=new CancellationTokenSource(10000);
        var work=server.Run(stop.Token);
        try
        {
            foreach(var action in new[]{"detach","disconnect","detach","exitAll"})
            {
                using var pipe=SarIpc.Client(SarIpc.PipeName(scope));
                await pipe.ConnectAsync(2000,stop.Token);
                using var rpc=new SarRpcConnection(pipe);
                Assert.True((await rpc.Call(new("state"),stop.Token)).Status!.Background);
                if(action=="disconnect")continue;
                var reply=await rpc.Call(new(action),stop.Token);
                Assert.True(reply.Ok);
                if(action=="detach")Assert.True(reply.Status!.Background);
            }
            await work.WaitAsync(stop.Token);
        }
        finally{stop.Cancel();if(work.IsFaulted)await work;}
    }
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public void TrayExitAlwaysStopsAudioEvenWithLegacyBackgroundConsent(bool? background)
    {
        Assert.True(MainWindow.MustStopAudioHost(updating:false,background));
        Assert.Equal(background!=true,MainWindow.MustStopAudioHost(updating:true,background));
    }

    static AudioRouting Route()=>new(){Mode=SarRouteMode.Both,PhysicalPlayback="physical"};
    [Fact]
    public void LegacyDefaultWriteConsentIsIgnoredAndBackgroundChoiceSurvives()
    {
        var old=Options.Decode("""{"AudioHostBackground":true,"AudioHostRestoreDefaults":true}""");
        Assert.True(old.AudioHostBackground);
        Assert.False(old.AudioHostLogin);
        Assert.DoesNotContain("AudioHostRestoreDefaults",System.Text.Json.JsonSerializer.Serialize(old));
        var intent=System.Text.Json.JsonSerializer.Deserialize<SarHostIntent>("""{"RestoreDefaults":true,"Background":true}""");
        Assert.True(intent!.Background);
        Assert.DoesNotContain("RestoreDefaults",System.Text.Json.JsonSerializer.Serialize(intent));
    }
    [Fact]
    public void BackgroundIsExplicitAndInvalidRawPathsCannotRestore()
    {
        var old=Options.Decode("{}");
        Assert.Null(old.AudioHostBackground);
        var i=new SarHostIntent(Route(),false,true,"mic",'V',true);
        Assert.True(i.Valid);
        Assert.True((i with{Japan=true}).Valid);
        Assert.False((i with{EnableTx=false}).Valid);
        Assert.False((i with{MicId="bad\nid"}).Valid);
        Assert.False((i with{GameKey=TalkKey.Mouse4}).Valid);
        Assert.True((i with{Japan=true,EnableTx=false,MicId="",GameKey=0}).Valid);
        string dir=Path.Combine(Path.GetTempPath(),"Wayu-host-test-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            SarIpc.SaveIntent(dir,i with{Background=false});Assert.Null(SarIpc.ReadIntent(dir));
            SarIpc.SaveIntent(dir,i);Assert.Equal(i,SarIpc.ReadIntent(dir));
            SarIpc.SaveIntent(dir,null);Assert.Null(SarIpc.ReadIntent(dir));
        }
        finally{if(!Directory.EnumerateFileSystemEntries(dir).Any())Directory.Delete(dir);}
    }
    [Fact]
    public void PhysicalDefaultsAreIndependentOfVirtualOwnership()
    {
        var x=new SarBoundEndpoints("rx","tx");
        Assert.False(SarWindowsIdentity.OwnsDefault(["a","b","c","d","e","f"],x));
        Assert.True(SarWindowsIdentity.OwnsDefault(["a","RX","c","d","e","f"],x));
        Assert.True(SarWindowsIdentity.OwnsDefault(["a","b","c","d","e","Tx"],x));
    }
    [Fact]
    public void LoginDefinitionDoesNotGrantElevationAndRestartsOnFailure()
    {
        var text=AudioHostStartup.TaskXml(@"C:\example\Wayu.AudioHost.exe","S-1-5-21-1");
        var doc=XDocument.Parse(text);XNamespace x="http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Equal("LeastPrivilege",doc.Descendants(x+"RunLevel").Single().Value);
        Assert.Equal("InteractiveToken",doc.Descendants(x+"LogonType").Single().Value);
        Assert.Equal("PT1M",doc.Descendants(x+"RestartOnFailure").Single().Element(x+"Interval")!.Value);
        Assert.Equal("--serve",doc.Descendants(x+"Arguments").Single().Value);
    }
    [Fact]
    public async Task RealLocalPipeFramesRejectTruncatedAndOversizedTraffic()
    {
        string name="Wayu.Ipc.Test."+Guid.NewGuid().ToString("N");
        using var server=SarIpc.Server(name);
        using var client=SarIpc.Client(name);
        using var stop=new CancellationTokenSource(3000);
        var wait=server.WaitForConnectionAsync(stop.Token);
        await client.ConnectAsync(stop.Token);await wait;
        Assert.True(SarIpc.PeerSession(server,true,out int pid));Assert.Equal(Environment.ProcessId,pid);
        var request=new SarRequest("send"){Ticket=42,Pcm=new byte[960]};
        await SarIpc.Write(client,request,stop.Token);
        var got=await SarIpc.Read<SarRequest>(server,stop.Token);
        Assert.Equal(42,got.Ticket);Assert.Equal(960,got.Pcm!.Length);
        await client.WriteAsync(BitConverter.GetBytes(SarIpc.MaxFrame+1),stop.Token);
        await Assert.ThrowsAsync<InvalidDataException>(()=>SarIpc.Read<SarRequest>(server,stop.Token));
    }
    [Fact]
    public async Task RpcFailureRevokesConnectionWithoutASecondCall()
    {
        string name="Wayu.Ipc.Test."+Guid.NewGuid().ToString("N");
        using var server=SarIpc.Server(name);
        var client=SarIpc.Client(name);
        var wait=server.WaitForConnectionAsync();
        await client.ConnectAsync(3000);await wait;
        using var rpc=new SarRpcConnection(client);
        var call=rpc.Call(new("state"),timeoutMs:1000);
        await SarIpc.Read<SarRequest>(server,CancellationToken.None);
        server.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(()=>call);
        Assert.True(rpc.Token.IsCancellationRequested);
        Assert.False(rpc.Connected);
    }
    [Fact]
    public void RuntimeIsContentAddressedAndDoesNotOverwriteRunningFiles()
    {
        string dir=Path.Combine(Path.GetTempPath(),"Wayu-host-copy-"+Guid.NewGuid().ToString("N"));
        string src=Path.Combine(dir,"source"),dest=Path.Combine(dir,"runtime");
        Directory.CreateDirectory(src);
        try
        {
            foreach(var name in SarIpc.HostFiles)File.WriteAllText(Path.Combine(src,name),name);
            var one=SarIpc.RuntimeDirectory(dest,src);
            Assert.Equal(one,SarIpc.RuntimeDirectory(dest,src));
            File.WriteAllText(Path.Combine(src,SarIpc.HostExe),"new version");
            var two=SarIpc.RuntimeDirectory(dest,src);
            Assert.NotEqual(one,two);
            Assert.Equal(SarIpc.HostExe,File.ReadAllText(Path.Combine(one,SarIpc.HostExe)));
        }
        finally{Directory.Delete(dir,true);}
    }
    sealed class MockPlayer(Action<VoicePlaybackRequest> emit):IVoiceOutputPlayer
    {public Task PlayAsync(VoicePlaybackRequest request,CancellationToken ct){emit(request);return Task.CompletedTask;}}
    [Fact]
    public async Task OldSynthesisCannotEnterReconnectedRouteButLocalStillPlays()
    {
        int local=0,game=0;string stamp="old";
        var mode=new AudioSelections(new(GameDeviceKind.SarRx),new(GameDeviceKind.SarTx),"mic","ear",
            EnglishDeliveryTarget.Both,"ear",60);
        var delivery=new VoiceDelivery(mode,new MockPlayer(_=>local++),new MockPlayer(_=>game++),
            ()=>VoiceBranchState.Ready,()=>VoiceBranchState.Ready,null,new(),gameEpoch:()=>stamp);
        var old=delivery.CaptureGameEpoch();stamp="new";
        var r=await delivery.PlayAsync(new([.1f,.2f],24000),null,default,old);
        Assert.Equal(VoiceBranchState.Completed,r.Local.State);
        Assert.Equal(VoiceBranchState.Unavailable,r.Game.State);Assert.Equal((1,0),(local,game));
        r=await delivery.PlayAsync(new([.1f,.2f],24000),null,default,delivery.CaptureGameEpoch());
        Assert.True(r.Game.Complete);Assert.Equal((2,1),(local,game));
    }
    [Fact]
    public void UninstallClearsOnlyOwnedRuntimeAndIntent()
    {
        string root=Path.Combine(Path.GetTempPath(),"Wayu-host-uninstall-"+Guid.NewGuid().ToString("N"));
        string bin=Path.Combine(root,"bin-"+new string('A',64));Directory.CreateDirectory(bin);
        string other=Path.Combine(root,"user-note.txt");
        try
        {
            File.WriteAllText(other,"keep");
            foreach(string name in SarIpc.HostFiles)File.WriteAllText(Path.Combine(bin,name),name);
            SarIpc.SaveIntent(root,new(Route(),false,true,"mic",'V',true));
            Assert.True(AudioHostStartup.RemoveRuntimeFiles(root));
            Assert.False(Directory.Exists(bin));Assert.Null(SarIpc.ReadIntent(root));
            Assert.Equal("keep",File.ReadAllText(other));
            File.Delete(other);Assert.True(AudioHostStartup.RemoveRuntimeFiles(root));
            Assert.False(Directory.Exists(root));
        }
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }

    sealed class MockKeys : IPttKeyHolder
    {
        internal int Downs,Ups;
        public Task<IAsyncDisposable> AcquireAsync(int virtualKey,int preDelayMs,int postDelayMs,CancellationToken ct,Action? watchdog=null)
        {
            Assert.Equal('V',(char)virtualKey);Interlocked.Increment(ref Downs);
            return Task.FromResult<IAsyncDisposable>(new MockLease(this));
        }
        internal int Releases=>Ups;
        sealed class MockLease(MockKeys keys):IAbortPttLease
        {
            int released;
            public bool Forced{get;private set;}
            public void ReleaseNow(){Forced=true;Release();}
            void Release(){if(Interlocked.Exchange(ref released,1)==0)Interlocked.Increment(ref keys.Ups);}
            public ValueTask DisposeAsync(){Release();return ValueTask.CompletedTask;}
        }
    }
    [Fact]
    public async Task IndependentPttWorkerReleasesOnClientDeathAndRevocation()
    {
        string name="Wayu.Ipc.MockPtt."+Guid.NewGuid().ToString("N");
        var keys=new MockKeys();int alive=1;
        var task=PttWorker.Run(name,Environment.ProcessId,keys,()=>Volatile.Read(ref alive)==1);
        var client=SarIpc.Client(name);
        await client.ConnectAsync(3000);
        using var rpc=new SarRpcConnection(client);
        Assert.True((await rpc.Call(new("ptt"){Key='V'})).Ok);
        Assert.Equal(1,keys.Downs);Assert.Equal(0,keys.Releases);
        Volatile.Write(ref alive,0);
        var sw=System.Diagnostics.Stopwatch.StartNew();
        while(keys.Releases==0&&sw.ElapsedMilliseconds<1000)await Task.Delay(5);
        Assert.Equal(1,keys.Releases);
        rpc.Dispose();
        try{await task.WaitAsync(TimeSpan.FromSeconds(3));}catch(IOException){}
        Assert.Equal(1,keys.Releases);
        name="Wayu.Ipc.MockPtt."+Guid.NewGuid().ToString("N");
        keys=new MockKeys();
        var second=PttWorker.Run(name,Environment.ProcessId,keys);
        var client2=SarIpc.Client(name);await client2.ConnectAsync(3000);
        using var rpc2=new SarRpcConnection(client2);
        Assert.True((await rpc2.Call(new("ptt"){Key='V'})).Ok);
        rpc2.Dispose();
        try{await second.WaitAsync(TimeSpan.FromSeconds(3));}catch(IOException){}
        Assert.Equal(1,keys.Releases);
    }

    [Fact]
    public void MappingIsPrivateExclusiveAndBoundToHostEpoch()
    {
        using var host=SarRings.Create();
        Assert.NotNull(host);
        Assert.Null(SarRings.Create(host.Id));
        Assert.Null(SarRings.Open(host.Id,host.Epoch+1));
        using var client=SarRings.Open(host.Id,host.Epoch);
        Assert.NotNull(client);
        using var next=SarRings.Create();
        Assert.NotNull(next);
        Assert.NotEqual(next.Epoch,host.Epoch);
        Assert.NotEqual(next.Id,host.Id);
        foreach(var signal in new[]{client.Received,client.Space,client.Changed})
        {
            var acl=signal.GetAccessControl();
            var sid=typeof(System.Security.Principal.SecurityIdentifier);
            Assert.Equal(SarIpc.Sid,acl.GetOwner(sid)!.Value);
            Assert.True(acl.AreAccessRulesProtected);
            var rules=acl.GetAccessRules(true,true,sid).Cast<System.Security.AccessControl.EventWaitHandleAccessRule>().ToArray();
            Assert.Equal(2,rules.Length);
            Assert.Contains(rules,x=>x.IdentityReference.Value=="S-1-5-2"&&x.AccessControlType==System.Security.AccessControl.AccessControlType.Deny);
            Assert.Contains(rules,x=>x.IdentityReference.Value==SarIpc.Sid&&x.AccessControlType==System.Security.AccessControl.AccessControlType.Allow);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MappingNegotiationWithoutSubscriptionKeepsLegacyPipeUsable(bool valid)
    {
        using var rings=SarRings.Create();
        Assert.NotNull(rings);
        var name=SarIpc.PipeName(Guid.NewGuid().ToString("N"));
        using var server=SarIpc.Server(name);
        using var client=SarIpc.Client(name);
        using var stop=new CancellationTokenSource(5000);
        var ct=stop.Token;
        var wait=server.WaitForConnectionAsync(ct);
        await client.ConnectAsync(ct);await wait;
        using var rpc=new SarRpcConnection(client);
        var handshake=rpc.Negotiate();
        Assert.Equal("shm",(await SarIpc.Read<SarRequest>(server,ct)).Op);
        await SarIpc.Write(server,new SarReply(true){Mapping=rings.Id,Epoch=valid?rings.Epoch:0},ct);
        await handshake;
        using var shared=rpc.Acquire();
        if(valid)
        {
            Assert.NotNull(shared);
            var ticket=shared.Prepare();
            shared.Write([1,2]);shared.Finish();
            Assert.True(rings.Arm(ticket));
        }
        else
        {
            Assert.Null(shared);
            foreach(var op in new[]{"read","send","sendStatus"})
            {
                var call=rpc.Call(new(op){Pcm=[1,0]},ct);
                Assert.Equal(op,(await SarIpc.Read<SarRequest>(server,ct)).Op);
                await SarIpc.Write(server,new SarReply(true){Done=true},ct);
                Assert.True((await call).Done);
            }
        }
    }
}
