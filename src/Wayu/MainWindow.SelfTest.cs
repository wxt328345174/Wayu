using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using static Wayu.SelfTestAction;
using static Wayu.SelfTestStepStatus;

namespace Wayu;

internal sealed record SelfTestRow(SelfTestStepResult Result)
{
    public string Label => SelfTestCoordinator.Label(Result.Id);
    public string Message => Result.Message;
    public Visibility ShowMessage => string.IsNullOrWhiteSpace(Message) ? Visibility.Collapsed : Visibility.Visible;
    public string Tone => Result.Status switch
    {
        Passed => "Success", Warning => "Warning", Failed or NeedsAction => "Error",
        Running => "Active", _ => "Muted"
    };
    public string State => Result.Status switch
    {
        Pending=>"待测", Running=>"检测中", Passed=>"通过", Warning=>"提示",
        NeedsAction=>"需处理", Failed=>"失败", Skipped=>"已跳过", _=>"已取消"
    };
    public Visibility ShowAction => Result.ActionKind==None ? Visibility.Collapsed : Visibility.Visible;
    public string ActionLabel => Result.ActionKind switch
    {
        RestartAudioHost=>"更新音频服务", RepairDefaults=>"一键修复默认设备", UnmuteMic or UnmuteListen or UnmuteLocal=>"一键解除静音",
        SwitchMonitor=>"切到当前耳机", OpenMicPrivacy=>"麦克风权限", InstallSar=>"安装 SAR",
        GoModels=>"模型配置", GoSettings=>"翻译设置", Retry=>"重试", _=>""
    };
}

internal sealed class SelfTestGroup : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public SelfTestCategory Category { get; }
    public string Title => SelfTestCoordinator.CategoryTitle(Category);
    public string Subtitle => SelfTestCoordinator.CategorySubtitle(Category);
    public string Glyph => SelfTestCoordinator.CategoryGlyph(Category);
    public ObservableCollection<SelfTestRow> Rows { get; }
    public string Summary { get; private set; }
    public string Tone { get; private set; }
    bool expanded, manuallyCollapsed;
    public bool IsExpanded
    {
        get => expanded;
        set
        {
            if (expanded == value) return;
            expanded = value;
            manuallyCollapsed = !value;
            PropertyChanged?.Invoke(this,new(nameof(IsExpanded)));
        }
    }

    internal SelfTestGroup(IGrouping<SelfTestCategory,SelfTestStepId> steps)
    {
        Category = steps.Key;
        Rows = new(steps.Select(id => new SelfTestRow(new(id,Pending))));
        (Summary,Tone) = Aggregate();
    }

    internal void Update(SelfTestStepResult result)
    {
        var row = Rows.First(x => x.Result.Id == result.Id);
        Rows[Rows.IndexOf(row)] = new(result);
        (Summary,Tone) = Aggregate();
        PropertyChanged?.Invoke(this,new(nameof(Summary)));
        PropertyChanged?.Invoke(this,new(nameof(Tone)));
        if (!manuallyCollapsed && result.Status is Failed or NeedsAction or Warning) IsExpanded = true;
    }

    (string,string) Aggregate()
    {
        var running = Rows.FirstOrDefault(x => x.Result.Status == Running);
        if (running != null) return ($"检测中 · {running.Label}","Active");
        int errors = Rows.Count(x => x.Result.Status is Failed or NeedsAction);
        if (errors > 0) return ($"{errors} 项异常","Error");
        int warnings = Rows.Count(x => x.Result.Status == Warning);
        if (warnings > 0) return ($"{warnings} 项提示","Warning");
        int passed = Rows.Count(x => x.Result.Status == Passed);
        if (passed == Rows.Count) return ($"通过 {passed}/{Rows.Count}","Success");
        if (Rows.All(x => x.Result.Status is Skipped or Canceled)) return ("已跳过","Muted");
        return (passed > 0 ? $"待测 ({passed}/{Rows.Count})" : $"待测 ({Rows.Count} 项)","Muted");
    }
}

public partial class MainWindow
{
    internal Func<Options, AudioSelections, ISelfTestEnvironment>? CreateSelfTestEnvironment { get; init; }
    internal Func<string,SarHostClient?,Action<int>,Action<int>,CancellationToken,Task<short[]>> RecordSelfTestAudio { get; init; }
        = InteractiveMicProbe.RecordAsync;
    internal Func<Options,ModelServices>? SelfTestModelFactory { get; init; }
    readonly ObservableCollection<SelfTestGroup> selfGroups = [];
    CancellationTokenSource? selfOperation, recordStop;
    Task selfWork = Task.CompletedTask;
    short[]? selfRecording;
    bool selfPassed;
    internal bool SelfTestOpen => SelfTestLayer.Visibility == Visibility.Visible;

    bool BlockedBySelfTest()
    {
        if (!SelfTestOpen && selfOperation == null) return false;
        if (SelfTestOpen) SelfTestSummaryText.Text = "请先关闭自检，或通过后点「立即开始翻译」。";
        else Feedback.Text = "正在停止自检，请稍候。";
        return true;
    }

    bool CanSelfTest => !closing && !SelfTestOpen && selfOperation == null && running == null &&
        !pickingArea && !VoiceBusy && !routeChanging && !applyingSar && !driverInstalling &&
        downloading == null && languageDownloading == null && pendingDialog == null &&
        UpdateLayer.Visibility != Visibility.Visible;

    void RefreshSelfTest()
    {
        if (SelfTestButton == null || SelfTestLayer == null) return;
        SelfTestButton.IsEnabled = CanSelfTest;
        bool idle = selfOperation == null;
        SelfTestRerunButton.IsEnabled = idle;
        SelfTestStartButton.IsEnabled = idle && selfPassed;
        SelfTestMicRecordButton.IsEnabled = idle || recordStop != null;
        SelfTestMicRecordButton.Content = recordStop == null ? "开始说话实测（5 秒）" : "停止录音";
        SelfTestMicReplayButton.IsEnabled = idle && selfRecording is {Length: >0};
        SelfTestMicTranslateButton.IsEnabled = settings.DictationEnabled && SelfTestMicReplayButton.IsEnabled;
    }

    void OpenSelfTest(object sender, RoutedEventArgs e)
    {
        if (!CanSelfTest) return;
        if (HasModelDraft)
        {
            SelectPage(NavModels);
            ScrollToCard(FirstDraft);
            Feedback.Text = "请先保存或撤销模型配置，再运行开局自检。";
            return;
        }
        var selection = Applied(settings);
        if (HasPendingSarChanges || (selection.WantsRx && selection.ListenOutput.Length == 0 ||
            settings.CanVoiceOutput && selection.WantsLocal && selection.LocalOutput.Length == 0))
        {
            SelectPage(NavSettings);
            ScrollToCard(AudioCard);
            Feedback.Text = "请先选择实体播放耳机并应用语音设备设置，或撤销待应用的修改。";
            return;
        }
        TranslationCard.Cancel();
        SpeechCard.Cancel();
        Workspace.IsEnabled = false;
        SelfTestGroupsList.ItemsSource = selfGroups;
        Motion.ShowDialog(SelfTestLayer, SelfTestCard);
        SelfTestCloseButton.Focus();
        BeginSelfOperation(ct => RunSelfTest(false,ct));
    }

    void BeginSelfOperation(Func<CancellationToken,Task> work)
    {
        if (!SelfTestOpen || selfOperation != null) return;
        selfWork = Execute();
        async Task Execute()
        {
            using var source = selfOperation = new();
            RefreshSelfTest();
            try { await work(source.Token); }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { }
            catch (Exception)
            {
                if (!source.IsCancellationRequested)
                    SelfTestSummaryText.Text = "操作未完成，请检查设备及模型配置后重试。";
            }
            finally
            {
                selfOperation = null;
                RefreshSelfTest();
            }
        }
    }

    void ToggleAllSelfTests(object sender,RoutedEventArgs e)
    {
        bool expand = !selfGroups.All(group => group.IsExpanded);
        foreach (var group in selfGroups) group.IsExpanded = expand;
    }

    void RefreshSelfTestToggle() => SelfTestToggleAllButton.Content =
        selfGroups.All(group => group.IsExpanded) ? "收起全部" : "展开全部";

    async Task RunSelfTest(bool force,CancellationToken ct)
    {
        selfPassed = false;
        selfRecording = null;
        SelfTestMicResult.Text = "";
        SelfTestSummaryText.Text = "正在自检…";
        SelfTestScroll.ScrollToTop();
        var config = settings with { };
        var selection = Applied(config);
        var plan = SelfTestCoordinator.BuildPlan(config,selection);
        selfGroups.Clear();
        foreach (var steps in plan.Steps.GroupBy(SelfTestCoordinator.Category))
        {
            var group = new SelfTestGroup(steps);
            group.PropertyChanged += (_,e) =>
            {
                if (e.PropertyName == nameof(SelfTestGroup.IsExpanded)) RefreshSelfTestToggle();
            };
            selfGroups.Add(group);
        }
        RefreshSelfTestToggle();
        SelfTestMicSection.Visibility = SelfTestMicCard.Visibility = config.DictationEnabled || selection.WantsTx ? Visibility.Visible : Visibility.Collapsed;
        SelfTestTxRow.Visibility = selection.WantsTx ? Visibility.Visible : Visibility.Collapsed;
        ResetMeters();
        SelfTestChecklistSection.Visibility = SelfTestChecklistCard.Visibility = plan.GameChecklist.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelfTestChecklistText.Text = string.Join("\n",plan.GameChecklist.Select(x=>"• "+x.Message));
        ISpeechSynthesizer? tts = null;
        try
        {
            var env = CreateSelfTestEnvironment?.Invoke(config,selection);
            if (env == null)
            {
                if (config.CanVoiceOutput && config.HasSupportedVoiceBackendForMode)
                {
                    if (!config.UsesCloudVoiceOutput) voiceModel = InspectModel(false);
                    try { tts = OpenVoiceModel(); }
                    catch (Exception) { /* The TTS step reports missing configuration independently. */ }
                }
                env = new SelfTestEnvironment(config,selection,CheckSelfTestSettingsAsync,Dispatcher,
                    SelfTestServices(config),connections,modelScheduler,tts,voiceCache,sarHost,vadPool.Rent,ocrPool.Rent,appLog);
            }
            var report = await SelfTestCoordinator.RunAsync(plan,env,ct,result =>
            {
                selfGroups.First(g => g.Category == SelfTestCoordinator.Category(result.Id)).Update(result);
            },force);
            ct.ThrowIfCancellationRequested();
            var errors = report.Steps.Where(x => x.Status is Failed or NeedsAction).ToArray();
            var warnings = report.Steps.Where(x => x.Status == Warning).ToArray();
            static string Modules(IEnumerable<SelfTestStepResult> results) => string.Join("、",
                results.Select(x => SelfTestCoordinator.Category(x.Id)).Distinct().Select(SelfTestCoordinator.CategoryTitle));
            selfPassed = report.Steps.All(x => x.Status is Passed or Warning);
            SelfTestSummaryText.Text = errors.Length > 0 ? $"请先处理 {errors.Length} 项异常（{Modules(errors)}）。" :
                !selfPassed ? "自检未完成，请重新自检。" :
                warnings.Length > 0 ? $"自检通过，有 {warnings.Length} 条提示（{Modules(warnings)}）。" :
                "自检全部通过，可以开始翻译。";
        }
        finally { tts?.Dispose(); }
    }

    internal ModelServices SelfTestServices(Options config) =>
        SelfTestModelFactory?.Invoke(config) ?? new(SavedClient(false),
            config.DictationEnabled || config.TeamVoiceEnabled ? SavedClient(true) : null);

    ModelClient SavedClient(bool voice)
    {
        try { return models.Client(voice); }
        catch (HubException) { return ModelClient.Unconfigured(voice); }
    }

    void RerunSelfTest(object sender,RoutedEventArgs e) => BeginSelfOperation(ct=>RunSelfTest(true,ct));
    void CloseSelfTestClick(object sender,RoutedEventArgs e) => CloseSelfTest();
    void SelfTestKeyDown(object sender,KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        CloseSelfTest();
    }

    void CloseSelfTest()
    {
        if (!SelfTestOpen) return;
        SelfTestLayer.Visibility = Visibility.Collapsed;
        selfOperation?.Cancel();
        ResetMeters();
        selfRecording = null;
        SelfTestMicResult.Text = "";
        selfPassed = false;
        Workspace.IsEnabled = true;
        RefreshSelfTest();
    }

    void StartAfterSelfTest(object sender,RoutedEventArgs e)
    {
        if (!SelfTestOpen || !selfPassed || selfOperation != null) return;
        CloseSelfTest();
        ToggleTranslation(explicitStart:true);
    }

    void SelfTestFix(object sender,RoutedEventArgs e)
    {
        if (!SelfTestOpen || selfOperation != null || sender is not Button {DataContext:SelfTestRow row}) return;
        var action = row.Result.ActionKind;
        switch (action)
        {
            case GoModels:
                CloseSelfTest();
                SelectPage(NavModels);
                ScrollToCard(row.Result.Id switch {SelfTestStepId.Speech=>SpeechCard,SelfTestStepId.Tts=>VoiceOutputCard,_=>TranslationCard});
                return;
            case GoSettings or InstallSar:
                CloseSelfTest();
                SelectPage(NavSettings);
                ScrollToCard(row.Result.Id switch
                {
                    SelfTestStepId.Screen=>ChatCard,
                    SelfTestStepId.Shortcuts=>ShortcutCard,
                    _=>AudioCard
                });
                if (action==InstallSar) InstallSarClick(sender,e);
                return;
            case OpenMicPrivacy:
                OpenMicrophonePrivacySettings(sender,e);
                SelfTestSummaryText.Text = Feedback.Text;
                return;
            default:
                BeginSelfOperation(ct=>RepairAndCheck(action,ct));
                return;
        }
    }

    async Task RepairAndCheck(SelfTestAction action,CancellationToken ct)
    {
        var selection = Applied(settings);
        selfPassed = false;
        SelfTestSummaryText.Text = "正在处理…";
        if (action==RepairDefaults && sarHost!=null) await sarHost.RepairDefaultsAsync(selection.ListenOutput,selection.Microphone);
        else if (action==RestartAudioHost)
        {
            if (!await RestartAudioHostAsync(ct))
            { SelfTestSummaryText.Text="更新失败，请从托盘退出瓦语后重新打开，再运行自检。"; return; }
        }
        else if (action==SwitchMonitor)
        {
            if (!LoadDevices() || playbackFailed ||
                AudioDeviceResolver.Playback(selection.ListenOutput,sarPlayback,false).Switch is not { } target)
            {
                SelfTestSummaryText.Text = "没有可切换的默认耳机，请在翻译设置中选择实体设备。";
                return;
            }
            draft = selection with {ListenOutput=target.Id};
            if (!await ApplySarSelectionsAsync(ct))
            {
                ResetSarDraft();
                if (!ct.IsCancellationRequested) SelfTestSummaryText.Text = "请在翻译设置中完成耳机配置。";
                return;
            }
        }
        else if (action is UnmuteMic or UnmuteListen or UnmuteLocal)
        {
            string id = action==UnmuteMic ? selection.Microphone : action==UnmuteListen ? selection.ListenOutput : selection.LocalOutput;
            await Task.Run(()=>
            {
                using var devices = new MMDeviceEnumerator();
                var flow = action==UnmuteMic ? DataFlow.Capture : DataFlow.Render;
                using var device = RenderSetup.Endpoint(devices,id,flow);
                ct.ThrowIfCancellationRequested();
                if (SarWindowsIdentity.Physical(device,flow)) SarWindowsIdentity.TryUnmuteEndpoint(device,.5f);
            },ct);
        }
        ct.ThrowIfCancellationRequested();
        await RunSelfTest(false,ct);
    }

    DispatcherTimer? meterTimer;
    internal bool SelfTestMeterRunning => meterTimer?.IsEnabled == true;

    string? TxMeterProblem() => sarHost switch
    {
        null or { Healthy: false } => "声卡未运行",
        { TxDefaultConflict: true } => "默认冲突",
        { TxMuted: true } => "已静音",
        { CanSend: false } or { Endpoints.Tx: null or "" } => "不可用",
        _ => null
    };

    void ResetMeters()
    {
        meterTimer?.Stop();
        meterTimer = null;
        SelfTestMicMeter.Value = SelfTestTxMeter.Value = 0;
        SelfTestMicMeterText.Text = "待测";
        SelfTestTxMeterText.Text = TxMeterProblem() ?? "待测";
    }

    sealed class MeterPeak
    {
        int pending;
        public void Push(int value)
        {
            int prior = Volatile.Read(ref pending);
            while (value > prior)
            {
                int observed = Interlocked.CompareExchange(ref pending,value,prior);
                if (observed == prior) break;
                prior = observed;
            }
        }

        public void Draw(ProgressBar bar,TextBlock label)
        {
            int peak = Interlocked.Exchange(ref pending,0);
            int next = Math.Max(peak,(int)bar.Value - 6);
            bar.Value = next;
            label.Text = $"{next}%";
        }
    }

    void RecordSelfTest(object sender,RoutedEventArgs e)
    {
        if (recordStop != null) { recordStop.Cancel(); return; }
        var selection = Applied(settings);
        if (string.IsNullOrWhiteSpace(selection.Microphone))
        {
            SelfTestMicResult.Text = "请先在翻译设置中选择本人麦克风。";
            return;
        }
        BeginSelfOperation(async ct=>
        {
            using var stop = recordStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            selfRecording = null;
            RefreshSelfTest();
            SelfTestMicResult.Text = "请对着麦克风说话…";
            var host = selection.WantsTx ? sarHost : null;
            var mic = new MeterPeak();
            var tx = new MeterPeak();
            int txStarted = 0, txFailed = 0;
            void ReceiveTx(int value)
            {
                if (value == InteractiveMicProbe.TxUnavailable) Interlocked.Exchange(ref txFailed,1);
                else
                {
                    tx.Push(value);
                    Interlocked.Exchange(ref txStarted,1);
                }
            }
            void DrawMeters()
            {
                mic.Draw(SelfTestMicMeter,SelfTestMicMeterText);
                var problem = Volatile.Read(ref txFailed) != 0 ? "采集失败" :
                    Volatile.Read(ref txStarted) == 0 || host != null ? TxMeterProblem() : null;
                if (problem == null) tx.Draw(SelfTestTxMeter,SelfTestTxMeterText);
                else
                {
                    SelfTestTxMeter.Value = 0;
                    SelfTestTxMeterText.Text = problem;
                }
            }
            meterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            meterTimer.Tick += (_,_) => DrawMeters();
            DrawMeters();
            meterTimer.Start();
            try
            {
                var pcm = await Task.Run(()=>RecordSelfTestAudio(selection.Microphone,host,
                    mic.Push,ReceiveTx,stop.Token),ct);
                ct.ThrowIfCancellationRequested();
                selfRecording = pcm;
                SelfTestMicResult.Text = pcm.Length==0 ? "没有录到声音，请检查麦克风。" : "录音完成，可在耳机中回放。";
            }
            catch (Exception) when (!ct.IsCancellationRequested) { SelfTestMicResult.Text="录音失败，请检查麦克风和权限。"; }
            finally
            {
                recordStop = null;
                ResetMeters();
            }
        });
    }

    void ReplaySelfTest(object sender,RoutedEventArgs e)
    {
        if (selfRecording is not {Length:>0} pcm) return;
        BeginSelfOperation(async ct=>
        {
            LoadDevices();
            var selection = Applied(settings);
            string? id = new[]{selection.LocalOutput,selection.ListenOutput}.FirstOrDefault(x=>sarPlayback.Any(d=>d.Id==x))
                ?? AudioDeviceResolver.Playback("",sarPlayback,true).Fill?.Id;
            if (id==null) { SelfTestMicResult.Text="请先连接并选择实体耳机。"; return; }
            var sound = new SynthesizedAudio(pcm.Select(v=>v/32768f).ToArray(),16000);
            await (VoicePlayer??VoiceOutputPlayer.Windows).PlayAsync(new(sound,id,selection.LocalVolume/100f,null,0),ct);
            if (!ct.IsCancellationRequested) SelfTestMicResult.Text="回放完成。";
        });
    }

    void TranslateSelfTest(object sender,RoutedEventArgs e)
    {
        if (!settings.DictationEnabled || selfRecording is not {Length:>0} pcm || HasModelDraft) return;
        BeginSelfOperation(async ct=>
        {
            SelfTestMicResult.Text="正在试译…";
            try
            {
                var services = SelfTestServices(settings);
                services.Translation.ValidateCredential();
                services.Speech!.ValidateCredential();
                var heard = await services.Speech!.RecognizeAsync(Wayu.Clip.EncodeWave(pcm),ct);
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(heard)) { SelfTestMicResult.Text="没有听清，请重新录音。"; return; }
                var text = await services.Translation.TranslateAsync(heard,ct,source:Source.Dictation,plan:new(settings));
                ct.ThrowIfCancellationRequested();
                SelfTestMicResult.Text=$"听到：“{heard}” → 译为：“{text}”";
            }
            catch (Exception) when (!ct.IsCancellationRequested) { SelfTestMicResult.Text="试译失败，请检查语音识别及翻译配置。"; }
        });
    }
}
