using System.IO;
using NAudio.CoreAudioApi;

namespace Wayu.Tests;

public class SarDefaultRestorerTests
{
    sealed class Policy : IDefaultAudioPolicy
    {
        internal readonly List<(string,Role)> Writes=[];
        public bool TrySetDefaultEndpoint(string id,Role role){Writes.Add((id,role));return true;}
    }
    readonly Policy policy=new();
    readonly SarDefaultRestorer restorer=new();
    readonly SarBoundEndpoints binding=new("rx","tx");
    readonly string?[] roles=["rx",null,null,null,null,"tx"];

    bool Restore(long now,bool bypass=false)=>restorer.TryRestoreConflicts(binding,()=>roles,
        (id,_)=>id!="gone",_=>"unique","ear","mic",policy,now,bypass);

    [Fact]
    public void LegacyFallbackDoesNotBorrowAnotherRolesDevice()
    {
        roles[1]="other";
        roles[4]="otherMic";
        Assert.True(restorer.TryRestoreConflicts(binding,()=>roles,(_,_)=>true,
            flow=>flow==DataFlow.Render?"onlyEar":null,null,null,policy,0,true,useOtherRoles:false));
        Assert.Equal(("onlyEar",Role.Console),Assert.Single(policy.Writes));
    }

    [Fact]
    public void ThreeRolesShareOneAttempt()
    {
        roles[1]=roles[2]="rx";
        roles[5]=null;
        for(int i=0;i<4;i++)
        {
            Assert.True(Restore(250*i));
            Assert.Equal(3*(i+1),policy.Writes.Count);
        }
        Assert.False(Restore(1000));
    }

    [Fact]
    public void AlignEmptyLocalOnly()
    {
        var choice=AudioSelections.Resolve(new Options(),[]) with {LocalOutput="",ListenOutput="old",Destination=EnglishDeliveryTarget.Both};
        Assert.False(MainWindow.NeedsPlaybackAlignment(choice,false));
        Assert.Equal(choice,MainWindow.AlignPlayback(choice,"new",false));
        Assert.True(MainWindow.NeedsPlaybackAlignment(choice,true));
        Assert.Equal(choice with{LocalOutput="new"},MainWindow.AlignPlayback(choice,"new",true));
        Assert.Equal(choice with{LocalOutput="old"},MainWindow.AlignPlayback(choice with{LocalOutput="old"},"new",true));
    }

    [Fact]
    public void OnlyConflictingRolesRestoreAndLatestThirdPartyDefaultsWin()
    {
        restorer.CaptureBaseline(["old","other",null,"input",null,"third-party"]);
        restorer.Observe(["Sonar",null,null,null,null,"tx"],binding);
        roles[1]="new";
        roles[3]="rx";
        Assert.True(Restore(0));
        Assert.Equal(new[]{("Sonar",Role.Console),("third-party",Role.Communications)},policy.Writes);
    }

    [Theory]
    [InlineData("original","preferred","other","original")]
    [InlineData("gone","preferred","other","preferred")]
    [InlineData("rx","gone","other","other")]
    [InlineData(null,null,"gone","unique")]
    [InlineData(null,null,null,null)]
    public void Priorities(string? original,string? preferred,string? other,string? expected)
    {
        restorer.CaptureBaseline([original,other,null,"wrong-flow",null,null],binding);
        roles[5]=null;
        bool changed=restorer.TryRestoreConflicts(binding,()=>roles,(id,_)=>id!="gone",
            flow=>flow==DataFlow.Render&&expected!=null?"unique":null,preferred,null,policy,0);
        Assert.Equal(expected!=null,changed);
        Assert.Equal(expected,policy.Writes.SingleOrDefault().Item1);
    }

    [Fact]
    public void SlidingWindowSurvivesClearSnapshotAndManualRepair()
    {
        Assert.True(Restore(0));
        Assert.False(Restore(249));
        Assert.True(Restore(250));
        Assert.True(Restore(500));
        Assert.True(Restore(750));
        roles[0]=roles[5]=null;
        Assert.False(Restore(800));
        roles[0]="rx";roles[5]="tx";
        Assert.False(Restore(1000));
        Assert.True(Restore(1001,true));
        Assert.False(Restore(14999));
        Assert.True(Restore(15000));
        Assert.Equal(12,policy.Writes.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RechecksBothRoleAndTargetBeforeWriting(bool roleChanged)
    {
        roles[5]=null;
        int reads=0;
        Assert.False(restorer.TryRestoreConflicts(binding,()=>++reads==1||!roleChanged?roles:
            ["user",null,null,null,null,null],(_,_)=>roleChanged||reads==1,_=>null,"ear",null,policy,0));
        Assert.Empty(policy.Writes);
    }

    [Fact]
    public void DifferentDirectionsHaveIndependentBudgets()
    {
        roles[5]=null;
        for(int i=0;i<4;i++)Assert.True(Restore(i*250));
        roles[5]="tx";
        Assert.True(Restore(751));
        Assert.Equal(("mic",Role.Communications),policy.Writes.Last());
        Assert.Equal(5,policy.Writes.Count);
    }

    [Fact]
    public void OnlyExplicitEmptyPlaybackCanBeFilled()
    {
        PlaybackChoice[] devices=[new("ear","Headset"),new("usb","USB",IsDefault:true)];
        Assert.Null(AudioDeviceResolver.Playback("",devices,false).Fill);
        Assert.Equal("usb",AudioDeviceResolver.Playback("",devices,true).Fill?.Id);
        Assert.Equal("ear",AudioDeviceResolver.Playback("",devices[..1],true).Fill?.Id);
        Assert.Null(AudioDeviceResolver.Playback("gone",devices,true).Fill);
        Assert.Equal("usb",AudioDeviceResolver.Playback("gone",devices,false).Switch?.Id);
        Assert.Null(AudioDeviceResolver.Playback("ear",devices,true).Switch);
        Assert.Null(AudioDeviceResolver.Microphone("gone",[new("camera","Camera",IsDefault:true)]));
    }

    [Fact]
    public void VolumeStates()
    {
        Assert.Equal(EndpointVolumeState.Muted,SarWindowsIdentity.Classify(true,.8f));
        Assert.Equal(EndpointVolumeState.LowVolume,SarWindowsIdentity.Classify(false,0));
        Assert.Equal(EndpointVolumeState.Normal,SarWindowsIdentity.Classify(false,SarWire.MinVolume));
        Assert.Equal(EndpointVolumeState.Unreadable,SarWindowsIdentity.ReadVolumeState(null!,null));
    }

    [Fact]
    public void ProductionSourcesNeverProbeTheGame()
    {
        DirectoryInfo? root=new(AppContext.BaseDirectory);
        while(root!=null&&!File.Exists(Path.Combine(root.FullName,"Wayu.slnx")))root=root.Parent;
        Assert.NotNull(root);
        foreach(var path in Directory.EnumerateFiles(Path.Combine(root.FullName,"src"),"*",SearchOption.AllDirectories))
        {
            if(Path.GetExtension(path) is not (".cs" or ".xaml")||path.Split(Path.DirectorySeparatorChar).Any(p=>p is "bin" or "obj"))continue;
            string source=File.ReadAllText(path);
            foreach(string token in new[]{"GameVoiceFocus","VALORANT-Win64-Shipping","GetForegroundWindow","GetWindowThreadProcessId"})
                Assert.DoesNotContain(token,source,StringComparison.OrdinalIgnoreCase);
        }
    }
}

public partial class WindowsTests
{
    [Fact]
    public Task AudioRepairButtonsFollowAppliedDevices()=>ui.RunAsync(_=>
    {
        var route=new AudioRouting{Mode=SarRouteMode.Both,PhysicalPlayback="gone"};
        var o=new Options{AudioRouting=route,TeamListenOutput="gone",Microphone="mic",Services=ModelAccounts.Defaults()};
        var w=new MainWindow(o,_=>{},new MemoryVault(),()=>[new("mic","本人")],supportFiles:syntheticSupport,
            listPlaybackDevices:()=>[new("ear","耳机",IsDefault:true)]);
        try
        {
            var status=System.Text.Json.JsonSerializer.Deserialize<SarHostStatus>("{}")! with
                {Healthy=true,Route=route,Rx="rx",Tx="tx"};
            var choice=AudioSelections.Resolve(o,["ear"]);
            w.ShowRouteChecklist(status with{TxDefaultConflict=true},choice,0,[]);
            Assert.Equal("一键修复默认设备",w.ChecklistRepairButton.Content);
            Assert.Equal(System.Windows.Visibility.Visible,w.ChecklistRepairButton.Visibility);
            w.ShowRouteChecklist(status,choice,0,[]);
            Assert.Equal("切到当前耳机",w.ChecklistRepairButton.Content);
            foreach(var muted in new[]{status with{TxMuted=true},status with{RxMuted=true},status with{ListenMuted=true}})
            {
                w.ShowRouteChecklist(muted,choice with{ListenOutput="ear"},0,[]);
                Assert.Equal("一键解除静音",w.ChecklistRepairButton.Content);
                Assert.Equal(System.Windows.Visibility.Visible,w.ChecklistRepairButton.Visibility);
            }
            w.ShowListenReport(MainWindow.SarReport("本人麦克风已静音或音量为零。"),default);
            Assert.Equal(System.Windows.Visibility.Visible,w.ListenRepairButton.Visibility);
            w.ShowListenReport(MainWindow.SarReport(null),default);
            Assert.Equal(System.Windows.Visibility.Collapsed,w.ListenRepairButton.Visibility);
        }
        finally{w.Close();}
    },15);
}
