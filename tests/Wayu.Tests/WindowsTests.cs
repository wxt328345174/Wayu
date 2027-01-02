using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SkiaSharp;

namespace Wayu.Tests;

public partial class WindowsTests(WindowsTests.UiHost ui) : IClassFixture<WindowsTests.UiHost>
{
    [Fact]
    public Task CaptionSlotsRebindAcrossHistoryReplyAndEmptyViews() => ui.RunAsync(_ =>
    {
        var board = new CaptionBoard();
        var layout = Assert.IsType<DockPanel>(board.Child);
        var voice = CaptionBoard.Sample(true)[2];
        var chat = CaptionBoard.Sample()[0];
        board.Render([voice], 20);
        var first = Assert.Single(CaptionLines(layout));
        var who = Assert.IsType<TextBlock>(first.Children[0]);
        var pair = Assert.IsType<StackPanel>(first.Children[1]);
        for (int pass = 0; pass < 3; pass++)
        {
            board.Render(Enumerable.Repeat(voice, 8 + pass).ToArray(), 20, true, 100, 120);
            Assert.Equal(8 + pass, CaptionLines(layout).Length);
            Assert.Same(first, CaptionLines(layout)[0]);
            Assert.Equal("语音", AutomationProperties.GetHelpText(who));
            Assert.Equal(2, pair.Children.Count);
            Assert.Equal("ja-jp", ((TextBlock)pair.Children[1]).Language.IetfLanguageTag);
            board.Reply = voice.Message;
            board.Render([chat], 16, false, 80, 120);
            Assert.NotNull(board.ReplyLine);
            Assert.Same(first, Assert.Single(CaptionLines(layout)));
            Assert.Equal("文字", AutomationProperties.GetHelpText(who));
            Assert.Single(pair.Children);
            Assert.Equal(16, ((TextBlock)pair.Children[0]).FontSize);
            board.Reply = null;
            board.Render([], 18);
            Assert.Empty(layout.Children);
            Assert.Empty(AutomationProperties.GetHelpText(who));
            Assert.Empty(((TextBlock)pair.Children[0]).Text);
            board.Render([voice], 18);
        }
    }, 30);

    // WPF permits one Application per AppDomain, even after Shutdown. Both tests
    // run on its STA, with independent windows, services and temporary files.
    public sealed class UiHost : IDisposable
    {
        readonly TaskCompletionSource<Application> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread? thread;

        public async Task RunAsync(Action<Application> test, int timeoutSeconds)
        {
            if (thread == null)
            {
                thread = new Thread(() =>
                {
                    try
                    {
                        var app = new Application
                        {
                            ShutdownMode = ShutdownMode.OnExplicitShutdown,
                            Resources = new ResourceDictionary { Source = new Uri("/Wayu;component/Theme.xaml", UriKind.Relative) }
                        };
                        ready.SetResult(app);
                        app.Run();
                    }
                    catch (Exception ex) when (!ready.Task.IsCompleted) { ready.SetException(ex); }
                }) { IsBackground = true };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
            }
            var app = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await app.Dispatcher.InvokeAsync(() => test(app)).Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds));
        }

        public void Dispose()
        {
            if (thread == null || !ready.Task.IsCompletedSuccessfully) return;
            var app = ready.Task.Result;
            app.Dispatcher.BeginInvoke(new Action(app.Shutdown));
            if (!thread.Join(5000)) throw new TimeoutException("WPF test dispatcher did not stop.");
        }
    }

    [ThreadStatic] static SupportFiles? syntheticSupport;
    [Fact]
    public Task SarRouteUiDoesNotTreatLegacyWireAsLiveOrOverrideSavedIds() => ui.RunAsync(_ =>
    {
        var o=new Options{TeamInput="old-wire",VoiceOutputDevice="old-out",TeamListenOutput="physical",
            AudioRouting=new(){Mode=SarRouteMode.Both,RxName="测试接收",TxName="测试发送",PhysicalPlayback="physical",KeepPaused=false},
            AutoCheckUpdates=false};
        var w=new MainWindow(o,_=>{},new MemoryVault(),()=>[new("mic","Synthetic microphone")],
            supportFiles:syntheticSupport,listPlaybackDevices:()=>[new("physical","Synthetic headphone")]);
        try
        {
            Assert.Equal(Visibility.Visible,w.SarSettings.Visibility);
            Assert.Equal("测试接收",w.SarRxName.Text);Assert.Equal("测试发送",w.SarTxName.Text);
            Assert.Null(w.FindName("SarMode"));
            Assert.IsType<GameDeviceChoice>(w.Device.SelectedItem);
            Assert.Equal(GameDeviceKind.SarRx,((GameDeviceChoice)w.Device.SelectedItem).Plan.Kind);
            Assert.Equal("测试接收",((GameDeviceChoice)w.Device.SelectedItem).Label);
            Assert.Equal(GameDeviceKind.SarTx,((GameDeviceChoice)w.GameVoiceInput.SelectedItem).Plan.Kind);
            Assert.Equal("测试发送",((GameDeviceChoice)w.GameVoiceInput.SelectedItem).Label);
            Assert.Equal("old-wire",o.TeamInput);Assert.Equal("old-out",o.VoiceOutputDevice);
            Assert.False(o.AudioRouting.KeepPaused);
            w.NavSettings.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
            RenderPanel(w.AudioCard,780,420,"SarCompactDual");
        }
        finally{w.Close();}
    },10);

    [Fact]
    public Task SarStepUUsesOneDeviceFormWithoutChangingAllEnabledIntent() => ui.RunAsync(_ =>
    {
        var o=new Options{TextEnabled=true,TeamVoiceEnabled=true,DictationEnabled=true,VoiceOutputEnabled=true,
            TeamListenOutput="head",Microphone="mic",AudioRouting=new(){Mode=SarRouteMode.LocalOnly,PhysicalPlayback="head",KeepPaused=false},
            AutoCheckUpdates=false};
        int saves=0;
        var w=new MainWindow(o,_=>saves++,new MemoryVault(),()=>[new("mic","Synthetic microphone")],
            supportFiles:syntheticSupport,listPlaybackDevices:()=>[new("head","Synthetic headphone"),new("head2","Other headphone")]);
        try
        {
            Assert.True(o.TeamVoiceEnabled&&o.DictationEnabled&&o.VoiceOutputEnabled&&o.TextEnabled);
            Assert.IsType<ComboBox>(w.FindName("GameVoiceInput"));
            Assert.IsType<ComboBox>(w.FindName("EnglishDestination"));
            Assert.Null(w.FindName("SarKeepPaused"));
            Assert.IsType<Button>(w.FindName("DisableSarButton"));
            Assert.Null(w.Device.SelectedItem);
            Assert.Null(w.GameVoiceInput.SelectedItem);
            Assert.DoesNotContain(w.Device.Items.Cast<GameDeviceChoice>(),choice=>choice.Plan.Kind==GameDeviceKind.Unspecified);
            Assert.DoesNotContain(w.GameVoiceInput.Items.Cast<GameDeviceChoice>(),choice=>choice.Plan.Kind==GameDeviceKind.Unspecified);
            w.NavSettings.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
            RenderPanel(w.AudioCard,780,420,"SarCompactLocal");
            Assert.Equal(Visibility.Visible,w.GameOutputHint.Visibility);Assert.Equal(Visibility.Visible,w.GameInputHint.Visibility);
            Assert.Null(w.FindName("SarMode"));
            Assert.Equal(0,saves);
        }
        finally{w.Close();}
    },10);

    [Fact]
    public Task HomeLinksAndShortcutRecordingRespectModeAndConflicts() => ui.RunAsync(_ =>
    {
        var options = new Options { DictationEnabled = true, VoiceOutputEnabled = true,
            EnglishDeliveryTarget = EnglishDeliveryTarget.Earphones, AutoCheckUpdates = false };
        var w = new MainWindow(options, _ => { }, new MemoryVault(), () => [], supportFiles: syntheticSupport);
        try
        {
            Assert.Contains("可能计费", w.IdleHint.Text);
            Assert.False(w.FailureLink.IsEnabled);
            w.UpdateFailures(2);
            Assert.True(w.FailureLink.IsEnabled);
            Assert.Equal(w.FindResource("WarningInk"), w.FailCount.Foreground);
            ClickUi(w.FailureLink);
            Assert.True(w.NavLogs.IsChecked);
            Assert.True(w.Logs.Issues.IsChecked);
            ClickUi(w.NavHome);
            ClickUi(w.TranslationLink);
            Assert.True(w.NavModels.IsChecked);
            ClickUi(w.NavHome);
            ClickUi(w.SpeechLink);
            Assert.Equal(Visibility.Visible, w.SpeechCard.Visibility);
            ClickUi(w.NavSettings);
            RenderPanel(w.ShortcutCard, 780, 280, "RecordShortcut");
            Assert.Equal(Visibility.Visible, w.GamePttLabel.Visibility);
            Assert.Equal(Visibility.Visible, w.GamePttButton.Visibility);
            Assert.Equal(Visibility.Visible, w.VoiceOutputKeyButton.Visibility);
            Assert.InRange(w.VoiceOutputKeyButton.ActualWidth, 84, 110);
            ClickUi(w.RecordDictation);
            Assert.Contains("Esc", w.Feedback.Text);
            w.CaptureShortcut(27);
            Assert.Equal(TalkKey.Mouse4, options.DictationKey);
            ClickUi(w.RecordDictation);
            w.CaptureShortcut(options.PauseKey);
            Assert.Contains("冲突", w.DictationHint.Text);
            Assert.Contains("冲突", w.PauseHint.Text);
            ClickUi(w.RecordDictation);
            w.CaptureShortcut(TalkKey.Mouse5);
            Assert.Equal(TalkKey.Mouse5, options.DictationKey);
            Assert.Empty(w.DictationHint.Text);
            ClickUi(w.RecordVoiceOutputKey);
            w.CaptureShortcut(options.AreaKey);
            Assert.Contains("冲突", w.AreaKeyHint.Text);
            Assert.Contains("冲突", w.VoiceOutputKeyHint.Text);
            ClickUi(w.RecordVoiceOutputKey);
            w.CaptureShortcut(4);
            Assert.Equal(4, options.VoiceOutputKey);
            Assert.Empty(w.AreaKeyHint.Text);
            ClickUi(w.RecordPause);
            w.CaptureShortcut(0x100 | 'K');
            Assert.Equal(0x100 | 'K', options.PauseKey);
            ClickUi(w.RecordLock);
            w.CaptureShortcut('K');
            Assert.Contains("冲突", w.PauseHint.Text);
            Assert.Contains("冲突", w.LockKeyHint.Text);
        }
        finally { w.Close(); }
    }, 10);

    [Fact]
    public Task LatestTtsDeviceLabelsAndNoDirectSendUi() => ui.RunAsync(_ =>
    {
        var o=Options.Decode("""{"DirectSendEnabled":true,"DirectSendKey":82,"DictationEnabled":true,"VoiceOutputEnabled":true,"AutoCheckUpdates":false}""");
        var w=new MainWindow(o,_=>{},new MemoryVault(),()=>[new("mic","测试麦克风")],
            supportFiles:syntheticSupport,listPlaybackDevices:()=>[new("head","测试耳机")]);
        try{
            Assert.Equal("语音收听",w.ListenLabel.Text);
            Assert.Equal("英文播报到",w.EnglishDestinationLabel.Text);
            Assert.Null(w.FindName("DirectSendToggle"));
            Assert.Null(w.FindName("DirectSendButton"));
            Assert.Null(w.FindName("ConfirmGameButton"));
            Assert.Null(w.FindName("VoiceOutputAutoPttToggle"));
            var key=Assert.IsType<ComboBox>(w.FindName("GamePttButton"));
            Assert.True(w.ShortcutCard.IsAncestorOf(key));
            Assert.Equal(0,((TalkKey)key.SelectedItem).Code);
            Assert.Equal("手动开麦",((TalkKey)key.SelectedItem).Label);
            key.SelectedItem=key.Items.Cast<TalkKey>().Single(k=>k.Code=='V');
            Assert.Equal((int)'V',o.GamePttKey);
            Assert.True(o.AutoGamePtt);
            key.SelectedIndex=0;
            Assert.Equal(0,o.GamePttKey);
            Assert.False(o.AutoGamePtt);
            w.NavSettings.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
            RenderPanel(w.ShortcutCard,780,280,"GamePttShortcut");
            Assert.Equal(1.1,w.VoiceOutputSpeedSlider.Value/100);
            w.VoiceOutputToggle.IsChecked = false;
            ClickUi(w.VoiceOutputToggle);
            Assert.False(o.VoiceOutputEnabled);
            Assert.Equal(Visibility.Visible, w.GamePttLabel.Visibility);
            Assert.Equal(Visibility.Visible, w.GamePttButton.Visibility);
        }finally{w.Close();}
    },10);

    [Fact]
    public Task SarCompactMissingChoicesDoNotBecomeDefaultOrVirtual() => ui.RunAsync(_ =>
    {
        var o=new Options{GameVoiceOutputPlan=new(GameDeviceKind.PhysicalPlayback,"missing-out"),
            GameVoiceInputPlan=new(GameDeviceKind.PhysicalCapture,"missing-in"),Microphone="missing-mic",
            TeamListenOutput="missing-head",EnglishDeliveryTarget=EnglishDeliveryTarget.Earphones,LocalSpeechOutput="missing-tts",
            TeamVoiceEnabled=true,VoiceOutputEnabled=true,DictationEnabled=true,TextEnabled=true,AutoCheckUpdates=false};
        Options? saved=null;
        var w=new MainWindow(o,v=>saved=v with{},new MemoryVault(),()=>[new("mic","真实麦克风")],
            supportFiles:syntheticSupport,listPlaybackDevices:()=>[new("head","真实耳机")]);
        try
        {
            foreach(var combo in new[]{w.Device,w.GameVoiceInput,w.Mic,w.ListenOutput,w.EnglishDestination})Assert.Null(combo.SelectedItem);
            Assert.DoesNotContain(w.Device.Items.Cast<GameDeviceChoice>(),x=>x.Plan.DeviceId=="missing-out");
            Assert.DoesNotContain(w.GameVoiceInput.Items.Cast<GameDeviceChoice>(),x=>x.Plan.DeviceId=="missing-in");
            Assert.DoesNotContain(w.Mic.Items.Cast<AudioChoice>(),x=>x.Id=="missing-mic");
            Assert.DoesNotContain(w.EnglishDestination.Items.Cast<EnglishDeviceChoice>(),x=>x.LocalId=="missing-tts");
            Assert.True(w.ApplySarSelectionsAsync().GetAwaiter().GetResult());
            Assert.Equal("missing-out",saved!.GameVoiceOutputPlan!.DeviceId);
            Assert.Equal("missing-in",saved.GameVoiceInputPlan!.DeviceId);
            Assert.Equal("missing-mic",saved.Microphone);Assert.Equal("missing-tts",saved.LocalSpeechOutput);
            Assert.Equal(SarRouteMode.LocalOnly,saved.AudioRouting!.Mode);
            Assert.True(saved.TeamVoiceEnabled&&saved.VoiceOutputEnabled&&saved.DictationEnabled&&saved.TextEnabled);
            foreach(var combo in new[]{w.Device,w.GameVoiceInput,w.Mic,w.ListenOutput,w.EnglishDestination})Assert.Null(combo.SelectedItem);
            w.EnglishDestination.SelectedItem=w.EnglishDestination.Items.Cast<EnglishDeviceChoice>().Single(x=>x.Target==EnglishDeliveryTarget.Earphones&&x.LocalId=="head");
            Assert.Equal("missing-tts",o.LocalSpeechOutput);
            Assert.True(w.ApplySarSelectionsAsync().GetAwaiter().GetResult());
            Assert.Equal("head",o.LocalSpeechOutput);Assert.Equal("missing-out",o.GameVoiceOutputPlan!.DeviceId);
            Assert.Equal(SarRouteMode.LocalOnly,o.AudioRouting!.Mode);
        }
        finally{w.Close();}
    },10);

    [Fact]
    public Task SarCompactDisableKeepsDeviceSelectionsAndPreventsRestore() => ui.RunAsync(_ =>
    {
        var o=new Options{TextEnabled=true,TeamVoiceEnabled=true,DictationEnabled=true,VoiceOutputEnabled=true,
            TeamListenOutput="head",Microphone="mic",AudioRouting=new(){Mode=SarRouteMode.Both,PhysicalPlayback="head",
                RxName="测试Rx",TxName="测试Tx",KeepPaused=false},
            EnglishDeliveryTarget=EnglishDeliveryTarget.Both,LocalSpeechOutput="other-head",AutoCheckUpdates=false};
        Options? saved=null;int writes=0;
        var w=new MainWindow(o,v=>{saved=v with{};writes++;},new MemoryVault(),()=>[new("mic","测试麦克风")],
            supportFiles:syntheticSupport,listPlaybackDevices:()=>[new("head","测试耳机"),new("other-head","另一耳机")]);
        try
        {
            Assert.True(w.DisableSarButton.IsEnabled);
            Assert.True(AudioRouting.ShouldRestore(o.AudioRouting,false));
            Assert.True(w.DisableSarAsync().GetAwaiter().GetResult());
            Assert.Equal(1,writes);Assert.NotNull(saved);
            Assert.Equal(SarRouteMode.LocalOnly,saved.AudioRouting!.Mode);
            Assert.False(AudioRouting.ShouldRestore(saved.AudioRouting,false));
            Assert.Equal("测试Rx",saved.AudioRouting.RxName);Assert.Equal("测试Tx",saved.AudioRouting.TxName);
            Assert.Equal(GameDeviceKind.SarRx,saved.GameVoiceOutputPlan!.Kind);
            Assert.Equal(GameDeviceKind.SarTx,saved.GameVoiceInputPlan!.Kind);
            Assert.Equal("head",saved.TeamListenOutput);Assert.Equal("mic",saved.Microphone);
            Assert.Equal("other-head",saved.LocalSpeechOutput);
            Assert.Equal(EnglishDeliveryTarget.Both,saved.EnglishDeliveryTarget);
            Assert.True(saved.TextEnabled&&saved.TeamVoiceEnabled&&saved.DictationEnabled&&saved.VoiceOutputEnabled);
            Assert.Equal("测试Rx",((GameDeviceChoice)w.Device.SelectedItem).Label);
            Assert.Equal("测试Tx",((GameDeviceChoice)w.GameVoiceInput.SelectedItem).Label);
            Assert.False(w.DisableSarButton.IsEnabled);
            Assert.False(w.DisableSarAsync().GetAwaiter().GetResult());
            Assert.Equal(1,writes);
            w.NavSettings.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
            w.SarSettings.IsExpanded=true;
            RenderPanel(w.AudioCard,780,620,"SarCompactAdvanced");
        }
        finally{w.Close();}
    },10);

    sealed class FixtureVoiceSynth : ISpeechSynthesizer
    {
        public bool IsCloud=>false;
        public void Dispose(){}
        public ValueTask<SynthesizedAudio> SynthesizeAsync(string text,SpeechSynthesisOptions options,CancellationToken ct)
            =>new(new SynthesizedAudio([.1f,.2f],24000));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SarStepUAllEnabledCanStartWithSeparatePhysicalDestinationAndNoVirtual(bool readyModel) => ui.RunAsync(_ =>
    {
        var folder=Directory.CreateTempSubdirectory("Wayu-Sar-U");
        var bytes=new byte[]{1,2,3};
        if(readyModel)File.WriteAllBytes(Path.Combine(folder.FullName,"fixture"),bytes);
        var spec=new TtsModelFileSpec("fixture",3,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),["https://example.invalid/model"]);
        var store=new TtsModelStore(Path.Combine(folder.FullName,"user"),folder.FullName,[spec]);
        var settings=new Options{TeamVoiceEnabled=true,TextEnabled=true,DictationEnabled=true,VoiceOutputEnabled=true,
            VoiceOutputBackend="local",Microphone="mic",TeamListenOutput="rx-monitor",AutoCheckUpdates=false,
            AudioRouting=new(){Mode=SarRouteMode.LocalOnly,PhysicalPlayback="rx-monitor",KeepPaused=false}};
        var vault=new MemoryVault();vault.Values[ModelStore.LegacyTarget]="mock";
        LiveSession? started=null;Options? saved=null;int writes=0;
        var w=new MainWindow(settings,v=>{saved=v with{};writes++;},vault,()=>[new("mic","真实麦"),new("legacy","fake cable","VB-Audio")],
            supportFiles:syntheticSupport,listPlaybackDevices:()=>[new("rx-monitor","同名耳机"),new("tts-head","同名耳机")])
        {
            VoiceModelStore=store,
            PrepareSession=session=>{started=session;return new(){Tts=readyModel?new FixtureVoiceSynth():null};},
            RunSession=(_,_,ct)=>Task.Delay(Timeout.Infinite,ct),
            CaptionKeyHeld=_=>false
        };
        UseOfflineProbes(w);
        try
        {
            int initialWrites=writes;
            w.EnglishDestination.SelectedItem=w.EnglishDestination.Items.Cast<EnglishDeviceChoice>().Single(c=>c.Target==EnglishDeliveryTarget.Earphones&&c.LocalId=="tts-head");
            Assert.Equal(initialWrites,writes);
            Assert.Null(settings.EnglishDeliveryTarget);Assert.Null(settings.LocalSpeechOutput);
            Assert.True(w.ApplySarSelectionsAsync().GetAwaiter().GetResult());
            Assert.Equal(initialWrites+1,writes);
            Assert.Equal("tts-head",saved!.LocalSpeechOutput);
            Assert.Equal("rx-monitor",saved.TeamListenOutput);
            Assert.Equal("mic",saved.Microphone);
            Assert.Equal(GameDeviceKind.Unspecified,saved.GameVoiceOutputPlan!.Kind);Assert.Equal(GameDeviceKind.Unspecified,saved.GameVoiceInputPlan!.Kind);
            Assert.Null(w.Device.SelectedItem);Assert.Null(w.GameVoiceInput.SelectedItem);
            Assert.True(settings.TeamVoiceEnabled&&settings.TextEnabled&&settings.DictationEnabled&&settings.VoiceOutputEnabled);
            Assert.True(w.ApplySarSelectionsAsync().GetAwaiter().GetResult());
            Assert.Equal(initialWrites+1,writes);
            Assert.Equal(SarRouteMode.LocalOnly,settings.AudioRouting!.Mode);
            w.ToggleTranslation();WaitUntilStarted(w);
            Assert.NotNull(started);Assert.False(started.ReadsTeam);
            Assert.True(started.ReadsChat&&started.ReadsMicrophone);Assert.Equal(readyModel,started.VoiceOutputEnabled);
            if(readyModel)Assert.Equal((VoiceBranchState.Ready,VoiceBranchState.NotSelected),started.Delivery!.Readiness());else Assert.Null(started.Delivery);
            Assert.True(settings.TeamVoiceEnabled&&w.TeamVoiceToggle.IsChecked==true&&settings.VoiceOutputEnabled&&w.VoiceOutputToggle.IsChecked==true);
            StopSession(w);
            Assert.True(settings.TeamVoiceEnabled&&settings.VoiceOutputEnabled);
        }
        finally
        {
            if(Equals(w.StartButton.Content,"暂停翻译"))StopSession(w);
            w.Close();folder.Delete(true);
        }
    },20);

    [Fact]
    public void LauncherAndLibraryReportTheSameVersionAsTheApp()
    {
        var assembly = typeof(MainWindow).Assembly;
        var version = assembly.GetName().Version!;
        Assert.Equal(version.ToString(3), App.DisplayVersion);
        foreach (var path in new[] { assembly.Location, Path.ChangeExtension(assembly.Location, ".exe") })
        {
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
            Assert.Equal(version.ToString(), info.FileVersion);
            Assert.Equal(App.DisplayVersion, info.ProductVersion?.Split('+')[0]);
        }
    }

    [Fact]
    public void FirstRunUsesTheCaptionAndShortcutPresetWithoutPersonalData()
    {
        var folder = Directory.CreateTempSubdirectory("WayuSettings-");
        string path = Path.Combine(folder.FullName, "settings.json");
        try
        {
            var preset = Options.Load(path);
            Assert.Equal(Providers.DeepSeek.Preset(false), preset.Services!.Translation);
            Assert.Equal(Providers.Bailian.Preset(true), preset.Services.Speech);
            Assert.True(preset.TextEnabled && !preset.TeamVoiceEnabled && !preset.DictationEnabled);
            Assert.True(preset.AutoCheckUpdates && preset.Locked && preset.HistoryEnabled);
            Assert.False(preset.SupportCollapsed);
            Assert.Equal((0x72, 0x73, 0x71, 0x70, 5),
                (preset.PauseKey, preset.AreaKey, preset.LockKey, preset.HistoryKey, preset.DictationKey));
            Assert.Empty(PauseShortcut.Conflict(preset));
            Assert.Empty(PauseShortcut.AreaConflict(preset));
            Assert.True(TalkKey.CanDictate(preset));
            Assert.Equal((18d, "#808080", 15), (preset.Font, preset.CaptionBackground, preset.BackgroundOpacity));
            Assert.Equal("hy-mt3-lite", preset.Model);
            Assert.Null(preset.LastUpdateCheck);
            Assert.Null(preset.Chat);
            Assert.All(new[] { preset.ChatNickname, preset.BillingKeyId, preset.Microphone, preset.TeamInput, preset.ChatDisplay },
                item => Assert.Empty(item));
            Assert.False(File.Exists(path));

            var changed = preset with { PauseKey = 0, Left = 125, Top = 240, BackgroundOpacity = 30,
                DictationEnabled = false, TeamVoiceEnabled = false };
            File.WriteAllText(path, JsonSerializer.Serialize(changed));
            Assert.Equal(changed, Options.Load(path));
            foreach (string json in new[] { "{}", "{", "null" })
            {
                File.WriteAllText(path, json);
                var old = Options.Load(path);
                Assert.False(old.NeedsMicrophone || old.TeamVoiceEnabled);
            }
        }
        finally { File.Delete(path); folder.Delete(); }
    }

    [Fact]
    public void DefaultCaptionPositionMatchesTheReferenceDisplay()
    {
        var area = CaptionPlacement.Area(new(0, 0, 2560, 1440), 1.25);
        Assert.Equal((5, 5, 2555, 1435), (area.Left, area.Top, area.Right, area.Bottom));
        Assert.Equal(714.4, CaptionPlacement.DefaultTop(1440 / 1.25), 5);
        Assert.Equal(893, CaptionPlacement.DefaultTop(1440));
        Assert.Equal(670, Math.Round(CaptionPlacement.DefaultTop(1080)));
    }

    [Theory]
    [InlineData(1, 4)]
    [InlineData(1.25, 5)]
    [InlineData(1.5, 6)]
    [InlineData(2, 8)]
    public void CaptionBoundsUseOneMonitorAndKeepTheWholeWindowInside(double scale, int gap)
    {
        var area = CaptionPlacement.Area(new(-1920, -300, 1920, 1080), scale);
        var corner = CaptionPlacement.Fit(new(-2000, -450, 500, 160), area);
        Assert.Equal((-1920 + gap, -300 + gap), (corner.Left, corner.Top));
        var opposite = CaptionPlacement.Fit(new(-20, 700, 500, 160), area);
        Assert.Equal((-gap, 780 - gap), (opposite.Right, opposite.Bottom));
        Assert.Equal(corner.Size, opposite.Size);
        Assert.Equal(opposite, CaptionPlacement.Fit(opposite, area));
        Assert.Equal(area, CaptionPlacement.Fit(new(100, 100, 3000, 4000), area));
    }

    [Fact]
    public void LockShortcutDefaultsToF2WithoutChangingTheSavedLockState()
    {
        var previous = JsonSerializer.Deserialize<Options>("""{"Locked":false,"HistoryKey":112}""")!;
        Assert.Equal(0x71, previous.LockKey);
        Assert.False(previous.Locked);
        foreach (var key in new[] { 0, 0x71, 'H', TalkKey.Mouse5 })
        {
            var saved = JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(previous with { LockKey = key }))!;
            Assert.Equal(key, saved.LockKey);
            Assert.False(saved.Locked);
            Assert.Equal(0x70, saved.HistoryKey);
        }
    }

    [Fact]
    public void HistorySwitchAndNicknameRoundTripSeparatelyFromTheChosenKey()
    {
        var defaults = JsonSerializer.Deserialize<Options>("{}")!;
        Assert.True(defaults.HistoryEnabled);
        Assert.Equal("", defaults.ChatNickname);
        var options = defaults with { HistoryEnabled = false, HistoryKey = 'G', ChatNickname = "测试昵称" };
        var saved = JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(options))!;
        Assert.False(saved.HistoryEnabled);
        Assert.Equal((int)'G', saved.HistoryKey);
        Assert.Equal("测试昵称", saved.ChatNickname);
        Assert.Distinct(TalkKey.CaptionChoices.Select(k => k.Code));
        foreach (int key in new[] { 9, 0x70, 0x77, 0x7B, 'G', '7', TalkKey.Mouse4, TalkKey.Mouse5 })
            Assert.Contains(TalkKey.CaptionChoices, k => k.Code == key);
    }

    [Fact]
    public void CaptionBackgroundHasIndependentDefaultsAndPersistsCustomColors()
    {
        var options = JsonSerializer.Deserialize<Options>("""{"CaptionOpacity":100,"Left":24,"Font":20}""")!;
        Assert.Equal("#808080", options.CaptionBackground);
        Assert.Equal(15, options.BackgroundOpacity);
        Assert.Equal(24, options.Left);
        Assert.Equal(20, options.Font);
        Assert.Equal(0x70, options.HistoryKey);
        options.HistoryKey = 0x78;
        options.CaptionBackground = "#1a2b3c";
        options.BackgroundOpacity = 100;
        var saved = JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(options))!;
        Assert.Equal("#1A2B3C", saved.CaptionBackground);
        Assert.Equal(0x78, saved.HistoryKey);
        Assert.Equal(100, saved.BackgroundOpacity);
        var invalid = JsonSerializer.Deserialize<Options>("""{"CaptionBackground":"#GG0000","BackgroundOpacity":-20}""")!;
        Assert.Equal("#808080", invalid.CaptionBackground);
        Assert.Equal(0, invalid.BackgroundOpacity);
    }

    [Fact]
    public Task RendersPanelsAndKeepsTextSessionRunningWhenHidden()
    {
        bool waitForIdle = Environment.GetEnvironmentVariable("WAYU_CAPTION_IDLE_TEST") == "1";
        return ui.RunAsync(app =>
        {
            var logs = Directory.CreateTempSubdirectory("WayuWindowTests-");
            try
            {
                syntheticSupport = new SupportFiles(Path.Combine(logs.FullName, "no-support-assets"), _ => { });
                using var writer = new LogWriter(logs.FullName);
                var legacy = new MainWindow(new() { HistoryKey = 0, ChatNickname = "测试昵称", LockKey = -1 },
                    _ => { }, new MemoryVault(), () => [], supportFiles: syntheticSupport);
                Assert.False(legacy.HistoryToggle.IsChecked);
                Assert.False(legacy.HistoryButton.IsEnabled);
                Assert.Equal("F1", Assert.IsType<TalkKey>(legacy.HistoryButton.SelectedItem).Label);
                Assert.Equal(0, Assert.IsType<TalkKey>(legacy.LockButton.SelectedItem).Code);
                Assert.Equal("测试昵称", legacy.ChatNickname.Text);
                legacy.Close();
                CheckStableNavigation();
                CheckFirstRunAndCaptionBounds(logs.FullName);
                CheckCaptionReset();
                CheckReleasePanel();
                CheckShortcutConflicts();
                CheckTeamListenAlerts(writer);
                var options = new Options { TextEnabled = true };
                Options? saved = null;
                int heldKey = 0;
                var window = new MainWindow(options, o => saved = o with { }, TranslationVault(options), () => [
                    new("mic", "测试麦克风")
                ], new(writer), supportFiles: syntheticSupport)
                {
                    // The tests never touch capture devices or register live shortcuts.
                    PrepareSession = _ => new(),
                    RunSession = (_, _, ct) => Task.Delay(Timeout.Infinite, ct),
                    CaptionKeyHeld = key => key == heldKey
                };
                UseOfflineProbes(window);
                var frame = Assert.IsAssignableFrom<BitmapFrame>(window.Icon);
                var decoder = Assert.IsType<IconBitmapDecoder>(frame.Decoder);
                Assert.Equal(new[] { 16, 20, 24, 32, 40, 48, 64, 96, 128, 256 }, decoder.Frames.Select(f => f.PixelWidth).Order());
                var root = (FrameworkElement)window.Content;
                Assert.Equal($"v{App.DisplayVersion}", window.VersionLabel.Text);
                Assert.Equal("队友语音", window.TeamVoiceToggle.Content);
                Assert.Null(window.FindName("SelfVoiceToggle"));
                Assert.Null(window.FindName("TalkButton"));
                Assert.Equal(3, window.Sources.Children.Count);
                Assert.Contains("原文", window.DirectionHint.Text);
                Assert.False(window.TeamVoiceToggle.IsChecked);
                Assert.Contains(window.Device.Items.Cast<GameDeviceChoice>(), x => x.Plan.Kind == GameDeviceKind.SarRx);
                Assert.Equal("mic", Assert.Single(window.Mic.Items.Cast<AudioChoice>()).Id);
                Assert.Equal("deepseek-flash", window.HomeTranslationModel.Text);
                Assert.Equal(Providers.QwenAudioAsr, window.HomeVoiceModel.Text);
                Assert.Equal("deepseek-flash", window.TranslationCard.Model.Text);
                Assert.Equal(Providers.QwenAudioAsr, window.SpeechCard.Model.Text);
                Assert.False(window.TranslationCard.Changed || window.SpeechCard.Changed);
                Assert.True(window.Mic.IsEnabled);
                void ToggleSource(CheckBox source, bool enabled)
                {
                    source.IsChecked = enabled;
                    source.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                }
                ToggleSource(window.TeamVoiceToggle, true);
                Assert.True(saved!.TeamVoiceEnabled);
                Assert.False(saved.NeedsMicrophone);
                ToggleSource(window.DictationToggle, true);
                Assert.True(saved.TeamVoiceEnabled && saved.DictationEnabled && window.Mic.IsEnabled);
                RenderPanel(root, 1040, 695, "VoiceSources");
                ToggleSource(window.TeamVoiceToggle, false);
                ToggleSource(window.DictationToggle, false);
                Assert.True(window.Mic.IsEnabled);
                Assert.Equal(1, window.Preview.Opacity);
                Assert.Equal("15%", window.OpacityText.Text);
                Assert.Equal("#808080", window.BackgroundText.Text);
                var background = Assert.IsType<SolidColorBrush>(window.Preview.Background);
                Assert.Equal(Colors.Gray, background.Color);
                Assert.Equal(0.15, background.Opacity);
                var swatches = window.BackgroundChoices.Children.OfType<RadioButton>().ToArray();
                Assert.True(swatches[0].IsChecked);
                CheckLogs(window, writer);
                foreach (var (width, height) in new[] { (778, 535), (906, 673), (1040, 695) })
                {
                    foreach (var item in new[] { window.NavHome, window.NavLogs, window.NavModels, window.NavSettings })
                    {
                        item.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                        RenderPanel(root, width, height, item.Name);
                        Assert.Equal(item == window.NavHome, window.Home.Visibility == Visibility.Visible);
                        Assert.Equal(item == window.NavLogs, window.Logs.Visibility == Visibility.Visible);
                        Assert.Equal(item == window.NavModels, window.ModelsPanel.Visibility == Visibility.Visible);
                        Assert.Equal(item == window.NavSettings, window.SettingsPanel.Visibility == Visibility.Visible);
                        Assert.Equal(Visibility.Collapsed, window.PauseWarning.Visibility);
                        Assert.Equal(Visibility.Visible, window.StartButton.Visibility);
                        var corner = window.StartButton.TranslatePoint(new Point(window.StartButton.ActualWidth, window.StartButton.ActualHeight), root);
                        Assert.InRange(corner.X, width - 36, width);
                        Assert.InRange(corner.Y, height - 28, height);
                        if (item == window.NavModels)
                        {
                            if (window.SpeechSummary.Visibility == Visibility.Visible)
                            {
                                ClickUi(window.ExpandSpeechButton);
                                root.UpdateLayout();
                            }
                            Assert.Equal("测试翻译", window.TranslationCard.Test.Content);
                            Assert.Equal("测试语音", window.SpeechCard.Test.Content);
                            foreach (var card in new[] { window.TranslationCard, window.SpeechCard })
                            {
                                Assert.True(card.Model.IsEditable && card.Model.ActualWidth > 115);
                                Assert.True(card.Vendor.ActualWidth >= 180);
                                Assert.True(card.Test.ActualWidth >= 74);
                                Assert.True(card.Save.TranslatePoint(new Point(card.Save.ActualWidth, 0), root).X <= width);
                                Assert.Empty(card.KeyInput.Password);
                                Assert.Equal(card == window.SpeechCard ? Visibility.Visible : Visibility.Collapsed,
                                    card.Tenant.Visibility);
                                Assert.Equal(Visibility.Collapsed, card.Advanced.Visibility);
                            }
                            Assert.True(window.NavLogs.TranslatePoint(new Point(0, window.NavLogs.ActualHeight), root).Y <= height);
                            Assert.True(window.VersionLabel.TranslatePoint(new Point(0, window.VersionLabel.ActualHeight), root).Y < height - 16);
                        }
                        if (item == window.NavSettings)
                        {
                            Assert.True(window.SettingsPanel.IsAncestorOf(window.SelectArea));
                            Assert.True(window.SelectArea.ActualWidth >= 100);
                            Assert.True(window.ResetArea.TranslatePoint(new Point(window.ResetArea.ActualWidth, 0), root).X < width);
                            Assert.True(window.ChatNickname.ActualWidth >= 200);
                            Assert.True(window.ChatNickname.TranslatePoint(new Point(window.ChatNickname.ActualWidth, 0), root).X <= width);
                            Assert.True(window.SettingsPanel.IsAncestorOf(window.ShortcutCard));
                            Assert.True(window.ShortcutCard.IsAncestorOf(window.HistoryToggle));
                            Assert.True(window.ShortcutCard.TranslatePoint(new Point(0, window.ShortcutCard.ActualHeight), window.ChatCard).Y < 0);
                            foreach (var key in new[] { window.PauseButton, window.LockButton, window.HistoryButton, window.AreaButton, window.DictationButton, window.VoiceOutputKeyButton })
                            {
                                Assert.True(window.ShortcutCard.IsAncestorOf(key));
                                if (key == window.VoiceOutputKeyButton)
                                {
                                    Assert.Equal(Visibility.Collapsed, key.Visibility);
                                    continue;
                                }
                                var end = key.TranslatePoint(new Point(key.ActualWidth, key.ActualHeight), window.Scroller);
                                Assert.InRange(end.X, key.ActualWidth, window.Scroller.ViewportWidth);
                                Assert.InRange(end.Y, key.ActualHeight, window.Scroller.ViewportHeight);
                                if (key == window.DictationButton)
                                    Assert.InRange(key.ActualWidth, 84, 110);
                                else Assert.InRange(key.ActualWidth, 60, 78);
                            }
                            Assert.True(window.HistoryButton.TranslatePoint(new Point(window.HistoryButton.ActualWidth, 0), window.HistoryToggle).X < 0);
                            Assert.True(window.HistoryToggle.TranslatePoint(new Point(window.HistoryToggle.ActualWidth, 0), window.DictationLabel).X <= -16);
                            window.Scroller.ScrollToVerticalOffset(window.Device.TranslatePoint(new Point(), window.SettingsPanel).Y - 62);
                            RenderPanel(root, width, height, "VoiceSettings");
                            Assert.True(window.Mic.TranslatePoint(new Point(window.Mic.ActualWidth, 0), root).X < width);
                            window.Scroller.ScrollToTop();
                        }
                        if (item == window.NavLogs)
                        {
                            Assert.True(window.Logs.Events.ActualHeight > 150);
                            Assert.True(window.Logs.Query.ActualWidth >= 175);
                            Assert.True(window.Logs.Copy.TranslatePoint(new Point(window.Logs.Copy.ActualWidth, 0), root).X <= width);
                        }
                        if (item != window.NavHome) continue;
                        Assert.True(window.CaptionSettings.IsAncestorOf(window.LockToggle));
                        var reset = window.ResetCaptionsButton;
                        Assert.Equal("恢复默认", reset.Content);
                        Assert.Same(window.LockToggle.Parent, reset.Parent);
                        Assert.True(window.LockToggle.TranslatePoint(new Point(window.LockToggle.ActualWidth, 0), reset).X < 0);
                        Assert.Contains("F3", Assert.IsType<string>(window.StartButton.ToolTip));
                        Assert.Equal("F3", AutomationProperties.GetHelpText(window.StartButton));
                        Assert.True(window.HomeTranslationModel.ActualWidth > 50);
                        Assert.True(window.HomeVoiceModel.ActualWidth > 50);
                        Assert.InRange(window.Preview.ActualWidth, 404.5, 405.5);
                        foreach (var source in new[] { window.ChatToggle, window.TeamVoiceToggle, window.DictationToggle })
                        {
                            Assert.True(window.Sources.IsAncestorOf(source));
                            Assert.True(source.ActualWidth > 60);
                        }
                        var preview = window.PreviewColumn.TranslatePoint(new Point(), window.Home);
                        if (width >= 906)
                        {
                            var right = window.SourceCard.TranslatePoint(new Point(window.SourceCard.ActualWidth, 0), window.Home);
                            Assert.True(preview.X >= right.X - 1);
                            Assert.Equal(1, window.Sources.Columns);
                        }
                        else
                        {
                            var bottom = window.SourceCard.TranslatePoint(new Point(0, window.SourceCard.ActualHeight), window.Home);
                            Assert.True(preview.Y >= bottom.Y - 1);
                            Assert.Equal(3, window.Sources.Columns);
                            var backdrop = window.PreviewBackdrop;
                            Assert.Equal(window.PreviewArea.ActualWidth + backdrop.Padding.Left + backdrop.Padding.Right,
                                backdrop.ActualWidth, 1);
                            window.Scroller.ScrollToVerticalOffset(Math.Max(0, preview.Y - 6));
                            RenderPanel(root, width, height, "NavHomePreview");
                            Assert.True(window.Preview.TranslatePoint(new Point(0, window.Preview.ActualHeight), window.SessionBar).Y < 0);
                            window.Scroller.ScrollToTop();
                        }
                    }
                }
                CheckCloudPanels(writer);
                CheckScreenSelection(writer);
                window.ChatNickname.Text = "  private  ";
                window.ChatNickname.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
                Assert.Equal("private", saved!.ChatNickname);
                window.ChatNickname.Clear();
                window.ChatNickname.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
                Assert.Equal("", saved.ChatNickname);
                var longDevice = new GameDeviceChoice(new(GameDeviceKind.SarRx), string.Concat(Enumerable.Repeat("测试录音设备 - ", 15)));
                window.Device.ItemsSource = new[] { longDevice };
                window.Device.SelectedIndex = 0;
                RenderPanel(root, 778, 535, "LongDevice");
                Assert.Equal(longDevice.FullLabel, window.Device.ToolTip);
                Assert.True(window.Device.ActualWidth < window.SettingsPanel.ActualWidth);
                ClickUi(window.DiscardSarDraftButton);
                window.NavHome.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                window.FontSlider.Value = 24;
                var longRows = CaptionBoard.Sample().Select(row => new Caption(row.Message with
                {
                    Translation = "等大家都到了以后再一起走，先别着急，注意身后的动静。"
                }, row.Latest)).ToArray();
                window.Preview.Render(longRows, 24);
                RenderPanel(root, 1040, 695, "LongCaptions");
                Assert.True(window.PreviewScroll.ScrollableHeight > 0);
                Assert.InRange(window.StartButton.TranslatePoint(new Point(0, window.StartButton.ActualHeight), root).Y, 667, 695);
                window.FontSlider.Value = 18;
                Assert.Equal(Visibility.Visible, window.Sources.Visibility);
                CheckCaptionLayout();
                window.ShowActivated = false;
                window.ShowInTaskbar = false;
                window.Opacity = 0;
                window.Show();
                var closed = false;
                window.Closed += (_, _) => closed = true;
                void Press(int key)
                {
                    heldKey = key;
                    window.PollCaptionKeys();
                    window.UpdateLayout();
                }
                CheckSupport(logs.FullName);
                CheckGlobalShortcut(window, options, () => saved!.PauseKey);
                CheckLockShortcut(window, options, Press);
                CheckHistory(window, options, Press);
                CheckDictation(window, options);
                window.StartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                WaitUntilStarted(window);
                Assert.False(window.SelectArea.IsEnabled);
                Assert.Contains(writer.Recent(), entry => entry.Code == "session.start" &&
                    entry.Matches("teamVoice=False") && !entry.Matches("selfVoice=") && entry.Matches("microphone=False"));
                var overlay = Assert.Single(app.Windows.OfType<Overlay>());
                overlay.Opacity = 0; // Exercise the HWND without showing synthetic captions on the desktop.
                overlay.UpdateLayout();
                window.UpdateLayout();
                Assert.True(overlay.IsVisible);
                CheckWaiting(overlay.Board);
                CheckWaiting(window.Preview);
                window.ReserveReplyArea(true);
                window.UpdateLayout();
                CheckRecordingPlacement(window, overlay, ReplyPhase.Recording);
                window.UpdateLayout();
                foreach (var board in new[] { window.Preview, overlay.Board })
                {
                    var content = Assert.IsType<DockPanel>(board.Child);
                    var hint = ReplyTexts(board)[^1];
                    Assert.Equal("录音中", hint.Text);
                    Assert.True(hint.ActualWidth > 0);
                    Assert.Empty(CaptionLines(content));
                }
                CheckRecordingPlacement(window, overlay, ReplyPhase.Idle);
                window.ReserveReplyArea(false);
                window.UpdateLayout();
                CheckWaiting(overlay.Board);
                CheckWaiting(window.Preview);
                RenderPanel(root, 1040, 695, "Waiting");
                Assert.True(overlay.IsExcludedFromDuplication);
                Assert.True(overlay.Locked);
                Press(0);
                // Let the real dispatcher timer observe the simulated F2 press with history off.
                window.HistoryToggle.IsChecked = false;
                window.HistoryToggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                heldKey = 0x71;
                var waitForUnlock = new DispatcherFrame();
                var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                timeout.Tick += (_, _) => waitForUnlock.Continue = false;
                void Unlocked(object sender, RoutedEventArgs e) => waitForUnlock.Continue = false;
                window.LockToggle.Unchecked += Unlocked;
                timeout.Start();
                try { Dispatcher.PushFrame(waitForUnlock); }
                finally
                {
                    timeout.Stop();
                    window.LockToggle.Unchecked -= Unlocked;
                }
                Assert.False(overlay.Locked);
                Assert.False(saved!.Locked);
                Press(0);
                window.HistoryToggle.IsChecked = true;
                window.HistoryToggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                DragOverlay(overlay, () =>
                {
                    overlay.Left = SystemParameters.WorkArea.Left + 16;
                    overlay.Top = SystemParameters.WorkArea.Bottom - 180;
                });
                Assert.Equal(overlay.Left, saved.Left);
                Assert.Equal(overlay.Top, saved.Top);
                Assert.Contains(writer.Recent(), entry => entry.Code == "caption.drag");
                Assert.True(overlay.IsExcludedFromDuplication);
                Press(0x71);
                Assert.True(overlay.Locked);
                Assert.True(saved.Locked);
                Assert.Equal(overlay.Left, saved.Left);
                Assert.Equal(overlay.Top, saved.Top);
                Press(0);
                Assert.True(overlay.IsExcludedFromDuplication);
                Assert.Same(window.Preview.Background, overlay.Board.Background);
                swatches[2].IsChecked = true;
                Assert.Equal("#263645", saved!.CaptionBackground);
                Assert.Equal("#263645", window.BackgroundText.Text);
                Assert.Equal(Color.FromRgb(38, 54, 69), Assert.IsType<SolidColorBrush>(overlay.Board.Background).Color);
                window.OpacitySlider.Value = 0;
                Assert.Equal(0, overlay.Board.Background.Opacity);
                Assert.True(overlay.Board.BorderBrush.Opacity > 0);
                Assert.Equal(1, overlay.Board.Opacity);
                window.OpacitySlider.Value = 75;
                Assert.Equal(75, saved.BackgroundOpacity);
                Assert.Equal(0.75, window.Preview.Background.Opacity);
                Assert.Same(window.Preview.Background, overlay.Board.Background);
                Assert.Equal(1, window.Preview.Opacity);
                Assert.Equal(1, overlay.Board.Opacity);
                CheckPersistentCaptions(window, overlay);
                Assert.Contains(writer.Recent(), e => e.Code == "caption.refresh" && e.Matches("msg=1") &&
                    e.Matches("slot=0") && e.Matches("self=True") && e.Matches("channel=all") && e.Matches("overlay=True"));
                Assert.Contains(writer.Recent(), e => e.Code == "caption.refresh" && e.Matches("msg=1") &&
                    e.Matches("slot=0") && e.Matches("self=False") && e.Matches("channel=team"));
                Press(Options.DefaultHistoryKey);
                CheckVisibleCaptions(window, overlay, 5);
                Press(0);
                CheckVisibleCaptions(window, overlay, 3);
                if (waitForIdle) CheckIdleCaptions(window, overlay);
                window.NavLogs.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                var logPanel = window.Logs;
                Assert.True(logPanel.Mark.IsEnabled);
                Assert.Contains("event=overlay.ready", logPanel.CopyText());
                Assert.Contains("event=caption.history expanded=True", logPanel.CopyText());
                Assert.Contains("event=caption.history expanded=False", logPanel.CopyText());
                Assert.Contains("event=caption.lock locked=False", logPanel.CopyText());
                Assert.Contains("event=caption.lock locked=True", logPanel.CopyText());
                Assert.Contains("microphone=False detailed=True", logPanel.CopyText());
                Assert.Contains("duplicate=True", logPanel.CopyText());
                Assert.Contains("event=caption.render msg=4 source=Chat slot=-1", logPanel.CopyText());
                Assert.Contains("self=False", logPanel.CopyText());
                Assert.Contains("self=True", logPanel.CopyText());
                Assert.DoesNotContain("event=caption.faded", logPanel.CopyText());
                logPanel.AutoRefresh.IsChecked = false;
                logPanel.AutoRefresh.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                logPanel.Mark.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.DoesNotContain("event=log.marker number=2", logPanel.CopyText());
                logPanel.AutoRefresh.IsChecked = true;
                logPanel.AutoRefresh.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                Assert.Contains("event=log.marker number=2", logPanel.CopyText());
                window.NavSettings.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                Assert.Equal("暂停翻译", window.StartButton.Content);
                Assert.True(window.StartButton.IsEnabled);
                Assert.True(window.PauseButton.IsEnabled && window.LockButton.IsEnabled && window.HistoryButton.IsEnabled);
                Assert.True(window.HistoryToggle.IsEnabled);
                Assert.False(window.DictationButton.IsEnabled);
                Assert.False(window.VoiceOutputKeyButton.IsEnabled);
                window.NavHome.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                for (int i = 0; i < 2; i++)
                {
                    window.Close();
                    Assert.False(window.IsVisible);
                    Assert.False(closed);
                    Assert.Single(app.Windows.OfType<Overlay>());
                    Press(0x71);
                    Assert.False(overlay.Locked);
                    Press(0);
                    Press(0x71);
                    Assert.True(overlay.Locked);
                    Assert.False(window.IsVisible);
                    Press(0);
                    Press(Options.DefaultHistoryKey);
                    Assert.Equal(5, CaptionLines((DockPanel)overlay.Board.Child).Length);
                    var preview = (DockPanel)window.Preview.Child;
                    Assert.Equal(3, CaptionLines(preview).Length);
                    var label = (TextBlock)CaptionLines(preview)[0].Children[0];
                    AutomationProperties.SetHelpText(label, "hidden");
                    Assert.True(overlay.IsExcludedFromDuplication);
                    Press(0);
                    CheckVisibleCaptions(window, overlay, 3);
                    if (waitForIdle && i == 0) CheckIdleCaptions(window, overlay);
                    Assert.Equal("hidden", AutomationProperties.GetHelpText(label));
                    window.RestoreFromTray();
                    Assert.NotEqual("hidden", AutomationProperties.GetHelpText(label));
                    CheckVisibleCaptions(window, overlay, 3);
                    Assert.True(window.IsVisible);
                    Assert.Equal("暂停翻译", window.StartButton.Content);
                }
                window.Close();
                Task quit = window.ExitAsync();
                if (!quit.IsCompleted)
                {
                    var pending = new DispatcherFrame();
                    quit.GetAwaiter().OnCompleted(() => pending.Continue = false);
                    Dispatcher.PushFrame(pending);
                }
                quit.GetAwaiter().GetResult();
                Assert.Contains(writer.Recent(), entry => entry.Code == "session.stop" &&
                    entry.Matches("outside=1") && entry.Matches("duplicates=2") && entry.Matches("rendered=4"));
                Assert.DoesNotContain(writer.Recent(), entry => entry.Code == "log.invalid" || entry.ToString().Contains("private"));
                Assert.Null(App.Log.Writer);
                Assert.True(closed);
                Assert.Empty(app.Windows.OfType<Overlay>());
            }
            finally
            {
                syntheticSupport = null;
                var codes = new DirectoryInfo(Path.Combine(logs.FullName, "codes"));
                if (codes.Exists)
                {
                    foreach (var file in codes.GetFiles()) file.Delete();
                    codes.Delete();
                }
                foreach (var file in logs.GetFiles()) file.Delete();
                logs.Delete();
            }
        }, waitForIdle ? 55 : 25);
    }

    static void CheckStableNavigation()
    {
        // Change WPF's layout DPI, not just the resolution of a rendered image.
        foreach (var scale in new[] { 1.0, 1.25, 1.5, 1.75, 2.0 })
        {
            var window = new MainWindow(new(), _ => { }, new MemoryVault(), () => [], supportFiles: syntheticSupport);
            var root = (FrameworkElement)window.Content;
            VisualTreeHelper.SetRootDpi(root, new DpiScale(scale, scale));
            var pages = new[] { window.NavHome, window.NavSettings, window.NavModels, window.NavLogs };
            FrameworkElement[] anchors = [.. pages, window.ThemePicker, window.SupportButton, window.VersionLabel, window.UpdateButton, window.StartButton];
            Assert.Same(window.WorkspaceHeader.Parent, window.SessionBar.Parent);
            Assert.True(window.WorkspaceHeader.IsAncestorOf(window.PageTabs));
            Assert.True(window.SessionBar.IsAncestorOf(window.StartButton));
            Assert.True(window.SessionBar.IsAncestorOf(window.PauseWarning));
            foreach (var (width, height) in new[] { (778, 535), (906, 673), (1040, 695) })
            {
                Rect[]? reference = null;
                foreach (var page in pages.Append(window.NavHome))
                {
                    page.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                    if (scale == 1.25) RenderPanel(root, width, height, $"Dpi120-{page.Name}", scale);
                    else { root.Measure(new Size(width, height)); root.Arrange(new Rect(0, 0, width, height)); root.UpdateLayout(); }
                    Assert.Equal(scale, VisualTreeHelper.GetDpi(window.NavHome).DpiScaleX);
                    Assert.True(window.NavLogs.TranslatePoint(new Point(0, window.NavLogs.ActualHeight), window.ThemePicker).Y <= 0);
                    Assert.True(window.ThemePicker.TranslatePoint(new Point(0, window.ThemePicker.ActualHeight), window.SupportButton).Y < 0);
                    Assert.All(pages, nav =>
                    {
                        Assert.True(nav.Focusable && nav.IsTabStop);
                        Assert.Equal(nav == page, nav.IsChecked == true);
                    });
                    var bounds = anchors.Select(el => new Rect(el.TranslatePoint(new Point(), root), el.RenderSize)).ToArray();
                    reference ??= bounds;
                    for (int i = 0; i < bounds.Length; i++)
                        Assert.True(reference[i] == bounds[i],
                            $"{scale}x {width} {page.Name} {anchors[i].Name}: {reference[i]} -> {bounds[i]}");
                    for (int i = 1; i < pages.Length; i++)
                        Assert.True(bounds[i - 1].Bottom <= bounds[i].Top + 0.5);
                }
            }
            window.Close();
        }
    }

    static void DragOverlay(Overlay overlay, Action move)
    {
        bool locked = overlay.Locked;
        if (locked) overlay.Lock(false);
        try { overlay.Drag(move, () => System.Windows.Forms.Screen.PrimaryScreen!); }
        finally { if (locked) overlay.Lock(true); }
    }

    [Fact]
    public Task CaptionPositionSurvivesUnrequestedMovesAndLayoutChanges() => ui.RunAsync(_ =>
    {
        var overlay = new Overlay(new Options()) { Opacity = 0 };
        try
        {
            overlay.Show();
            overlay.UpdateLayout();
            var origin = overlay.RestoreBounds.TopLeft;
            overlay.Board.ReserveReply = true;
            var rows = CaptionBoard.Sample();
            void CheckPosition()
            {
                overlay.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                var bounds = overlay.RestoreBounds;
                double visibleTop = bounds.Top + (overlay.Board.Above?.ActualHeight ?? 0);
                Assert.Equal(origin, overlay.CaptionPosition);
                Assert.Equal(origin.X, bounds.Left, 3);
                Assert.InRange(Math.Abs(origin.Y - visibleTop), 0, 1);
            }
            overlay.Render([], 18, false);
            CheckPosition();
            foreach (var locked in new[] { false, true })
            {
                overlay.Lock(locked);
                Assert.Equal(Visibility.Visible, overlay.LockBadge.Visibility);
                Assert.Equal(locked ? "位置已锁定" : "已解锁 · 可拖动", overlay.LockBadge.Text);
                overlay.Render(rows[^2..], 18, false);
                CheckPosition();
                // A window move without a drag must not move the captions or become the saved position.
                overlay.Left = origin.X + 40;
                overlay.Top = SystemParameters.PrimaryScreenHeight;
                CheckPosition();
                overlay.Render(rows, 18, false);
                CheckPosition();
                overlay.Render(rows, 18, true);
                CheckPosition();
                overlay.Render(rows, 18, false);
                CheckPosition();
            }
            WaitFor(() => overlay.LockBadge.Visibility == Visibility.Collapsed);
            CheckPosition();
            overlay.Drag(() => Assert.Fail("Locked overlay accepted a drag"), () => System.Windows.Forms.Screen.PrimaryScreen!);
            overlay.Lock(false);
            overlay.Render(rows[^2..], 18, false);
            double expected = origin.Y - 48;
            DragOverlay(overlay, () =>
            {
                overlay.Top -= 48;
                overlay.Render(rows, 18, false);
            });
            Assert.InRange(Math.Abs(expected - overlay.CaptionPosition.Y), 0, 1);
        }
        finally { overlay.Close(); }
    }, 15);

    static void CheckFirstRunAndCaptionBounds(string folder)
    {
        var preset = Options.Load(Path.Combine(folder, "missing", "settings.json"));
        preset.Microphone = "mic";
        var main = new MainWindow(preset, _ => { }, new MemoryVault(), () => [new("mic", "测试麦克风")], supportFiles: syntheticSupport)
        {
            PrepareSession = _ => new(),
            CaptionKeyHeld = _ => false,
            RunSession = (_, _, ct) => Task.Delay(Timeout.Infinite, ct)
        };
        Assert.Equal("开始翻译", main.StartButton.Content);
        foreach (var toggle in new[] { main.ChatToggle, main.HistoryToggle, main.LockToggle }) Assert.True(toggle.IsChecked);
        var initialAudio = AudioSelections.Resolve(preset, []);
        Assert.False(SarDriverProvision.ShouldGuide(SarProvisionState.Missing, preset.SarInstallGuideSeen,
            preset.TeamVoiceEnabled || initialAudio.WantsTx || preset.CanVoiceOutput && initialAudio.WantsGame));
        Assert.False(main.TeamVoiceToggle.IsChecked);
        Assert.False(main.DictationToggle.IsChecked);
        Assert.Equal("15%", main.OpacityText.Text);
        Assert.Equal(18, main.FontSlider.Value);
        Assert.False(main.VoiceOutputToggle.IsChecked);
        Assert.Equal(new[] { "F3", "F2", "F1", "F4", "Mouse4" },
            new[] { main.PauseButton, main.LockButton, main.HistoryButton, main.AreaButton, main.DictationButton }
                .Select(key => Assert.IsType<TalkKey>(key.SelectedItem).ShortLabel));
        main.ToggleTranslation();
        AwaitBlocked(main);
        Assert.Equal("配置翻译服务", main.CloudStatus.Content);
        Assert.Contains("DeepSeek API 密钥", main.TranslationCard.Result.Text);
        Assert.Empty(main.SpeechCard.Result.Text);
        Assert.True(main.NavModels.IsChecked);
        Assert.Contains("DeepSeek API 密钥", main.Feedback.Text);
        Assert.DoesNotContain("业务空间", main.Feedback.Text);
        Assert.Contains("测试翻译", main.Feedback.Text);
        main.TranslationCard.KeyInput.Password = "demo-key";
        main.TranslationCard.Save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        UseOfflineProbes(main);
        main.ToggleTranslation();
        WaitUntilStarted(main);
        Assert.False(main.ModelPresetBar.IsEnabled);
        main.ToggleTranslation();
        WaitUntilStopped(main);
        Assert.Contains("快速开始或暂停", main.IdleHint.Text);
        main.PauseButton.SelectedIndex = 0;
        Assert.Equal("点击右侧按钮开始翻译", main.IdleHint.Text);
        main.DictationToggle.IsChecked = true;
        main.DictationToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        main.ToggleTranslation();
        AwaitBlocked(main);
        Assert.Contains("业务空间 ID 和 API 密钥", main.Feedback.Text);
        Assert.Contains("测试语音", main.Feedback.Text);
        Assert.Equal(Visibility.Collapsed, main.SpeechCard.Copy.Visibility);
        Assert.Equal("开始翻译", main.StartButton.Content);
        main.Close();

        static Overlay Open(Options settings)
        {
            var window = new Overlay(settings) { Opacity = 0 };
            Assert.True(window.PrepareForCapture(settings.ReadsChat));
            window.Show();
            window.UpdateLayout();
            return window;
        }
        double width = SystemParameters.PrimaryScreenWidth, height = SystemParameters.PrimaryScreenHeight;
        var overlay = Open(preset);
        var initial = overlay.RestoreBounds;
        try
        {
            Assert.Equal(4, initial.Left, 2);
            Assert.InRange(Math.Abs(initial.Top - CaptionPlacement.DefaultTop(height)), 0, 0.5);
            overlay.Lock(false);
            DragOverlay(overlay, () =>
            {
                overlay.Left = width - overlay.ActualWidth + 25;
                overlay.Top = height - overlay.ActualHeight + 25;
            });
            void CheckLowerRight()
            {
                Rect bounds = overlay.RestoreBounds;
                Assert.InRange(width - bounds.Right, 3.99, 4.01);
                Assert.InRange(height - bounds.Bottom, 3.99, 4.01);
                Assert.Equal(bounds.Left, overlay.Left, 3);
                Assert.Equal(bounds.Top, overlay.Top, 3);
            }
            CheckLowerRight();
            var originalAnchor = overlay.CaptionPosition;
            overlay.Lock(true);
            var longRows = Enumerable.Range(1, 8).Select(id => new Caption(new(id, id, Source.Voice, "队友",
                "Watch the flank", "等大家都到了以后再一起走，先别着急，注意身后的动静。"), id == 8)).ToArray();
            overlay.Render(longRows[^3..], 24, false);
            overlay.UpdateLayout();
            Assert.InRange(overlay.ActualHeight, 127, 129);
            var recent = Assert.Single(overlay.Board.Viewports);
            Assert.True(recent.ScrollableHeight > 0);
            Assert.Equal(0, recent.VerticalOffset);
            var start = Environment.TickCount64;
            long cycle = (long)Math.Ceiling(1000 * (recent.ScrollableHeight / 36 + 2));
            foreach (var elapsed in new[] { cycle, cycle * 2, cycle * 3 })
            {
                overlay.ScrollOverflow(start + elapsed);
                overlay.UpdateLayout();
                Assert.Equal(recent.ScrollableHeight, recent.VerticalOffset, 3);
            }
            CheckLowerRight();
            Assert.Equal(originalAnchor, overlay.CaptionPosition);
            overlay.Render(longRows, 24, true);
            CheckLowerRight();
            Assert.Equal(originalAnchor, overlay.CaptionPosition);
            Assert.Equal(0, overlay.Board.Viewports.Last().VerticalOffset);
            overlay.Render(longRows[^3..], 24, false);
            CheckLowerRight();
            overlay.Lock(false);
            DragOverlay(overlay, () =>
            {
                overlay.Left = -25;
                overlay.Top = -25;
            });
            Assert.Equal(new Point(4, 4), overlay.RestoreBounds.TopLeft);
            overlay.Render(longRows, 24, true);
            Assert.True(overlay.RestoreBounds.Top >= 4);
            Assert.True(overlay.IsExcludedFromDuplication);
        }
        finally { overlay.Close(); }

        var partial = Open(preset with { Left = width - initial.Width + 10, Top = height - initial.Height + 10 });
        try
        {
            Assert.Equal(width - 4, partial.RestoreBounds.Right, 3);
            Assert.Equal(height - 4, partial.RestoreBounds.Bottom, 3);
        }
        finally { partial.Close(); }
        var detached = Open(preset with { Left = 100000, Top = 100000 });
        try
        {
            Assert.Equal(initial, detached.RestoreBounds);
        }
        finally { detached.Close(); }
        var saved = Open(preset with { Left = 120, Top = 80 });
        try
        {
            Assert.Equal(new Point(120, 80), saved.RestoreBounds.TopLeft);
        }
        finally { saved.Close(); }
    }

    static void CheckCaptionReset()
    {
        var options = new Options
        {
            Left = 240, Top = 100, Locked = false, Font = 24, CaptionBackground = "#263645", BackgroundOpacity = 75,
            LockKey = 'H', HistoryKey = 'T', PauseKey = 0, DictationKey = TalkKey.Mouse5,
            ChatNickname = "测试昵称", Model = "hy-mt3-plus", SupportCollapsed = true
        };
        options.Apply(ChatFixture.Chat, 1280, 720, "display-two");
        bool fail = true, history = false;
        int saves = 0;
        Options? saved = null;
        var window = new MainWindow(options, o =>
        {
            saves++;
            if (fail) throw new IOException();
            saved = o with { };
        }, TranslationVault(options), () => [], supportFiles: syntheticSupport)
        {
            PrepareSession = _ => new(),
            RunSession = (_, _, ct) => Task.Delay(Timeout.Infinite, ct),
            CaptionKeyHeld = key => history && key == 'T'
        };
        UseOfflineProbes(window);
        void Reset()
        {
            int before = saves;
            Assert.True(window.ResetCaptionsButton.IsEnabled);
            window.ResetCaptionsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(before + 1, saves);
        }
        var initial = options with { };
        Reset();
        Assert.Contains("无法保存", window.Feedback.Text);
        Assert.Equal(initial, options);
        Assert.False(window.LockToggle.IsChecked);
        Assert.Equal(24, window.FontSlider.Value);
        Assert.Equal("#263645", window.BackgroundText.Text);
        fail = false;
        Reset();
        var expected = initial with { Left = null, Top = null, Locked = true, Font = 18,
            CaptionBackground = "#808080", BackgroundOpacity = 15 };
        Assert.Equal(expected, saved);
        Assert.Equal(expected, options);
        Assert.Equal("开始翻译", window.StartButton.Content);
        Assert.Equal(18, window.FontSlider.Value);
        Assert.Equal(15, window.OpacitySlider.Value);
        Assert.Equal("#808080", window.BackgroundText.Text);
        Assert.True(window.LockToggle.IsChecked);
        Assert.Equal(0.15, window.Preview.Background.Opacity);
        Assert.Empty(Application.Current.Windows.OfType<Overlay>());

        window.ToggleTranslation();
        WaitUntilStarted(window);
        var overlay = Assert.Single(Application.Current.Windows.OfType<Overlay>());
        overlay.Opacity = 0;
        overlay.UpdateLayout();
        var origin = overlay.RestoreBounds.TopLeft;
        for (int id = 1; id <= 8; id++)
            window.DisplayMessage(new(id, id, Source.Chat, "队友", "wait", $"等一下 {id}"));
        foreach (bool expanded in new[] { false, true })
        {
            window.LockToggle.IsChecked = false;
            window.LockToggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            DragOverlay(overlay, () =>
            {
                overlay.Left = 240;
                overlay.Top = 80;
            });
            window.FontSlider.Value = 24;
            window.OpacitySlider.Value = 80;
            window.BackgroundChoices.Children.OfType<RadioButton>().ElementAt(2).IsChecked = true;
            overlay.UpdateLayout();
            history = expanded;
            window.PollCaptionKeys();
            Reset();
            Assert.Equal(expected, saved);
            Assert.Same(overlay, Assert.Single(Application.Current.Windows.OfType<Overlay>()));
            Assert.True(overlay.Locked && overlay.IsExcludedFromDuplication);
            Assert.False(overlay.IsHitTestVisible);
            Assert.Same(window.Preview.Background, overlay.Board.Background);
            Assert.Equal(0.15, overlay.Board.Background.Opacity);
            CheckVisibleCaptions(window, overlay, expanded ? 8 : 3);
            history = false;
            window.PollCaptionKeys();
            CheckVisibleCaptions(window, overlay, 3);
            Assert.Equal(origin, overlay.RestoreBounds.TopLeft);
        }
        StopSession(window);
        Assert.Equal(origin.X, saved!.Left!.Value, 3);
        Assert.Equal(origin.Y, saved.Top!.Value, 3);
        window.Close();
    }

    static void CheckScreenSelection(LogWriter writer)
    {
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var options = new Options { ChatNickname = "private" };
        Options? saved = null;
        bool fail = false, cancel = false;
        var window = new MainWindow(options, value =>
        {
            if (fail) throw new IOException("private failure");
            saved = value with { };
        }, new MemoryVault(), () => [], new(writer), supportFiles: syntheticSupport)
        {
            PickChatArea = (_, _) => cancel ? null : (ChatFixture.Chat, 1280, 720, "display-two")
        };
        window.NavSettings.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        Assert.False(window.ResetArea.IsEnabled);
        Assert.Contains("自动缩放", window.ChatLabel.Text);
        fail = true;
        Click(window.SelectArea);
        Assert.Null(options.Chat);
        Assert.Null(saved);
        Assert.Contains("无法保存", window.Feedback.Text);
        fail = false;
        Click(window.SelectArea);
        Assert.Equal(ChatFixture.Chat, saved!.Chat);
        Assert.Equal("display-two", saved.ChatDisplay);
        Assert.Equal("private", saved.ChatNickname);
        Assert.True(window.ResetArea.IsEnabled);
        Assert.Equal("460 × 166 像素", window.ChatLabel.Text);
        Assert.Contains("1280 × 720", Assert.IsType<string>(window.ChatLabel.ToolTip));
        Assert.Equal(ChatFixture.Chat, options.ChatArea(1280, 720));
        Assert.False(options.SizeMatches(1920, 1080));
        Assert.Contains(writer.Recent(), e => e.Code == "calibration.applied" &&
            e.Matches("screen=1280x720") && e.Matches("box=32,500,460,166"));
        cancel = true;
        var before = saved;
        Click(window.SelectArea);
        Assert.Same(before, saved);
        Assert.Equal(ChatFixture.Chat, options.Chat);
        Assert.Contains("取消", window.Feedback.Text);
        fail = true;
        Click(window.ResetArea);
        Assert.Equal(ChatFixture.Chat, options.Chat);
        Assert.Equal((1280, 720), (options.ScreenW, options.ScreenH));
        Assert.True(window.ResetArea.IsEnabled);
        fail = false;
        Click(window.ResetArea);
        Assert.Null(saved!.Chat);
        Assert.Empty(saved.ChatDisplay);
        Assert.Equal((0, 0), (saved.ScreenW, saved.ScreenH));
        Assert.False(window.ResetArea.IsEnabled);
        Assert.Null(window.ChatLabel.ToolTip);
        Assert.True(options.SizeMatches(1920, 1080));
        window.Close();

        var existing = new Options();
        existing.Apply(ChatFixture.Chat, 1280, 720);
        var editor = new Calibration(1280, 720, existing);
        var root = (Grid)editor.Content;
        using var sample = ChatFixture.Screen();
        root.Background = new ImageBrush(BitmapSource.Create(sample.Width, sample.Height, 96, 96, PixelFormats.Bgr32,
            null, sample.GetPixels(), sample.ByteCount, sample.RowBytes));
        foreach (var (width, height) in new[] { (1280, 720), (1024, 576), (853, 480), (640, 360) })
        {
            RenderPanel(root, width, height, "ChatSelection");
            Assert.Equal(ChatFixture.Chat, editor.Selection);
            Assert.True(editor.ApplyButton.IsEnabled);
            Assert.Equal(VerticalAlignment.Top, editor.Tools.VerticalAlignment);
            Assert.Equal((0, 0), editor.Pixel(new(-5, -2)));
            Assert.Equal((640, 360), editor.Pixel(new(width / 2d, height / 2d)));
            Assert.Equal((1280, 720), editor.Pixel(new(width + 2, height + 5)));
            Assert.Equal((32, 500), editor.Pixel(editor.Opening.Rect.TopLeft));
            Assert.Equal((492, 666), editor.Pixel(editor.Opening.Rect.BottomRight));
            Assert.True(editor.Tools.ActualWidth <= width);
            Assert.Contains("右侧滚动条", editor.Guide.Text);
            Assert.Contains("待输入行", editor.Guide.Text);
            string diagram = string.Concat(editor.DiagramText.Inlines
                .OfType<System.Windows.Documents.Run>().Select(r => r.Text));
            Assert.Contains("排除滚动条", diagram);
            Assert.Contains("排除输入框", diagram);
            if (width >= 1024)
            {
                Assert.Equal(Visibility.Visible, editor.DiagramCard.Visibility);
                var cardRect = new Rect(Canvas.GetLeft(editor.DiagramCard), Canvas.GetTop(editor.DiagramCard),
                    editor.DiagramCard.ActualWidth, editor.DiagramCard.ActualHeight);
                Assert.True(cardRect.Left >= 0 && cardRect.Top >= 0 && cardRect.Right <= width && cardRect.Bottom <= height);
                Assert.False(cardRect.IntersectsWith(editor.Opening.Rect));
            }
            else if (editor.DiagramCard.Visibility == Visibility.Visible)
            {
                var cardRect = new Rect(Canvas.GetLeft(editor.DiagramCard), Canvas.GetTop(editor.DiagramCard),
                    editor.DiagramCard.ActualWidth, editor.DiagramCard.ActualHeight);
                Assert.True(cardRect.Left >= 0 && cardRect.Top >= 0 && cardRect.Right <= width && cardRect.Bottom <= height);
                Assert.False(cardRect.IntersectsWith(editor.Opening.Rect));
            }
        }
        editor.Close();
        // When the saved box fills almost the entire screen, the diagram hides to avoid covering the selection.
        var fullScreenOptions = new Options();
        fullScreenOptions.Apply(new Region(0, 0, 1280, 720), 1280, 720);
        var fullEditor = new Calibration(1280, 720, fullScreenOptions);
        RenderPanel((Grid)fullEditor.Content, 1024, 576, "ChatSelectionFull");
        Assert.True(fullEditor.Tools.ActualWidth <= 1024);
        Assert.Equal(Visibility.Collapsed, fullEditor.DiagramCard.Visibility);
        fullEditor.Close();
        // Verify area hotkey binding, conflict checks, tray behavior, and auto-pause/resume while running.
        CheckAreaShortcutFlow(writer, syntheticSupport);
        var other = new Calibration(1920, 1080, existing);
        Assert.Equal(Options.ChatPreset(1920, 1080), other.Selection);
        Assert.Equal(ChatFixture.Chat, existing.Chat);
        other.Close();

        // Exercise the actual borderless HWND with invisible synthetic controls and local routed keys.
        foreach (bool confirm in new[] { false, true })
        {
            var modal = new Calibration(1280, 720, existing) { ShowActivated = false, Opacity = 0 };
            (Point Start, Point End) actual = default;
            modal.Loaded += (_, _) =>
            {
                actual = (modal.Surface.PointToScreen(new()), modal.Surface.PointToScreen(
                    new(modal.Surface.ActualWidth, modal.Surface.ActualHeight)));
                void Press(Key key) => modal.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(modal), Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                Press(Key.Right);
                if (confirm) Click(modal.ApplyButton);
                else Press(Key.Escape);
            };
            int x = confirm ? 10 : -100;
            Assert.Equal(confirm, modal.ShowAt(x, 20));
            Assert.Equal(new Point(x, 20), actual.Start);
            Assert.Equal(new Point(x + 1280, 740), actual.End);
            Assert.Equal(33, modal.Selection.X);
            Assert.Equal(ChatFixture.Chat, existing.Chat);
        }
    }

    [Fact]
    public Task DeepSeekSpeechShowsSelectedModelAfterSwitchAndReload() => ui.RunAsync(_ =>
    {
        var store = new ModelStore(new Options { Services = ModelAccounts.Defaults() }, new MemoryVault(), _ => { });
        var card = new ModelCard();
        card.Attach(true, store, () => { }, default);
        void CheckSelection(string name)
        {
            RenderPanel(card, 760, 260, name, 1.25);
            Assert.Equal(Providers.DeepSeekAsr, card.Model.Text);
            Assert.Equal(Providers.DeepSeekAsr, card.Model.SelectedValue);
            Assert.Equal(Providers.DeepSeekAsr, Assert.IsType<ModelCard.ModelChoice>(card.Model.SelectionBoxItem).Id);
        }
        try
        {
            card.Vendor.SelectedItem = "DeepSeek";
            CheckSelection("DeepSeekSwitch");
            card.KeyInput.Password = "demo-asr";
            CheckSelection("DeepSeekInput");
            store.Save(ModelEndpoint.Resolve(Providers.DeepSeek.Preset(true), true), "demo-asr", false);
            card.Reset();
            Assert.False(card.Changed);
            card.Vendor.SelectedItem = Providers.Bailian.Name;
            Assert.True(card.Model.IsEditable);
            card.Vendor.SelectedItem = "DeepSeek";
            CheckSelection("DeepSeekRecall");
            Assert.Equal(Visibility.Visible, card.Stored.Visibility);
            Assert.False(card.Changed);
        }
        finally { card.Detach(); }
    }, 15);


    [Fact]
    public Task SiliconModelCardsKeepSelectionAndTestAndSaveIndependently() => ui.RunAsync(_ =>
    {
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var options = new Options { Services = ModelAccounts.Defaults() };
        var store = new ModelStore(options, new MemoryVault(), _ => { });
        var mt = new ModelCard();
        var asr = new ModelCard();
        mt.Attach(false, store, () => { }, default);
        asr.Attach(true, store, () => { }, default);
        int mtCalls = 0, asrCalls = 0;
        mt.Probe = (client, _) =>
        {
            Assert.False(client.Voice);
            mtCalls++;
            return Task.FromResult(("中路两个", 1L));
        };
        asr.Probe = (client, _) =>
        {
            Assert.True(client.Voice);
            Assert.False(client.UsesSpeechHints);
            asrCalls++;
            return Task.FromResult(("Two mid", 1L));
        };
        try
        {
            mt.Vendor.SelectedItem = Providers.Silicon.Name;
            asr.Vendor.SelectedItem = Providers.Silicon.Name;
            Assert.True(mt.Address.IsReadOnly && asr.Address.IsReadOnly);
            Assert.False(mt.Model.IsEditable || asr.Model.IsEditable);
            Assert.Equal(Providers.Silicon.Text, mt.Model.Items.Cast<ModelCard.ModelChoice>().Select(x => x.Id));
            Assert.Equal(Providers.Silicon.Audio!, asr.Model.Items.Cast<ModelCard.ModelChoice>().Select(x => x.Id));
            Assert.Equal(Providers.SiliconDeepSeek, mt.Model.SelectedValue);
            Assert.Equal(Providers.SiliconQwenAsr, asr.Model.SelectedValue);

            mt.Model.SelectedValue = Providers.SiliconHunyuan;
            mt.KeyInput.Password = "silicon-test-mt";
            Click(mt.Test);
            Assert.Equal(1, mtCalls);
            Assert.Equal(0, asrCalls);
            Assert.Equal("deepseek", store.Current.Translation.Provider);
            Assert.Equal("bailian", store.Current.Speech.Provider);
            Click(mt.Save);
            Assert.Equal(Providers.SiliconHunyuan, store.Current.Translation.Model);
            Assert.Equal("bailian", store.Current.Speech.Provider);

            asr.Refresh();
            asr.Model.SelectedValue = Providers.SiliconSenseVoice;
            Assert.Equal(Visibility.Visible, asr.Copy.Visibility);
            Click(asr.Copy);
            Click(asr.Test);
            Assert.Equal(1, asrCalls);
            Assert.Equal("bailian", store.Current.Speech.Provider);
            Click(asr.Save);
            Assert.Equal(Providers.SiliconSenseVoice, store.Current.Speech.Model);
            Assert.NotEqual(store.Current.Translation.Credential, store.Current.Speech.Credential);

            asr.Vendor.SelectedItem = Providers.DeepSeek.Name;
            asr.Vendor.SelectedItem = Providers.Silicon.Name;
            Assert.Equal(Providers.SiliconSenseVoice, asr.Model.SelectedValue);
            Assert.Equal(Visibility.Visible, asr.Stored.Visibility);
        }
        finally { mt.Detach(); asr.Detach(); }
    }, 15);

    static IEnumerable<T> VisualChildrenOf<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var node = VisualTreeHelper.GetChild(root, i);
            if (node is T match) yield return match;
            foreach (var descendant in VisualChildrenOf<T>(node)) yield return descendant;
        }
    }

    static void AssertPlainModelField(ModelCard card, string id)
    {
        Assert.Equal(id, card.Model.Text);
        card.UpdateLayout();
        var field = Assert.IsType<StackPanel>(card.Model.Parent);
        Assert.Equal(field.ActualWidth, card.Model.ActualWidth, 3);
        bool recommended = card.Model.Items.Cast<ModelCard.ModelChoice>().Any(c => c.Id == id && c.Recommended);
        Assert.Equal(recommended ? 1 : 0, VisibleRecommendations(card.Model));
        if (!recommended) Assert.Null(card.Model.Tag);
        if (recommended)
        {
            var badge = Assert.IsType<Border>(card.Model.Tag);
            var x = badge.TranslatePoint(new Point(), card.Model).X;
            Assert.True(x > 10 && x + badge.ActualWidth <= card.Model.ActualWidth - 29);
            var measured = new TextBlock { Text = id, FontFamily = card.Model.FontFamily, FontSize = card.Model.FontSize };
            measured.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert.True(x <= measured.DesiredSize.Width + 26, $"Badge too far from {id}: {x}");
            var text = Assert.IsAssignableFrom<FrameworkElement>(card.Model.Template.FindName(
                card.Model.IsEditable ? "PART_EditableTextBox" : "Selection", card.Model));
            Assert.InRange(x - text.TranslatePoint(new Point(text.ActualWidth, 0), card.Model).X, 5, 7);
        }
        if (card.Model.IsEditable)
        {
            var edit = Assert.IsType<TextBox>(card.Model.Template.FindName("PART_EditableTextBox", card.Model));
            Assert.Equal(id, edit.Text);
        }
        else
        {
            var selection = Assert.IsType<ContentPresenter>(card.Model.Template.FindName("Selection", card.Model));
            Assert.Null(selection.ContentTemplate);
            selection.ApplyTemplate();
            Assert.Equal(id, Assert.Single(VisualChildrenOf<TextBlock>(selection)).Text);
        }
    }

    [Fact]
    public Task ModelRecommendationRendersOnlyForSupportedPresetsInTheOpenPopup() => ui.RunAsync(_ =>
    {
        var expected = new Dictionary<(string Vendor, bool Voice), string[]>
        {
            [("bailian", false)] = ["qwen-flash", "qwen3.7-flash", "qwen3.8-flash"],
            [("deepseek", false)] = ["deepseek-flash", "deepseek-v4-pro"],
            [("tencent", false)] = ["hy4-flash"],
            [("silicon", false)] = ["deepseek-ai/DeepSeek-V4.1-Flash"],
            [("bailian", true)] = ["qwen-audio-3.1-asr-flash", "qwen3-asr-flash"],
            [("deepseek", true)] = [], [("tencent", true)] = [], [("silicon", true)] = []
        };
        var store = new ModelStore(new Options { Services = ModelAccounts.Defaults() }, new MemoryVault(), _ => { });
        var counts = new List<int>();
        int unmarked = 0;
        foreach (bool voice in new[] { false, true })
        {
            int marked = 0;
            var card = new ModelCard();
            card.Attach(voice, store, () => { }, default);
            try
            {
                // Attach the real combo and popup to an invisible native test host. No desktop interaction.
                using var host = new HwndSource(new HwndSourceParameters("WayuModelChoicesTest", 540, 360)
                {
                    WindowStyle = unchecked((int)0x80000000), // WS_POPUP without WS_VISIBLE
                    ExtendedWindowStyle = 0x08000080 // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                });
                host.RootVisual = card;
                RenderPanel(card, 540, 360, $"ModelPicker-{voice}", 1.25);
                var popup = Assert.IsType<Popup>(card.Model.Template.FindName("PART_Popup", card.Model));
                var popupBody = Assert.IsType<Border>(popup.Child);
                popupBody.Opacity = 0;
                popupBody.IsHitTestVisible = false;
                void SetOpen(bool open)
                {
                    card.Model.IsDropDownOpen = open;
                    card.Dispatcher.Invoke(DispatcherPriority.ContextIdle, () => { });
                    card.UpdateLayout();
                    popupBody.UpdateLayout();
                    Assert.Equal(open, card.Model.IsDropDownOpen);
                    Assert.Equal(open, popup.IsOpen);
                }
                foreach (var vendor in Providers.All)
                {
                    card.Vendor.SelectedItem = vendor.Name;
                    var choices = card.Model.Items.Cast<ModelCard.ModelChoice>().ToArray();
                    var first = expected[(vendor.Id, voice)];
                    Assert.Equal(first.Concat(vendor.Models(voice).Except(first)), choices.Select(x => x.Id));
                    Assert.Equal(expected[(vendor.Id, voice)], choices.Where(x => x.Recommended).Select(x => x.Id));
                    Assert.DoesNotContain("推荐", card.ModelNote.Text);
                    if (vendor.Id == "silicon") Assert.Contains("免费", card.ModelNote.Text);
                    SetOpen(true);
                    string initial = card.Model.Text;
                    AssertPlainModelField(card, initial);
                    foreach (var choice in choices)
                    {
                        var visibility = choice.Recommended ? Visibility.Visible : Visibility.Collapsed;
                        var item = Assert.IsType<ComboBoxItem>(card.Model.ItemContainerGenerator.ContainerFromItem(choice));
                        var template = Assert.IsType<DataTemplate>(item.ContentTemplate);
                        var actualRow = Assert.Single(VisualChildrenOf<ContentPresenter>(item), x => x.ContentTemplate == template);
                        Assert.Equal(visibility, Assert.IsType<Border>(template.FindName("ItemRecommendation", actualRow)).Visibility);
                        // Subject the actual item's template to a narrower width, including long IDs.
                        var row = new ContentPresenter { ContentTemplate = template, Content = choice };
                        RenderPanel(row, 136, 30, $"ModelChoice-{vendor.Id}-{voice}-{Array.IndexOf(choices, choice)}", 1.25);
                        var label = Assert.IsType<TextBlock>(template.FindName("ItemId", row));
                        var badge = Assert.IsType<Border>(template.FindName("ItemRecommendation", row));
                        Assert.Equal(choice.Id, label.Text);
                        Assert.Equal(choice.Id, Assert.IsType<DockPanel>(VisualTreeHelper.GetParent(label)).ToolTip);
                        Assert.Equal(TextTrimming.CharacterEllipsis, label.TextTrimming);
                        Assert.Equal(visibility, badge.Visibility);
                        if (choice.Recommended)
                        {
                            marked++;
                            Assert.Equal("推荐", Assert.IsType<TextBlock>(badge.Child).Text);
                            Assert.True(badge.ActualWidth > 0 && label.ActualWidth > 0);
                            Assert.True(badge.TranslatePoint(new Point(badge.ActualWidth, 0), row).X <= 136);
                        }
                        else unmarked++;

                        item.IsSelected = true;
                        AssertPlainModelField(card, choice.Id);
                        Assert.Equal(visibility, Assert.IsType<Border>(template.FindName("ItemRecommendation", actualRow)).Visibility);
                        Assert.Equal(choice.Id, card.Model.ToolTip);
                        SetOpen(false);
                        AssertPlainModelField(card, choice.Id);
                        SetOpen(true);
                        AssertPlainModelField(card, choice.Id);
                    }
                    var unchanged = card.Model.Text;
                    card.Model.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, host, Environment.TickCount, Key.Escape)
                    { RoutedEvent = Keyboard.KeyDownEvent });
                    Assert.False(card.Model.IsDropDownOpen);
                    Assert.False(popup.IsOpen);
                    AssertPlainModelField(card, unchanged);
                }
            }
            finally { card.Detach(); }
            counts.Add(marked);
        }
        Assert.Equal(new[] { 7, 2 }, counts);
        Assert.Equal(8, unmarked);
        Assert.False(Providers.IsRecommendedModel("deepseek", false, "qwen-flash"));
        Assert.False(Providers.IsRecommendedModel("bailian", true, "qwen-flash"));
        Assert.False(Providers.IsRecommendedModel("silicon", true, Providers.SiliconHunyuan));
    }, 20);

    [Fact]
    public Task ModelRecommendationFollowsEditableDraftSaveUndoAndReloadWithoutTouchingCredentialScope() => ui.RunAsync(_ =>
    {
        static void Click(Button btn) => btn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        const string custom = "deepseek-v4-pro-custom";
        var vault = new MemoryVault();
        string? json = null;
        var options = new Options { Services = ModelAccounts.Defaults() };
        var store = new ModelStore(options, vault, saved => json = JsonSerializer.Serialize(saved));
        var card = new ModelCard();
        card.Attach(false, store, () => { }, default);
        try
        {
            RenderPanel(card, 540, 360, "ModelPickerEditable", 1.25);
            AssertPlainModelField(card, "deepseek-flash");
            card.KeyInput.Password = "test-card-key";
            Click(card.Save);
            var first = ModelEndpoint.Resolve(store.Current.Translation, false);
            var credential = first.Profile.Credential;
            Assert.NotEqual(Guid.Empty, credential);

            card.Model.Text = custom;
            Assert.True(card.Changed);
            AssertPlainModelField(card, custom);
            Assert.DoesNotContain(card.Model.Items.Cast<ModelCard.ModelChoice>(), x => x.Id == custom);
            Assert.Equal("deepseek-flash", store.Current.Translation.Model);
            Click(card.Undo);
            AssertPlainModelField(card, "deepseek-flash");

            card.Vendor.SelectedItem = Providers.Tencent.Name;
            card.Model.Text = "deepseek-v4-pro";
            AssertPlainModelField(card, "deepseek-v4-pro");
            card.Vendor.SelectedItem = Providers.DeepSeek.Name;
            card.Model.SelectedValue = "deepseek-v4-pro";
            AssertPlainModelField(card, "deepseek-v4-pro");
            Click(card.Save);
            var after = ModelEndpoint.Resolve(store.Current.Translation, false);
            Assert.Equal("deepseek-v4-pro", after.Profile.Model);
            Assert.Equal(first.Scope, after.Scope);
            Assert.Equal(credential, after.Profile.Credential);
            Assert.Equal(first.Target(credential), Assert.Single(vault.Values).Key);
            Assert.DoesNotContain("推荐", json);

            card.Model.Text = custom;
            Click(card.Save);
            var restored = new ModelStore(JsonSerializer.Deserialize<Options>(json!)!, vault, _ => { });
            var reopened = new ModelCard();
            reopened.Attach(false, restored, () => { }, default);
            try
            {
                RenderPanel(reopened, 540, 360, "ModelPickerEditableReload", 1.25);
                AssertPlainModelField(reopened, custom);
                Assert.Equal(Visibility.Visible, reopened.Stored.Visibility);
                Assert.Equal(credential, restored.Current.Translation.Credential);
                Assert.Equal(first.Scope, ModelEndpoint.Resolve(restored.Current.Translation, false).Scope);
                Assert.DoesNotContain("推荐", json);
            }
            finally { reopened.Detach(); }
        }
        finally { card.Detach(); }
    }, 15);

    static void CheckCloudPanels(LogWriter writer)
    {
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var calls = new List<bool>();
        var options = new Options { Services = ModelAccounts.Defaults() };
        var vault = new MemoryVault();
        var window = new MainWindow(options, _ => { }, vault, () => [], new(writer), supportFiles: syntheticSupport);
        var root = (FrameworkElement)window.Content;
        var mt = window.TranslationCard;
        var asr = window.SpeechCard;
        mt.Probe = asr.Probe = (service, _) =>
        {
            calls.Add(service.Voice);
            return Task.FromResult((service.Voice ? "Hello, welcome to the team." : "中路两个 B 点一个", 321L));
        };
        window.NavModels.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        Assert.Equal(["阿里云百炼（北京）", "DeepSeek", "腾讯云 TokenHub（广州）", "硅基流动"], mt.Vendor.Items.Cast<string>());
        Assert.Equal(["阿里云百炼（北京）", "DeepSeek", "腾讯云 TokenHub（广州）", "硅基流动"], asr.Vendor.Items.Cast<string>());
        Assert.Equal("deepseek-flash", mt.Model.Text);
        Assert.Equal(Providers.QwenAudioAsr, asr.Model.Text);
        Assert.Null(window.FindName("RuleNote"));
        Assert.Equal(Visibility.Collapsed, window.Feedback.Visibility);
        Assert.Equal(Visibility.Collapsed, mt.Tenant.Visibility);
        Assert.Equal(Visibility.Visible, asr.Tenant.Visibility);
        Assert.Equal(Visibility.Collapsed, asr.Copy.Visibility);
        RenderPanel(root, 1040, 695, "ModelFresh");
        mt.Vendor.SelectedItem = Providers.Bailian.Name;
        Assert.Equal("qwen-flash", mt.Model.Text);
        Assert.Equal(Visibility.Collapsed, mt.Advanced.Visibility);
        Assert.Equal(Visibility.Collapsed, mt.Destination.Visibility);
        Assert.Equal(Visibility.Collapsed, mt.More.Visibility);
        Assert.Equal(Visibility.Collapsed, mt.Advanced.Visibility);
        Assert.Equal(Visibility.Visible, mt.Tenant.Visibility);
        Assert.True(mt.Model.IsEditable);
        RenderPanel(root, 1040, 695, "ModelBailian");
        mt.Model.Text = "qwen-mt-flash";

        mt.Workspace.Text = "ws-ui-bailian";
        mt.KeyInput.Password = "private";
        Click(asr.Test);
        Assert.Empty(calls);
        Assert.Contains("业务空间", asr.Result.Text);
        Click(mt.Test);
        Assert.Contains("321 ms", mt.Result.Text);
        Assert.Contains("未保存", mt.Result.Text);
        Click(mt.Save);
        Assert.Equal("qwen-mt-flash", window.HomeTranslationModel.Text);
        Assert.Empty(mt.KeyInput.Password);
        asr.Workspace.Text = "ws-ui-bailian";
        Assert.Equal(Visibility.Visible, asr.Copy.Visibility);
        Click(asr.Copy);
        Click(asr.Save);
        Assert.NotEqual(options.Services!.Translation.Credential, options.Services.Speech.Credential);
        Click(asr.Test);
        Assert.Equal(new[] { false, true }, calls);
        Assert.Contains("Hello", asr.Result.Text);
        Click(mt.Test);
        mt.Model.SelectedValue = "qwen-flash";
        Assert.Equal(Visibility.Collapsed, mt.Result.Visibility);
        Assert.Equal(Visibility.Visible, asr.Result.Visibility);
        Click(mt.Save);
        Assert.Equal("qwen-flash", window.HomeTranslationModel.Text);
        RenderPanel(root, 1040, 695, "ModelUpgrade");

        var slow = new TaskCompletionSource<(string, long)>();
        CancellationToken old = default;
        mt.Probe = (_, token) => { old = token; return slow.Task; };
        Click(mt.Test);
        mt.Vendor.SelectedItem = Providers.Tencent.Name;
        Assert.True(old.IsCancellationRequested);
        slow.SetResult(("private stale result", 50));
        Assert.DoesNotContain("stale", mt.Result.Text);
        Assert.Equal("hy-mt3-pro", mt.Model.Text);
        Assert.Equal(Visibility.Visible, mt.KeyInput.Visibility);
        Click(mt.Test);
        Assert.Contains("密钥", mt.Result.Text);
        mt.KeyInput.Password = "private-tencent";
        Assert.True(mt.Vendor.TabIndex < mt.Model.TabIndex && mt.Model.TabIndex < mt.KeyInput.TabIndex &&
            mt.KeyInput.TabIndex < mt.Test.TabIndex && mt.Test.TabIndex < mt.Save.TabIndex);
        mt.Model.Text = "hy4-flash";
        Click(mt.More);
        RenderPanel(root, 778, 535, "ModelAdvanced");
        Assert.True(mt.Address.ActualWidth > 230);
        Assert.True(mt.Protocol.ActualWidth > 160);
        Assert.True(mt.Save.TranslatePoint(new Point(mt.Save.ActualWidth, 0), root).X <= 778);
        Click(mt.Save);
        Assert.Equal("hy4-flash", options.Services.Translation.Model);
        Assert.Equal("hy4-flash", window.HomeTranslationModel.Text);

        // Unsaved warning and undo when switching speech card.
        asr.Vendor.SelectedItem = Providers.Tencent.Name;
        asr.KeyInput.Password = "private-audio";
        window.NavHome.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        Assert.Equal(Visibility.Visible, window.DiscardPanel.Visibility);
        Assert.True(window.NavModels.IsChecked);
        Click(asr.Undo);
        Assert.Equal(Visibility.Collapsed, window.DiscardPanel.Visibility);
        window.NavHome.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        Assert.Empty(asr.KeyInput.Password);
        Assert.True(window.NavHome.IsChecked);
        Assert.DoesNotContain(writer.Recent(), entry => entry.ToString().Contains("Hello") || entry.ToString().Contains("private"));

        // Switching back to a previously saved vendor restores its workspace, model and saved key state without re-typing.
        window.NavModels.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        mt.Vendor.SelectedIndex = 0;
        Assert.Equal("ws-ui-bailian", mt.Workspace.Text);
        Assert.Equal("qwen-flash", mt.Model.Text);
        Assert.Equal(Visibility.Visible, mt.Stored.Visibility);
        Assert.Equal("已保存", mt.KeyStatus.Text);
        Assert.True(mt.Save.IsEnabled);
        Click(mt.Save);
        Assert.Equal("bailian", options.Services.Translation.Provider);
        Assert.Equal("qwen-flash", window.HomeTranslationModel.Text);
        mt.Vendor.SelectedItem = Providers.Tencent.Name;
        Assert.Equal("hy4-flash", mt.Model.Text);
        Assert.Equal("已保存", mt.KeyStatus.Text);
        mt.Vendor.SelectedItem = "DeepSeek";
        asr.Vendor.SelectedItem = "DeepSeek";
        Assert.Equal("deepseek-flash", mt.Model.Text);
        Assert.Equal(Providers.DeepSeekAsr, asr.Model.Text);
        Assert.False(asr.Model.IsEditable);
        Assert.Equal(Visibility.Collapsed, asr.Copy.Visibility);
        mt.Probe = asr.Probe;
        mt.KeyInput.Password = "demo-ds";
        Click(mt.Test);
        Assert.Contains("未保存", mt.Result.Text);
        Click(mt.Save);
        Assert.Equal(Visibility.Visible, asr.Copy.Visibility);
        Click(asr.Copy);
        Click(asr.Test);
        Assert.Contains("Hello", asr.Result.Text);
        Click(asr.Save);
        Assert.Equal("deepseek-flash", window.HomeTranslationModel.Text);
        Assert.Equal(Providers.DeepSeekAsr, window.HomeVoiceModel.Text);
        asr.Vendor.SelectedIndex = 0;
        Assert.True(asr.Model.IsEditable);
        Assert.Equal(Providers.QwenAudioAsr, asr.Model.Text);
        Click(asr.Undo);
        Assert.Equal(Providers.DeepSeekAsr, asr.Model.Text);
        window.Close();
    }

    static void CheckIdleCaptions(MainWindow window, Overlay overlay)
    {
        // Keep the WPF dispatcher running so delayed animations and timers can fire.
        string[] Captions() => new[] { window.Preview, overlay.Board }
            .SelectMany(board => CaptionLines((DockPanel)board.Child))
            .SelectMany(line => line.Children.OfType<StackPanel>())
            .SelectMany(pair => pair.Children.OfType<TextBlock>()).Select(text => text.Text).ToArray();
        var before = Captions();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        timer.Tick += (_, _) => frame.Continue = false;
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        CheckVisibleCaptions(window, overlay, 3);
        Assert.NotEmpty(before);
        Assert.Equal(before, Captions());
    }

    static void CheckLogs(MainWindow window, LogWriter writer)
    {
        var panel = window.Logs;
        writer.NewSession().Warn("message.dropped", "msg=1 source=Chat scan=1 reason=queue_full");
        var log = writer.NewSession();
        log.Info("session.start", "text=True voice=False cloud=True");
        log.Info("ocr.scan", "scan=1 ms=103 lines=3 parsed=2 eligible=2 suppressed=1 new=1 align=latest matched=0 retained=2 history=0 recent=0 registered=2 broadcast=0 system=0 invalid=0");
        log.Info("message.ready", "msg=1 source=Chat scan=1 route=cloud queueMs=0 totalMs=1",
            LogEntry.FormatContent("sample phrase", "示例译文"));
        log.Info("caption.render", "msg=1 source=Chat slot=0 latencyMs=116 overlay=True");
        log.Error("message.failed", new HubException("private response", 429), "msg=10 source=Chat scan=5 stage=translation totalMs=123");
        panel.Refresh();
        panel.Query.Text = "msg=1";
        Assert.Equal(3, panel.Events.Items.Count);
        panel.Latest.IsChecked = true;
        panel.Latest.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.Equal(2, panel.Events.Items.Count);
        string copy = panel.CopyText();
        Assert.Contains($"run={writer.Run} session=2 event=message.ready", copy);
        Assert.True(copy.IndexOf("message.ready", StringComparison.Ordinal) < copy.IndexOf("caption.render", StringComparison.Ordinal));
        Assert.DoesNotContain("msg=10", copy);
        Assert.True(panel.MetadataOnly.IsChecked);
        Assert.DoesNotContain("sample phrase", copy);
        Assert.DoesNotContain("示例译文", copy);
        panel.MetadataOnly.IsChecked = false;
        Assert.Contains("sample phrase", panel.CopyText());
        Assert.Contains("示例译文", panel.CopyText());
        panel.MetadataOnly.IsChecked = true;
        panel.Issues.IsChecked = true;
        panel.Issues.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.Empty(panel.Events.Items);
        Assert.False(panel.Copy.IsEnabled);
        panel.Query.Text = "source=Chat http=429";
        Assert.Single(panel.Events.Items.Cast<LogEntry>());
        Assert.DoesNotContain("private", panel.CopyText());
        panel.Query.Text = "private search";
        Assert.Empty(panel.CopyText());
        panel.Issues.IsChecked = panel.Latest.IsChecked = false;
        panel.Query.Clear();
        panel.Detail.IsChecked = true;
        panel.Detail.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.True(log.Detailed);
        panel.Mark.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        panel.Refresh();
        Assert.StartsWith("log.marker", ((LogEntry)panel.Events.Items[0]).Code);
        Assert.Contains("event=log.marker number=1", panel.CopyText());
    }

    [Fact]
    public Task ExportSelectorsOnlyOfferOrderedMarkersFromOneSession() => ui.RunAsync(_ =>
    {
        var folder = Directory.CreateTempSubdirectory("WayuTests-");
        try
        {
            using var writer = new LogWriter(folder.FullName);
            var panel = new LogPanel();
            panel.Attach(writer, _ => { }, Assert.Fail);
            writer.NewSession();
            writer.Mark();
            writer.NewSession();
            writer.Mark();
            panel.Export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Visible, panel.RangeHint.Visibility);
            Assert.False(panel.SaveRange.IsEnabled);
            panel.Mark.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(panel.SaveRange.IsEnabled);
            Assert.Equal(2, Assert.IsType<LogMarker>(panel.FromMarker.SelectedItem).Number);
            Assert.Equal(3, Assert.IsType<LogMarker>(panel.ToMarker.SelectedItem).Number);
            writer.NewSession();
            writer.Mark();
            panel.Mark.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(4, Assert.IsType<LogMarker>(panel.FromMarker.SelectedItem).Number);
            panel.FromMarker.SelectedIndex = 0;
            Assert.Equal(3, Assert.Single(panel.ToMarker.Items.Cast<LogMarker>()).Number);
            panel.Refresh();
            RenderPanel(panel, 704, 380, "LogRange");
            Assert.True(panel.Events.ActualHeight >= 120);
            Assert.True(panel.FromMarker.ActualWidth >= 170 && panel.ToMarker.ActualWidth >= 170);
            panel.Export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Collapsed, panel.RangePanel.Visibility);
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }, 10);

    static void CheckRecordingPlacement(MainWindow window, Overlay overlay, ReplyPhase phase)
    {
        var source = (HwndSource)PresentationSource.FromVisual(overlay)!;
        var tops = new List<double>();
        var bounds = overlay.RestoreBounds;
        var panel = overlay.Board.Above;
        var previewPanel = window.Preview.Above;
        var rows = CaptionLines((DockPanel)overlay.Board.Child);
        Assert.NotNull(panel);
        Assert.NotNull(previewPanel);
        nint Observe(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
        {
            const int WindowPosChanged = 0x0047, NoSizeOrMove = 3;
            if (msg == WindowPosChanged && (Marshal.ReadInt32(lParam, 2 * IntPtr.Size + 16) & NoSizeOrMove) != NoSizeOrMove)
                tops.Add(overlay.PointToScreen(new Point()).Y);
            return 0;
        }
        source.AddHook(Observe);
        try
        {
            window.SetReplyPhase(phase);
            overlay.UpdateLayout();
        }
        finally { source.RemoveHook(Observe); }
        Assert.Empty(tops);
        Assert.Equal(bounds, overlay.RestoreBounds);
        Assert.Same(panel, overlay.Board.Above);
        Assert.Same(previewPanel, window.Preview.Above);
        Assert.Equal(rows, CaptionLines((DockPanel)overlay.Board.Child));
    }

    static void CheckWaiting(CaptionBoard board)
    {
        Assert.Equal(Visibility.Visible, board.Visibility);
        Assert.InRange(board.ActualHeight, 127, 129);
        Assert.Equal(new Thickness(1), board.BorderThickness);
        Assert.Equal(new CornerRadius(10), board.CornerRadius);
        Assert.Empty(Assert.IsType<DockPanel>(board.Child).Children);
    }

    static TextBlock[] ReplyTexts(CaptionBoard board) =>
        Assert.IsType<Grid>(Assert.IsType<Border>(board.ReplyLine).Child).Children.OfType<TextBlock>()
            .OrderBy(Grid.GetColumn).ToArray();

    static Grid[] CaptionLines(Panel content) =>
        content.Children.Cast<UIElement>().Select(child => child is ScrollViewer scroll ? scroll.Content : child)
            .OfType<StackPanel>().SelectMany(panel => panel.Children.OfType<Grid>()).ToArray();

    static void CheckVisibleCaptions(MainWindow window, Overlay overlay, int count)
    {
        Assert.True(overlay.IsVisible);
        foreach (var board in new[] { window.Preview, overlay.Board })
        {
            var content = Assert.IsType<DockPanel>(board.Child);
            // A delayed animation is already attached while the text is still fully opaque.
            Assert.False(board.HasAnimatedProperties);
            Assert.False(content.HasAnimatedProperties);
            Assert.Equal(Visibility.Visible, board.Visibility);
            Assert.Equal(Visibility.Visible, content.Visibility);
            Assert.Equal(1, board.Opacity);
            Assert.Equal(1, content.Opacity);
            Assert.Equal(count, CaptionLines(content).Length);
        }
    }

    static MemoryVault TranslationVault(Options options)
    {
        var vault = new MemoryVault();
        var store = new ModelStore(options, vault, _ => { });
        store.Save(ModelEndpoint.Resolve(store.Current.Translation, false), "mock", false);
        return vault;
    }

    static void UseOfflineProbes(MainWindow window) =>
        window.TranslationCard.Probe = window.SpeechCard.Probe = (_, _) => Task.FromResult(("测试", 1L));

    static void WaitUntilStarted(MainWindow window)
    {
        WaitFor(() => !Equals(window.StartButton.Content, "取消检测"));
        Assert.True(Equals(window.StartButton.Content, "暂停翻译"), window.Feedback.Text);
    }

    static void WaitUntilStopped(MainWindow window)
    {
        if (!window.StartButton.IsEnabled)
        {
            var frame = new DispatcherFrame();
            var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            timeout.Tick += (_, _) => frame.Continue = false;
            void Changed(object sender, DependencyPropertyChangedEventArgs args) => frame.Continue = false;
            window.StartButton.IsEnabledChanged += Changed;
            timeout.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { timeout.Stop(); window.StartButton.IsEnabledChanged -= Changed; }
        }
        Assert.Equal("开始翻译", window.StartButton.Content);
        Assert.True(window.DictationButton.IsEnabled);
        Assert.True(window.VoiceOutputKeyButton.IsEnabled);
        Assert.Empty(Application.Current.Windows.OfType<Overlay>());
    }

    static void StopSession(MainWindow window)
    {
        Assert.Equal("暂停翻译", window.StartButton.Content);
        window.StartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitUntilStopped(window);
    }

    static void CheckShortcutConflicts()
    {
        // Long saved labels and multiple warnings must fit at minimum window width.
        var options = new Options
        {
            PauseKey = 0x100 | 'W', LockKey = 0x14, HistoryKey = 0x14,
            DictationKey = 0x14, DictationEnabled = true
        };
        var window = new MainWindow(options, _ => { }, new MemoryVault(), () => [], supportFiles: syntheticSupport);
        window.AttachPauseShortcut(new((_, _, _) => false, _ => { }, () => { }));
        var root = (FrameworkElement)window.Content;
        RenderPanel(root, 778, 535, "ShortcutWarning");
        Assert.True(window.PauseWarning.TranslatePoint(new Point(window.PauseWarning.ActualWidth, 0), window.StartButton).X < 0);
        window.PauseWarning.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        RenderPanel(root, 778, 535, "ShortcutConflicts");
        Assert.InRange(window.PauseButton.ActualWidth, 112, 150);
        Assert.True(window.HistoryToggle.TranslatePoint(new Point(window.HistoryToggle.ActualWidth, 0), window.DictationLabel).X <= -16);
        foreach (var hint in new[] { window.PauseHint, window.LockKeyHint, window.HistoryHint })
        {
            Assert.Equal(Visibility.Visible, hint.Visibility);
            Assert.InRange(hint.ActualHeight, 12, 24);
            Assert.True(hint.TranslatePoint(new Point(0, hint.ActualHeight), window.ChatCard).Y < 0);
        }
        window.Close();
    }

    static void CheckTeamListenAlerts(LogWriter writer)
    {
        int privacy = 0, sound = 0;
        var window = new MainWindow(new(), _ => { }, new MemoryVault(), () => [], new(writer), syntheticSupport)
        {
            OpenSoundSettings = () => sound++,
            OpenMicPrivacySettings = () => privacy++
        };
        try
        {
            ClickUi(window.NavSettings);
            var root = (FrameworkElement)window.Content;
            window.ShowListenReport(MainWindow.SarReport("Windows 禁止桌面应用访问麦克风。"), new(writer));
            RenderPanel(root, 778, 535, "AudioCardPrivacy");
            Assert.Equal(Visibility.Visible, window.OpenMicPrivacyButton.Visibility);
            ClickUi(window.OpenMicPrivacyButton);
            Assert.Equal(1, privacy);
            window.ShowListenReport(MainWindow.SarReport("本人麦克风已静音或音量为零。"), new(writer));
            Assert.Equal(Visibility.Visible, window.ListenSoundButton.Visibility);
            ClickUi(window.ListenSoundButton);
            Assert.Equal(1, sound);
            window.ShowListenReport(MainWindow.SarReport(null), new(writer));
            RenderPanel(root, 778, 535, "AudioCardPassHintNarrow");
            Assert.Equal(Visibility.Visible, window.TeamListenPassHint.Visibility);
            Assert.True(window.TeamListenPassHint.TranslatePoint(new Point(window.TeamListenPassHint.ActualWidth, 0), window.AutoConfigureAudioButton).X <= 0);
        }
        finally { window.Close(); }
    }

    static void CheckGlobalShortcut(MainWindow window, Options settings, Func<int> saved)
    {
        int id = 0, registered = 0, modifiers = 0;
        var binding = new PauseShortcut((next, flags, code) =>
        {
            if (code == 0x78) return false;
            (id, registered, modifiers) = (next, code, flags);
            return true;
        }, _ => registered = 0, window.ToggleTranslation);
        window.AttachPauseShortcut(binding);
        Assert.Equal(0x72, registered);
        Assert.Equal(0x4000, modifiers); // MOD_NOREPEAT
        Assert.Equal("开始翻译", window.StartButton.Content);
        int stale = id;
        bool Send(int keyId)
        {
            bool handled = false;
            binding.Receive(0, 0x312, keyId, 0, ref handled);
            return handled;
        }
        void Bind(int key) => window.PauseButton.SelectedItem = PauseShortcut.Choices.Single(k => k.Code == key);
        Bind(0);
        Assert.Equal(0, registered);
        Assert.Empty(AutomationProperties.GetHelpText(window.StartButton));
        Assert.Equal("首次使用或更改配置后会自动测试所需接口，可能计费。\n切换窗口后仍会采集\n选区内英语占一半或以上的聊天和有效语音可能上传并计费", window.StartButton.ToolTip);
        Assert.False(Send(stale));
        Assert.Equal(0, settings.PauseKey);
        Assert.Equal(0, saved());
        Bind(0x100 | 'V');
        Assert.Equal('V', registered);
        Assert.Empty(window.PauseHint.Text);
        foreach (int conflict in new[] { Options.DefaultHistoryKey, Options.DefaultLockKey })
        {
            Bind(conflict);
            Assert.Equal(0, registered);
            Assert.Contains("冲突", window.PauseHint.Text);
        }
        Bind(0x78);
        Assert.Contains("占用", window.PauseHint.Text);
        Assert.Equal(Visibility.Visible, window.PauseWarning.Visibility);
        Assert.Empty(AutomationProperties.GetHelpText(window.StartButton));
        Assert.Equal("首次使用或更改配置后会自动测试所需接口，可能计费。\n切换窗口后仍会采集\n选区内英语占一半或以上的聊天和有效语音可能上传并计费", window.StartButton.ToolTip);
        window.PauseWarning.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.UpdateLayout();
        Assert.True(window.NavSettings.IsChecked);
        Assert.Equal(Visibility.Collapsed, window.PauseWarning.Visibility);
        Assert.True(window.PauseHint.IsVisible);
        Bind(0x100 | 'W');
        window.UpdateLayout();
        Assert.Equal(Visibility.Collapsed, window.PauseHint.Visibility);
        Assert.InRange(window.PauseButton.ActualWidth, 112, 150);
        Assert.Contains("Ctrl+Shift+W", Assert.IsType<string>(window.StartButton.ToolTip));
        Assert.Equal("Ctrl+Shift+W", AutomationProperties.GetHelpText(window.StartButton));
        Assert.Equal(0x4006, modifiers);
        Bind(0x77);
        Assert.Equal(0x77, registered);
        Assert.Equal(0x77, saved());
        Assert.Empty(window.PauseHint.Text);
        window.NavHome.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        Assert.Equal(Visibility.Collapsed, window.PauseWarning.Visibility);
        Assert.False(Send(stale));
        window.Close();
        Assert.False(window.IsVisible);
        Assert.True(Send(id));
        WaitUntilStarted(window);
        Assert.False(window.IsVisible);
        Assert.Equal("暂停翻译", window.StartButton.Content);
        Assert.Single(Application.Current.Windows.OfType<Overlay>()).Opacity = 0;
        Assert.True(Send(id));
        WaitUntilStopped(window);
        Assert.False(window.IsVisible);
        window.RestoreFromTray();
        Bind(Options.DefaultPauseKey);
    }

    static void CheckAreaShortcutFlow(LogWriter writer, SupportFiles? syntheticSupport)
    {
        var areaOptions = new Options();
        int areaId = 0, areaRegistered = 0, areaModifiers = 0, pickedCount = 0, sessionStarts = 0;
        var areaWindow = new MainWindow(areaOptions, _ => { }, TranslationVault(areaOptions), () => [], new(writer), supportFiles: syntheticSupport)
        {
            PickChatAreaFromHotkey = (_, _) =>
            {
                pickedCount++;
                return (ChatFixture.Chat, 1280, 720, "display-hotkey");
            },
            PrepareSession = _ => new(),
            RunSession = async (_, _, ct) =>
            {
                Interlocked.Increment(ref sessionStarts);
                try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            }
        };
        UseOfflineProbes(areaWindow);
        var areaBinding = new PauseShortcut((next, flags, code) =>
        {
            if (code == 0x79) return false;
            (areaId, areaRegistered, areaModifiers) = (next, code, flags);
            return true;
        }, _ => areaRegistered = 0, areaWindow.TriggerAreaSelection, PauseShortcut.AreaIdBase);
        areaWindow.AttachAreaShortcut(areaBinding);
        Assert.Equal(Options.DefaultAreaKey, areaRegistered);
        Assert.Equal(0x4000, areaModifiers);
        Assert.True(areaId > PauseShortcut.AreaIdBase);
        Assert.Contains("F4", Assert.IsType<string>(areaWindow.SelectArea.ToolTip));
        Assert.Contains("右侧滚动条", Assert.IsType<string>(areaWindow.SelectArea.ToolTip));
        Assert.Contains("待输入行", Assert.IsType<string>(areaWindow.SelectArea.ToolTip));

        void BindArea(int key) => areaWindow.AreaButton.SelectedItem = PauseShortcut.Choices.Single(k => k.Code == key);
        BindArea(Options.DefaultPauseKey);
        Assert.Equal(0, areaRegistered);
        Assert.Contains("启停键冲突", areaWindow.AreaKeyHint.Text);
        Assert.Contains("框选键冲突", areaWindow.PauseHint.Text);
        BindArea(0x79);
        Assert.Contains("占用", areaWindow.AreaKeyHint.Text);
        BindArea(Options.DefaultAreaKey);
        Assert.Empty(areaWindow.AreaKeyHint.Text);
        Assert.Empty(areaWindow.PauseHint.Text);

        Assert.Equal(1, Calibration.ScreenIndex(["left", "right"], "RIGHT", "left"));
        Assert.Equal(0, Calibration.ScreenIndex(["left", "right"], "missing", "left"));
        // Paused & hidden (tray) state: hotkey picks the area without showing main window or starting translation.
        areaWindow.Hide();
        areaWindow.TriggerAreaSelection();
        WaitFor(() => pickedCount == 1 && areaOptions.Chat == ChatFixture.Chat);
        Assert.False(areaWindow.IsVisible);
        Assert.Equal("display-hotkey", areaOptions.ChatDisplay);
        Assert.Equal("开始翻译", areaWindow.StartButton.Content);
        Assert.Equal(0, Volatile.Read(ref sessionStarts));

        // Running state: only chat pauses and the original session survives.
        areaWindow.ToggleTranslation();
        WaitFor(() => Volatile.Read(ref sessionStarts) == 1 && (string)areaWindow.StartButton.Content == "暂停翻译");
        areaWindow.TriggerAreaSelection();
        WaitFor(() => pickedCount == 2 && Volatile.Read(ref sessionStarts) == 1 && (string)areaWindow.StartButton.Content == "暂停翻译");
        Assert.False(areaWindow.IsVisible);
        areaWindow.ToggleTranslation();
        WaitUntilStopped(areaWindow);
        areaWindow.Close();
    }

    static void WaitFor(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("Timed out waiting for condition.");
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }
    }

    static void CheckSupport(string folder)
    {
        static void RenderCodes(FrameworkElement panel, string name)
        {
            panel.Measure(new Size(728, double.PositiveInfinity));
            int height = (int)Math.Ceiling(panel.DesiredSize.Height);
            Assert.InRange(height, 350, 395);
            RenderPanel(panel, 728, height, name);
            RenderAtDpi(panel, 728, height, name);
        }

        static void RenderAtDpi(FrameworkElement panel, int logicalWidth, int height, string name)
        {
            if (Environment.GetEnvironmentVariable("WAYU_UI_TEST_DIR") is not { Length: > 0 } output) return;
            foreach (int dpi in new[] { 120, 144, 192 })
            {
                int width = logicalWidth * dpi / 96;
                var image = new RenderTargetBitmap(width, (int)Math.Ceiling(height * dpi / 96d), dpi, dpi, PixelFormats.Pbgra32);
                image.Render(panel);
                SaveRender(image, Path.Combine(output, $"{name}-{width}.png"));
            }
        }

        string? copied = null;
        var files = new SupportFiles(folder, value => copied = value);
        var dialog = new SupportWindow(files, files.ReadGroup());
        Assert.False(dialog.CopyGroup.IsEnabled);
        Assert.Null(dialog.QQ.Content);
        Assert.Null(dialog.WeChat.Content);
        Assert.Null(dialog.Alipay.Content);
        RenderPanel((FrameworkElement)dialog.Content, 728, 372, "SupportEmpty");
        dialog.Close();
        File.WriteAllText(Path.Combine(folder, "qq-group.txt"), "invalid");
        var codes = Directory.CreateDirectory(Path.Combine(folder, "codes")).FullName;
        File.WriteAllText(Path.Combine(codes, "qq.png"), "invalid");
        dialog = new SupportWindow(files, files.ReadGroup());
        Assert.Null(dialog.QQ.Content);
        Assert.False(dialog.CopyGroup.IsEnabled);
        dialog.Close();
        var sample = new string('1', 8);
        File.WriteAllText(Path.Combine(folder, "qq-group.txt"), sample);
        var rectangular = new PngBitmapEncoder();
        rectangular.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 2, 96, 96, PixelFormats.Bgr32, null, new byte[8], 4)));
        using (var file = File.Create(Path.Combine(codes, "qq.png"))) rectangular.Save(file);
        Assert.Null(files.ReadCode("qq"));
        // A plain pixel tests local image loading without adding payment or contact data.
        foreach (var name in new[] { "wechat.png", "alipay.png", "qq.png" })
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr32, null, new byte[4], 4)));
            using var file = File.Create(Path.Combine(codes, name));
            encoder.Save(file);
        }
        dialog = new SupportWindow(files, files.ReadGroup());
        Assert.True(dialog.CopyGroup.IsEnabled);
        foreach (var code in new[] { dialog.QQ, dialog.WeChat, dialog.Alipay })
            Assert.True(Assert.IsAssignableFrom<BitmapSource>(code.Content).IsFrozen);
        dialog.CopyGroup.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(sample, copied);
        Assert.Equal("已复制", dialog.CopyGroup.Content);
        WaitFor(() => Equals("复制群号", dialog.CopyGroup.Content));
        dialog.Close();

        var assets = files;
        var number = sample;
        dialog = new SupportWindow(assets, number);
        var panel = (FrameworkElement)dialog.Content;
        RenderCodes(panel, "Support");
        Assert.Equal("感谢你的支持！", dialog.Thanks.Text);
        Assert.Contains(number, dialog.GroupLabel.Text);
        Assert.Equal(Visibility.Visible, dialog.Cards.Visibility);
        foreach (var button in new[] { dialog.WeChat, dialog.Alipay, dialog.QQ })
        {
            var code = Assert.IsAssignableFrom<BitmapSource>(button.Content);
            Assert.True(code.IsFrozen);
            Assert.InRange(button.ActualWidth, 180, 192);
            Assert.Equal(button.ActualWidth, button.ActualHeight);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Visible, dialog.Zoom.Visibility);
            Assert.Same(code, dialog.ZoomCode.Content);
            RenderCodes(panel, "Zoom" + button.Name);
            dialog.BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Visibility.Collapsed, dialog.Zoom.Visibility);
            Assert.Equal(Visibility.Visible, dialog.Cards.Visibility);
        }
        dialog.CopyGroup.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(number, copied);
        dialog.Close();

        var options = JsonSerializer.Deserialize<Options>("{}")!;
        string saved = "";
        var sidebar = new MainWindow(options, o => saved = JsonSerializer.Serialize(o), new MemoryVault(), () => [], supportFiles: assets);
        Assert.Empty(Application.Current.Windows.OfType<SupportWindow>());
        Assert.Equal(Visibility.Visible, sidebar.SidebarGroup.Visibility);
        Assert.Equal(number, sidebar.SidebarNumber.Content);
        foreach (var code in new[] { sidebar.SidebarWeChat, sidebar.SidebarAlipay })
            Assert.True(Assert.IsAssignableFrom<BitmapSource>(code.Content).IsFrozen);
        RenderPanel((FrameworkElement)sidebar.Content, 1040, 695, "HomeSupport");
        RenderAtDpi((FrameworkElement)sidebar.Content, 1040, 695, "Sidebar");
        copied = null;
        sidebar.CopySidebarGroup.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(number, copied);
        sidebar.FoldSupport.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(options.SupportCollapsed);
        Assert.Equal(Visibility.Collapsed, sidebar.SidebarGroup.Visibility);
        Assert.Null(sidebar.SidebarWeChat.Content);
        Assert.Null(sidebar.SidebarAlipay.Content);
        Assert.Equal(Visibility.Visible, sidebar.SupportButton.Visibility);
        RenderPanel((FrameworkElement)sidebar.Content, 778, 535, "SupportFolded");
        sidebar.Close();
        var restored = new MainWindow(JsonSerializer.Deserialize<Options>(saved)!, o => saved = JsonSerializer.Serialize(o),
            new MemoryVault(), () => [], supportFiles: assets);
        Assert.Equal(Visibility.Collapsed, restored.SidebarGroup.Visibility);
        restored.FoldSupport.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(JsonSerializer.Deserialize<Options>(saved)!.SupportCollapsed);
        Assert.Equal(Visibility.Visible, restored.SidebarGroup.Visibility);
        Assert.NotNull(restored.SidebarWeChat.Content);
        Assert.NotNull(restored.SidebarAlipay.Content);
        restored.Close();

        var failed = new MainWindow(new(), _ => throw new IOException(), new MemoryVault(), () => [],
            supportFiles: new SupportFiles(folder, _ => throw new InvalidOperationException()));
        failed.FoldSupport.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Visibility.Visible, failed.SidebarGroup.Visibility);
        failed.CopySidebarGroup.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Contains("失败", failed.Feedback.Text);
        failed.Close();
    }

    static void CheckLockShortcut(MainWindow window, Options options, Action<int> press)
    {
        const int f1 = 0x70, f2 = 0x71;
        void Bind(int key) => window.LockButton.SelectedItem = window.LockButton.Items.Cast<TalkKey>().Single(k => k.Code == key);
        void Click(CheckBox toggle)
        {
            toggle.IsChecked = !toggle.IsChecked;
            toggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        }
        Assert.Equal("F2", Assert.IsType<TalkKey>(window.LockButton.SelectedItem).Label);
        press(f2);
        Assert.True(options.Locked);
        window.ToggleTranslation();
        WaitUntilStarted(window);
        var overlay = Assert.Single(Application.Current.Windows.OfType<Overlay>());
        overlay.Opacity = 0;
        void Check(bool locked)
        {
            Assert.Equal(locked, options.Locked);
            Assert.Equal(locked, window.LockToggle.IsChecked);
            Assert.Equal(locked, overlay.Locked);
            Assert.Equal(!locked, overlay.IsHitTestVisible);
            Assert.Equal(locked, overlay.Board.BorderBrush.Opacity < 1);
        }

        press(f2); // Already held when the overlay appeared.
        Check(true);
        press(0);
        press(f2);
        Check(false);
        press(f2);
        press(f2);
        press(0);
        Check(false);
        Click(window.LockToggle);
        Check(true);

        Bind(f1);
        Assert.Contains("回看键冲突", window.LockKeyHint.Text);
        press(f1);
        Check(true);
        Assert.Contains("松开收起", window.PreviewHint.Text);
        Click(window.HistoryToggle);
        Assert.Empty(window.LockKeyHint.Text);
        Check(true);
        press(0);
        press(f1);
        Check(false); // Position locking works independently of history.
        press(0);
        Click(window.HistoryToggle);
        Bind(0);
        Assert.Equal(0, options.LockKey);
        press(f2);
        Check(false);
        press('H');
        Bind('H');
        press('H');
        Check(false);
        press(0);
        press('H');
        Check(true);
        press(0);
        Bind(f2);
        options.DictationEnabled = true;
        window.DictationButton.SelectedItem = TalkKey.Choices.Single(k => k.Code == f2);
        Assert.Contains("录音键冲突", window.LockKeyHint.Text);
        press(f2);
        Check(true);
        press(0);
        options.DictationEnabled = false;
        window.DictationButton.SelectedIndex = 0;
        Assert.Empty(window.LockKeyHint.Text);
        var stable = overlay.CaptionPosition;
        overlay.Top = SystemParameters.PrimaryScreenHeight;
        StopSession(window);
        Assert.Equal(stable.Y, options.Top);
        Assert.Empty(Application.Current.Windows.OfType<Overlay>());
    }

    static void CheckHistory(MainWindow window, Options options, Action<int> press)
    {
        const int f1 = 0x70, f8 = 0x77, f9 = 0x78;
        Assert.Equal(f1, options.HistoryKey);
        Assert.Contains("按住 F1 回看", window.PreviewHint.Text);
        Assert.Equal("按住回看最近 8 条字幕，默认 F1", window.HistoryButton.ToolTip);
        window.ToggleTranslation();
        WaitUntilStarted(window);
        window.DisplayMessage(new(1, 1, Source.Chat, "队友", "wait", "等等"));
        var overlay = Assert.Single(Application.Current.Windows.OfType<Overlay>());
        overlay.Opacity = 0;
        var content = (DockPanel)overlay.Board.Child;
        double Anchor() => CaptionLines(content)[^3].PointToScreen(new Point()).Y;
        double PreviewBottom() => window.Preview.PointToScreen(new Point(0, window.Preview.ActualHeight)).Y;
        void Count(int count) => CheckVisibleCaptions(window, overlay, count);
        press(f1);
        Count(1);
        press(0);
        for (int id = 2; id <= 10; id++)
            window.DisplayMessage(new(id, id, id % 2 == 0 || id % 3 == 0 ? Source.Chat : Source.Voice,
                id % 3 == 0 ? "我" : "队友", "wait", $"等一下 {id}")
                { Channel = id is 3 or 4 ? "全體" : "队伍" });
        overlay.UpdateLayout();
        Count(3);
        DragOverlay(overlay, () => overlay.Top = SystemParameters.WorkArea.Bottom - overlay.ActualHeight - 40);
        var original = overlay.RestoreBounds;
        double anchor = Anchor();
        press(f8);
        Count(3);
        press(f9);
        Count(3);
        double previewBottom = PreviewBottom();
        double previewHeight = window.Preview.ActualHeight;
        press(f1);
        Count(8);
        Assert.True(overlay.Top < original.Top);
        Assert.InRange(Math.Abs(anchor - Anchor()), 0, 1);
        Assert.Equal(previewBottom, PreviewBottom());
        Assert.True(window.Preview.ActualHeight > previewHeight);
        Assert.True(window.PreviewScroll.ScrollableHeight > 0);
        Assert.Equal(original.Width, overlay.RestoreBounds.Width);
        Assert.True(overlay.Locked);
        var oldest = CaptionLines(content)[0];
        var first = (StackPanel)oldest.Children[^1];
        Assert.Equal("等一下 3", Assert.IsType<TextBlock>(first.Children[0]).Text);
        foreach (var shown in new[] { content, (DockPanel)window.Preview.Child })
        {
            var history = CaptionLines(shown);
            Assert.Equal(8, history.Length);
            Assert.Equal(new[] { "我·全体", "全体玩家", "队伍", "我" }, history.Take(4)
                .Select(row => Assert.Single(row.Children.OfType<TextBlock>()).Text));
            Assert.Equal(Color.FromRgb(0xEA,0xEE,0xB2), Ink(Assert.Single(history[0].Children.OfType<TextBlock>())));
            Assert.Equal(Color.FromRgb(0xF0,0x5C,0x57), Ink(Assert.Single(history[1].Children.OfType<TextBlock>())));
            Assert.All(history.Take(7), row => Assert.Single(((StackPanel)row.Children[^1]).Children));
        }
        press(f1);
        Assert.Same(oldest, CaptionLines(content)[0]);
        window.OpacitySlider.Value = 35;
        Assert.Equal(original.Top, options.Top!.Value, 3);
        window.OpacitySlider.Value = 30;
        RenderPanel((FrameworkElement)window.Content, 1040, 695, "History");
        press(0);
        Count(3);
        Assert.Equal(original, overlay.RestoreBounds);

        window.ReserveReplyArea(true);
        var reply = new Message(99, 99, Source.Dictation, "我", "等我", "Wait") { Copy = CopyResult.Copied };
        window.DisplayMessage(reply with { Translation = new string('W', 1200) });
        Assert.InRange(Math.Abs(anchor - Anchor()), 0, 1);
        var wrapped = ReplyTexts(overlay.Board)[1];
        Assert.Equal(18, wrapped.FontSize);
        Assert.Equal(1200, wrapped.Text.Length);
        Assert.True(Assert.IsType<ScrollViewer>(overlay.Board.ReplyViewport).ScrollableHeight > 0);
        Assert.True(wrapped.ActualHeight > wrapped.FontSize * 3);
        Assert.Equal(TextTrimming.None, wrapped.TextTrimming);
        press(f1);
        Count(8);
        Assert.Null(overlay.Board.ReplyLine);
        Assert.Null(window.Preview.ReplyLine);
        Assert.Equal(-1, window.DisplayMessage(reply with { Id = 100 }));
        window.SetReplyPhase(ReplyPhase.Recording);
        Assert.Null(overlay.Board.ReplyLine);
        Assert.Null(window.Preview.ReplyLine);
        window.SetReplyPhase(ReplyPhase.Idle);
        press(0);
        Count(3);
        Assert.Null(overlay.Board.ReplyLine);
        Assert.Null(window.Preview.ReplyLine);
        Assert.InRange(Math.Abs(anchor - Anchor()), 0, 1);

        window.ReserveReplyArea(false);
        window.HistoryButton.SelectedItem = window.HistoryButton.Items.Cast<TalkKey>().Single(k => k.Code == f9);
        Assert.Equal(f9, options.HistoryKey);
        options.DictationEnabled = true;
        window.DictationButton.SelectedItem = TalkKey.Choices.Single(k => k.Code == f9);
        Assert.Contains("冲突", window.HistoryHint.Text);
        press(f9);
        Count(3);
        options.DictationEnabled = false;
        window.DictationButton.SelectedIndex = 0;
        press(f9);
        Count(8);
        Assert.Equal(7, window.DisplayMessage(new(11, 11, Source.Chat, "我", "Wait for me",
            "等大家都到了以后再一起走，先别着急，注意身后的动静。")));
        window.FontSlider.Value = 24;
        Assert.InRange(Math.Abs(anchor - Anchor()), 0, 1);
        Count(8);
        window.FontSlider.Value = 18;
        press(0);
        Count(3);
        Assert.InRange(Math.Abs(anchor - Anchor()), 0, 1);

        DragOverlay(overlay, () => overlay.Top = SystemParameters.WorkArea.Top + 64);
        anchor = Anchor();
        press(f9);
        Count(8);
        Assert.True(overlay.Top >= 0);
        Assert.InRange(Math.Abs(anchor - Anchor()), 0, 1);
        window.HistoryToggle.IsChecked = false;
        window.HistoryToggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.False(window.HistoryButton.IsEnabled);
        Assert.False(options.HistoryEnabled);
        Assert.Equal(f9, options.HistoryKey);
        Assert.DoesNotContain("F9", window.PreviewHint.Text);
        Count(3);
        press(f9);
        Count(3);
        press(0);
        window.HistoryToggle.IsChecked = true;
        window.HistoryToggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.True(window.HistoryButton.IsEnabled);
        Assert.Contains("F9", window.PreviewHint.Text);
        press(f9);
        Count(8);
        window.HistoryButton.SelectedItem = window.HistoryButton.Items.Cast<TalkKey>().Single(k => k.Code == 'G');
        Count(3);
        press(f1);
        Count(3);
        press('G');
        Count(8);
        press(0);
        Count(3);
        window.HistoryButton.SelectedItem = window.HistoryButton.Items.Cast<TalkKey>().Single(k => k.Code == f8);
        press(f8);
        Count(8);
        press(0);
        window.HistoryButton.SelectedItem = window.HistoryButton.Items.Cast<TalkKey>().Single(k => k.Code == f1);
        DragOverlay(overlay, () => overlay.Top = SystemParameters.WorkArea.Top);
        anchor = Anchor();
        press(f1);
        for (int id = 12; id <= 19; id++)
            window.DisplayMessage(new(id, id, Source.Voice, "队友", "wait", "等大家都到了以后再一起走，先别着急，等我一下。"));
        press(0);
        Count(3);
        Assert.InRange(Math.Abs(anchor - Anchor()), 0, 1);
        Assert.True(overlay.Top >= 0);
        DragOverlay(overlay, () => overlay.Top = SystemParameters.WorkArea.Top + 64);
        window.FontSlider.Value = 19;
        window.FontSlider.Value = 18;
        overlay.UpdateLayout();
        var before = overlay.RestoreBounds;
        anchor = Anchor();
        for (int i = 0; i < 5; i++)
        {
            press(f1);
            Assert.InRange(overlay.Top, 0, before.Top);
            Assert.InRange(Math.Abs(anchor - Anchor()), 0, 1);
            Assert.True(CaptionLines(content)[0].TranslatePoint(new Point(), overlay.Board).Y >= 0);
            press(0);
            Assert.Equal(before, overlay.RestoreBounds);
        }
        press(f1);
        Count(8);
        StopSession(window);
        Assert.Equal(64 + SystemParameters.WorkArea.Top, options.Top!.Value, 3);
        press(0);
        Assert.Empty(Application.Current.Windows.OfType<Overlay>());
    }

    static void CheckDictation(MainWindow window, Options options)
    {
        void Toggle(bool enabled)
        {
            window.DictationToggle.IsChecked = enabled;
            window.DictationToggle.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        }
        Assert.False(window.DictationToggle.IsChecked);
        Assert.Equal(5, Assert.IsType<TalkKey>(window.DictationButton.SelectedItem).Code);
        Toggle(true);
        Assert.True(window.Mic.IsEnabled);
        Assert.True(options.DictationEnabled);
        Assert.False(options.TeamVoiceEnabled);
        Assert.Contains("填写语音识别密钥", window.DirectionHint.Text);
        window.Mic.SelectedIndex = 0;
        Assert.True(window.HasPendingSarChanges);
        window.StartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        AwaitBlocked(window);
        Assert.Equal("mic", options.Microphone);
        Assert.Contains("密钥", window.Feedback.Text);
        Assert.Equal("开始翻译", window.StartButton.Content);
        window.NavHome.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
        window.SpeechCard.Workspace.Text = "ws-mock-test";
        window.SpeechCard.KeyInput.Password = "mock-speech";
        Assert.True(window.SpeechCard.TrySave(), window.SpeechCard.Result.Text);
        Assert.Contains("Mouse4", window.DirectionHint.Text);
        window.DictationButton.SelectedItem = TalkKey.Choices.Single(k => k.Code == options.LockKey);
        Assert.Contains("录音键冲突", window.LockKeyHint.Text);
        window.DictationButton.SelectedIndex = 0;
        Assert.Empty(window.LockKeyHint.Text);
        window.DictationButton.SelectedItem = TalkKey.Choices.Single(k => k.Code == 'V');
        Assert.Contains("按住 V", window.DirectionHint.Text);
        window.DictationButton.SelectedItem = TalkKey.Choices.Single(k => k.Code == options.HistoryKey);
        Assert.Contains("冲突", window.HistoryHint.Text);
        window.DictationButton.SelectedIndex = 1;
        Assert.Equal(6, options.DictationKey);
        Assert.Contains("Mouse5", window.DirectionHint.Text);
        window.DictationButton.SelectedIndex = 0;
        Toggle(false);
        window.ToggleTranslation();
        WaitUntilStarted(window);
        window.ReserveReplyArea(true);
        window.DisplayMessage(new(101, 101, Source.Chat, "队友", "wait", "等等"));
        var overlay = Assert.Single(Application.Current.Windows.OfType<Overlay>());
        overlay.Opacity = 0;
        var reply = new Message(103, 103, Source.Dictation, "我", "先别转点，等我去 B。", "Don't rotate yet. Wait for me to go B.");
        window.DisplayMessage(new(102, 102, Source.Chat, "队友", "Two mid", "中路两个"));
        var beforeRecording = overlay.RestoreBounds;
        CheckRecordingPlacement(window, overlay, ReplyPhase.Preparing);
        Assert.Equal("准备中", ReplyTexts(overlay.Board)[^1].Text);
        CheckRecordingPlacement(window, overlay, ReplyPhase.Recording);
        var fixedLine = overlay.Board.ReplyLine;
        var fixedText = ReplyTexts(overlay.Board);
        var statusPosition = fixedText[^1].PointToScreen(new Point(0, 0)).Y;
        var fixedRows = CaptionLines((DockPanel)overlay.Board.Child);
        CheckRecordingPlacement(window, overlay, ReplyPhase.Translating);
        window.DisplayMessage(reply with { Copy = CopyResult.Copied });
        window.UpdateLayout();
        overlay.UpdateLayout();
        foreach (var board in new[] { window.Preview, overlay.Board })
        {
            var content = (DockPanel)board.Child;
            Assert.Equal(2, CaptionLines(content).Length);
            var line = Assert.IsType<Border>(board.ReplyLine);
            var viewport = Assert.IsType<ScrollViewer>(board.ReplyViewport);
            Assert.Same(line, viewport.Content);
            Assert.True(viewport.TranslatePoint(new Point(0, viewport.ActualHeight), CaptionLines(content)[0]).Y <= 0);
            var text = ReplyTexts(board);
            Assert.Equal(new[] { "转译", reply.Translation, reply.Original, "英文已复制" }, text.Select(t => t.Text));
            Assert.True(text[2].TranslatePoint(new Point(), text[1]).Y >= text[1].ActualHeight);
            Assert.Equal(TextWrapping.Wrap, text[2].TextWrapping);
            Assert.Equal(TextTrimming.None, text[2].TextTrimming);
            Assert.Equal("中译英", AutomationProperties.GetHelpText(text[0]));
            Assert.Equal(Color.FromRgb(0xB6, 0xEE, 0xFF), Ink(text[0]));
            Assert.Equal(Colors.White, Ink(text[1]));
            Assert.Equal(TextWrapping.Wrap, text[1].TextWrapping);
            Assert.Equal(options.Font, text[1].FontSize);
            Assert.Equal(TextTrimming.None, text[1].TextTrimming);
            Assert.Equal("瓦语", Assert.Single(content.Children.OfType<TextBlock>()).Text);
        }
        Assert.Equal(fixedText, ReplyTexts(overlay.Board));
        Assert.True(fixedText[^1].PointToScreen(new Point(0, 0)).Y <= statusPosition);
        RenderPanel((FrameworkElement)window.Content, 1040, 695, "Dictation");
        window.ShowVoiceOutputResult(reply.Id - 1, VoiceOutputResult.Failed);
        Assert.Equal("英文已复制", ReplyTexts(window.Preview)[^1].Text);
        long now = Environment.TickCount64;
        window.DisplayMessage(reply with { Copy = CopyResult.Copied });
        long shown = Environment.TickCount64;
        window.PollReply(now + 4999);
        Assert.Equal(1, window.Preview.ReplyLine!.Opacity);
        window.PollReply(shown + 5125);
        Assert.InRange(overlay.Board.ReplyLine!.Opacity, 0.001, 0.5);
        Assert.Equal(overlay.Board.ReplyLine.Opacity, window.Preview.ReplyLine.Opacity);
        CheckRecordingPlacement(window, overlay, ReplyPhase.Recording);
        window.ShowVoiceOutputResult(reply.Id, VoiceOutputResult.Played);
        window.PollReply(shown + 5250);
        Assert.Null(overlay.Board.Reply);
        Assert.Null(window.Preview.Reply);
        CheckVisibleCaptions(window, overlay, 2);
        RenderPanel((FrameworkElement)window.Content, 1040, 695, "Recording");
        foreach (var board in new[] { window.Preview, overlay.Board })
        {
            Assert.Equal("录音中", ReplyTexts(board)[^1].Text);
        }
        double recordingHeight = overlay.ActualHeight;
        window.SetReplyPhase(ReplyPhase.Translating);
        window.PollReply(Environment.TickCount64 + 8000);
        foreach (var board in new[] { window.Preview, overlay.Board })
        {
            Assert.Equal("翻译中", ReplyTexts(board)[^1].Text);
            Assert.Equal(1, board.ReplyLine!.Opacity);
        }
        Assert.Equal(recordingHeight, overlay.ActualHeight);
        double top = overlay.Top;
        window.SetReplyPhase(ReplyPhase.Recording);
        Assert.Equal(top, overlay.Top);
        Assert.Equal(recordingHeight, overlay.ActualHeight);
        Assert.Equal("录音中", ReplyTexts(overlay.Board)[^1].Text);
        window.SetReplyPhase(ReplyPhase.Translating);
        now = Environment.TickCount64;
        window.DisplayMessage(reply with { Copy = CopyResult.Changed });
        window.SetReplyPhase(ReplyPhase.Idle);
        Assert.Equal(ReplyPhase.Idle, overlay.Board.Phase);
        long displayed = Environment.TickCount64;
        Assert.Contains("未复制", ReplyTexts(window.Preview)[^1].Text);
        Assert.Equal(beforeRecording, overlay.RestoreBounds);
        Assert.Same(fixedLine, overlay.Board.ReplyLine);
        Assert.Equal(fixedRows, CaptionLines((DockPanel)overlay.Board.Child));
        window.DisplayMessage(new(104, 104, Source.Voice, "队友", "Wait", "等等"));
        window.PollReply(now + 4999);
        Assert.Equal(1, window.Preview.ReplyLine!.Opacity);
        window.PollReply(displayed + 5250);
        Assert.Null(window.Preview.ReplyLine);
        Assert.Null(overlay.Board.ReplyLine);
        window.DisplayMessage(reply with { JapaneseOutput = true, Translation = "待って", Copy = CopyResult.Copied });
        foreach (var board in new[] { window.Preview, overlay.Board })
        {
            var japanese = ReplyTexts(board);
            Assert.Equal(new[] { "转译", "待って", reply.Original, "日文已复制" }, japanese.Select(t => t.Text));
            Assert.Equal("中译日", AutomationProperties.GetHelpText(japanese[0]));
        }
        window.PollReply(Environment.TickCount64 + 5125);
        now = Environment.TickCount64;
        window.DisplayMessage(reply with { Id = 105, Translation = "Wait", Copy = CopyResult.Copied });
        window.PollReply(now + 4999);
        foreach (var board in new[] { window.Preview, overlay.Board })
        {
            Assert.Equal("Wait", board.Reply!.Translation);
            Assert.Equal(1, board.ReplyLine!.Opacity);
            Assert.Equal(new[] { "转译", "Wait", reply.Original, "英文已复制" }, ReplyTexts(board).Select(t => t.Text));
        }
        Assert.Same(fixedLine, overlay.Board.ReplyLine);
        var finalBounds = overlay.RestoreBounds;
        var finalRows = CaptionLines((DockPanel)overlay.Board.Child);
        window.PollReply(Environment.TickCount64 + 5250);
        Assert.Equal(finalRows, CaptionLines((DockPanel)overlay.Board.Child));
        Assert.Equal(finalBounds, overlay.RestoreBounds);
        Assert.All(fixedText.Skip(1), text => Assert.Empty(text.Text));
        Assert.Null(overlay.Board.ReplyLine);
        Assert.Null(window.Preview.ReplyLine);
        CheckVisibleCaptions(window, overlay, 3);
        var lines = CaptionLines((DockPanel)window.Preview.Child);
        Assert.Equal("中路两个", Assert.Single(((StackPanel)lines[^2].Children[^1]).Children.OfType<TextBlock>()).Text);
        Assert.Equal(new[] { "等等", "Wait" }, ((StackPanel)lines[^1].Children[^1]).Children.OfType<TextBlock>().Select(t => t.Text));
        StopSession(window);
        Toggle(false);
        Assert.True(window.Mic.IsEnabled);
    }

    static void CheckPersistentCaptions(MainWindow window, Overlay overlay)
    {
        var text = Assert.IsType<DockPanel>(overlay.Board.Child);
        var previewText = Assert.IsType<DockPanel>(window.Preview.Child);
        var background = overlay.Board.Background;
        overlay.Lock(false);
        var author = new ChatAuthor("Player") { Id = 1, CurrentRoute = new("所有玩家", false) };
        var first = new Message(1, 10, Source.Chat, "Player", "wait", "等等") { Channel = "所有玩家", Author = author };
        Assert.Equal(0, window.DisplayMessage(first));
        author.Revision = first with { Original = "wall", Translation = "冰墙" };
        foreach (var name in new[] { "我", "Player" })
        {
            author.Name = name;
            window.RefreshChatAuthor(author);
            foreach (var panel in new[] { text, previewText })
            {
                var line = Assert.Single(CaptionLines(panel));
                var label = Assert.Single(line.Children.OfType<TextBlock>());
                Assert.Equal(name == "我" ? "我·全体" : "全体玩家", label.Text);
                Assert.Equal(name == "我" ? Color.FromRgb(0xEA,0xEE,0xB2) : Color.FromRgb(0xF0,0x5C,0x57), Ink(label));
                var pair = Assert.IsType<StackPanel>(line.Children[^1]);
                Assert.Equal(new[] { "冰墙", "wall" }, pair.Children.OfType<TextBlock>().Select(t => t.Text));
            }
        }
        author.CurrentRoute = new("队伍", true);
        window.RefreshChatAuthor(author);
        foreach (var panel in new[] { text, previewText })
        {
            var line = Assert.Single(CaptionLines(panel));
            var label = Assert.Single(line.Children.OfType<TextBlock>());
            Assert.Equal("队伍", label.Text);
            Assert.Equal(Color.FromRgb(0x9A,0xC6,0xDA), Ink(label));
        }
        first = first with { Author = null };
        overlay.UpdateLayout();
        Assert.InRange(overlay.ActualHeight, 127, 129);
        Assert.True(overlay.IsExcludedFromDuplication);
        CheckVisibleCaptions(window, overlay, 1);
        window.FontSlider.Value = 19;
        Assert.Equal(0, window.DisplayMessage(first));
        CheckVisibleCaptions(window, overlay, 1);
        Assert.Equal(1, window.DisplayMessage(first with { Id = 2, At = 30 }));
        CheckVisibleCaptions(window, overlay, 2);

        var voice = new Message(3, 20, Source.Voice, "队友", "wait", "等大家都到了以后再一起走，先别着急，注意身后的动静。");
        Assert.Equal(1, window.DisplayMessage(voice));
        Assert.Equal(-1, window.DisplayMessage(first with { Id = 4, At = 1 }));
        overlay.UpdateLayout();
        Assert.True(overlay.ActualHeight > 135);
        CheckVisibleCaptions(window, overlay, 3);
        Assert.Same(background, overlay.Board.Background);
        Assert.Equal(0.75, overlay.Board.Background.Opacity);
        Assert.True(overlay.IsExcludedFromDuplication);
        RenderPanel((FrameworkElement)window.Content, 1040, 695, "LiveCaptions");
        window.FontSlider.Value = 18;
        Assert.Equal(1, window.DisplayMessage(voice));
        CheckVisibleCaptions(window, overlay, 3);
        Assert.Equal(2, window.DisplayMessage(voice with { Id = 5, At = 40, Source = Source.Chat, Speaker = "我" }));
        CheckVisibleCaptions(window, overlay, 3);
        Assert.True(overlay.IsExcludedFromDuplication);
        foreach (var content in new[] { text, previewText })
        {
            var activeLabels = CaptionLines(content).Select(line => Assert.Single(line.Children.OfType<TextBlock>())).ToArray();
            Assert.Equal(new[] { "队伍", "全体玩家", "我" }, activeLabels.Select(label => label.Text));
            Assert.Equal(new[] { Color.FromRgb(0x9A,0xC6,0xDA), Color.FromRgb(0xF0,0x5C,0x57),
                Color.FromRgb(0xEA,0xEE,0xB2) }, activeLabels.Select(Ink));
            Assert.Equal("瓦语", Assert.Single(content.Children.OfType<TextBlock>()).Text);
        }
        overlay.Lock(true);
    }

    static Color Ink(TextBlock text) => Assert.IsType<SolidColorBrush>(text.Foreground).Color;

    static void CheckCaptionLayout()
    {
        var board = new CaptionBoard();
        var content = Assert.IsType<DockPanel>(board.Child);
        void Layout(Caption[] rows, double font = 18)
        {
            board.Render(rows, font);
            board.Measure(new Size(405, 500));
            board.Arrange(new Rect(0, 0, 405, board.DesiredSize.Height));
            if (rows.Length == 0) return;
            var brand = Assert.Single(content.Children.OfType<TextBlock>());
            Assert.Equal("瓦语", brand.Text);
            var corner = brand.TranslatePoint(new Point(0, brand.ActualHeight), content);
            Assert.Equal(0, corner.X, 1);
            Assert.Equal(new CornerRadius(10), board.CornerRadius);
            Assert.Equal(content.ActualHeight, corner.Y, 1);
            var last = CaptionLines(content)[^1];
            Assert.True(last.TranslatePoint(new Point(0, last.ActualHeight), brand).Y <= 0);
            var stack = Assert.Single(content.Children.OfType<StackPanel>());
            Assert.Equal(rows.Length - 1, stack.Children.OfType<Border>().Count());
        }
        static TextBlock Label(Grid line) => Assert.Single(line.Children.OfType<TextBlock>());
        static void CheckBilingual(Grid line, string chinese, string english)
        {
            var pair = Assert.IsAssignableFrom<Panel>(line.Children[^1]);
            Assert.Equal(2, pair.Children.Count);
            var translation = Assert.IsType<TextBlock>(pair.Children[0]);
            var original = Assert.IsType<TextBlock>(pair.Children[1]);
            Assert.Equal(chinese, translation.Text);
            Assert.Equal(english, original.Text);
            var offset = original.TranslatePoint(new Point(), translation);
            Assert.Equal(0, offset.X);
            Assert.True(offset.Y >= translation.ActualHeight);
        }
        Layout(CaptionBoard.Sample());
        Assert.InRange(board.ActualHeight, 128, 166);
        var lines = CaptionLines(content);
        Assert.Equal(3, lines.Length);
        var labels = lines.Select(Label).ToArray();
        static TextBlock[] Body(Grid line) => Assert.IsType<StackPanel>(line.Children[^1]).Children.Cast<TextBlock>().ToArray();
        Assert.All(lines.SelectMany(Body), text => Assert.Equal(Colors.White, Ink(text)));
        Assert.Single(lines.Select(l => l.Children[^1].TranslatePoint(new Point(), board).X).Distinct());
        Assert.All(lines.Take(2), line => Assert.Single(Assert.IsAssignableFrom<Panel>(line.Children[^1]).Children.Cast<UIElement>()));
        var sample = CaptionBoard.Sample()[^1];
        if (sample.Secondary is { } secondary) CheckBilingual(lines[2], sample.Primary, secondary);

        // The latest caption used to paint an opaque background over the global one.
        var image = new RenderTargetBitmap(405, (int)Math.Ceiling(board.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        image.Render(board);
        var column = new byte[image.PixelHeight * 4];
        image.CopyPixels(new Int32Rect(300, 0, 1, image.PixelHeight), column, 4, 0);
        int alpha = (int)Math.Round(255 * Options.DefaultBackgroundOpacity / 100d);
        foreach (var line in lines)
        {
            int top = (int)Math.Ceiling(line.TranslatePoint(new Point(), board).Y);
            foreach (int y in Enumerable.Range(top, (int)line.ActualHeight))
                Assert.InRange(column[4 * y + 3], alpha - 1, alpha + 1);
        }

        Layout([]);
        CheckWaiting(board);
        Layout([new(new(1, 1, Source.Voice, "队友", "wait", "等等"), true)]);
        Assert.InRange(board.ActualHeight, 127, 129);
        var voice = Assert.Single(CaptionLines(content));
        Assert.Equal("队伍", Label(voice).Text);
        CheckBilingual(voice, "等等", "wait");
        Assert.Equal(Color.FromRgb(0x9A, 0xC6, 0xDA), Ink(Label(voice)));
        Assert.All(Body(voice), text => Assert.Equal(Colors.White, Ink(text)));
        var voiceInk = Body(voice).Select(Ink).ToArray(); // Layout rebinds the same grid.
        Layout([new(new(1, 1, Source.Chat, "Young", "Behind you", "在你身后"), false),
            new(new(2, 2, Source.Chat, "You", "wait", "等等"), false),
            new(new(3, 3, Source.Chat, "我", "Please wait for everyone before going B.",
                "等大家都到了以后再一起走，先别着急，注意身后的动静。"), true)], 24);
        Assert.Equal(new[] { "队伍", "队伍", "我" }, CaptionLines(content).Select(l => Label(l).Text));
        Assert.Equal(voiceInk, Body(CaptionLines(content)[^1]).Select(Ink));
        Layout([new(new(1, 1, Source.Chat, "ME", "wait", "等等"), false),
            new(new(2, 2, Source.Chat, "我 （聖祈）", "Behind you", "在你身后"), true)], 15);
        Assert.Equal(new[] { "队伍", "我" }, CaptionLines(content).Select(line => Label(line).Text));
        CheckBilingual(CaptionLines(content)[^1], "在你身后", "Behind you");
        foreach (string channel in new[] { "全體", "全体", "所有玩家", "全體玩家", "全体玩家" })
        {
            var others = new Message(1, 1, Source.Chat, "Other", "???", "???")
                { Channel = channel, OriginalOnly = true };
            var self = new Message(2, 2, Source.Chat, "我", "???", "???")
                { Channel = channel, TeamColor = true, OriginalOnly = true };
            var teammate = new Message(3, 3, Source.Chat, "Third", "wait", "等等")
                { Channel = "队伍" };
            foreach (double font in new[] { 15d, 24d })
            {
                Layout([new(others, false), new(self, false), new(teammate, true)], font);
                var layout = CaptionLines(content);
                Assert.Equal(new[] { "全体玩家", "我·全体", "队伍" }, layout.Select(line => Label(line).Text));
                Assert.Equal(new[] { Color.FromRgb(0xF0,0x5C,0x57), Color.FromRgb(0xEA,0xEE,0xB2),
                    Color.FromRgb(0x9A,0xC6,0xDA) }, layout.Select(line => Ink(Label(line))));
                Assert.Single(Body(layout[0]));
                Assert.Single(Body(layout[1]));
                Assert.All(layout.SelectMany(Body), text => Assert.Equal(Colors.White, Ink(text)));
                foreach (var line in layout.Take(2))
                {
                    var front = Label(line);
                    var width = new TextBlock { Text = front.Text, FontFamily = front.FontFamily, FontWeight = front.FontWeight,
                        FontSize = front.FontSize, Language = front.Language };
                    width.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    Assert.True(width.DesiredSize.Width <= front.ActualWidth + 1);
                    Assert.True(front.ActualWidth <= Body(line)[0].TranslatePoint(new Point(), line).X);
                }
            }
        }
        var allyAll = new Message(1, 1, Source.Chat, "菲德", "G", "G")
            { Channel = "所有玩家", TeamColor = true, OriginalOnly = true };
        Layout([new(allyAll, true)]);
        var allyLabel = Label(Assert.Single(CaptionLines(content)));
        Assert.Equal("全体玩家", allyLabel.Text);
        Assert.Equal(Color.FromRgb(0x9A, 0xC6, 0xDA), Ink(allyLabel));
        Layout([new(new Message(1, 1, Source.Chat, "You", "???", "???")
            { Channel = "All", OriginalOnly = true }, true)]);
        var unrecognized = Label(Assert.Single(CaptionLines(content)));
        Assert.Equal("队伍", unrecognized.Text);
        Assert.Equal(Color.FromRgb(0x9A,0xC6,0xDA), Ink(unrecognized));
        Layout([]);
        CheckWaiting(board);

        var samples = CaptionBoard.Sample();
        CheckReplyFade(samples);

        var eight = Enumerable.Range(0, 8).Select(i => new Caption(samples[i % samples.Length].Message, i == 7)).ToArray();
        void CheckStatus(string expected)
        {
            var brand = Assert.Single(content.Children.OfType<TextBlock>());
            Assert.Equal("瓦语", brand.Text);
            var brandBottom = brand.TranslatePoint(new Point(0, brand.ActualHeight), content);
            Assert.Equal(0, brandBottom.X, 1);
            Assert.Equal(content.ActualHeight, brandBottom.Y, 1);
            var status = ReplyTexts(board)[^1];
            Assert.Equal(expected, status.Text);
            Assert.InRange(status.TranslatePoint(new Point(status.ActualWidth, 0), content).X, content.ActualWidth - 1, content.ActualWidth + 1);
            Assert.True(status.TranslatePoint(new Point(0, status.ActualHeight), CaptionLines(content)[0]).Y <= 0);
        }

        void RenderCase(Caption[] rows, string name, string? expected = null)
        {
            board.ReserveReply = board.HasReplyLine;
            board.Render(rows, 18);
            board.Measure(new Size(405, 700));
            RenderPanel(board, 405, (int)Math.Ceiling(board.DesiredSize.Height), name);
            Assert.Equal(rows.Length, CaptionLines(content).Length);
            if (board.Reply != null)
            {
                var chinese = ReplyTexts(board)[2];
                double bottom = chinese.TranslatePoint(new Point(0, chinese.ActualHeight), board).Y;
                Assert.True(bottom <= board.Above!.ActualHeight - 4,
                    $"{name}: original bottom {bottom}, split {board.Above.ActualHeight}, view {board.ReplyViewport!.ActualHeight}");
            }
            if (expected is not null) CheckStatus(expected);
        }
        var longMessage = new Message(4, 4, Source.Chat, "队友", new string('W', 120), new string('中', 90));
        board.Reply = new Message(5, 5, Source.Dictation, "我", "等我", "Please wait for the whole team before you push. Watch your flank and stay together.") { Copy = CopyResult.Copied };
        RenderCase([.. samples[..2], new(longMessage, true)], "CaptionsWrapped");
        var wrappedPair = Body(CaptionLines(content)[^1]);
        Assert.Equal(new[] { longMessage.Translation, longMessage.Original }, wrappedPair.Select(t => t.Text));
        Assert.Equal(new[] { 18d, 14d }, wrappedPair.Select(t => t.FontSize));
        Assert.All(wrappedPair, text =>
        {
            Assert.Equal(TextWrapping.Wrap, text.TextWrapping);
            Assert.Equal(TextTrimming.None, text.TextTrimming);
            Assert.True(double.IsPositiveInfinity(text.MaxHeight));
            Assert.True(text.ActualHeight > text.FontSize * 4);
        });
        board.Reply = null;
        RenderCase(eight, "CaptionsExpanded");
        board.Phase = ReplyPhase.Recording;
        RenderCase(samples, "CaptionsRecording", "录音中");
        board.Phase = ReplyPhase.Idle;
        board.Reply = new Message(4, 4, Source.Dictation, "我", "先别转点，等我去 B。", "Don't rotate yet. Wait for me to go B.") { Copy = CopyResult.Copied };
        RenderCase(samples, "CaptionsCopied", "英文已复制");
        board.Reply = board.Reply with { JapaneseOutput = true, Original = "中路有两个人。", Translation = "ミッドに二人います。" };
        RenderCase(samples, "CaptionsJapanese", "日文已复制");
        board.Reply = board.Reply with { Copy = CopyResult.Changed };
        RenderCase(samples, "CaptionsCopyFailed", "未复制 · 已保留新的剪贴板内容");
        board.Reply = null;
        board.ReserveReply = false;

        board.Background = CaptionBoard.Color("#191D22", 80);
        board.Render(CaptionBoard.Sample(), 18);
        var backdrop = new Border { Background = CaptionBoard.Color("#755A4B"), Padding = new(16), Child = board };
        RenderPanel(backdrop, image.PixelWidth + 32, image.PixelHeight + 32, "Captions");
    }

    static void CheckReplyFade(Caption[] samples)
    {
        var board = new CaptionBoard { ReserveReply = true };
        board.Render(samples, 18, above: 160);
        board.Measure(new Size(405, double.PositiveInfinity));
        board.Arrange(new Rect(0, 0, 405, board.DesiredSize.Height));
        var size = board.RenderSize;
        var dpi = VisualTreeHelper.GetDpi(board);
        int width = (int)Math.Round(size.Width * dpi.DpiScaleX), stride = width * 4;
        int height = (int)Math.Round(size.Height * dpi.DpiScaleY);
        var slot = Assert.IsType<Border>(board.Above);
        int split = (int)Math.Round(slot.ActualHeight * dpi.DpiScaleY);
        Assert.True(split > 0);
        byte[] Snapshot(string name)
        {
            board.UpdateLayout();
            Assert.Same(slot, board.Above);
            Assert.Equal(size, board.RenderSize);
            var bitmap = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(board);
            if (Environment.GetEnvironmentVariable("WAYU_UI_TEST_DIR") is { Length: > 0 } path)
                SaveRender(bitmap, Path.Combine(path, $"Reply-{name}.png"));
            var pixels = new byte[height * stride];
            bitmap.CopyPixels(pixels, stride, 0);
            return pixels;
        }
        var idle = Snapshot("Idle");
        Assert.False(idle.AsSpan(0, split * stride).ContainsAnyExcept((byte)0));
        Assert.Equal(0, idle[split * stride + 3]);
        Assert.True(idle[split * stride + 30 * 4 + 3] > 0);
        board.Phase = ReplyPhase.Recording;
        board.UpdateReply();
        var recording = Snapshot("Recording");
        int top = (int)Math.Round(board.ReplyTop * dpi.DpiScaleY);
        var latest = CaptionLines((DockPanel)board.Child)[^1];
        Assert.InRange(slot.ActualHeight - board.ReplyTop - latest.ActualHeight - 4, 10, 18);
        Assert.True(top > 0);
        Assert.Equal(0, recording[top * stride + 3]);
        Assert.False(recording.AsSpan(0, top * stride).ContainsAnyExcept((byte)0));
        board.Phase = ReplyPhase.Idle;
        board.Reply = new Message(4, 4, Source.Dictation, "我", "等我一起进点。", "Wait for me to push.") { Copy = CopyResult.Copied };
        board.UpdateReply();
        var shown = Snapshot("Shown");
        Assert.InRange(Math.Abs(top - board.ReplyTop * dpi.DpiScaleY), 0, 1);
        board.SetReplyOpacity(0.5);
        var fading = Snapshot("Fading");
        // Sample the top edge, both sides, and the fill outside the text.
        foreach (int pixel in new[] { 30, width * 24, width * 25 - 1, width * 24 + 5 })
        {
            int a = top * stride + pixel * 4 + 3;
            Assert.True(recording[a] > 0);
            Assert.Equal(recording[a], shown[a]);
            Assert.InRange((int)fading[a], shown[a] / 2 - 1, shown[a] / 2 + 1);
        }
        foreach (var frame in new[] { recording, shown, fading })
            Assert.True(idle.AsSpan(split * stride).SequenceEqual(frame.AsSpan(split * stride)));
        board.SetReplyOpacity(1);
        var shortReply = board.Reply;
        board.Reply = shortReply with { Translation = "Don't rotate yet. Wait for me to go B.", Original = "先别转点，等我去 B。" };
        board.UpdateReply();
        var longer = Snapshot("Longer");
        Assert.True(board.ReplyTop * dpi.DpiScaleY < top - 10);
        Assert.Equal(0, board.ReplyViewport!.ScrollableHeight);
        Assert.True(idle.AsSpan(split * stride).SequenceEqual(longer.AsSpan(split * stride)));
        board.Reply = shortReply;
        board.UpdateReply();
        Assert.True(shown.AsSpan().SequenceEqual(Snapshot("ShortAgain")));
        board.Reply = null;
        board.UpdateReply();
        Assert.True(idle.AsSpan().SequenceEqual(Snapshot("Cleared")));
    }

    static void CheckReleasePanel()
    {
        int requests = 0;
        string opened = "";
        var options = new Options();
        Options? saved = null;
        var window = new MainWindow(options, value => saved = value with { }, new MemoryVault(), () => [], supportFiles: syntheticSupport)
        {
            QueryLatest = _ => ++requests switch
            {
                1 => Task.FromResult<PublicRelease?>(new(new Version(99, 1, 0), "模拟更新\n· 改善字幕显示\n· 调整语音设置")),
                2 => Task.FromException<PublicRelease?>(new HttpRequestException("private-test-error")),
                3 => Task.FromException<PublicRelease?>(new TaskCanceledException("timeout")),
                _ => Task.FromResult<PublicRelease?>(null)
            },
            BrowseRelease = url => opened = url
        };
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var root = (FrameworkElement)window.Content;
        var feedback = window.Feedback.Text;
        window.CheckUpdatesAsync(true).GetAwaiter().GetResult();
        window.CheckUpdatesAsync(true).GetAwaiter().GetResult();
        Assert.Equal(1, requests);
        Assert.NotNull(saved!.LastUpdateCheck);
        Assert.Equal(Visibility.Collapsed, window.UpdateLayer.Visibility);
        Assert.Equal("发现新版", window.UpdateButton.Content);
        Assert.Equal(feedback, window.Feedback.Text);
        Assert.Equal("", opened);
        Click(window.UpdateButton);
        Assert.Equal(Visibility.Visible, window.UpdateLayer.Visibility);
        Assert.False(window.Workspace.IsEnabled);
        Assert.Contains("模拟更新", window.ReleaseNotes.Text);
        Assert.Equal(Visibility.Collapsed, window.InstallUpdate.Visibility);
        RenderPanel(root, 778, 535, "Update");
        Assert.True(window.OpenDownload.TranslatePoint(new Point(), root).Y + window.OpenDownload.ActualHeight < 535);
        Click(window.OpenDownload);
        Assert.Equal("https://github.com/wxt328345174/Wayu/releases/tag/v99.1.0", opened);
        window.CheckOnStartup.IsChecked = false;
        window.CheckOnStartup.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Assert.False(saved!.AutoCheckUpdates);
        Click(window.RetryUpdate);
        Assert.Equal(2, requests);
        Assert.Equal(Visibility.Collapsed, window.OpenDownload.Visibility);
        Assert.DoesNotContain("private-test-error", window.UpdateSummary.Text);
        Assert.Contains("重试", window.UpdateSummary.Text);
        Click(window.DismissUpdates);
        Assert.True(window.Workspace.IsEnabled);
        options.LastUpdateCheck = null;
        window.CheckUpdatesAsync(true).GetAwaiter().GetResult();
        Assert.Equal(2, requests);
        Click(window.UpdateButton);
        Assert.Equal(3, requests);
        Assert.Equal("暂时无法检查更新", window.UpdateTitle.Text);
        Click(window.RetryUpdate);
        Assert.Equal(4, requests);
        Assert.Equal("暂未找到公开正式版", window.UpdateTitle.Text);
        Assert.Equal(feedback, window.Feedback.Text);
        window.Close();

        int downloads = 0;
        var version = new Version(99, 1, 0);
        var release = new PublicRelease(version, "模拟更新") { Package = new(version, 12, new string('a', 64)) };
        var pending = new TaskCompletionSource();
        window = new MainWindow(new Options(), _ => { }, new MemoryVault(), () => [], supportFiles: syntheticSupport)
        {
            QueryLatest = _ => Task.FromResult<PublicRelease?>(release),
            InstallPackage = (_, progress, token) =>
            {
                downloads++;
                progress.Report(new(6, 12, 1048576));
                return downloads switch
                {
                    1 => pending.Task.WaitAsync(token),
                    2 => Task.FromException(new InvalidDataException("private-test-error")),
                    _ => Task.CompletedTask
                };
            }
        };
        Click(window.UpdateButton);
        Assert.Equal(0, downloads);
        Assert.Equal(Visibility.Visible, window.InstallUpdate.Visibility);
        RenderPanel((FrameworkElement)window.Content, 778, 535, "OneClick");
        var bounds = window.InstallUpdate.TranslatePoint(new Point(), (FrameworkElement)window.Content);
        Assert.True(bounds.X + window.InstallUpdate.ActualWidth < 778 && bounds.Y + window.InstallUpdate.ActualHeight < 535);
        var first = window.InstallUpdateAsync();
        window.InstallUpdateAsync().GetAwaiter().GetResult();
        Assert.Equal(1, downloads);
        Assert.False(window.RetryUpdate.IsEnabled);
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        Assert.Equal(50, window.UpdateProgress.Value);
        Assert.Contains("MB/s", window.UpdateAdvice.Text);
        Click(window.DismissUpdates);
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        Assert.True(first.IsCompletedSuccessfully);
        Assert.Equal("已取消更新", window.UpdateTitle.Text);
        Click(window.InstallUpdate);
        Assert.Contains("校验失败", window.UpdateAdvice.Text);
        Assert.DoesNotContain("private-test-error", window.UpdateAdvice.Text);
        Assert.True(window.OpenDownload.IsEnabled);
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        Click(window.InstallUpdate);
        Assert.True(closed);
        Assert.Equal(3, downloads);
    }

    static void RenderPanel(FrameworkElement root, int width, int height, string name, double scale = 1)
    {
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        if (Environment.GetEnvironmentVariable("WAYU_UI_TEST_DIR") is not { Length: > 0 } folder) return;
        // Only render this program's own control tree. Never capture the user's screen.
        var target = new RenderTargetBitmap((int)Math.Ceiling(width * scale), (int)Math.Ceiling(height * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        target.Render(root);
        SaveRender(target, Path.Combine(folder, $"{name}-{width}.png"));
    }

    static void SaveRender(BitmapSource target, string path)
    {
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(target));
        using var file = File.Create(path);
        png.Save(file);
    }

    [Theory]
    [InlineData(2560, 1440, 54, 1063, 556, 310)]
    [InlineData(1920, 1080, 41, 797, 417, 233)]
    [InlineData(1280, 720, 27, 532, 278, 155)]
    [InlineData(1680, 1050, 35, 775, 365, 226)]
    [InlineData(3840, 2160, 81, 1595, 834, 465)]
    [InlineData(3440, 1440, 73, 1063, 747, 310)]
    public void ChatPresetScalesWithinPhysicalClient(int w, int h, int x, int y, int width, int height)
    {
        var options = new Options();
        var chat = options.ChatArea(w, h);
        Assert.Equal(new Region(x, y, width, height), chat);
        Assert.True(chat.Within(w, h));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task PlayerSettingsExcludeLanguageManagement(bool japan) => ui.RunAsync(_ =>
    {
        var settings = new Options { JapanMode = japan, Services = ModelAccounts.Defaults(), DictationEnabled = true };
        var win = new MainWindow(settings, _ => { }, new MemoryVault(), () => [],
            supportFiles: new SupportFiles("empty", _ => { }));
        try
        {
            ClickUi(win.NavSettings);
            Assert.Equal(new[] { "NavHome", "NavSettings", "NavModels", "NavLogs" },
                win.PageTabs.Children.OfType<RadioButton>().Select(tab => tab.Name));
            Assert.Equal(new[] { "ShortcutCard", "ChatCard", "AudioCard" },
                win.SettingsNav.Children.OfType<Button>().Select(button => button.CommandParameter as string));
            foreach (var name in new[] { "NavTerms", "Terms", "PromptJump", "PromptCard", "PromptInput",
                "EditPrompt", "ComparePanel", "TeamLanguageBox", "JapanLanguage", "TermStyleBox",
                "UseContext", "UseHotwords", "UseTerms" })
                Assert.Null(win.FindName(name));
            Assert.DoesNotContain("50%", win.DirectionHint.Text);
            Assert.True(win.ChatJump.IsEnabled);
            Assert.True(win.Device.IsEnabled && win.Mic.IsEnabled);
        }
        finally { win.Close(); }
    }, 35);

    static void ChooseTheme(RadioButton choice)
    {
        choice.IsChecked = true;
        ClickUi(choice);
    }

    [Fact]
    public Task PaletteChangesRepaintTheExistingNativeFrame() => ui.RunAsync(_ =>
    {
        if (SystemParameters.HighContrast) return;
        // Exercise a real non-client frame without showing the application or adding a tray icon.
        var frame = new Window
        {
            Width = 320, Height = 160, Left = SystemParameters.VirtualScreenLeft - 500,
            Top = SystemParameters.VirtualScreenTop - 320, ShowActivated = false, ShowInTaskbar = false
        };
        int paints = 0;
        nint Observe(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
        {
            const int NonClientPaint = 0x0085;
            if (message == NonClientPaint) paints++;
            return 0;
        }
        try
        {
            frame.Show();
            var source = Assert.IsType<HwndSource>(PresentationSource.FromVisual(frame));
            source.AddHook(Observe);
            try
            {
                foreach (bool light in new[] { true, false, true, false })
                {
                    int before = paints;
                    WorkspaceTheme.Apply(frame, light);
                    Assert.True(paints > before, "Non-client paint was deferred");
                    Assert.Equal(light ? 0xF8F4EF : 0x221710, WorkspaceTheme.ColorRef(frame, "Paper"));
                    Assert.Equal(light ? 0x3E2914 : 0xFFF6F0, WorkspaceTheme.ColorRef(frame, "Ink"));
                    Assert.Same(source, PresentationSource.FromVisual(frame));
                }
            }
            finally { source.RemoveHook(Observe); }
        }
        finally { frame.Close(); }
    }, 15);

    [Fact]
    public Task ThemeSelectionSurvivesRestartAndFailedSavesWithoutChangingCaptions() => ui.RunAsync(app =>
    {
        var folder = Directory.CreateTempSubdirectory("WayuTheme-");
        var profile = new ProfileStore(folder.FullName, Path.Combine(folder.FullName, "backups"));
        var settings = profile.Open();
        Assert.False(settings.LightTheme);
        Assert.False(Options.Decode("{}").LightTheme);
        var support = new SupportFiles("empty", _ => { });
        bool reject = false;
        void Save(Options value)
        {
            if (reject) throw new IOException();
            profile.Save(value);
        }
        var window = new MainWindow(settings, Save, new MemoryVault(), () => [], supportFiles: support);
        void CheckBackdrop(bool light)
        {
            var content = (FrameworkElement)window.Content;
            content.Measure(new Size(1040, 695));
            content.Arrange(new Rect(0, 0, 1040, 695));
            content.UpdateLayout();
            var backdrop = Assert.IsType<SolidColorBrush>(window.PreviewBackdrop.Background);
            Assert.Same(window.FindResource("PreviewScenery"), backdrop);
            var darkBackdrop = Assert.IsType<SolidColorBrush>(app.FindResource("PreviewScenery"));
            Assert.Equal(light, backdrop.Color != darkBackdrop.Color);
        }
        try
        {
            var root = (FrameworkElement)window.Content;
            RenderPanel(root, 1040, 695, "ThemeBefore");
            CheckBackdrop(false);
            var dark = window.Background;
            var caption = window.Preview.Background;
            var sample = window.Preview.Reply;
            var appPaper = app.FindResource("Paper");
            Assert.True(window.DarkMode.IsChecked);
            ChooseTheme(window.LightMode);
            CheckBackdrop(true);
            Assert.True(settings.LightTheme);
            Assert.True(window.LightMode.IsChecked);
            Assert.NotSame(dark, window.Background);
            Assert.Same(window.FindResource("Paper"), window.Background);
            Assert.Same(window.FindResource("Surface"), window.SourceCard.Background);
            Assert.Same(caption, window.Preview.Background);
            Assert.Same(sample, window.Preview.Reply);
            var saved = profile.Open();
            Assert.True(saved.LightTheme);
            window.Close();
            window = new MainWindow(saved, Save, new MemoryVault(), () => [], supportFiles: support);
            Assert.True(window.LightMode.IsChecked);
            Assert.Same(appPaper, app.FindResource("Paper"));
            Assert.NotSame(appPaper, window.Background);
            CheckBackdrop(true);
            reject = true;
            ChooseTheme(window.DarkMode);
            Assert.True(saved.LightTheme);
            Assert.True(window.LightMode.IsChecked);
            CheckBackdrop(true);
            Assert.Contains("无法保存", window.Feedback.Text);
            reject = false;
            ChooseTheme(window.DarkMode);
            Assert.False(profile.Open().LightTheme);
            Assert.True(window.DarkMode.IsChecked);
            CheckBackdrop(false);
            Assert.Same(dark, window.Background);
            Assert.Same(appPaper, app.FindResource("Paper"));
        }
        finally
        {
            reject = false;
            if (window.LightMode.IsChecked == true) ChooseTheme(window.DarkMode);
            window.Close();
            folder.Delete(true);
        }
    }, 20);

    [Fact]
    public Task CaptionOutputUiTests() => ui.RunAsync(app =>
    {
        var vault = new MemoryVault();
        vault.Values[ModelStore.LegacyTarget] = "mock";
        var o = new Options { TextEnabled = false, DictationEnabled = true, Microphone = "mic", VoiceOutputEnabled = true,
            VoiceOutputBackend = "local", VoiceOutputDevice = "out", SupportCollapsed = true };
        LiveSession? session = null;
        var w = new MainWindow(o, _ => { }, vault, () => [new("mic", "麦克风")], supportFiles: new("empty", _ => { }))
        {
            ListVoiceOutputDevices = () => [new("out", "earphones", "physical", false)],
            CaptionKeyHeld = _ => false,
            PrepareSession = s => { session = s; return new(); },
            RunSession = (_, _, ct) => Task.Delay(Timeout.Infinite, ct)
        };
        UseOfflineProbes(w);
        try
        {
            var root = (FrameworkElement)w.Content;
            Assert.Equal(3, w.SettingsNav.Children.Count);
            Assert.Equal(0, ((TalkKey)w.VoiceOutputKeyButton.SelectedItem).Code);
            Assert.Equal(new[]{"local","bailian","silicon","tencent","deepseek"},VoiceTtsBackends.Choices);
            Assert.Equal("local", w.VoiceOutputBackendCombo.SelectedValue);
            Assert.Equal(0, w.VoiceOutputBackendCombo.SelectedIndex);
            Assert.Null(w.FindName("MicThrough"));
            Assert.Null(w.TranslationCard.FindName("Clear"));
            Assert.Null(w.SpeechCard.FindName("Clear"));
            Assert.NotNull(w.TranslationCard.FindName("Replace"));
            Assert.Equal(110, o.VoiceOutputSpeedPercent);
            Assert.Equal("1.10x", w.VoiceOutputSpeedText.Text);
            w.VoiceOutputBackendCombo.SelectedValue = "bailian";
            Assert.Equal(Visibility.Visible, w.VoiceCloudConfigPanel.Visibility);
            Assert.Equal(6, w.VoiceOutputVoiceCombo.Items.Count);
            w.VoiceCloudWorkspace.Text = "llm-test";
            w.VoiceCloudKeyInput.Password = "fake-key";
            ClickUi(w.SaveVoiceCloudButton);
            Assert.Equal("云端已配置", w.VoiceOutputStatusBadge.Text);
            Assert.Empty(w.VoiceCloudKeyInput.Password);
            w.VoiceCloudModelCombo.SelectedValue = VoiceTtsCatalog.BailianQwen3Tts;
            Assert.Equal("Aiden", o.ActiveVoiceOutputVoice);
            Assert.Equal("自然语速", w.VoiceOutputSpeedText.Text);
            Assert.Equal("云端已配置", w.VoiceOutputStatusBadge.Text);
            ClickUi(w.ClearVoiceCloudButton);
            Assert.Equal("确认清除？", w.ClearVoiceCloudButton.Content);
            ClickUi(w.CancelClearCloud);
            Assert.Equal("清除密钥", w.ClearVoiceCloudButton.Content);
            ClickUi(w.ClearVoiceCloudButton);
            ClickUi(w.ClearVoiceCloudButton);
            Assert.Equal("未配置密钥", w.VoiceOutputStatusBadge.Text);
            Assert.Equal(110, o.VoiceOutputSpeedPercent);
            Assert.Equal(100, o.EffectiveVoiceOutputSpeed);
            w.VoiceOutputBackendCombo.SelectedValue = "local";
            Assert.Equal(110, o.EffectiveVoiceOutputSpeed);
            Assert.Equal("1.10x", w.VoiceOutputSpeedText.Text);
            Assert.Equal(4, w.VoiceOutputVoiceCombo.Items.Count);
            Assert.Equal(Visibility.Collapsed, w.VoiceCloudConfigPanel.Visibility);
            foreach (var width in new[] { 778, 906, 1040 })
            {
                RenderPanel(root, width, 673, "OutputLayout");
                var master = (Border)w.DictationToggle.Template.FindName("Toggle", w.DictationToggle);
                Assert.True(w.DictationToggleTitle.ActualWidth >= 40, $"{width}: {w.Sources.Columns} col, source {w.SourceCard.ActualWidth} slot {w.VoiceOutputSlot.ActualWidth} title {w.DictationToggleTitle.ActualWidth} control {w.ControlColumn.ActualWidth} dir {w.DirectionHint.ActualWidth}");
                AssertSeparated(w.DictationToggleTitle, w.VoiceOutputToggle);
                AssertSeparated(w.VoiceOutputToggle, master);
                Assert.Equal(60, w.IntentBar.ActualHeight);
                ClickUi(w.NavSettings);
                RenderPanel(root, width, 673, "OutputKeys");
                Assert.False(w.VoiceOutputCard.IsVisible);
                ClickUi(w.NavModels);
                Assert.Same(w.ModelsPanel, w.VoiceOutputCard.Parent);
                ClickUi(w.VoiceOutputJump);
                Assert.True(w.ModelsPanel.Children.IndexOf(w.SpeechCard) < w.ModelsPanel.Children.IndexOf(w.VoiceOutputCard));
                RenderPanel(root, width, 673, "OutputSettings");
                Assert.InRange(w.VoiceOutputCard.TranslatePoint(new Point(),w.Scroller).Y,-1,w.Scroller.ViewportHeight);
                Assert.True(w.VoiceDestinationSummary.ActualWidth > 0);
                ClickUi(w.NavHome);
            }
            w.ToggleTranslation();
            WaitUntilStarted(w);
            var overlay = Assert.Single(app.Windows.OfType<Overlay>());
            overlay.Opacity = 0;
            w.ReserveReplyArea(true);
            var m = new Message(77, 0, Source.Dictation, "我", "甲", "Alpha") { Copy = CopyResult.Copied, ExpectsVoiceOutput = true };
            w.DisplayMessage(m);
            w.SetReplyPhase(ReplyPhase.Speaking);
            w.PollReply(Environment.TickCount64 + 9000);
            foreach (var board in new[] { w.Preview, overlay.Board })
            {
                Assert.Equal("播报中", ReplyTexts(board)[^1].Text);
                Assert.Equal("Alpha", board.Reply!.Translation);
            }
            w.ShowVoiceOutputResult(78, VoiceOutputResult.Failed);
            Assert.Null(w.Preview.Reply!.VoiceOutput);
            w.ShowVoiceOutputResult(77, VoiceOutputResult.Played);
            w.SetReplyPhase(ReplyPhase.Idle);
            Assert.Equal("英文已播报", ReplyTexts(w.Preview)[^1].Text);
            Assert.Equal("英文已播报", ReplyTexts(overlay.Board)[^1].Text);
            w.PollReply(Environment.TickCount64 + 4800);
            Assert.NotNull(w.Preview.Reply);
            w.PollReply(Environment.TickCount64 + 5500);
            Assert.Null(w.Preview.Reply);
            w.VoiceOutputToggle.IsChecked = false;
            ClickUi(w.VoiceOutputToggle);
            Assert.False(session!.VoiceOutputEnabled);
            Assert.False(w.ShortcutSettings.CanVoiceOutput);
            Assert.True(o.VoiceOutputEnabled);
            Assert.Equal(Visibility.Visible, w.TemporaryVoiceHint.Visibility);
            StopSession(w);
            Assert.True(w.VoiceOutputToggle.IsChecked);
            ClickUi(w.JapanMode);
            Assert.Equal(Visibility.Visible, w.VoiceOutputToggle.Visibility);
            Assert.Equal(Visibility.Visible, w.VoiceOutputCard.Visibility);
            Assert.Equal(Visibility.Visible, w.VoiceOutputKeyButton.Visibility);
            Assert.Equal("日文语音输出", w.VoiceOutputCardTitle.Text);
            Assert.Equal("日语音色", w.VoiceOutputVoiceLabel.Text);
            Assert.Equal("日文播报到", w.EnglishDestinationLabel.Text);
        }
        finally
        {
            if (Equals(w.StartButton.Content, "暂停翻译")) StopSession(w);
            w.Close();
        }
    }, 15);

    static void AssertSeparated(FrameworkElement first, FrameworkElement second)
    {
        Assert.True(first.ActualWidth > 0 && second.ActualWidth > 0);
        Point p = first.TranslatePoint(new Point(), second);
        Assert.True(p.X + first.ActualWidth <= 0 || p.X >= second.ActualWidth ||
                    p.Y + first.ActualHeight <= 0 || p.Y >= second.ActualHeight,
            $"{first.Name} overlaps {second.Name} at {p}");
    }

    [Fact]
    public Task ChineseFilterTogglesStaySeparateAcrossModeChangesAndLiveSessions() => ui.RunAsync(_ =>
    {
        var options = new Options { TeamVoiceEnabled = true, GameVoiceOutputPlan = new(GameDeviceKind.SarRx) };
        var vault = new MemoryVault();
        vault.Values[ModelStore.LegacyTarget] = "mock";
        Options? saved = null;
        LiveSession? active = null;
        bool fail = false;
        var win = new MainWindow(options, o =>
        {
            if (fail) throw new IOException();
            saved = o with { };
        }, vault, () => [],
            supportFiles: new SupportFiles("empty", _ => { }))
        {
            ReceiveReadyOverride = _ => true,
            CaptionKeyHeld = _ => false,
            PrepareSession = _ => new(),
            RunSession = (session, _, ct) =>
            {
                Volatile.Write(ref active, session);
                return Task.Delay(Timeout.Infinite, ct);
            }
        };
        UseOfflineProbes(win);
        void Set(ToggleButton button, bool value)
        {
            Assert.True(button.IsEnabled);
            button.IsChecked = value;
            ClickUi(button);
        }
        try
        {
            foreach (var (width, height) in new[] { (778, 535), (1040, 695), (906, 600) })
            {
                RenderPanel((FrameworkElement)win.Content, width, height, "ChineseFilters");
                foreach (var (toggle, master) in new[] { (win.ChatFilterToggle, win.ChatToggle), (win.TeamVoiceFilterToggle, win.TeamVoiceToggle) })
                {
                    Assert.Equal("隐藏中文原文", toggle.Content);
                    Assert.True(toggle.IsChecked);
                    Assert.StartsWith(Assert.IsType<string>(master.Content), AutomationProperties.GetName(toggle));
                    var slider = (Border)master.Template.FindName("Toggle", master);
                    var label = master == win.ChatToggle ? win.ChatToggleTitle : win.TeamVoiceToggleTitle;
                    AssertSeparated(label, toggle);
                    AssertSeparated(toggle, slider);
                }
            }
            Set(win.ChatFilterToggle, false);
            Assert.False(saved!.ChatChineseFilter);
            Assert.True(saved.TeamVoiceChineseFilter);
            ClickUi(win.JapanMode);
            Assert.Equal(Visibility.Visible, win.ChatFilterSlot.Visibility);
            Assert.True(win.ChatFilterToggle.IsEnabled);
            Assert.False(win.ChatFilterToggle.IsChecked);
            Assert.True(win.TeamVoiceFilterToggle.IsEnabled);
            ClickUi(win.HongKongMode);
            Assert.False(win.ChatFilterToggle.IsChecked);
            Set(win.TeamVoiceToggle, false);
            Assert.False(win.TeamVoiceFilterToggle.IsEnabled);
            Assert.True(win.TeamVoiceFilterToggle.IsChecked);
            Set(win.TeamVoiceToggle, true);
            win.ToggleTranslation();
            WaitUntilStarted(win);
            WaitFor(() => Volatile.Read(ref active) != null);
            var plan = active!.Translator.Plan;
            Assert.False(plan.ChatChineseFilter);
            Assert.True(plan.TeamVoiceChineseFilter);
            Assert.False(win.ChatToggle.IsEnabled);
            Assert.False(win.TeamVoiceToggle.IsEnabled);
            Set(win.ChatFilterToggle, true);
            Set(win.TeamVoiceFilterToggle, false);
            Assert.True(plan.ChatChineseFilter);
            Assert.False(plan.TeamVoiceChineseFilter);
            fail = true;
            Set(win.TeamVoiceFilterToggle, true);
            Assert.False(win.TeamVoiceFilterToggle.IsChecked);
            Assert.False(plan.TeamVoiceChineseFilter);
            fail = false;
            StopSession(win);
            Assert.True(saved!.ChatChineseFilter && saved.TextEnabled && saved.TeamVoiceEnabled);
            Assert.False(saved.TeamVoiceChineseFilter);
        }
        finally
        {
            if (Equals(win.StartButton.Content, "暂停翻译")) StopSession(win);
            win.Close();
        }
    }, 35);

    [Fact]
    public Task LegacyDirectConfigurationDoesNotAddUiOrConflictAndKeepsCalibration() => ui.RunAsync(app =>
    {
        var settings=Options.Decode("""{"TextEnabled":true,"DictationEnabled":true,"Microphone":"mic","DirectSendEnabled":true,"DirectSendKey":112,"AutoCheckUpdates":false}""");
        settings.Services=null; // synthetic legacy vault fixture only
        var vault=new MemoryVault();vault.Values[ModelStore.LegacyTarget]="mock";
        LiveSession? active=null;int saves=0;
        var win=new MainWindow(settings,_=>saves++,vault,()=>[new("mic","测试麦克风")],
            supportFiles:new SupportFiles("empty",_=>{}))
        {
            CaptionKeyHeld=_=>false, PickChatAreaFromHotkey=(_,_)=>null, PrepareSession=_=>new(),
            RunSession=(s,_,ct)=>{Volatile.Write(ref active,s);return Task.Delay(Timeout.Infinite,ct);}
        };
        try{
            UseOfflineProbes(win);
            Assert.Null(win.FindName("DirectSendToggle"));Assert.Null(win.FindName("DirectSendButton"));
            Assert.Null(win.FindName("DirectSendGuide"));Assert.DoesNotContain("当前窗口",win.DirectionHint.Text);
            Assert.Empty(win.HistoryHint.Text);
            win.ToggleTranslation();WaitUntilStarted(win);
            var overlay=Assert.Single(app.Windows.OfType<Overlay>());overlay.Opacity=0;
            WaitFor(()=>Volatile.Read(ref active)!=null);
            var session=active!;
            var background=overlay.Board.Background;
            ChooseTheme(win.LightMode);Assert.Same(win.FindResource("SuccessInk"),win.Light.Fill);Assert.Same(background,overlay.Board.Background);
            ChooseTheme(win.DarkMode);Assert.Same(overlay,Assert.Single(app.Windows.OfType<Overlay>()));Assert.Same(session,Volatile.Read(ref active));
            Assert.True(win.ToggleVoiceCardButton.IsEnabled);
            Assert.True(win.SarSettings.IsEnabled);
            Assert.False(win.RefreshDevicesButton.IsEnabled);
            Assert.False(win.VoiceOutputBackendCombo.IsEnabled);
            Assert.False(win.SelectArea.IsEnabled);
            Assert.False(win.ChatNickname.IsEnabled);
            Assert.True(win.ListenSoundButton.IsEnabled);
            int writesBefore = saves;
            win.VoiceOutputVolumeSlider.Value = 80;
            win.VoiceOutputVolumeSlider.Value = 90;
            Assert.Equal(90, session.Playback.GameVolume);
            Assert.Equal(writesBefore, saves);
            WaitFor(() => saves > writesBefore);
            Assert.Equal(writesBefore + 1, saves);
            win.TriggerAreaSelection();Assert.Same(session,Volatile.Read(ref active));
            Assert.NotNull(active);Assert.Null(win.FindName("DirectSendToggle"));
            StopSession(win);Assert.Contains("复制英文",win.DirectionHint.Text);
            Assert.True(saves>0);
        }finally{if(Equals(win.StartButton.Content,"暂停翻译"))StopSession(win);win.Close();}
    },35);

    [Fact]
    public Task LatestTtsSpeedUiKeepsIndependentPreferencesWithoutIncidentalWrites() => ui.RunAsync(_ =>
    {
        var o=new Options{DictationEnabled=true,VoiceOutputBackend="local",AutoCheckUpdates=false};
        var w=new MainWindow(o,_=>{},new MemoryVault(),()=>[],supportFiles:syntheticSupport);
        try{
            Assert.Equal(110,w.VoiceOutputSpeedSlider.Value);Assert.Equal(150,w.VoiceOutputSpeedSlider.Maximum);Assert.Null(o.LocalVoiceSpeedPercent);
            w.VoiceOutputVolumeSlider.Value=110;Assert.Null(o.LocalVoiceSpeedPercent);
            w.VoiceOutputSpeedSlider.Value=150;Assert.Equal(150,o.LocalVoiceSpeedPercent);
            w.VoiceOutputBackendCombo.SelectedValue="bailian";
            Assert.Equal(110,w.VoiceOutputSpeedSlider.Value);Assert.Equal(135,w.VoiceOutputSpeedSlider.Maximum);Assert.Equal("1.10x",w.VoiceOutputSpeedText.Text);Assert.Null(o.CloudVoiceSpeedPercent);Assert.Equal(150,o.LocalVoiceSpeedPercent);
            w.VoiceOutputVoiceCombo.SelectedIndex=1;Assert.Null(o.CloudVoiceSpeedPercent);
            w.VoiceOutputSpeedSlider.Value=115;Assert.Equal(115,o.CloudVoiceSpeedPercent);
            w.VoiceOutputBackendCombo.SelectedValue="deepseek";
            Assert.False(w.VoiceOutputSpeedSlider.IsEnabled);Assert.Equal("自然语速",w.VoiceOutputSpeedText.Text);Assert.Equal(100,o.EffectiveVoiceOutputSpeed);
            w.VoiceOutputVolumeSlider.Value=120;Assert.Equal(115,o.CloudVoiceSpeedPercent);
            w.VoiceOutputBackendCombo.SelectedValue="local";Assert.Equal(150,w.VoiceOutputSpeedSlider.Value);Assert.Equal("1.50x",w.VoiceOutputSpeedText.Text);Assert.Equal(150,w.VoiceOutputSpeedSlider.Maximum);
            w.VoiceOutputBackendCombo.SelectedValue="silicon";Assert.Equal(115,w.VoiceOutputSpeedSlider.Value);Assert.Equal("1.15x",w.VoiceOutputSpeedText.Text);
            w.VoiceOutputBackendCombo.SelectedValue="bailian";Assert.Equal(115,w.VoiceOutputSpeedSlider.Value);
        }finally{w.Close();}
    },15);
    [Fact]
    public Task JapanModePreservesHongKongChatAndAreaBinding() => ui.RunAsync(_ =>
    {
        static void Click(System.Windows.Controls.Primitives.ButtonBase b) => b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var settings = new Options { TeamVoiceEnabled = true, DictationEnabled = true,
            ChatNickname = "tester", Chat = new(1,2,100,100) };
        bool fail = false;
        var win = new MainWindow(settings, _ => { if (fail) throw new IOException(); }, new MemoryVault(),
            () => [], supportFiles: new SupportFiles("empty", _ => { }))
        {
            PickChatAreaFromHotkey = (_, _) => throw new InvalidOperationException()
        };
        try
        {
            var root = (FrameworkElement)win.Content;
            Assert.Contains("英语占一半或以上的私聊", Assert.IsType<string>(win.ChatToggle.ToolTip));
            Assert.Equal("中译英快捷键", AutomationProperties.GetName(win.DictationButton));
            Assert.Contains("计费", Assert.IsType<string>(win.StartButton.ToolTip));
            int areaKey = 0;
            using var shortcut = new PauseShortcut((_, _, key) => { areaKey = key; return true; },
                _ => areaKey = 0, win.TriggerAreaSelection, PauseShortcut.AreaIdBase);
            win.AttachAreaShortcut(shortcut);
            Assert.Equal(Options.DefaultAreaKey, areaKey);
            fail = true;
            Click(win.JapanMode);
            Assert.False(settings.JapanMode);
            fail = false;
            Click(win.JapanMode);
            Assert.Equal(Options.DefaultAreaKey, areaKey);
            Assert.True(settings.JapanMode && settings.TextEnabled);
            Assert.True(win.ChatToggle.IsEnabled && win.ChatToggle.IsChecked == true && win.AreaButton.IsEnabled && win.ChatCard.IsEnabled);
            Assert.Equal("文字聊天", win.ChatToggle.Content);
            Assert.Contains("日语或英语占一半或以上的私聊", Assert.IsType<string>(win.ChatToggle.ToolTip));
            Assert.Equal("中译日", win.DictationToggle.Content);
            foreach (int width in new[] { 778, 1040 })
            {
                RenderPanel(root, width, 695, "JapanHome");
                Assert.Equal(win.Sources.Columns == 3 ? Visibility.Collapsed : Visibility.Visible, win.ChatToggleDetail.Visibility);
                Assert.Equal("100 × 100 像素", win.ChatToggleDetail.Text);
                Assert.True(win.NavLogs.TranslatePoint(new Point(0, win.NavLogs.ActualHeight), win.SupportButton).Y <= 0);
            }
            Click(win.NavSettings);
            Assert.Equal("中译日快捷键", AutomationProperties.GetName(win.DictationButton));
            Assert.True(win.ChatJump.IsEnabled);
            foreach (var item in new FrameworkElement[] { win.ChatJump, win.ChatCard, win.AreaButton, win.AreaKeyLabel })
                Assert.Equal(Visibility.Visible, item.Visibility);
            Assert.Equal(Visibility.Visible, win.GameVoiceInput.Visibility);
            Assert.Equal(Visibility.Visible, win.EnglishDestination.Visibility);
            Assert.Equal(Visibility.Collapsed, win.Feedback.Visibility);
            RenderPanel(root, 778, 535, "JapanSettings");
            Assert.Equal(Visibility.Visible, win.SettingsNav.Visibility);
            var nav = win.SettingsNav.TranslatePoint(new Point(), root);
            Click((Button)win.SettingsNav.Children[2]);
            RenderPanel(root, 778, 535, "JapanAudio");
            Assert.True(win.Scroller.VerticalOffset > 0);
            Assert.Equal(nav, win.SettingsNav.TranslatePoint(new Point(), root));
            Assert.True(nav.Y + win.SettingsNav.ActualHeight <= win.Scroller.TranslatePoint(new Point(), root).Y);
            Click((Button)win.SettingsNav.Children[0]);
            root.UpdateLayout();
            Assert.Equal(0, win.Scroller.VerticalOffset);
            Click(win.NavHome);
            Click(win.HongKongMode);
            Assert.True(win.ChatToggle.IsEnabled && win.ChatToggle.IsChecked == true && win.AreaButton.IsEnabled);
            Assert.Equal(Options.DefaultAreaKey, areaKey);
            Assert.Equal("中译英", win.DictationToggle.Content);
            Assert.Equal(Visibility.Collapsed, win.SettingsNav.Visibility);
            Assert.Equal("tester", settings.ChatNickname);
            Assert.Equal(new Region(1,2,100,100), settings.Chat);
        }
        finally { win.Close(); }
    }, 35);

    [Fact]
    public Task RendersOffscreenUiSnapshots()
    {
        return ui.RunAsync(application =>
        {
            // Keep filenames distinct from the interactive test when both export.
            static void RenderPanel(FrameworkElement root, int width, int height, string name, double scale = 1) =>
                WindowsTests.RenderPanel(root, width, height, "Offscreen-" + name, scale);

            var folder = Directory.CreateTempSubdirectory("WayuOffscreenUi-");
            try
            {
                var supportDir = Directory.CreateDirectory(Path.Combine(folder.FullName, "support")).FullName;
                var codesDir = Directory.CreateDirectory(Path.Combine(supportDir, "codes")).FullName;
                File.WriteAllText(Path.Combine(supportDir, "qq-group.txt"), "987654321");
                foreach (var (name, color) in new[] { ("wechat.png", Colors.SeaGreen), ("alipay.png", Colors.SteelBlue), ("qq.png", Colors.Teal) })
                {
                    var bmp = new RenderTargetBitmap(128, 128, 96, 96, PixelFormats.Pbgra32);
                    var dv = new DrawingVisual();
                    using (var dc = dv.RenderOpen())
                    {
                        dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 128, 128));
                        dc.DrawRectangle(new SolidColorBrush(color), null, new Rect(14, 14, 100, 100));
                        dc.DrawRectangle(Brushes.White, null, new Rect(28, 28, 24, 24));
                        dc.DrawRectangle(Brushes.White, null, new Rect(76, 28, 24, 24));
                        dc.DrawRectangle(Brushes.White, null, new Rect(28, 76, 24, 24));
                        dc.DrawRectangle(Brushes.White, null, new Rect(64, 64, 30, 30));
                    }
                    bmp.Render(dv);
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(bmp));
                    using var f = File.Create(Path.Combine(codesDir, name));
                    png.Save(f);
                }

                var offscreenSupport = new SupportFiles(supportDir, _ => { });
                using var writer = new LogWriter(folder.FullName);

                // 1. 5档 DPI x 3档宽度 切页稳定性验证（完全离屏，不调用 Window.Show）
                foreach (var scale in new[] { 1.0, 1.25, 1.5, 1.75, 2.0 })
                {
                    var dpiWin = new MainWindow(new(), _ => { }, new MemoryVault(), () => [], supportFiles: offscreenSupport);
                    var dpiRoot = (FrameworkElement)dpiWin.Content;
                    VisualTreeHelper.SetRootDpi(dpiRoot, new DpiScale(scale, scale));
                    var pages = new[] { dpiWin.NavHome, dpiWin.NavSettings, dpiWin.NavModels, dpiWin.NavLogs };
                    FrameworkElement[] anchors = [.. pages, dpiWin.ThemePicker, dpiWin.SupportButton, dpiWin.VersionLabel, dpiWin.UpdateButton, dpiWin.StartButton];
                    foreach (var (w, h) in new[] { (778, 535), (906, 673), (1040, 695) })
                    {
                        Rect[]? reference = null;
                        foreach (var page in pages.Append(dpiWin.NavHome))
                        {
                            page.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                            if (scale == 1.25) RenderPanel(dpiRoot, w, h, $"Dpi120-{page.Name}", scale);
                            else { dpiRoot.Measure(new Size(w, h)); dpiRoot.Arrange(new Rect(0, 0, w, h)); dpiRoot.UpdateLayout(); }
                            if (page == dpiWin.NavHome)
                            {
                                if (w >= 906)
                                {
                                    var stats = dpiWin.Statistics;
                                    Assert.True(stats.TranslatePoint(new Point(0, stats.ActualHeight), dpiWin.Scroller).Y <= dpiWin.Scroller.ViewportHeight,
                                        $"Statistics cut off at {w} × {h}, {scale}x");
                                }
                                else
                                {
                                    Assert.True(dpiWin.HomeTranslationModel.TranslatePoint(
                                        new Point(dpiWin.HomeTranslationModel.ActualWidth, 0), dpiWin.HomeVoiceModel).X < -12);
                                }
                            }
                            var bounds = anchors.Select(el => new Rect(el.TranslatePoint(new Point(), dpiRoot), el.RenderSize)).ToArray();
                            reference ??= bounds;
                            for (int i = 0; i < bounds.Length; i++)
                                Assert.True(reference[i] == bounds[i],
                                    $"{scale}x {w} {page.Name} {anchors[i].Name}: {reference[i]} -> {bounds[i]}");
                        }
                    }
                    dpiWin.Close();
                }

                // 2. 主窗口四页多尺寸渲染
                var options = new Options { TextEnabled = true, TeamVoiceEnabled = true, DictationEnabled = true };
                var vault = new MemoryVault();
                var window = new MainWindow(options, _ => { }, vault, () => [
                    new("mic", "HyperX QuadCast S (USB Audio)")
                ], new(writer), supportFiles: offscreenSupport)
                {
                    QueryLatest = _ => Task.FromResult<PublicRelease?>(new(new Version(99, 1, 0),
                        "模拟版本更新\n· 优化窗口界面排版与 Fluent 控件视觉层级\n· 增强字幕预览容器对比度与日志可读性"))
                };
                var root = (FrameworkElement)window.Content;

                VisualTreeHelper.SetRootDpi(root, new DpiScale(1, 1));

                // 写入合成多级别日志
                writer.NewSession().Warn("message.dropped", "msg=1 source=Chat scan=1 reason=queue_full");
                var log = writer.NewSession();
                log.Info("session.start", "text=True voice=True cloud=True teamVoice=True dictation=True");
                log.Info("ocr.scan", "scan=1 ms=42 lines=3 parsed=2 eligible=2 suppressed=1 new=1 align=latest matched=0 retained=2");
                log.Info("message.ready", "msg=1 source=Chat scan=1 route=cloud queueMs=0 totalMs=1");
                log.Info("caption.render", "msg=1 source=Chat slot=0 latencyMs=86 overlay=True");
                log.Error("message.failed", new HubException("rate limit", 429), "msg=10 source=Chat scan=5 stage=translation totalMs=123");
                window.Logs.Refresh();

                foreach (bool light in new[] { true, false })
                {
                    ChooseTheme(light ? window.LightMode : window.DarkMode);
                    string prefix = light ? "Light-" : "";
                    foreach (var (w, h) in new[] { (1040, 695), (906, 673), (778, 535) })
                    {
                        foreach (var page in new[] { window.NavHome, window.NavSettings, window.NavModels, window.NavLogs })
                        {
                            ClickUi(page);
                            RenderPanel(root, w, h, prefix + page.Name);
                            if (page == window.NavHome && w == 778)
                            {
                                var preview = window.PreviewColumn.TranslatePoint(new Point(), window.Home);
                                window.Scroller.ScrollToVerticalOffset(preview.Y - 6);
                                RenderPanel(root, w, h, prefix + "NavHomePreview");
                                window.Scroller.ScrollToTop();
                            }
                        }
                    }
                    ClickUi(window.NavHome);
                    ClickUi(window.JapanMode);
                    RenderPanel(root, 1040, 695, prefix + "JapanHome");
                    ClickUi(window.HongKongMode);
                    root.UpdateLayout();
                    Assert.Equal(Visibility.Visible, window.VoiceOutputToggle.Visibility);
                    Assert.True(window.VoiceOutputToggle.ActualWidth > 70);
                    Assert.True(window.VoiceOutputSlot.ActualWidth >= window.VoiceOutputToggle.ActualWidth);
                }

                // 主页字幕与运行态模拟（离屏设置控件状态，不启动真实采集或弹出 Overlay）
                window.StartButton.Content = "暂停翻译";
                window.PreviewTitle.Text = "实时字幕";
                window.StateText.Text = "翻译中";
                window.Light.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "SuccessInk");
                window.StatePill.SetResourceReference(Border.BackgroundProperty, "SuccessBg");
                window.StateText.SetResourceReference(TextBlock.ForegroundProperty, "SuccessInk");
                window.ChatCount.Text = "18";
                window.VoiceCount.Text = "7";
                window.ScanCount.Text = "142 次";
                window.CloudCount.Text = "19 次";
                window.AudioDuration.Text = "24.6 秒";
                window.FailCount.Text = "0 次";
                window.Logs.UpdateTimings("耗时（ms）    识别 38    排队 0    转写 240    翻译 185    语音上屏 463");
                Assert.Equal(Visibility.Visible, window.Logs.Timings.Visibility);
                window.BackgroundChoices.Children.OfType<RadioButton>().ElementAt(2).IsChecked = true;
                window.OpacitySlider.Value = 75;
                window.FontSlider.Value = 19;
                var liveSamples = CaptionBoard.Sample().Select(row => new Caption(row.Message with
                {
                    Translation = row.Latest ? "注意看 B 点二楼 他们可能静步摸过来了" : row.Message.Translation
                }, row.Latest)).ToArray();
                window.Preview.Render(liveSamples, 19);
                RenderPanel(root, 1040, 695, "HomeLive");
                ChooseTheme(window.LightMode);
                RenderPanel(root, 1040, 695, "Light-HomeLive");
                ChooseTheme(window.DarkMode);

                // 恢复默认状态以便截其他状态
                window.StartButton.Content = "开始翻译";
                window.PreviewTitle.Text = "字幕预览 · 示例";
                window.StateText.Text = "已暂停";
                window.Light.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Muted");
                window.StatePill.SetResourceReference(Border.BackgroundProperty, "SurfacePressed");
                window.StateText.SetResourceReference(TextBlock.ForegroundProperty, "InkSecondary");
                window.Logs.UpdateTimings("");
                window.OpacitySlider.Value = 15;
                window.FontSlider.Value = 18;
                window.BackgroundChoices.Children.OfType<RadioButton>().ElementAt(0).IsChecked = true;
                window.Preview.Render(CaptionBoard.Sample(), 18);

                // 主页底部滚动预览（展示服务与模型、本次运行及赞赏与交流横向卡片）
                window.NavHome.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                window.Scroller.ScrollToBottom();
                RenderPanel(root, 1040, 695, "NavHomeBottom");
                window.Scroller.ScrollToTop();

                // 赞赏收起态
                window.FoldSupport.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                RenderPanel(root, 778, 535, "HomeSupportFolded");
                window.FoldSupport.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                // 翻译设置在最小窗口下可直接跳转至语音设备
                ClickUi(window.NavSettings);
                RenderPanel(root, 778, 535, "SettingsTop");
                ClickUi((Button)window.SettingsNav.Children[2]);
                RenderPanel(root, 778, 535, "AudioSettings");
                Assert.True(window.Mic.TranslatePoint(new Point(0, window.Mic.ActualHeight), window.Scroller).Y
                    <= window.Scroller.ViewportHeight + 1);
                window.Scroller.ScrollToTop();

                // 模型配置：已保存+测试成功+未保存提醒条+高级展开
                window.NavModels.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                window.TranslationCard.Probe = (svc, _) => Task.FromResult(("中路两个 B 点一个", 285L));
                window.TranslationCard.Vendor.SelectedItem = Providers.Bailian.Name;
                window.TranslationCard.Workspace.Text = "ws-demo";
                window.TranslationCard.KeyInput.Password = "sk-test-token";
                window.TranslationCard.Save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.TranslationCard.Test.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.TranslationCard.More.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                RenderPanel(root, 1040, 695, "ModelsTested");
                window.SpeechCard.Vendor.SelectedItem = Providers.Tencent.Name;
                window.NavHome.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent)); // 触发未保存提示横幅
                RenderPanel(root, 1040, 695, "ModelsConfiguredAndDiscard");
                RenderPanel(root, 778, 535, "ModelsConfiguredNarrow");
                window.DiscardPanel.Visibility = Visibility.Collapsed;
                window.SpeechCard.Undo.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                // 窄窗快捷键多冲突提示态
                var conflictWin = new MainWindow(new Options
                {
                    PauseKey = 0x100 | 'W', LockKey = 0x14, HistoryKey = 0x14,
                    DictationKey = 0x14, DictationEnabled = true
                }, _ => { }, new MemoryVault(), () => [], supportFiles: offscreenSupport);
                conflictWin.AttachPauseShortcut(new((_, _, _) => false, _ => { }, () => { }));
                conflictWin.NavSettings.RaiseEvent(new RoutedEventArgs(RadioButton.ClickEvent));
                RenderPanel((FrameworkElement)conflictWin.Content, 778, 535, "ShortcutConflicts");
                conflictWin.Close();

                // 更新弹窗（发现新版本）
                window.CheckUpdatesAsync(true).GetAwaiter().GetResult();
                window.UpdateLayer.Visibility = Visibility.Visible;
                window.Workspace.IsEnabled = false;
                RenderPanel(root, 1040, 695, "UpdateModal");
                window.UpdateLayer.Visibility = Visibility.Collapsed;
                window.Workspace.IsEnabled = true;

                // 赞赏与交流弹窗（离屏构造与渲染，不调用 Show()）
                var supportDlg = new SupportWindow(offscreenSupport, "987654321");
                var supportRoot = (FrameworkElement)supportDlg.Content;
                supportRoot.Measure(new Size(728, double.PositiveInfinity));
                int supportH = (int)Math.Ceiling(supportRoot.DesiredSize.Height);
                RenderPanel(supportRoot, 728, supportH, "SupportOverview");
                var originalPaper = supportDlg.Background;
                WorkspaceTheme.Apply(supportDlg, true);
                RenderPanel(supportRoot, 728, supportH, "Light-SupportOverview");
                Assert.NotSame(originalPaper, supportDlg.Background);
                WorkspaceTheme.Apply(supportDlg, false);
                Assert.Same(originalPaper, supportDlg.Background);
                supportDlg.WeChat.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                supportRoot.Measure(new Size(728, double.PositiveInfinity));
                RenderPanel(supportRoot, 728, (int)Math.Ceiling(supportRoot.DesiredSize.Height), "SupportZoom");
                supportDlg.Close();

                // 屏幕框选工具条（离屏渲染，不调用 ShowAt()）
                using var sampleScreen = ChatFixture.Screen();
                var backdrop = new ImageBrush(BitmapSource.Create(sampleScreen.Width, sampleScreen.Height, 96, 96, PixelFormats.Bgr32,
                    null, sampleScreen.GetPixels(), sampleScreen.ByteCount, sampleScreen.RowBytes));
                foreach (bool light in new[] { false, true })
                {
                    var calib = new Calibration(1280, 720, new() { LightTheme = light });
                    var calibRoot = (Grid)calib.Content;
                    calibRoot.Background = backdrop;
                    RenderPanel(calibRoot, 1024, 576, light ? "Light-ChatSelection" : "ChatSelection");
                    Assert.Equal(light, calib.Guide.Foreground != application.FindResource("InkSecondary"));
                    calib.Close();
                }

                window.Close();
            }
            finally
            {
                try { Directory.Delete(folder.FullName, true); } catch { }
            }
        }, 25);
    }

    [Fact]
    public Task SessionWarningClearsOnMessageOrExpiryWithoutClearingPersistentNotice() => ui.RunAsync(_ =>
    {
        var window = new MainWindow(new Options(), _ => { }, new MemoryVault(), () => []);
        try
        {
            window.SessionWarningDuration = TimeSpan.FromMilliseconds(80);
            window.ShowSessionWarning("服务请求未成功（400）。");
            Assert.Equal("服务请求未成功（400）。", window.Feedback.Text);

            window.DisplayMessage(new(1, 100, Source.Chat, "Peer", "ready", "准备好了"));
            Assert.Equal("", window.Feedback.Text);

            window.ShowSessionWarning("服务请求未成功（400）。");
            Assert.Equal("服务请求未成功（400）。", window.Feedback.Text);
            var deadline = Environment.TickCount64 + 1500;
            while (window.Feedback.Text.Length != 0 && Environment.TickCount64 < deadline)
            {
                DispatcherFrame frame = new();
                window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
                Thread.Sleep(15);
            }
            Assert.Equal("", window.Feedback.Text);

            window.ShowSessionWarning("服务请求未成功（400）。");
            const string persistent = "系统无法从采集画面中排除字幕窗。本次仅在主页显示字幕，暂停后可重试。";
            window.Feedback.Text = persistent;
            window.DisplayMessage(new(2, 200, Source.Chat, "Peer", "go", "冲"));
            Assert.Equal(persistent, window.Feedback.Text);
            Thread.Sleep(110);
            DispatcherFrame settle = new();
            window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => settle.Continue = false));
            Dispatcher.PushFrame(settle);
            Assert.Equal(persistent, window.Feedback.Text);

            window.ShowSessionWarning("服务请求未成功（400）。");
            window.ShowSessionWarning("服务审核未通过，已跳过本次内容（400）。");
            window.DisplayMessage(new(3, 300, Source.Voice, "", "go", "冲"));
            Assert.Equal(persistent, window.Feedback.Text);
            window.ShowSessionWarning("服务请求未成功（400）。");
            const string device = "麦克风不可用，请检查设备和录音权限。";
            window.ShowPersistentWarning(device);
            window.DisplayMessage(new(4, 400, Source.Chat, "Peer", "go", "冲"));
            Assert.Equal(device, window.Feedback.Text);
        }
        finally { window.Close(); }
    }, 15);

    [Fact]
    public Task OverlayPreLayoutsReservedReplyAreaBeforeShow() => ui.RunAsync(_ =>
    {
        var overlay = new Overlay(new Options { Locked = true, DictationEnabled = true }) { Opacity = 0 };
        try
        {
            overlay.Board.ReserveReply = true;
            Assert.True(overlay.PrepareForCapture(readsChat: false));
            var anchor = overlay.CaptionPosition;
            overlay.Render([], 18, history: false);

            double topBeforeShow = overlay.Top;
            double heightBeforeShow = overlay.Height;
            Assert.True(topBeforeShow < anchor.Y - 100);
            Assert.True(heightBeforeShow > CaptionBoard.WaitingHeight + 100);
            Assert.Equal(SizeToContent.Height, overlay.SizeToContent);
            Assert.Equal(anchor, overlay.CaptionPosition);

            overlay.Show();
            overlay.UpdateLayout();

            Assert.InRange(overlay.Top, topBeforeShow - 1, topBeforeShow + 1);
            Assert.InRange(overlay.ActualHeight, heightBeforeShow - 1, heightBeforeShow + 1);
            Assert.Equal(anchor, overlay.CaptionPosition);
            Assert.NotNull(overlay.Board.Above);
            Assert.InRange(overlay.Top + overlay.Board.Above!.ActualHeight, anchor.Y - 1, anchor.Y + 1);
        }
        finally { overlay.Close(); }
    }, 15);

    [Fact]
    public Task UnsupportedTtsModelPromptsOnClickAndStartup() => ui.RunAsync(_ =>
    {
        var vault = new MemoryVault();
        vault.Values[ModelStore.LegacyTarget] = "mock";
        var o = new Options
        {
            JapanMode = true,
            TextEnabled = false,
            DictationEnabled = true,
            VoiceOutputEnabled = false,
            VoiceOutputBackend = VoiceTtsBackends.Local,
            Microphone = "mic",
            AutoCheckUpdates = false,
            SupportCollapsed = true
        };
        LiveSession? session = null;
        var w = new MainWindow(o, _ => { }, vault, () => [new("mic", "麦克风")], supportFiles: new("empty", _ => { }))
        {
            ListVoiceOutputDevices = () => [new("sp", "耳机", "Audio", false, true)],
            PrepareSession = s => { session = s; return new(); },
            RunSession = (_, _, ct) => Task.Delay(Timeout.Infinite, ct)
        };
        UseOfflineProbes(w);
        try
        {
            // Turning on voice output in Japan mode with local backend prompts immediately.
            w.VoiceOutputToggle.IsChecked = true;
            ClickUi(w.VoiceOutputToggle);
            Assert.Contains("本地轻量模型仅支持英语语音输出", w.Feedback.Text);

            // In model settings, clicking Test or Download prompts instead of doing nothing.
            ClickUi(w.NavModels);
            w.Feedback.Text = "";
            Assert.True(w.TestVoiceOutputButton.IsEnabled);
            ClickUi(w.TestVoiceOutputButton);
            Assert.Contains("本地轻量模型仅支持英语语音输出", w.Feedback.Text);

            w.Feedback.Text = "";
            Assert.True(w.DownloadVoiceModelButton.IsEnabled);
            ClickUi(w.DownloadVoiceModelButton);
            Assert.Contains("本地轻量模型仅支持英语语音输出", w.Feedback.Text);

            // Switching backend away and back to local prompts immediately.
            w.VoiceOutputBackendCombo.SelectedValue = VoiceTtsBackends.Bailian;
            w.Feedback.Text = "";
            w.VoiceOutputBackendCombo.SelectedValue = VoiceTtsBackends.Local;
            Assert.Contains("本地轻量模型仅支持英语语音输出", w.Feedback.Text);

            // Starting translation carries explicit unsupported reason and notice.
            w.ToggleTranslation();
            WaitUntilStarted(w);
            Assert.NotNull(session?.VoiceUnavailableReason);
            Assert.Contains("本地轻量模型仅支持英语语音输出", w.Feedback.Text);
            StopSession(w);
        }
        finally { w.Close(); }
    }, 15);
}
