namespace Wayu;

internal readonly record struct AudioPacket(long StartSample, int Samples, long Arrived, long Position, long Qpc,
    bool Silent, bool Gap, bool Detailed);

// One recorder, one producer, one consumer. Input and control share the gate's
// short lock. Inference never holds that lock. Stop is independent of free space.
internal sealed class AudioBuffer
{
    internal delegate void Consume(AudioPacket packet, ReadOnlySpan<short> samples);

    readonly object sync;
    readonly short[] ring, scratch;
    readonly AudioPacket[] packets;
    readonly Thread worker;
    readonly Consume consume;
    readonly Action<long> poll;
    int head, count, start, used, peak;
    bool busy, stopping;
    long? pollAt;
    Exception? failure;

    internal int PeakBufferedMs => (peak + 15) / 16;
    internal int Overruns { get; private set; }
    internal long DroppedSamples { get; private set; }

    internal AudioBuffer(object sync, int capacityMs, Consume consume, Action<long> poll)
    {
        if (capacityMs is < 1 or > 2000) throw new ArgumentOutOfRangeException(nameof(capacityMs));
        this.sync = sync;
        this.consume = consume;
        this.poll = poll;
        ring = new short[capacityMs * 16];
        scratch = new short[ring.Length];
        // Bound metadata independently, including for pathological sub-ms packets.
        packets = new AudioPacket[capacityMs];
        worker = new Thread(Run) { Name = "Wayu audio processing", IsBackground = true };
        worker.Start();
    }

    // Called under sync. Never retain NAudio's borrowed input, even for a single frame.
    // Overflow invalidates the old prefix. Only the team lane may resume from this packet.
    internal bool Write(AudioPacket packet, ReadOnlySpan<short> samples, bool microphone)
    {
        if (stopping) return false;
        bool full = samples.Length > ring.Length - used || count == packets.Length;
        if (full)
        {
            Overruns++;
            DroppedSamples += used;
            ClearQueue();
            if (microphone || samples.Length > ring.Length)
            {
                DroppedSamples += samples.Length;
                if (microphone) return false;
                // Even an oversized block must invalidate the previous sentence.
                samples = [];
            }
            packet = packet with { Gap = true, Samples = samples.Length };
        }

        int write = (start + used) % ring.Length;
        int first = Math.Min(samples.Length, ring.Length - write);
        var a = ring.AsSpan(write, first);
        var b = ring.AsSpan(0, samples.Length - first);
        if (packet.Silent) { a.Clear(); b.Clear(); }
        else { samples[..first].CopyTo(a); samples[first..].CopyTo(b); }
        packets[(head + count) % packets.Length] = packet;
        count++;
        used += samples.Length;
        peak = Math.Max(peak, used);
        pollAt = null; // A packet has arrived since any outstanding idle check.
        Monitor.PulseAll(sync);
        return !full;
    }

    internal void Poll(long at)
    {
        if (stopping) return;
        pollAt = at;
        Monitor.PulseAll(sync);
    }

    void ClearQueue()
    {
        Array.Clear(ring);
        head = count = start = used = 0;
        pollAt = null;
    }

    internal void Stop(bool discard)
    {
        stopping = true;
        pollAt = null;
        if (discard) ClearQueue();
        Monitor.PulseAll(sync);
    }

    internal void Check()
    {
        if (failure != null) throw new InvalidOperationException("Audio processing failed.", failure);
    }

    internal void Drain()
    {
        lock (sync)
        {
            while (busy || count != 0 || pollAt != null) Monitor.Wait(sync);
            Check();
        }
    }

    internal void Join() => worker.Join();

    AudioPacket Take()
    {
        var packet = packets[head];
        head = (head + 1) % packets.Length;
        count--;
        int first = Math.Min(packet.Samples, ring.Length - start);
        var a = ring.AsSpan(start, first);
        var b = ring.AsSpan(0, packet.Samples - first);
        a.CopyTo(scratch);
        b.CopyTo(scratch.AsSpan(first));
        a.Clear();
        b.Clear();
        start = (start + packet.Samples) % ring.Length;
        used -= packet.Samples;
        return packet;
    }

    void Run()
    {
        try
        {
            while (true)
            {
                AudioPacket packet = default;
                long? idle = null;
                lock (sync)
                {
                    busy = false;
                    Monitor.PulseAll(sync);
                    while (count == 0 && pollAt == null && !stopping) Monitor.Wait(sync);
                    if (count != 0) packet = Take();
                    else if (stopping) return;
                    else { idle = pollAt; pollAt = null; }
                    busy = true;
                }
                if (idle.HasValue) poll(idle.Value);
                else
                {
                    var pcm = scratch.AsSpan(0, packet.Samples);
                    consume(packet, pcm);
                    pcm.Clear();
                }
            }
        }
        catch (Exception ex)
        {
            lock (sync)
            {
                failure = ex;
                busy = false;
                Stop(discard: true);
            }
        }
        finally { Array.Clear(scratch); }
    }
}
