using static Wayu.SelfTestStepId;
using static Wayu.SelfTestStepStatus;

namespace Wayu.Tests;

public class SelfTestCoordinatorTests
{
    [Fact]
    public void StepsFollowCategoryOrder()
    {
        var groups = Enum.GetValues<SelfTestStepId>().GroupBy(SelfTestCoordinator.Category).ToArray();
        Assert.Equal(Enum.GetValues<SelfTestCategory>(),groups.Select(g => g.Key));
        Assert.Equal([Configuration,Drafts,Shortcuts,LanguageResources],groups[0]);
        Assert.Equal([Screen,Ocr,Exclusion],groups[1]);
        Assert.Equal([Translation,OutboundTranslation,Speech,Tts],groups[2]);
        Assert.Equal([MicPermission,Microphone,ListenDevice,LocalOutput,Rx,Tx],groups[3]);
    }

    [Theory]
    [InlineData(0,0)]
    [InlineData(95,0)]
    [InlineData(96,7)]
    [InlineData(1500,25)]
    [InlineData(5000,43)]
    [InlineData(10000,59)]
    [InlineData(32768,100)]
    public void MeterUsesPerceptualScale(int peak,int expected) =>
        Assert.Equal(expected,SarLoopbackProbe.ToMeterPercent(peak));

    static readonly AudioSelections all=new(new(GameDeviceKind.SarRx),new(GameDeviceKind.SarTx),
        "mic","ear",EnglishDeliveryTarget.Both,"ear",60);
    static Options Full()=>new(){TextEnabled=true,TeamVoiceEnabled=true,DictationEnabled=true,VoiceOutputEnabled=true};

    [Fact]
    public void OnlyEnabledFeatures()
    {
        var text=new Options{TextEnabled=true};
        var plan=SelfTestCoordinator.BuildPlan(text,AudioSelections.Resolve(text,[]));
        Assert.Equal([Configuration,Drafts,Shortcuts,LanguageResources,Screen,Ocr,Exclusion,Translation],plan.Steps);
        Assert.Equal(Screen,Assert.Single(plan.GameChecklist).Id);
        var full=SelfTestCoordinator.BuildPlan(Full() with{AudioRouting=new(){RxName="接收测试",TxName="发送测试"}},all);
        Assert.Contains("「接收测试」",full.GameChecklist[1].Message);
        Assert.Contains("「发送测试」",full.GameChecklist[2].Message);
        Assert.Equal(SelfTestAction.UnmuteListen,SelfTestEnvironment.DeviceResult(ListenDevice,EndpointVolumeState.Muted).ActionKind);
        Assert.Equal(SelfTestAction.UnmuteLocal,SelfTestEnvironment.DeviceResult(LocalOutput,EndpointVolumeState.LowVolume).ActionKind);
        Assert.Equal(Enum.GetValues<SelfTestStepId>(),full.Steps);
        Assert.Equal([Screen,Rx,Tx],full.GameChecklist.Select(x=>x.Id));
    }

    sealed class Fake(Func<SelfTestStepId,Task<SelfTestStepResult>> run):ISelfTestEnvironment
    {
        public Task<SelfTestStepResult> CheckAsync(SelfTestStepId id,bool force,CancellationToken ct)=>run(id);
    }

    [Fact]
    public async Task IndependentResults()
    {
        var result=await SelfTestCoordinator.RunAsync(SelfTestCoordinator.BuildPlan(Full(),all),
            new Fake(id=>id switch{
                MicPermission=>throw new InvalidOperationException(),
                Screen=>Task.FromResult(new SelfTestStepResult(id,Warning)),
                Ocr or Exclusion or Tts=>throw new InvalidOperationException(),
                _=>Task.FromResult(new SelfTestStepResult(id,Passed))}),default);
        var byId=result.Steps.ToDictionary(x=>x.Id);
        Assert.Equal(SelfTestAction.OpenMicPrivacy,byId[MicPermission].ActionKind);
        Assert.Equal(Warning,byId[Screen].Status);
        Assert.Equal(Failed,byId[Ocr].Status);
        Assert.Equal(Failed,byId[Exclusion].Status);
        Assert.Equal(SelfTestAction.GoModels,byId[Tts].ActionKind);
        Assert.Equal(Passed,byId[Tx].Status);
    }

    [Fact]
    public async Task CanceledResultNeverPublished()
    {
        using var cancel=new CancellationTokenSource();
        var late=new TaskCompletionSource<SelfTestStepResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        List<SelfTestStepResult> seen=[];
        var run=SelfTestCoordinator.RunAsync(SelfTestCoordinator.BuildPlan(Full(),all),new Fake(_=>late.Task),cancel.Token,seen.Add);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>run);
        late.SetResult(new(Configuration,Passed));
        Assert.Equal(Running,Assert.Single(seen).Status);
    }

    [Fact]
    public async Task SyntheticImageRunsRealOcr()
    {
        int created=0;
        using var pool=new ModelPool<LocalOcr>(()=>{created++;return new();},ocr=>ocr.ClearCache());
        var env=new SelfTestEnvironment(Full(),all,null!,null!,null!,null!,null!,null!,new(),null,null!,pool.Rent,default);
        Assert.Equal(Passed,(await env.CheckAsync(Ocr,false,default)).Status);
        using var lease=pool.Rent();
        Assert.Equal(1,created);
    }

    [Fact]
    public void SignalRequiresDurationAndContrast()
    {
        Assert.Equal((32768,32768d),SarLoopbackProbe.ComputeSignalStats([short.MinValue]));
        Assert.Equal((0,0d),SarLoopbackProbe.ComputeSignalStats([]));
        Assert.False(SarLoopbackProbe.EvaluateTxCapture(0,0,0,0,12,6));
        Assert.False(SarLoopbackProbe.EvaluateTxCapture(500,160,600,200,12,6));
        Assert.False(SarLoopbackProbe.EvaluateTxCapture(5,2,30000,1000,1,6));
        Assert.False(SarLoopbackProbe.EvaluateTxCapture(5,40,30000,101,12,6));
        Assert.True(SarLoopbackProbe.EvaluateTxCapture(5,2,3000,900,12,6));
        foreach(bool japan in new[]{true,false})
            Assert.True(SarLoopbackProbe.ComputeSignalStats(SarLoopbackProbe.DecodeWavePcm16(ConnectionTest.VoiceSample(japan))).Rms>0);
    }

    [Fact]
    public void ServerKeepsIsolationUntilOuterRelease()
    {
        var leases=new AudioServer.SpeechReservations();
        int held=0;
        leases.Reserve(()=>held++);
        leases.Reserve(()=>held++);
        Assert.Throws<InvalidOperationException>(()=>leases.Reserve(()=>held++));
        leases.Release(()=>held--);
        Assert.Equal(1,held);
        leases.Release(()=>held--);
        Assert.Equal(0,held);
        Assert.Throws<InvalidOperationException>(()=>leases.Release(()=>held--));
    }
}

public partial class ModelTests
{
    [Theory]
    [InlineData(false,"Two mid, watch flank.",true)]
    [InlineData(true,"ミッドに二人、裏に気をつけて。",true)]
    [InlineData(false,"",false)]
    [InlineData(false,"中路两个，小心绕后",false)]
    [InlineData(true,"Two mid, watch flank.",false)]
    public async Task OutboundProbeValidatesTarget(bool japan,string reply,bool valid)
    {
        using var http=Http(_=>Task.FromResult(Chat(reply)));
        var client=new ModelClient(Endpoint("deepseek"),"demo",http);
        var probe=ConnectionTest.RunOutboundAsync(client,japan,default);
        if(valid)Assert.Equal(reply,(await probe).Text);
        else await Assert.ThrowsAsync<HubException>(()=>probe);
    }

    sealed class TestCloudVoice:ICloudSpeechSynthesizer
    {
        public (ModelProfile Profile,string Stamp) ConnectionIdentity=>(Preset("deepseek"),"stamp");
        public int Requests;
        public bool IsCloud=>true;
        public bool SupportsStreaming=>false;
        public ModelUsage LastUsage=>default;
        public TtsPayloadInfo LastPayload=>default;
        public long FirstValidPcmMs=>0;
        public void ValidateCredential(){}
        public void Dispose(){}
        public ValueTask<SynthesizedAudio> SynthesizeAsync(string text,SpeechSynthesisOptions options,CancellationToken ct)
        {Requests++;return ValueTask.FromResult(new SynthesizedAudio([.1f],16000));}
        public Task<StreamCompletion> ProduceAsync(string text,SpeechSynthesisOptions options,
            Func<ReadOnlyMemory<byte>,CancellationToken,ValueTask> append,CancellationToken ct)=>throw new NotSupportedException();
    }

    [Fact]
    public async Task OutboundOnlySelfTestDoesNotChargeForInboundAtStart()
    {
        using var http=Http(_=>throw new InvalidOperationException());
        var mt=new ModelClient(Endpoint("deepseek"),"demo",http);
        var asr=new ModelClient(Endpoint("bailian",true),"demo",http);
        var services=new ModelServices(mt,asr);
        var connections=new StartupConnections();
        var config=new Options{TextEnabled=false,DictationEnabled=true};
        connections.RecordOutboundTranslationPassed(mt,false,default);
        connections.RecordSpeechPassed(asr,false,default);
        int requests=0;
        Task<StartupConnections.Failure?> Start()=>connections.CheckAsync(services,false,(_,_)=>{
            requests++;
            return Task.FromResult(("测试",1L));
        },new(),default,default,config:config);
        Assert.Null(await Start());
        Assert.Equal(0,requests);
        Assert.False(connections.IsTranslationPassed(mt,false));
        config.TextEnabled=true;
        Assert.Null(await Start());
        Assert.Equal(1,requests);
    }

    [Fact]
    public async Task SelfTestReusesEachServiceOnStart()
    {
        int requests=0;
        using var http=Http(_=>Task.FromResult(Chat(++requests==1?"中路两个，B点一个":"Two mid, watch flank.")));
        using var speechHttp=Http(_=>{requests++;return Task.FromResult<object>(new{text="Two mid."});});
        var mt=new ModelClient(Endpoint("deepseek"),"demo",http);
        var asr=new ModelClient(Endpoint("bailian",true),"demo",speechHttp);
        var services=new ModelServices(mt,asr);
        var connections=new StartupConnections();
        var scheduler=new ModelScheduler();
        using var tts=new TestCloudVoice();
        var config=new Options{DictationEnabled=true,VoiceOutputEnabled=true,VoiceOutputBackend=VoiceTtsBackends.Bailian};
        var env=new SelfTestEnvironment(config,AudioSelections.Resolve(config,[]),null!,null!,services,connections,
            scheduler,tts,new(),null,null!,null!,default);
        foreach(var id in new[]{Translation,OutboundTranslation,Speech,Tts})
        {
            Assert.Equal(Passed,(await env.CheckAsync(id,false,default)).Status);
            Assert.Equal(Passed,(await env.CheckAsync(id,false,default)).Status);
        }
        Assert.False(connections.IsOutboundTranslationPassed(mt,true));
        Assert.False(connections.IsTranslationPassed(new(Endpoint("deepseek"),"changed",http),false));
        Assert.Throws<OperationCanceledException>(()=>connections.RecordSpeechPassed(asr,true,new(true)));
        Assert.Null(await connections.CheckAsync(services,false,(_,_)=>throw new InvalidOperationException(),
            scheduler,default,default,tts,config));
        Assert.Equal(3,requests);
        Assert.Equal(1,tts.Requests);
    }
}
