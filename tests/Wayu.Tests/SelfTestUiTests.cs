using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using static Wayu.SelfTestStepStatus;

namespace Wayu.Tests;

public partial class WindowsTests
{
    sealed class UiSelfTest(Func<SelfTestStepId,bool,CancellationToken,Task<SelfTestStepResult>> check) : ISelfTestEnvironment
    {
        public Task<SelfTestStepResult> CheckAsync(SelfTestStepId id,bool force,CancellationToken ct) => check(id,force,ct);
    }

    [Theory]
    [InlineData(778,535,1)]
    [InlineData(906,673,1.5)]
    [InlineData(778,600,1.25)]
    [InlineData(980,680,1.75)]
    [InlineData(1280,800,2)]
    public Task SelfTestUiTestsStableLayoutAndEscape(int width,int height,double scale) => ui.RunAsync(_ =>
    {
        var late = new TaskCompletionSource<SelfTestStepResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken token = default;
        int picks=0;
        var window = new MainWindow(new(),_=>{},new MemoryVault(),()=>[],supportFiles:new("empty",_=>{}))
        {
            CreateSelfTestEnvironment=(_,_)=>new UiSelfTest((_,_,ct)=>{token=ct;return late.Task;}),
            PickChatAreaFromHotkey=(_,_)=>{picks++;return null;}
        };
        var root=(FrameworkElement)window.Content;
        FrameworkElement[] anchors=[window.StartButton,window.SessionBar,window.Scroller,window.ChatToggle,
            window.VoiceOutputToggle,window.TeamVoiceToggle,window.IntentBar,window.ServiceSummary,
            window.PreviewColumn,window.CaptionSettings,window.Statistics];
        Rect Bounds(FrameworkElement e)=>new(e.TranslatePoint(new Point(),root),e.RenderSize);
        Rect[] Layout()
        {
            RenderPanel(root,width,height,"SelfTest-"+scale,scale);
            var state=Bounds(window.StatePill);
            var test=Bounds(window.SelfTestButton);
            var start=Bounds(window.StartButton);
            Assert.True(Math.Abs(test.Height-start.Height)*scale<=1);
            Assert.Equal(window.StartButton.FontSize,window.SelfTestButton.FontSize);
            Assert.Equal(window.StartButton.FontWeight,window.SelfTestButton.FontWeight);
            Assert.True(state.Right<=test.Left && test.Right<=start.Left);
            Assert.All(new[]{state,test,start},rect=>{
                Assert.True(Bounds(window.SessionBar).Contains(rect));
                Assert.True(rect.Width>0 && rect.Right<=width+1);
            });
            return anchors.Select(Bounds).ToArray();
        }
        try
        {
            using var source=new HwndSource(new HwndSourceParameters("SelfTest"){WindowStyle=0,Width=1,Height=1});
            VisualTreeHelper.SetRootDpi(root,new(scale,scale));
            Layout();
            if(width==778)window.Scroller.ScrollToVerticalOffset(120);
            var initial=Layout();
            ClickUi(window.SelfTestButton);
            Assert.True(window.SelfTestOpen,window.Feedback.Text);
            Assert.Equal(initial,Layout());
            Assert.False(window.SelfTestStartButton.IsEnabled);
            window.ToggleTranslation();
            window.TriggerAreaSelection();
            ClickUi(window.TestVoiceOutputButton);
            Assert.True(window.DownloadVoiceModelAsync().IsCompletedSuccessfully);
            Assert.Contains("关闭自检",window.SelfTestSummaryText.Text);
            Assert.Equal(0,picks);
            Assert.Equal("开始翻译",window.StartButton.Content);
            Assert.Equal(initial,Layout());
            window.SelfTestLayer.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,source,0,Key.Escape)
                {RoutedEvent=Keyboard.PreviewKeyDownEvent});
            Assert.True(token.IsCancellationRequested);
            Assert.False(window.SelfTestOpen);
            Assert.Equal(initial,Layout());
            late.SetResult(new(SelfTestStepId.Configuration,Passed));
            WaitFor(()=>window.SelfTestButton.IsEnabled);
            Assert.False(window.SelfTestStartButton.IsEnabled);
            Assert.Equal(initial,Layout());
        }
        finally { window.Close(); }
    },20);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task SelfTestUiTestsLiveMeters(bool close) => ui.RunAsync(_ => WithMotion(() =>
    {
        var options=new Options { DictationEnabled=true,VoiceOutputEnabled=true,Microphone="mic",
            LocalSpeechOutput="head",EnglishDeliveryTarget=EnglishDeliveryTarget.Both,GameVoiceInputPlan=new(GameDeviceKind.SarTx) };
        var done=new TaskCompletionSource<short[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window=new MainWindow(options,_=>{},new MemoryVault(),()=>[new("mic","麦克风")],
            listPlaybackDevices:()=>[new("head","耳机")],supportFiles:new("empty",_=>{}))
        {
            CreateSelfTestEnvironment=(_,_)=>new UiSelfTest((id,_,_)=>Task.FromResult(id==SelfTestStepId.Microphone
                ? new SelfTestStepResult(id,Warning,"测试提示",SelfTestAction.GoSettings) : new SelfTestStepResult(id,Passed))),
            RecordSelfTestAudio=(_,_,mic,tx,ct)=>{
                mic(60); mic(0); tx(40); tx(0);
                return done.Task.WaitAsync(ct);
            }
        };
        try
        {
            ClickUi(window.SelfTestButton);
            Assert.True(window.SelfTestOpen,window.Feedback.Text);
            RenderPanel((FrameworkElement)window.Content,900,620,"SelfTestMeters");
            Assert.Equal("待测",window.SelfTestMicMeterText.Text);
            Assert.Equal("声卡未运行",window.SelfTestTxMeterText.Text);
            ClickUi(window.SelfTestMicRecordButton);
            WaitFor(()=>window.SelfTestMicMeter.Value>0 && window.SelfTestTxMeter.Value>0);
            Assert.True(window.SelfTestMeterRunning);
            Assert.Equal("自检通过，有 1 条提示（语音与虚拟声卡）。",window.SelfTestSummaryText.Text);
            Assert.True(window.SelfTestToggleAllButton.IsEnabled);
            var fix=VisualChildrenOf<Button>(window.SelfTestGroupsList).Single(b=>Equals(b.Content,"翻译设置"));
            Assert.False(fix.IsEnabled);
            foreach(var (bar,label) in new[]{(window.SelfTestMicMeter,window.SelfTestMicMeterText),
                (window.SelfTestTxMeter,window.SelfTestTxMeterText)})
            {
                Assert.False(Motion.GetProgressMotion(bar));
                Assert.Equal($"{bar.Value}%",label.Text);
                bar.UpdateLayout();
                var indicator=(FrameworkElement)bar.Template.FindName("PART_Indicator",bar);
                var track=(FrameworkElement)bar.Template.FindName("PART_Track",bar);
                Assert.True(indicator.ActualWidth>0);
                Assert.InRange(Math.Abs(indicator.ActualWidth-track.ActualWidth*bar.Value/100),0,1);
            }
            WaitFor(()=>window.SelfTestMicMeter.Value<60);
            if(close) ClickUi(window.SelfTestCloseButton);
            else done.SetResult(new short[16000]);
            WaitFor(()=>!window.SelfTestMeterRunning);
            Assert.Equal(0,window.SelfTestMicMeter.Value);
            Assert.Equal(0,window.SelfTestTxMeter.Value);
            Assert.Equal("待测",window.SelfTestMicMeterText.Text);
            Assert.Equal("声卡未运行",window.SelfTestTxMeterText.Text);
        }
        finally { done.TrySetResult([]); window.Close(); }
    }),30);

    [Fact]
    public Task SelfTestUpgradeButtonRunsInsideOpenPanel() => ui.RunAsync(_ =>
    {
        var options=new Options { DictationEnabled=true,Microphone="mic",GameVoiceInputPlan=new(GameDeviceKind.SarTx) };
        var window=new MainWindow(options,_=>{},new MemoryVault(),()=>[new("mic","麦克风")],
            listPlaybackDevices:()=>[],supportFiles:new("empty",_=>{}))
        {
            CreateSelfTestEnvironment=(_,_)=>new UiSelfTest((id,_,_)=>Task.FromResult(
                SelfTestEnvironment.UpgradeRequired(id,true)??new SelfTestStepResult(id,Passed)))
        };
        try
        {
            ClickUi(window.SelfTestButton);
            Assert.True(window.SelfTestOpen,window.Feedback.Text);
            var tx=window.SelfTestGroupsList.Items.Cast<SelfTestGroup>().SelectMany(g=>g.Rows)
                .Single(r=>r.Result.Id==SelfTestStepId.Tx);
            foreach(var text in new[]{"对局外","通话会短暂中断","重选语音设备"})
                Assert.Contains(text,tx.Result.Message);
            RenderPanel((FrameworkElement)window.Content,900,620,"SelfTestUpgrade");
            ClickUi(VisualChildrenOf<Button>(window.SelfTestGroupsList).Single(b=>Equals(b.Content,"更新音频服务")));
            // No real host is attached. The restart must reach its guard, not a blocked dialog.
            Assert.StartsWith("更新失败",window.SelfTestSummaryText.Text);
            Assert.True(window.SelfTestOpen);
        }
        finally { window.Close(); }
    },20);

    [Fact]
    public Task SelfTestUiTestsFullPlanAndNavigation() => ui.RunAsync(_ =>
    {
        var options=new Options { TextEnabled=true,TeamVoiceEnabled=true,DictationEnabled=true,VoiceOutputEnabled=true,
            Microphone="mic",TeamListenOutput="head",LocalSpeechOutput="head",EnglishDeliveryTarget=EnglishDeliveryTarget.Both,
            GameVoiceOutputPlan=new(GameDeviceKind.SarRx),GameVoiceInputPlan=new(GameDeviceKind.SarTx) };
        bool reran=false;
        var window=new MainWindow(options,_=>{},new MemoryVault(),()=>[new("mic","麦克风")],
            listPlaybackDevices:()=>[new("head","耳机")],supportFiles:new("empty",_=>{}))
        {
            CreateSelfTestEnvironment=(_,_)=>new UiSelfTest((id,force,_)=>{
                reran|=force;
                return Task.FromResult(id switch {
                    SelfTestStepId.Screen=>new SelfTestStepResult(id,Warning,"选区全黑"),
                    SelfTestStepId.Speech=>new(id,Failed,"识别不可用",SelfTestAction.GoModels),
                    _=>new(id,Passed)});
            })
        };
        try
        {
            ClickUi(window.SelfTestButton);
            Assert.True(window.SelfTestOpen,window.Feedback.Text);
            var groups=window.SelfTestGroupsList.Items.Cast<SelfTestGroup>().ToArray();
            var rows=groups.SelectMany(group=>group.Rows).ToArray();
            Assert.Equal(("通过 4/4","Success",false),(groups[0].Summary,groups[0].Tone,groups[0].IsExpanded));
            Assert.Equal(("1 项提示","Warning",true),(groups[1].Summary,groups[1].Tone,groups[1].IsExpanded));
            Assert.Equal(("1 项异常","Error",true),(groups[2].Summary,groups[2].Tone,groups[2].IsExpanded));
            Assert.Equal("请先处理 1 项异常（模型与服务）。",window.SelfTestSummaryText.Text);
            ClickUi(window.SelfTestToggleAllButton);
            Assert.All(groups,g=>Assert.True(g.IsExpanded));
            Assert.Equal("收起全部",window.SelfTestToggleAllButton.Content);
            ClickUi(window.SelfTestToggleAllButton);
            Assert.All(groups,g=>Assert.False(g.IsExpanded));
            Assert.Equal("展开全部",window.SelfTestToggleAllButton.Content);
            groups[1].Update(new(SelfTestStepId.Ocr,Warning));
            Assert.False(groups[1].IsExpanded);
            Assert.Equal(Enum.GetValues<SelfTestStepId>(),rows.Select(x=>x.Result.Id));
            Assert.Contains(rows,x=>x.State=="提示");
            Assert.Contains(rows,x=>x.State=="失败");
            Assert.Equal(Visibility.Visible,window.SelfTestMicCard.Visibility);
            Assert.Equal(Visibility.Visible,window.SelfTestTxRow.Visibility);
            Assert.False(window.SelfTestMicTranslateButton.IsEnabled);
            Assert.False(window.SelfTestMicReplayButton.IsEnabled);
            Assert.Equal(3,window.SelfTestChecklistText.Text.Split('\n').Length);
            Assert.False(window.SelfTestStartButton.IsEnabled);
            ClickUi(window.SelfTestRerunButton);
            Assert.True(reran);
            RenderPanel((FrameworkElement)window.Content,900,620,"SelfTestFull");
            ClickUi(VisualChildrenOf<Button>(window.SelfTestGroupsList).Single(b=>Equals(b.Content,"模型配置")));
            Assert.False(window.SelfTestOpen);
            Assert.Equal(Visibility.Visible,window.ModelsPanel.Visibility);
        }
        finally { window.Close(); }
    },20);

    [Fact]
    public Task SelfTestUiTestsReuseConnectionsAndRejectDrafts() => ui.RunAsync(_ =>
    {
        var options=new Options {TextEnabled=true};
        int probes=0, checks=0;
        MainWindow? owner=null;
        var window=owner=new MainWindow(options,_=>{},TranslationVault(options),()=>[],supportFiles:new("empty",_=>{}))
        {
            CreateSelfTestEnvironment=(config,_)=>new UiSelfTest((id,_,ct)=>{
                checks++;
                if(id==SelfTestStepId.Translation)
                    owner!.connections.RecordTranslationPassed(owner.SelfTestServices(config).Translation,config.ListenJapanese,ct);
                return Task.FromResult(new SelfTestStepResult(id,Passed));
            }),
            PrepareSession=_=>new(), CaptionKeyHeld=_=>false,
            RunSession=(_,_,ct)=>Task.Delay(Timeout.Infinite,ct)
        };
        window.TranslationCard.Probe=(_,_)=>{probes++;return Task.FromResult(("测试",1L));};
        try
        {
            ClickUi(window.SelfTestButton);
            Assert.True(window.SelfTestStartButton.IsEnabled,window.Feedback.Text);
            Assert.Equal(["基础准备","文字聊天与字幕","模型与服务"],
                window.SelfTestGroupsList.Items.Cast<SelfTestGroup>().Select(g=>g.Title));
            Assert.Equal("自检全部通过，可以开始翻译。",window.SelfTestSummaryText.Text);
            Assert.Equal(Visibility.Collapsed,window.SelfTestMicCard.Visibility);
            ClickUi(window.SelfTestStartButton);
            Assert.False(window.SelfTestOpen);
            WaitUntilStarted(window);
            Assert.False(window.SelfTestButton.IsEnabled);
            Assert.Equal(0,probes);
            StopSession(window);
            int before=checks;
            window.TranslationCard.KeyInput.Password="unsaved";
            ClickUi(window.SelfTestButton);
            Assert.False(window.SelfTestOpen);
            Assert.Equal(before,checks);
            Assert.Equal(Visibility.Visible,window.ModelsPanel.Visibility);
        }
        finally
        {
            if(Equals(window.StartButton.Content,"暂停翻译"))StopSession(window);
            window.Close();
        }
    },20);

    sealed class SelfTestPlayer : IVoiceOutputPlayer
    {
        public string? Device;
        public Task PlayAsync(VoicePlaybackRequest request,CancellationToken ct)
        {
            Device=request.OutputDeviceId;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public Task SelfTestUiTestsRecordingRequiresExplicitUpload() => ui.RunAsync(_ =>
    {
        int replies=0;
        var handler=new BailianTtsSynthesizerTests.Handler(_=>{
            string text=++replies==1?"中路两个":"Two mid";
            return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK){
                Content=new System.Net.Http.StringContent(System.Text.Json.JsonSerializer.Serialize(
                    new {output=new {text},choices=new[]{new {finish_reason="stop",message=new {content=text}}}}))};
        });
        using var http=new System.Net.Http.HttpClient(handler);
        var player=new SelfTestPlayer();
        var options=new Options {DictationEnabled=true,Microphone="mic",LocalSpeechOutput="head"};
        var window=new MainWindow(options,_=>{},new MemoryVault(),()=>[new("mic","麦克风")],
            listPlaybackDevices:()=>[new("head","耳机")],supportFiles:new("empty",_=>{}))
        {
            CreateSelfTestEnvironment=(_,_)=>new UiSelfTest((id,_,_)=>Task.FromResult(new SelfTestStepResult(id,Passed))),
            VoicePlayer=player,
            SelfTestModelFactory=_=>new ModelServices("test-only",client:http),
            RecordSelfTestAudio=(_,_,mic,_,_)=>{mic(50);return Task.FromResult(new short[16000]);}
        };
        try
        {
            ClickUi(window.SelfTestButton);
            ClickUi(window.SelfTestMicRecordButton);
            WaitFor(()=>window.SelfTestMicReplayButton.IsEnabled);
            ClickUi(window.SelfTestMicReplayButton);
            WaitFor(()=>window.SelfTestMicTranslateButton.IsEnabled);
            Assert.Equal("head",player.Device);
            Assert.Equal(0,handler.Calls);
            ClickUi(window.SelfTestMicTranslateButton);
            WaitFor(()=>window.SelfTestMicTranslateButton.IsEnabled);
            Assert.Equal(2,handler.Calls);
            Assert.Contains("中路两个",window.SelfTestMicResult.Text);
            Assert.Contains("Two mid",window.SelfTestMicResult.Text);
            ClickUi(window.SelfTestCloseButton);
            Assert.Empty(window.SelfTestMicResult.Text);
            ClickUi(window.SelfTestButton);
            Assert.False(window.SelfTestMicTranslateButton.IsEnabled);
        }
        finally { window.Close(); }
    },20);

    [Fact]
    public Task SelfTestUiTestsCloseCancels() => ui.RunAsync(_ =>
    {
        CancellationToken token=default;
        var window=new MainWindow(new(),_=>{},new MemoryVault(),()=>[],supportFiles:new("empty",_=>{}))
        {
            CreateSelfTestEnvironment=(_,_)=>new UiSelfTest(async (id,_,ct)=>{
                token=ct;
                await Task.Delay(Timeout.Infinite,ct);
                return new(id,Passed);
            })
        };
        ClickUi(window.SelfTestButton);
        window.Close();
        Assert.True(token.IsCancellationRequested);
        Assert.False(window.SelfTestOpen);
    },20);
}
