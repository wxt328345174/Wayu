using System.Text.Json;

namespace Wayu.Tests;

public sealed class AudioSelectionTests
{
    [Fact]
    public void LegacyCableAndChatKeysDoNotAuthorizeSending()
    {
        var o=Options.Decode("""{"CableVoiceEnabled":true,"DictationEnabled":true,"DirectSendEnabled":true,"DirectSendKey":6,"Microphone":"mic","TeamInput":"legacy","TeamListenOutput":"phones"}""");
        var s=AudioSelections.Resolve(o,["phones"]);
        Assert.True(o.TeamVoiceEnabled && o.DictationEnabled);
        Assert.Equal("mic",s.Microphone);
        Assert.False(s.WantsRx || s.WantsTx || s.WantsGame || o.VoiceOutputEnabled || o.AutoGamePtt);
    }

    [Theory]
    [InlineData(SarRouteMode.LocalOnly,false,EnglishDeliveryTarget.Earphones,false,false)]
    [InlineData(SarRouteMode.ReceiveOnly,false,EnglishDeliveryTarget.Earphones,true,false)]
    [InlineData(SarRouteMode.SendOnly,true,EnglishDeliveryTarget.Both,false,true)]
    [InlineData(SarRouteMode.Both,false,EnglishDeliveryTarget.Game,true,true)]
    public void MigrationPreservesChoicesAndDefaultFlags(SarRouteMode mode,bool monitor,EnglishDeliveryTarget target,bool rx,bool tx)
    {
        var o=new Options{TextEnabled=true,TeamVoiceEnabled=true,DictationEnabled=true,VoiceOutputEnabled=true,
            AudioRouting=new(){Mode=mode,PhysicalPlayback="h1"},TeamListenOutput="h1",Microphone="m1",
            VoiceOutputMonitor=monitor,VoiceOutputVolume=125,VoiceOutputMonitorVolume=45,VoiceOutputDevice="legacy"};
        var s=AudioSelections.Resolve(o,["h1","h2"]);
        Assert.Equal(target,s.Destination);Assert.Equal(rx,s.WantsRx);Assert.Equal(tx,s.WantsTx);
        Assert.Equal("h1",s.LocalOutput);Assert.Equal("m1",s.Microphone);
        Assert.Equal(tx?45:125,s.LocalVolume);
        Assert.Null(o.EnglishDeliveryTarget);
        var saved=s.Apply(o,o.AudioRouting);
        Assert.True(saved.TeamVoiceEnabled&&saved.DictationEnabled&&saved.VoiceOutputEnabled&&saved.TextEnabled);
        Assert.Equal("legacy",saved.VoiceOutputDevice);
        Assert.Equal(s,AudioSelections.Resolve(JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(saved))!,["h1","h2"]));
    }
    [Fact]
    public void InvalidNewFieldsAreIsolatedWithoutUsingOldVirtualOrDefault()
    {
        var o=JsonSerializer.Deserialize<Options>("""{"GameVoiceOutputPlan":{"Kind":"SarTx"},"GameVoiceInputPlan":17,"EnglishDeliveryTarget":"bad","LocalSpeechOutput":{},"LocalSpeechVolume":"broken","TeamInput":"legacy","Microphone":"mic","CableVoiceEnabled":true,"CaptionBackground":"#123456"}""")!;
        var s=AudioSelections.Resolve(o,["head"]);
        Assert.False(s.WantsRx||s.WantsTx||s.WantsGame);
        Assert.Equal("",s.LocalOutput);Assert.Equal(60,s.LocalVolume);
        Assert.Equal("mic",s.Microphone);Assert.True(o.TeamVoiceEnabled);Assert.Equal("#123456",o.CaptionBackground);
    }
    [Fact]
    public void PlansAreIndependentOfPreparedEndpoints()
    {
        var o=new Options{TeamVoiceEnabled=true,DictationEnabled=true,VoiceOutputEnabled=true};
        var s=AudioSelections.Resolve(o,[]) with{GameOutput=new(GameDeviceKind.SarRx),GameInput=new(GameDeviceKind.SarTx),
            ListenOutput="head",LocalOutput="other",Destination=EnglishDeliveryTarget.Both};
        Assert.Equal(SarRouteMode.Both,s.Prepared(null,"rx","tx",false,true).Mode);
        Assert.Equal(SarRouteMode.SendOnly,s.Prepared(null,"rx","tx",false,false).Mode);
        var saved=s.Prepared(null,"rx","tx",false,true);
        var local=s with{GameOutput=GameDevicePlan.None,GameInput=GameDevicePlan.None,Destination=EnglishDeliveryTarget.Earphones};
        Assert.Equal(SarRouteMode.LocalOnly,local.Prepared(null,"rx","tx",false,true).Mode);
        Assert.Equal(saved,local.Prepared(saved,"rx","tx",false,true));
        Assert.Equal((false,true),local.EnabledInputs(o,false,true));
        Assert.Equal((false,true),local.EnabledInputs(o,true,true)); // direct/no route is not capture
        Assert.Equal((true,true),s.EnabledInputs(o,true,true));
        Assert.Equal((false,true),s.EnabledInputs(o,false,true));
        Assert.True(o.TeamVoiceEnabled&&o.DictationEnabled&&o.VoiceOutputEnabled);
    }
    [Fact]
    public void ListsAssociateDeviceIdentityNotFriendlyNameAndAllowJapanTx()
    {
        var same=new[]{("one","耳机"),("two","耳机")};
        var english=AudioSelections.EnglishChoices(same,"瓦语麦克风");
        Assert.Equal(2,english.Count(c=>c.Target==EnglishDeliveryTarget.Both));
        Assert.Equal(["one","two"],english.Where(c=>c.Target==EnglishDeliveryTarget.Both).Select(c=>c.LocalId));
        var choices=AudioSelections.GameChoices(true,false,"rx",same);
        Assert.Contains(choices,x=>x.Plan.Kind==GameDeviceKind.SarRx);
        Assert.DoesNotContain(choices,x=>x.Plan.Kind==GameDeviceKind.SarTx);
        var japan=AudioSelections.GameChoices(false,true,"tx",same);
        Assert.Contains(japan,x=>x.Plan.Kind==GameDeviceKind.SarTx);
    }
    [Fact]
    public void VisibleGameChoicesNeverOfferUnconfigured()
    {
        var physical=new[]{("head","耳机")};
        var output=AudioSelections.GameChoices(true,false,"瓦语扬声器",physical,"瓦语扬声器 (实际设备全名)");
        var input=AudioSelections.GameChoices(false,false,"瓦语麦克风",physical);
        Assert.DoesNotContain(output,d=>d.Plan.Kind==GameDeviceKind.Unspecified);
        Assert.DoesNotContain(input,d=>d.Plan.Kind==GameDeviceKind.Unspecified);
        Assert.Equal(new[]{"瓦语扬声器","耳机"},output.Select(x=>x.Label));
        Assert.Equal(new[]{"瓦语麦克风","耳机"},input.Select(x=>x.Label));
        Assert.Equal("瓦语扬声器 (实际设备全名)",output[0].FullLabel);
        var english=AudioSelections.EnglishChoices(physical,"瓦语麦克风","瓦语麦克风 (实际全名)");
        Assert.Equal(new[]{"耳机","瓦语麦克风","耳机 + 游戏"},english.Select(x=>x.Label));
        Assert.Equal("耳机 + 瓦语麦克风 (实际全名)",english[^1].FullLabel);
        Assert.All(english.Where(x=>x.Target!=EnglishDeliveryTarget.Game),x=>Assert.NotEmpty(x.LocalId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StartupRestoresPreviouslyApprovedEndpointsRegardlessOfLegacyKeepPaused(bool keepPaused)
    {
        var plan=new AudioRouting{Mode=SarRouteMode.Both,PhysicalPlayback="head",RxName="rx",TxName="tx",KeepPaused=keepPaused};
        Assert.True(AudioRouting.ShouldRestore(plan,false));
        Assert.True(AudioRouting.ShouldRestore(plan,true));
        Assert.Equal(SarRouteMode.Both,AudioSelections.AvailableHardware(plan,true,true).Mode);
        Assert.True(AudioRouting.ShouldRestore(plan with{Mode=SarRouteMode.SendOnly},false));
        Assert.True(AudioRouting.ShouldRestore(plan with{Mode=SarRouteMode.SendOnly},true));
        Assert.False(AudioRouting.ShouldRestore(plan with{FormatVersion=2},false));
        Assert.False(AudioRouting.ShouldRestore(null,false));
        var disabled=plan.WithoutVirtualDevices();
        Assert.Equal("rx",disabled.RxName);Assert.Equal("tx",disabled.TxName);
        Assert.Equal("head",disabled.PhysicalPlayback);
        Assert.False(AudioRouting.ShouldRestore(disabled,false));
        Assert.False(AudioRouting.ShouldRestore(disabled,true));
        var roundtrip=JsonSerializer.Deserialize<AudioRouting>(JsonSerializer.Serialize(disabled));
        Assert.False(AudioRouting.ShouldRestore(roundtrip,false));
        var selection=AudioSelections.Resolve(new Options{AudioRouting=roundtrip,
            GameVoiceOutputPlan=new(GameDeviceKind.SarRx),GameVoiceInputPlan=new(GameDeviceKind.SarTx),TeamListenOutput="head"},["head"]);
        Assert.True(selection.WantsRx&&selection.WantsTx);
        // Re-enable only by explicit apply of those retained selections.
        Assert.Equal(SarRouteMode.Both,selection.Prepared(roundtrip,"rx","tx",false,true).Mode);
    }

    [Fact]
    public void MissingMonitorMasksOnlyActualRxAndPreservesAuthorizedPlan()
    {
        var plan=new AudioRouting{Mode=SarRouteMode.Both,PhysicalPlayback="detached"};
        var actual=AudioSelections.AvailableHardware(plan,false,false);
        Assert.Equal(SarRouteMode.SendOnly,actual.Mode);
        Assert.Equal(SarRouteMode.SendOnly,AudioSelections.AvailableHardware(plan,true,false).Mode);
        Assert.Equal(SarRouteMode.Both,plan.Mode);
        Assert.True(actual.Send(false));Assert.False(actual.Receive(false));
    }

    [Fact]
    public void LocalAndSendOnlyDoNotRequireAnUnrelatedMonitor()
    {
        Assert.True(new AudioRouting{Mode=SarRouteMode.LocalOnly}.Valid);
        Assert.True(new AudioRouting{Mode=SarRouteMode.SendOnly}.Valid);
        Assert.False(new AudioRouting{Mode=SarRouteMode.ReceiveOnly}.Valid);
        Assert.False(new AudioRouting{Mode=SarRouteMode.Both}.Valid);
    }
}

public sealed class IndependentVoiceDeliveryTests
{
    sealed class Player(Func<VoicePlaybackRequest,CancellationToken,Task> play):IVoiceOutputPlayer
    {
        public Task PlayAsync(VoicePlaybackRequest request,CancellationToken ct)=>play(request,ct);
    }
    static AudioSelections Select(EnglishDeliveryTarget target)=>new(new(GameDeviceKind.SarRx),new(GameDeviceKind.SarTx),
        "mic","team-ear",target,"tts-ear",60);
    static SynthesizedAudio Audio=>new([.1f,.2f,.3f],24000);

    [Fact]
    public async Task LocalStartsWithoutTxAndSurvivesTxTimeout()
    {
        var localStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gameStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var audio=Audio;int localCount=0,gameCount=0;
        var local=new Player((r,_)=>{Assert.Same(audio.Samples,r.Audio.Samples);Assert.Equal("tts-ear",r.OutputDeviceId);Assert.Null(r.MonitorDeviceId);
            Assert.Equal(.6f,r.OutputGain);localCount++;r.PrimaryStarted?.Invoke();localStarted.SetResult();return Task.CompletedTask;});
        var game=new Player(async(r,ct)=>{Assert.Same(audio.Samples,r.Audio.Samples);Assert.Equal(SarVoicePlayer.Target,r.OutputDeviceId);
            gameCount++;gameStarted.SetResult();await release.Task.WaitAsync(ct);throw new TimeoutException();});
        var delivery=new VoiceDelivery(Select(EnglishDeliveryTarget.Both),local,game,()=>VoiceBranchState.Ready,()=>VoiceBranchState.Ready,null,new());
        var work=delivery.PlayAsync(audio,null,default);
        await gameStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await localStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(work.IsCompleted);release.SetResult();
        var result=await work;
        Assert.Equal(VoiceBranchState.Completed,result.Local.State);Assert.Equal(VoiceBranchState.Waiting,result.Game.State);
        Assert.Equal(VoiceOutputResult.LocalPlayedGameUnavailable,result.Summary);
        Assert.Equal((1,1),(localCount,gameCount));
    }
    [Theory]
    [InlineData(EnglishDeliveryTarget.Earphones,VoiceBranchState.Ready,VoiceBranchState.Ready,1,0,VoiceOutputResult.Played)]
    [InlineData(EnglishDeliveryTarget.Game,VoiceBranchState.Ready,VoiceBranchState.Ready,0,1,VoiceOutputResult.GamePlayed)]
    [InlineData(EnglishDeliveryTarget.Both,VoiceBranchState.Ready,VoiceBranchState.Unavailable,1,0,VoiceOutputResult.LocalPlayedGameUnavailable)]
    [InlineData(EnglishDeliveryTarget.Both,VoiceBranchState.Unavailable,VoiceBranchState.Ready,0,1,VoiceOutputResult.GamePlayedLocalUnavailable)]
    [InlineData(EnglishDeliveryTarget.Both,VoiceBranchState.Ready,VoiceBranchState.Ready,1,1,VoiceOutputResult.BothPlayed)]
    public async Task SelectionGatesEachOutput(EnglishDeliveryTarget target,object localState,object gameState,
        int locals,int games,object expected)
    {
        int l=0,g=0;
        var delivery=new VoiceDelivery(Select(target),new Player((_,_)=>{l++;return Task.CompletedTask;}),
            new Player((_,_)=>{g++;return Task.CompletedTask;}),()=>(VoiceBranchState)localState,()=>(VoiceBranchState)gameState,null,new());
        Assert.Equal(locals+games>0,delivery.CanDeliver);
        var r=await delivery.PlayAsync(Audio,null,default);
        Assert.Equal((locals,games),(l,g));Assert.Equal((VoiceOutputResult)expected,r.Summary);
    }
    [Fact]
    public async Task LocalFailureDoesNotCancelGameAndOuterCancelStopsBoth()
    {
        var gameDone=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivery=new VoiceDelivery(Select(EnglishDeliveryTarget.Both),new Player((_,_)=>throw new InvalidOperationException()),
            new Player((_,_)=>{gameDone.SetResult();return Task.CompletedTask;}),()=>VoiceBranchState.Ready,()=>VoiceBranchState.Ready,null,new());
        var r=await delivery.PlayAsync(Audio,null,default);
        Assert.True(gameDone.Task.IsCompletedSuccessfully);
        Assert.Equal(VoiceOutputResult.GamePlayedLocalUnavailable,r.Summary);
        using var cancel=new CancellationTokenSource();
        var localReady=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gameReady=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        delivery=new VoiceDelivery(Select(EnglishDeliveryTarget.Both),new Player((_,ct)=>{localReady.SetResult();return Task.Delay(-1,ct);}),
            new Player((_,ct)=>{gameReady.SetResult();return Task.Delay(-1,ct);}),()=>VoiceBranchState.Ready,()=>VoiceBranchState.Ready,null,new());
        var work=delivery.PlayAsync(Audio,null,cancel.Token);
        await Task.WhenAll(localReady.Task,gameReady.Task).WaitAsync(TimeSpan.FromSeconds(2));cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>work);
    }

    [Theory]
    [InlineData(false,false,false,false,VoiceBranchState.Unavailable)]
    [InlineData(false,true,true,true,VoiceBranchState.Unavailable)]
    [InlineData(true,false,false,false,VoiceBranchState.Waiting)]
    [InlineData(true,false,false,true,VoiceBranchState.Ready)]
    [InlineData(true,true,true,false,VoiceBranchState.Ready)]
    [InlineData(true,true,false,true,VoiceBranchState.Unavailable)]
    public void GameReadyRequiresPreparedIdentityAndFlowOrValidExplicitAutoKey(bool prepared,bool automatic,bool ptt,bool active,object expected)
        =>Assert.Equal((VoiceBranchState)expected,VoiceDelivery.GameRouteState(prepared,automatic,ptt,active));

    [Fact]
    public async Task ManualKeyPlaysBothWithoutInjection()
    {
        int injected=0,game=0,local=0;var o=new Options{GameVoiceKey='V'};
        var ptt=new PttKeyHolder(keys=>{injected++;return (uint)keys.Length;},_=>1);
        var delivery=new VoiceDelivery(Select(EnglishDeliveryTarget.Both),new Player((_,_)=>{local++;return Task.CompletedTask;}),
            new Player((_,_)=>{game++;return Task.CompletedTask;}),()=>VoiceBranchState.Ready,()=>VoiceBranchState.Ready,ptt,o,_=>true);
        Assert.True(delivery.CanDeliver);
        Assert.Equal(VoiceBranchState.Ready,delivery.Readiness().Game);
        var result=await delivery.PlayAsync(Audio,null,default);
        Assert.Equal(VoiceBranchState.Completed,result.Game.State);
        Assert.Equal(VoiceBranchState.Completed,result.Local.State);
        Assert.Equal((0,1,1),(injected,game,local));
    }

    [Fact]
    public async Task HeldGameKeyIsNeverInjectedOrReleasedAndStopsSpeechOnUserRelease()
    {
        int down=1,injected=0;
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ptt=new PttKeyHolder(keys=>{injected++;return 1;},_=>1);
        var game=new Player(async(_,ct)=>{entered.SetResult();await Task.Delay(Timeout.Infinite,ct);});
        var delivery=new VoiceDelivery(Select(EnglishDeliveryTarget.Game),game,game,
            ()=>VoiceBranchState.Ready,()=>VoiceBranchState.Ready,ptt,new(){GameVoiceKey='V'},
            key=>key=='V'&&Volatile.Read(ref down)!=0);
        var playing=delivery.PlayAsync(Audio,null,default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Volatile.Write(ref down,0);
        var result=await playing.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(VoiceBranchState.Canceled,result.Game.State);
        Assert.Equal(0,injected);
    }

    [Fact]
    public async Task ExplicitAutoOpensBeforeFirstFlowAndReleasesOnTimeout()
    {
        var keys=new System.Collections.Concurrent.ConcurrentQueue<uint>();
        var ptt=new PttKeyHolder(inputs=>{keys.Enqueue(inputs[0].Flags);return 1;},_=>1,(_,_)=>Task.CompletedTask);
        var o=new Options{GameVoiceKey='V'};
        var delivery=new VoiceDelivery(Select(EnglishDeliveryTarget.Game),new Player((_,_)=>throw new Exception("unexpected local")),
            new Player((_,_)=>{Assert.Equal(new[]{0u},keys);throw new TimeoutException();}),
            ()=>VoiceBranchState.Ready,()=>VoiceDelivery.GameRouteState(true,true,true,false),ptt,o);
        Assert.True(delivery.CanDeliver);
        var result=await delivery.PlayAsync(Audio,null,default);
        Assert.Equal(VoiceBranchState.Waiting,result.Game.State);
        Assert.Equal(new[]{0u,2u},keys);
    }
}
