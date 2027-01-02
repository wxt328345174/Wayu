using System.Buffers.Binary;
using NAudio.Wave.SampleProviders;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Wayu;

// The device owns its callback until disposal has joined the capture thread.
internal interface IAudioRecorder : IAsyncDisposable
{
    CaptureState State { get; }
    void Start(CaptureDataAvailableHandler receive, Action<bool> stopped);
    void Stop();
}

internal sealed class WasapiInput(string id,bool microphone,int rate=16000)
    : SharedCapture(id,rate,endpoint=>microphone&&SarWindowsIdentity.Physical(endpoint,DataFlow.Capture));

internal abstract class SharedCapture : IAudioRecorder
{
    readonly MMDevice endpoint;
    readonly object sync = new();
    WasapiRecorder? recorder;
    readonly int sampleRate;
    volatile bool stopping;
    Task? disposal;

    protected SharedCapture(string id,int rate,Func<MMDevice,bool> validate)
    {
        using var devices = new MMDeviceEnumerator();
        sampleRate=rate;
        endpoint = RenderSetup.Endpoint(devices,id,DataFlow.Capture);
        try
        {
            if (!validate(endpoint)) throw new InvalidOperationException();
        }
        catch { endpoint.Dispose(); throw; }
    }

    public CaptureState State { get { lock(sync) return recorder?.CaptureState ?? CaptureState.Stopped; } }

    public void Start(CaptureDataAvailableHandler receive, Action<bool> stopped)
    {
        lock(sync)
        {
            ObjectDisposedException.ThrowIf(disposal!=null,this);
            if(stopping || recorder!=null) throw new InvalidOperationException();
            recorder=CaptureSetup.Initialize((poll,native)=>{
                var builder=new WasapiRecorderBuilder().WithDevice(endpoint).WithSharedMode();
                if(poll) builder=builder.WithPollingSync().WithBufferLength(100);
                else builder=builder.WithEventSync().WithBufferLength(30);
                if(!native) builder=builder.WithFormat(new WaveFormat(sampleRate,16,1));
                return builder.Build();
            },(input,native,notify)=>{
                CaptureDataAvailableHandler deliver=receive;
                if(native) deliver=new CaptureAdapter(input.WaveFormat,sampleRate,receive).Receive;
                else if(input.WaveFormat.SampleRate!=sampleRate || input.WaveFormat is not { BitsPerSample:16, Channels:1 })
                    throw new NotSupportedException();
                input.RecordingStopped+=(_,args)=>notify(args.Exception==null);
                input.DataAvailable+=(data,flags,position,qpc)=>{
                    // A stalled NAudio start can publish Capturing after Stop.
                    if(stopping && input.CaptureState==CaptureState.Capturing) input.StopRecording();
                    deliver(data,flags,position,qpc);
                };
                input.StartRecording();
            },stopped);
        }
    }

    public void Stop()
    {
        stopping=true;
        lock(sync) recorder?.StopRecording();
    }

    public ValueTask DisposeAsync()
    {
        stopping=true;
        lock(sync)
        {
            if(disposal==null)
            {
                var input=recorder;
                recorder=null;
                disposal=CloseAsync(input);
            }
            return new(disposal);
        }
    }

    async Task CloseAsync(WasapiRecorder? input)
    {
        try { if(input!=null) await input.DisposeAsync().ConfigureAwait(false); }
        finally { endpoint.Dispose(); }
    }
}

internal static class CaptureSetup
{
    internal static T Initialize<T>(Func<bool,bool,T> build, Action<T,bool,Action<bool>> start,
        Action<bool> stopped) where T:class,IDisposable
    {
        for(int step=0;;step++)
        {
            bool poll=(step&1)!=0, native=step>=2;
            T? input=null;
            // Only commit stop notifications once StartRecording has succeeded.
            var gate=new Lock();
            bool active=false;
            bool? pending=null;
            void Notify(bool ok)
            {
                lock(gate)
                {
                    if(!active) { pending=ok; return; }
                }
                stopped(ok);
            }
            try
            {
                input=build(poll,native);
                start(input,native,Notify);
            }
            catch(Exception ex)
            {
                ex.Data["captureStage"]=step switch {0=>"pcm_event",1=>"pcm_poll",2=>"native_event",_=>"native_poll"};
                try { input?.Dispose(); } catch { }
                if(step==3 || !(ex is CoreAudioException && RenderSetup.Retryable(ex.HResult) || ex is NotSupportedException)) throw;
                continue;
            }
            lock(gate) active=true;
            if(pending is bool ok) stopped(ok);
            return input;
        }
    }
}

internal sealed class CaptureAdapter
{
    sealed class Block(int rate):ISampleProvider
    {
        public WaveFormat WaveFormat { get; }=WaveFormat.CreateIeeeFloatWaveFormat(rate,1);
        internal float[] Data=[];
        internal int Offset,Count;
        public int Read(Span<float> buffer)
        {
            int n=Math.Min(buffer.Length,Count);
            Data.AsSpan(Offset,n).CopyTo(buffer);
            Offset+=n;
            Count-=n;
            return n;
        }
    }

    readonly Block source;
    readonly int rate,target,channels,width;
    readonly bool floating;
    readonly CaptureDataAvailableHandler receive;
    WdlResamplingSampleProvider? resampler;
    float[] output=[];
    byte[] pcm=[];
    long remainder;

    internal CaptureAdapter(WaveFormat format,int target,CaptureDataAvailableHandler receive)
    {
        rate=format.SampleRate;
        channels=format.Channels;
        width=format.BitsPerSample/8;
        var encoding=format is WaveFormatExtensible ext ? ext.SubFormat switch
        {
            var id when id==AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT => WaveFormatEncoding.IeeeFloat,
            var id when id==AudioMediaSubtypes.MEDIASUBTYPE_PCM => WaveFormatEncoding.Pcm,
            _=>throw new NotSupportedException()
        } : format.Encoding;
        floating=encoding==WaveFormatEncoding.IeeeFloat;
        if(rate is <8000 or >384000 || channels is <1 or >32 || format.BlockAlign!=channels*width ||
            (floating ? format.BitsPerSample!=32 : encoding!=WaveFormatEncoding.Pcm || format.BitsPerSample is not (16 or 24 or 32)))
            throw new NotSupportedException();
        this.target=target;
        this.receive=receive;
        source=new(rate);
        Reset();
    }

    void Reset()
    {
        remainder=0;
        if(rate==target) return;
        resampler=new(source,target);
        // Keep lookahead for WDL so a packet boundary never signals end of stream.
        source.Offset=0;
        source.Count=4;
        if(source.Data.Length<4) source.Data=new float[4];
        source.Data.AsSpan(0,4).Clear();
    }

    internal void Receive(ReadOnlySpan<byte> data,AudioClientBufferFlags flags,long position,long qpc)
    {
        if((flags&AudioClientBufferFlags.DataDiscontinuity)!=0) Reset();
        bool silent=(flags&AudioClientBufferFlags.Silent)!=0;
        int frames=data.Length/(width*channels);
        source.Data.AsSpan(source.Offset,source.Count).CopyTo(source.Data);
        source.Offset=0;
        int size=source.Count+frames;
        if(source.Data.Length<size) Array.Resize(ref source.Data,size);
        Span<float> mono=source.Data.AsSpan(source.Count,frames);
        if(silent) mono.Clear();
        else for(int i=0;i<frames;i++)
        {
            double sum=0;
            for(int c=0;c<channels;c++,data=data[width..])
            {
                if(floating)
                {
                    float sample=BinaryPrimitives.ReadSingleLittleEndian(data);
                    if(float.IsFinite(sample)) sum+=sample;
                }
                else sum+=width switch
                {
                    2=>BinaryPrimitives.ReadInt16LittleEndian(data)/32768d,
                    3=>((data[0]<<8)|(data[1]<<16)|(data[2]<<24))/2147483648d,
                    _=>BinaryPrimitives.ReadInt32LittleEndian(data)/2147483648d
                };
            }
            mono[i]=(float)(sum/channels);
        }
        if(resampler!=null)
        {
            source.Count=size;
            remainder+=(long)frames*target;
            int count=(int)(remainder/rate);
            remainder%=rate;
            if(output.Length<count) output=new float[count];
            mono=output.AsSpan(0,count);
            if(count>0) mono[resampler.Read(mono)..].Clear();
        }
        int bytes=mono.Length*2;
        if(pcm.Length<bytes) pcm=new byte[bytes];
        for(int i=0;i<mono.Length;i++)
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i*2),silent?(short)0:
                (short)Math.Clamp(MathF.Round(mono[i]*32768),short.MinValue,short.MaxValue));
        receive(pcm.AsSpan(0,bytes),flags,position,qpc);
    }
}
