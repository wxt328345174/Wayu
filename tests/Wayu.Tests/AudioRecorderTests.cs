using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Wayu.Tests;

public partial class VoiceTests
{
    public sealed class AudioRecorderTests
    {
        static readonly TimeSpan Limit = TimeSpan.FromSeconds(4);
        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        sealed class FakeInput : IAudioRecorder
        {
            internal readonly TaskCompletionSource Opened = Signal(), Started = Signal(), Closing = Signal();
            internal TaskCompletionSource? UnblockClose;
            internal Action? OnStop;
            internal bool NoStopEvent, SlowStart, CloseError;
            internal int StopCount;
            internal volatile CaptureState Status;
            CaptureDataAvailableHandler? receive;
            Action<bool>? stopped;
            public CaptureState State => Status;

            public void Start(CaptureDataAvailableHandler receive, Action<bool> stopped)
            {
                this.receive = receive;
                this.stopped = stopped;
                Status = SlowStart ? CaptureState.Starting : CaptureState.Capturing;
                Started.SetResult();
            }

            public void Packet(AudioClientBufferFlags flags = 0) =>
                receive!(MemoryMarshal.AsBytes(Sound(96).AsSpan()), flags, 0, 0);

            public void End(bool ok)
            {
                Status = CaptureState.Stopped;
                stopped!(ok);
            }

            public void Stop()
            {
                StopCount++;
                OnStop?.Invoke();
                if (!NoStopEvent) End(true);
            }

            public async ValueTask DisposeAsync()
            {
                Closing.SetResult();
                if (UnblockClose != null) await UnblockClose.Task.WaitAsync(Limit);
                if (CloseError) throw new InvalidOperationException();
            }
        }

        sealed class Trial : IDisposable
        {
            internal readonly CancellationTokenSource Cancel = new();
            internal readonly FakeInput Input = new();
            internal readonly List<Clip> Clips = [];
            internal readonly RecorderSlot Slot;
            internal readonly AudioRecorder Recorder;
            internal readonly VoiceGate Gate;
            internal volatile Permit Key = Permit.Capture;
            internal int Opens;

            internal Trial(bool microphone = true, int startupMs = 3000, int closeMs = 1000,
                ManualResetEventSlim? opening = null)
            {
                Slot = new(microphone, (id, mic) =>
                {
                    Interlocked.Increment(ref Opens);
                    Assert.Equal(("test-device", microphone), (id, mic));
                    Input.Opened.SetResult();
                    if (opening != null && !opening.Wait(Limit)) throw new TimeoutException();
                    return Input;
                });
                Recorder = new(Slot, startupMs, closeMs);
                Gate = new(new Marker(), Clips.Add,
                    () => Recorder.Failed || Cancel.IsCancellationRequested ? Permit.Invalid : Key,
                    onRelease: microphone, buffered: true, clock: () => 100);
            }

            internal Task Run() => Recorder.RunAsync("test-device", Gate, Cancel.Token).WaitAsync(Limit);

            internal async Task Released()
            {
                using var timeout = new CancellationTokenSource(Limit);
                while (Slot.Busy) await Task.Delay(5, timeout.Token);
            }

            public void Dispose()
            {
                Cancel.Cancel();
                Input.UnblockClose?.TrySetResult();
                Gate.Discard();
                Cancel.Dispose();
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ReleaseWaitsForStopAndDrainAndHonorsLateGap(bool gap)
        {
            using var trial = new Trial();
            var input = trial.Input;
            input.UnblockClose = Signal();
            input.OnStop = () => input.Packet(gap ? AudioClientBufferFlags.DataDiscontinuity : 0);
            var run = trial.Run();
            await input.Started.Task.WaitAsync(Limit);
            input.Packet();
            trial.Key = Permit.Released;
            await input.Closing.Task.WaitAsync(Limit);
            Assert.Empty(trial.Clips);
            input.UnblockClose.SetResult();
            await run;
            Assert.Equal(1, input.StopCount);
            Assert.Equal(1, trial.Gate.Stats.Packets);
            Assert.Equal(gap ? Permit.Gap : Permit.Released, trial.Gate.Stats.End);
            if (gap) Assert.Empty(trial.Clips);
            else Assert.Equal(Clip.EncodeWave(Sound(96)), Assert.Single(trial.Clips).Wav);
        }

        [Theory]
        [InlineData("device")]
        [InlineData("stop")]
        [InlineData("signal")]
        [InlineData("missing")]
        [InlineData("close")]
        public async Task DeviceAndStopFailuresVetoPress(string failure)
        {
            using var trial = new Trial();
            var input = trial.Input;
            input.NoStopEvent = failure is "missing" or "signal";
            input.CloseError = failure == "close";
            if (failure == "stop") input.OnStop = () => throw new InvalidOperationException();
            if (failure == "signal") input.OnStop = () => input.End(false);
            var run = trial.Run();
            await input.Started.Task.WaitAsync(Limit);
            input.Packet();
            if (failure == "device") input.End(false);
            else trial.Key = Permit.Released;
            await Assert.ThrowsAsync<InvalidOperationException>(() => run);
            Assert.True(input.Closing.Task.IsCompleted);
            Assert.False(trial.Slot.Busy);
            Assert.Empty(trial.Clips);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CanceledOrReleasedWhileOpeningCannotStart(bool cancel)
        {
            using var open = new ManualResetEventSlim();
            using var trial = new Trial(opening: open);
            var run = trial.Run();
            await trial.Input.Opened.Task.WaitAsync(Limit);
            if (cancel)
            {
                trial.Cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
                Assert.True(trial.Slot.Busy);
            }
            else trial.Key = Permit.Released;
            open.Set();
            if (!cancel) await run;
            await trial.Released();
            Assert.False(trial.Input.Started.Task.IsCompleted);
            Assert.True(trial.Input.Closing.Task.IsCompleted);
            Assert.Empty(trial.Clips);
        }

        [Fact]
        public async Task EarlyReleaseDuringDriverStartupRejectsPacketsAndStopsAfterStart()
        {
            using var trial = new Trial();
            trial.Input.SlowStart = true;
            var run = trial.Run();
            await trial.Input.Started.Task.WaitAsync(Limit);
            trial.Key = Permit.Released;
            trial.Input.Packet();
            Assert.True(trial.Gate.AwaitingStop);
            Assert.Equal(0, trial.Input.StopCount);
            trial.Input.Status = CaptureState.Capturing;
            await run;
            Assert.Equal(1, trial.Input.StopCount);
            Assert.False(trial.Gate.HasPackets);
            Assert.Empty(trial.Clips);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MicrophoneNoPacketOrNoStartTimesOutAndCloses(bool slowStart)
        {
            using var trial = new Trial(startupMs: 200);
            trial.Input.SlowStart = slowStart;
            var run = trial.Run();
            await trial.Input.Started.Task.WaitAsync(Limit);
            await Assert.ThrowsAsync<TimeoutException>(() => run);
            Assert.True(trial.Recorder.Failed);
            await trial.Released();
            Assert.Equal(1, trial.Input.StopCount);
            Assert.True(trial.Input.Closing.Task.IsCompleted);
            Assert.Empty(trial.Clips);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task BlockedStopCannotCommitAfterTimeoutOrPause(bool pause)
        {
            using var unblock = new ManualResetEventSlim();
            using var trial = new Trial(closeMs: pause ? 3000 : 150);
            var stopping = Signal();
            trial.Input.OnStop = () =>
            {
                stopping.SetResult();
                if (!unblock.Wait(Limit)) throw new TimeoutException();
            };
            var run = trial.Run();
            await trial.Input.Started.Task.WaitAsync(Limit);
            trial.Input.Packet();
            trial.Key = Permit.Released;
            await stopping.Task.WaitAsync(Limit);
            try
            {
                if (pause)
                {
                    trial.Cancel.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
                }
                else await Assert.ThrowsAsync<TimeoutException>(() => run);
                Assert.True(trial.Slot.Busy);
                trial.Input.Packet(AudioClientBufferFlags.DataDiscontinuity);
                Assert.Equal(0, trial.Gate.Gaps);
                Assert.Empty(trial.Clips);
            }
            finally { unblock.Set(); }
            await trial.Released();
            Assert.True(trial.Input.Closing.Task.IsCompleted);
            Assert.Empty(trial.Clips);
        }

        [Fact]
        public async Task TimedOutCloseDetachesCallbacksAndGuardsOnlyThatInput()
        {
            using var trial = new Trial(closeMs: 150);
            var input = trial.Input;
            input.UnblockClose = Signal();
            var run = trial.Run();
            await input.Started.Task.WaitAsync(Limit);
            input.Packet();
            trial.Key = Permit.Released;
            await input.Closing.Task.WaitAsync(Limit);
            await Assert.ThrowsAsync<TimeoutException>(() => run);
            Assert.Empty(trial.Clips);
            Assert.True(trial.Slot.Busy);
            input.Packet(AudioClientBufferFlags.DataDiscontinuity);
            Assert.Equal(0, trial.Gate.Gaps);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new AudioRecorder(trial.Slot).RunAsync("test-device", trial.Gate, default));
            Assert.Equal(1, trial.Opens);
            using var cable = new Trial(microphone: false);
            var team = cable.Run();
            await cable.Input.Started.Task.WaitAsync(Limit);
            cable.Cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => team);
            await cable.Released();
            input.UnblockClose.SetResult();
            await trial.Released();
            Assert.Empty(trial.Clips);
        }
    }
}
