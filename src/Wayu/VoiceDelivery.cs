namespace Wayu;

internal enum VoiceBranchState { NotSelected, Ready, Waiting, Unavailable, Completed, Failed, Canceled }
internal readonly record struct VoiceBranchResult(VoiceBranchState State,long FirstMs=-1,long DoneMs=-1)
{
    internal bool Complete=>State==VoiceBranchState.Completed;
}
internal readonly record struct VoiceDeliveryResult(VoiceBranchResult Local,VoiceBranchResult Game)
{
    internal bool AnyCompleted=>Local.Complete||Game.Complete;
    internal VoiceOutputResult Summary => (Local.State,Game.State) switch
    {
        (VoiceBranchState.Completed,VoiceBranchState.Completed)=>VoiceOutputResult.BothPlayed,
        (VoiceBranchState.Completed,VoiceBranchState.NotSelected)=>VoiceOutputResult.Played,
        (VoiceBranchState.Completed,_)=>VoiceOutputResult.LocalPlayedGameUnavailable,
        (VoiceBranchState.NotSelected,VoiceBranchState.Completed)=>VoiceOutputResult.GamePlayed,
        (_,VoiceBranchState.Completed)=>VoiceOutputResult.GamePlayedLocalUnavailable,
        (VoiceBranchState.Canceled,_) or (_,VoiceBranchState.Canceled)=>VoiceOutputResult.Canceled,
        (VoiceBranchState.Failed,_) or (_,VoiceBranchState.Failed)=>VoiceOutputResult.Failed,
        (VoiceBranchState.NotSelected,VoiceBranchState.Waiting)=>VoiceOutputResult.GameWaiting,
        (VoiceBranchState.NotSelected,_)=>VoiceOutputResult.GameUnavailable,
        (_,VoiceBranchState.NotSelected)=>VoiceOutputResult.LocalUnavailable,
        _=>VoiceOutputResult.OutputUnavailable
    };
    internal string Fields=>$"localResult={Local.State} gameResult={Game.State} localFirstMs={Local.FirstMs} localDoneMs={Local.DoneMs} gameFirstMs={Game.FirstMs} gameDoneMs={Game.DoneMs}";
}

// One utterance, one synthesis; independent players receive the same immutable PCM.
// Readiness is checked again immediately before playback, after the synthesis delay.
internal sealed class VoiceDelivery(AudioSelections selection,IVoiceOutputPlayer localPlayer,
    IVoiceOutputPlayer? gamePlayer,Func<VoiceBranchState> localState,Func<VoiceBranchState> gameState,
    IPttKeyHolder? ptt,Options settings,Func<int,bool>? held=null,Func<string>? gameEpoch=null)
{
    readonly int gameKey = settings.GamePttKey;
    internal volatile VoicePlaybackParams Playback = new(settings.VoiceOutputSpeedPercent,
        settings.VoiceOutputVolume, selection.LocalVolume);

    // A prepared route with an authorized auto key may open its own client
    // stream; manual playback requires an already stable active stream.
    internal static VoiceBranchState GameRouteState(bool prepared,bool automatic,bool validPtt,bool active)=>
        !prepared||automatic&&!validPtt?VoiceBranchState.Unavailable:
        active||automatic&&validPtt?VoiceBranchState.Ready:VoiceBranchState.Waiting;

    VoiceBranchState GameReadiness()
    {
        if(!selection.WantsGame)return VoiceBranchState.NotSelected;
        return gameState();
    }
    internal (VoiceBranchState Local,VoiceBranchState Game) Readiness()=>(
        selection.WantsLocal?localState():VoiceBranchState.NotSelected,GameReadiness());
    internal bool CanDeliver {get {var state=Readiness();return state.Local==VoiceBranchState.Ready||state.Game==VoiceBranchState.Ready;}}
    internal VoiceDeliveryResult Unavailable()
    {
        var (local,game)=Readiness();
        return new(new(local==VoiceBranchState.Ready?VoiceBranchState.Unavailable:local),
            new(game==VoiceBranchState.Ready?VoiceBranchState.Unavailable:game));
    }

    internal bool CanStream(bool? requested,VoiceSynthesisCache.CacheKey key,ISpeechSynthesizer synth)=>
        (!selection.WantsLocal||StreamingVoicePlayback.CanUse(requested,key,synth,localPlayer))&&
        (!selection.WantsGame||gamePlayer!=null&&StreamingVoicePlayback.CanUse(requested,key,synth,gamePlayer))&&
        (selection.WantsLocal||selection.WantsGame);

    internal async Task<VoiceDeliveryResult> PlayStreamAsync(IStreamingSpeechSynthesizer synth,
        VoiceSynthesisCache.CacheKey key,VoiceSynthesisCache? cache,Action<bool,bool>? pttEvent,
        CancellationToken ct,string? expectedEpoch=null,Action<bool,Exception>? onBranchFailed=null,
        Action? renderCompat=null,Action<StreamPlaybackMetrics>? report=null, VoicePlaybackParams? playback=null)
    {
        playback ??= Playback;
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var buffer=new StreamingVoiceBuffer(lifetime.Token);
        long start=Environment.TickCount64,synthDone=-1;
        ModelUsage usage=default;
        async Task Produce()
        {
            try
            {
                var done=await synth.ProduceAsync(key.NormalizedText,new(key.VoiceId,key.SpeedPercent,key.Japan),
                    (pcm,token)=>{token.ThrowIfCancellationRequested();buffer.Append(pcm);return ValueTask.CompletedTask;},
                    lifetime.Token).ConfigureAwait(false);
                buffer.Complete();
                usage=done.Usage;
                synthDone=Environment.TickCount64-start;
                ct.ThrowIfCancellationRequested();
                if(cache!=null&&buffer.Cacheable)cache.Put(key,buffer.ToAudio());
            }
            catch(Exception ex){buffer.Fail(ex);lifetime.Cancel();throw;}
        }
        async Task<VoiceDeliveryResult> Play()
        {
            await buffer.Ready.ConfigureAwait(false);
            return await PlayAsync(default,pttEvent,lifetime.Token,expectedEpoch,onBranchFailed,renderCompat,buffer,playback).ConfigureAwait(false);
        }
        var producer=Produce();
        var playing=Play();
        try
        {
            await Task.WhenAll(producer,playing).ConfigureAwait(false);
            return await playing;
        }
        finally
        {
            report?.Invoke(new(buffer.FirstPcmMs,buffer.BufferReadyMs,buffer.FirstOutputMs,synthDone,
                Environment.TickCount64-start,buffer.Underruns,buffer.GapMs,buffer.AudioMs,usage));
        }
    }

    internal string? CaptureGameEpoch()=>gameEpoch?.Invoke();
    internal async Task<VoiceDeliveryResult> PlayAsync(SynthesizedAudio audio,Action<bool,bool>? pttEvent,CancellationToken ct,string? expectedEpoch=null,
        Action<bool,Exception>? onBranchFailed=null,Action? renderCompat=null,StreamingVoiceBuffer? stream=null, VoicePlaybackParams? playback=null)
    {
        playback ??= Playback;
        long start=Environment.TickCount64;
        var local=Task.Run(()=>PlayOne(false),CancellationToken.None);
        var game=Task.Run(()=>PlayOne(true),CancellationToken.None);
        await Task.WhenAll(local,game).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new(await local,await game);

        async Task<VoiceBranchResult> PlayOne(bool tx)
        {
            long first=-1;
            try{return await PlayReady().ConfigureAwait(false);}
            catch(OperationCanceledException)when(ct.IsCancellationRequested){return new(VoiceBranchState.Canceled,first);}
            catch(Exception ex)
            {
                try{onBranchFailed?.Invoke(tx,ex);}catch{}
                return new(VoiceBranchState.Failed,first,Environment.TickCount64-start);
            }

            async Task<VoiceBranchResult> PlayReady()
            {
                if(ct.IsCancellationRequested)return new(VoiceBranchState.Canceled);
                if(tx&&expectedEpoch!=null&&gameEpoch?.Invoke()!=expectedEpoch)return new(VoiceBranchState.Unavailable);
                var state=tx?GameReadiness():
                    (selection.WantsLocal?localState():VoiceBranchState.NotSelected);
                if(state!=VoiceBranchState.Ready)return new(state);
                var player=tx?gamePlayer:localPlayer;
                if(player==null)return new(VoiceBranchState.Unavailable);
                // A user-held key belongs to the user. Never inject a second down or release it.
                bool manual=tx&&ptt!=null&&held?.Invoke(gameKey)==true;
                bool StillHeld()=>!manual||held!(gameKey);
                using var guarded=manual?CancellationTokenSource.CreateLinkedTokenSource(ct):null;
                var token=guarded?.Token??ct;
                async Task WatchManualKey()
                {
                    if(guarded==null)return;
                    try
                    {
                        while(!token.IsCancellationRequested)
                        {
                            if(!StillHeld()){guarded.Cancel();return;}
                            await Task.Delay(20,token).ConfigureAwait(false);
                        }
                    }
                    catch(OperationCanceledException)when(token.IsCancellationRequested){}
                }
                var watching=WatchManualKey();
                try
                {
                    var r=new VoicePlaybackRequest(audio,tx?SarVoicePlayer.Target:selection.LocalOutput,
                        (tx ? playback.GameVolume : playback.LocalVolume)/100f,null,0)
                    { Stream=stream,IsolateReader=stream!=null,RenderCompat=renderCompat,PrimaryStarted=()=>Interlocked.CompareExchange(ref first,Environment.TickCount64-start,-1),RouteEpoch=tx?expectedEpoch:null };
                    // No lease or automatic keypress for the physical output. The
                    // game player alone owns the lease and verifies stream continuity.
                    await StreamingVoicePlayback.PlayCompleteAsync(player,r,tx&&!manual?ptt:null,
                        gameKey,tx?pttEvent:null,token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if(stream is {CompleteSuccessfully:false})throw new InvalidOperationException("Incomplete playback.");
                    return new(VoiceBranchState.Completed,Interlocked.Read(ref first),Environment.TickCount64-start);
                }
                catch(OperationCanceledException)when(ct.IsCancellationRequested){return new(VoiceBranchState.Canceled,Interlocked.Read(ref first));}
                catch(OperationCanceledException)when(manual&&token.IsCancellationRequested)
                {return new(VoiceBranchState.Canceled,Interlocked.Read(ref first));}
                catch(TimeoutException)when(tx){return new(VoiceBranchState.Waiting,Interlocked.Read(ref first),Environment.TickCount64-start);}
                finally
                {
                    if(guarded!=null){guarded.Cancel();await watching.ConfigureAwait(false);}
                }
            }
        }
    }
}
