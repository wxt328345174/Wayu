using System.Text.Json;
using SkiaSharp;

namespace Wayu.Tests;

public class GlobalTests
{
    [Fact]
    public void FirstRunMatchesRecommendedDefaultsWithoutSharingLocalSettings()
    {
        var options = Options.Load(System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"), "settings.json"));
        Assert.Equal(ModelAccounts.Defaults(), options.Services);
        Assert.Equal("deepseek-flash", options.Services!.Translation.Model);
        Assert.Equal("qwen-audio-3.1-asr-flash", options.Services.Speech.Model);
        Assert.True(options.ReadsChat && options.TeamVoiceEnabled && options.DictationEnabled);
        Assert.False(options.DirectSendEnabled);
        Assert.Equal(TalkKey.Mouse5, options.DirectSendKey);
        Assert.True(options.Locked && options.HistoryEnabled);
        Assert.Equal(18, options.Font);
        Assert.Equal("#808080", options.CaptionBackground);
        Assert.Equal(15, options.BackgroundOpacity);
        Assert.Null(options.Chat);
        Assert.Empty(options.ChatDisplay);
        Assert.Empty(options.ChatNickname);
        Assert.Empty(options.TeamInput);
        Assert.Empty(options.Microphone);
        Assert.Equal(new Region(54, 1063, 556, 310), options.ChatArea(2560, 1440));
        Assert.False((options with { JapanMode = true }).ReadsChat);
    }

    [Fact]
    public void ChineseFiltersDefaultOnForBothNewAndExistingProfilesAndRoundTripIndependently()
    {
        foreach (var options in new[] { new Options(), Options.Decode("""{"TextEnabled":false,"CableVoiceEnabled":true}""") })
        {
            Assert.True(options.ChatChineseFilter);
            Assert.True(options.TeamVoiceChineseFilter);
            var chatOnly = Options.Decode(JsonSerializer.Serialize(options with { TeamVoiceChineseFilter = false }));
            Assert.True(chatOnly.ChatChineseFilter);
            Assert.False(chatOnly.TeamVoiceChineseFilter);
            var voiceOnly = Options.Decode(JsonSerializer.Serialize(options with { ChatChineseFilter = false }));
            Assert.False(voiceOnly.ChatChineseFilter);
            Assert.True(voiceOnly.TeamVoiceChineseFilter);
            Assert.Equal(options.TextEnabled, voiceOnly.TextEnabled);
            Assert.Equal(options.TeamVoiceEnabled, voiceOnly.TeamVoiceEnabled);
        }
    }

    [Fact]
    public void DirectSendNeedsAnExplicitChoiceAndAcceptsSharedOrSeparateHongKongKeys()
    {
        var legacy = Options.Decode("""{"DictationEnabled":true}""");
        Assert.False(legacy.CanDirectSend);
        Assert.False(legacy.DirectSendEnabled);
        Assert.Equal(TalkKey.Mouse5, legacy.DirectSendKey);
        var current = legacy with { DirectSendEnabled = true, DirectSendKey = 'R' };
        var json = JsonSerializer.Serialize(current);
        Assert.DoesNotContain("CanDirectSend", json);
        var saved = Options.Decode(json);
        Assert.Equal('R', saved.DirectSendKey);
        Assert.True(saved.CanDirectSend);
        Assert.False((saved with { JapanMode = true }).CanDirectSend);
        Assert.False((saved with { DictationEnabled = false }).CanDirectSend);
        var shared = Options.Decode(JsonSerializer.Serialize(saved with { DictationKey = 'R' }));
        Assert.True(shared.CanDirectSend);
        Assert.False((shared with { DirectSendEnabled = false }).CanDirectSend);
        Assert.False((saved with { DirectSendKey = 0 }).CanDirectSend);
        Assert.False((saved with { DirectSendKey = -1 }).CanDirectSend);
        foreach (var key in new[] { (int)'R', 0xA2 })
        {
            var conflict = saved with { PauseKey = 0x100 | 'R', DirectSendKey = key };
            Assert.Contains("直接发送", PauseShortcut.Conflict(conflict));
            Assert.Contains("直接发送", PauseShortcut.AreaConflict(conflict with { AreaKey = conflict.PauseKey }));
            Assert.Empty(PauseShortcut.Conflict(conflict with { JapanMode = true }));
            Assert.Empty(PauseShortcut.Conflict(conflict with { DirectSendEnabled = false }));
        }
    }

    [Fact]
    public void ManualSelectionStaysOnItsDisplayAndResetRestoresPrimaryPreset()
    {
        var options = JsonSerializer.Deserialize<Options>("{}")!;
        Assert.Equal(0x72, options.PauseKey);
        Assert.Equal(0x73, options.AreaKey);
        var screen = new CaptureScreen("two", -2560, -400, 2560, 1440);
        Assert.Equal(new Region(54, 1063, 556, 310), screen.Resolve(options));
        var box = new Region(120, 120, 420, 220);
        options.Apply(box, screen.Width, screen.Height, screen.Device);
        options.PauseKey = 0;
        var saved = JsonSerializer.Deserialize<Options>(JsonSerializer.Serialize(options))!;
        Assert.Equal(0, saved.PauseKey);
        Assert.Equal(box, (screen with { X = 0, Y = 0 }).Resolve(saved));
        Assert.Null((screen with { Device = "one" }).Resolve(saved));
        Assert.Null((screen with { Height = 1080 }).Resolve(saved));
        Assert.Null(screen.Resolve(saved with { Chat = box with { X = int.MaxValue } }));
        saved.ResetAreas();
        Assert.Empty(saved.ChatDisplay);
        Assert.Equal(Options.ChatPreset(1280, 720), (screen with { Width = 1280, Height = 720 }).Resolve(saved));
    }

    [Fact]
    public void ChordConflictsAndRegistrationAreCheckedOnEveryChange()
    {
        const int chord = 0x100 | 'P';
        var options = new Options { PauseKey = chord };
        Assert.Empty(PauseShortcut.Conflict(options));
        Assert.Contains("中译英", PauseShortcut.Conflict(options with { DictationKey = 'P' }));
        Assert.Contains("回看", PauseShortcut.Conflict(options with { HistoryKey = 0xA2 }));
        Assert.Empty(PauseShortcut.Conflict(options with { HistoryKey = 0xA2, HistoryEnabled = false }));
        Assert.Contains("锁定", PauseShortcut.Conflict(options with { LockKey = 'P' }));
        Assert.Contains("框选", PauseShortcut.Conflict(options with { AreaKey = chord }));
        Assert.Contains("启停", PauseShortcut.AreaConflict(options with { AreaKey = chord }));
        Assert.Empty(PauseShortcut.AreaConflict(new Options { AreaKey = 0x100 | 'R' }));
        Assert.Distinct(PauseShortcut.Choices.Select(k => k.Code));
        List<(int, int, int)> binds = [];
        List<int> released = [];
        using (var binding = new PauseShortcut((id, flags, key) => { binds.Add((id, flags, key)); return true; },
            released.Add, () => Assert.Fail()))
        {
            Assert.True(binding.Bind(chord));
            Assert.True(binding.Bind(chord));
            Assert.Equal((1, 0x4006, (int)'P'), Assert.Single(binds));
            Assert.True(binding.Bind(0));
            Assert.False(binding.Bind(int.MaxValue));
            Assert.True(binding.Bind(Options.DefaultPauseKey));
        }
        Assert.Equal(new[] { 1, 2 }, released);
        List<int> areaIds = [];
        using (var areaBinding = new PauseShortcut((id, _, _) => { areaIds.Add(id); return true; },
            _ => { }, () => Assert.Fail(), PauseShortcut.AreaIdBase))
        {
            Assert.True(areaBinding.Bind(Options.DefaultAreaKey));
            Assert.True(areaBinding.Bind(0x74));
        }
        Assert.Equal(new[] { PauseShortcut.AreaIdBase + 1, PauseShortcut.AreaIdBase + 2 }, areaIds);
    }

    [Fact]
    public async Task ScreenChangesRetryOnlyTextWhileAudioKeepsRunning()
    {
        var options = new Options { TeamVoiceEnabled = true, DictationEnabled = true };
        var screen = new CaptureScreen("two", -1280, 0, 1280, 720);
        var box = new Region(27, 412, 520, 185);
        options.Apply(box, screen.Width, screen.Height, screen.Device);
        using var stop = new CancellationTokenSource();
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var states = new List<string>();
        var frames = new List<(CaptureScreen, Region)>();
        int queries = 0, lanes = 0, opened = 0, disposed = 0;
        var session = new LiveSession(options, new(""), _ => Assert.Fail(), states.Add, Assert.Fail, stop.Token)
        {
            FindScreen = device => device != screen.Device ? null : ++queries switch
            {
                1 => null,
                2 => screen with { Width = 1920 },
                4 => null, // The display changed during OCR. Discard the stale result and rescan.
                _ => screen
            },
            OpenCapture = (display, area) =>
            {
                var instance = ++opened;
                if (instance == 2) throw new CaptureUnavailableException("initialize_failed");
                var reads = 0;
                return new SyntheticCaptureFeed(() =>
                {
                    // First session is closed after the in-flight frame's display vanishes.
                    // The third simulates device loss after an empty poll.
                    if (instance == 3 && ++reads == 1) return null;
                    if (instance == 3) throw new CaptureUnavailableException("frame_failed");
                    frames.Add((display, area));
                    if (frames.Count == 3) seen.TrySetResult();
                    var frame = new SKBitmap(area.Width, area.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
                    frame.Erase(SKColors.Black);
                    return frame;
                }, () => disposed++);
            },
            RunAudio = (_, ct) => { lanes++; return Task.Delay(Timeout.Infinite, ct); }
        };
        var worker = session.RunAsync();
        try { await seen.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        finally
        {
            stop.Cancel();
            try { await worker; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        Assert.Equal(2, lanes);
        Assert.Equal((4, 3), (opened, disposed));
        Assert.Contains(states, state => state.Contains("断开") && state.Contains("语音运行中"));
        Assert.Contains(states, state => state.Contains("重新框选"));
        Assert.Equal("文字与语音翻译中", states.Last());
        Assert.All(frames, entry => Assert.Equal((screen, box), entry));
        Assert.True(session.Scans >= 2);
        Assert.Equal(0, session.Translator.Stats.Calls);
    }
}
