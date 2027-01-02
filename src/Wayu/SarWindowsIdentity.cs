// Real endpoint identity and default role recovery.
using System.Runtime.InteropServices;
using System.IO;
using NAudio.CoreAudioApi;
namespace Wayu;
internal sealed record SarBoundEndpoints(string? Rx,string? Tx);
internal static class SarWindowsIdentity
{
    static readonly PropertyKey SarId=new(new Guid("F4B15B6F-8C3F-48B6-A115-42FDE19EF05B"),0);
    static readonly PropertyKey ShortName=new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),2);
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode)]static extern uint CM_Locate_DevNodeW(out uint dev,string id,uint flags);
    [DllImport("cfgmgr32.dll")]static extern uint CM_Get_Parent(out uint parent,uint dev,uint flags);
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode)]static extern uint CM_Get_Device_IDW(uint dev,[Out] char[] id,uint length,uint flags);
    static string? StringProperty(MMDevice d,PropertyKey p)=>d.Properties.TryGetValue<string>(p,out var value)?value:null;
    internal static string? LogicalId(MMDevice d)=>StringProperty(d,SarId);
    static string? ParentInstance(MMDevice d)
    {
        string instance=@"SWD\MMDEVAPI\"+d.ID;
        if(CM_Locate_DevNodeW(out var dev,instance,0)!=0||CM_Get_Parent(out var parent,dev,0)!=0)return null;
        char[] chars=new char[1024];
        return CM_Get_Device_IDW(parent,chars,(uint)chars.Length,0)==0?new string(chars).TrimEnd('\0'):null;
    }
    // Positive physical identity. No reliance on a mutable friendly name. Unknown virtual buses fail closed.
    internal static bool Physical(MMDevice d,DataFlow direction)
    {
        if(d.DataFlow!=direction||d.State!=DeviceState.Active||!string.IsNullOrEmpty(LogicalId(d)))return false;
        return IsPhysicalBus(ParentInstance(d));
    }

    internal static bool IsPhysicalBus(string? parentInstanceId)
    {
        string? bus=parentInstanceId?.Split('\\',2)[0].ToUpperInvariant();
        return bus is "USB" or "HDAUDIO" or "BTHENUM" or "BTHHFENUM" or "BTHLEDEVICE" or "PCI" or "ACPI"
            or "INTELAUDIO" or "AMDACPBUS" or "ACP" or "AMDI2S" or "SDW" or "SOUNDWIRE";
    }
    internal static string?[] ReadDefaults(MMDeviceEnumerator e)
    {
        string?[] r=new string?[6];
        for(int i=0;i<6;i++)if(e.TryGetDefaultAudioEndpoint((DataFlow)(i/3),(Role)(i%3),out var ep)&&ep!=null)
            using(ep)r[i]=ep.ID;
        return r;
    }
    internal static EndpointVolumeState Classify(bool muted,float volume)=>
        muted?EndpointVolumeState.Muted:volume<SarWire.MinVolume?EndpointVolumeState.LowVolume:EndpointVolumeState.Normal;

    internal static EndpointVolumeState ReadVolumeState(MMDeviceEnumerator e,string? id)
    {
        if(string.IsNullOrEmpty(id))return EndpointVolumeState.Unreadable;
        try
        {
            using var device=e.GetDevice(id);
            return ReadVolumeState(device);
        }
        catch{return EndpointVolumeState.Unreadable;}
    }

    internal static EndpointVolumeState ReadVolumeState(MMDevice device)
    {
        try
        {
            using var volume=device.AudioEndpointVolume;
            return Classify(volume.Mute,volume.MasterVolumeLevelScalar);
        }
        catch{return EndpointVolumeState.Unreadable;}
    }

    internal static bool TryUnmuteEndpoint(string deviceId,float fallbackVolume)
    {
        try
        {
            using var e=new MMDeviceEnumerator();
            using var device=RenderSetup.Endpoint(e,deviceId);
            return TryUnmuteEndpoint(device,fallbackVolume);
        }
        catch{return false;}
    }

    internal static bool TryUnmuteEndpoint(MMDevice device,float fallbackVolume)
    {
        try
        {
            if(device.State!=DeviceState.Active)return false;
            using var volume=device.AudioEndpointVolume;
            if(volume.MasterVolumeLevelScalar<SarWire.MinVolume)volume.MasterVolumeLevelScalar=fallbackVolume;
            if(volume.Mute)volume.Mute=false;
            return Classify(volume.Mute,volume.MasterVolumeLevelScalar)==EndpointVolumeState.Normal;
        }
        catch{return false;}
    }

    internal static bool Same(string?[] a,string?[] b)=>a.SequenceEqual(b,StringComparer.OrdinalIgnoreCase);
    internal static bool OwnsDefault(string?[] roles,SarBoundEndpoints binding)=>
        roles.Select((id,i)=>(id,owned:i<3?binding.Rx:binding.Tx))
            .Any(x=>x.owned!=null&&string.Equals(x.id,x.owned,StringComparison.OrdinalIgnoreCase));
    internal static void CheckNoExisting(MMDeviceEnumerator e)
    {
        for(int s=0;s<2;s++)foreach(var d in e.EnumerateAudioEndPoints((DataFlow)s,DeviceState.Active|DeviceState.Disabled))
            using(d){if(LogicalId(d) is SarWire.RxId or SarWire.TxId)throw new SarSetupException("endpoint_exists");}
    }
    internal static void CheckNames(MMDeviceEnumerator e,string? rx,string? tx)
    {
        for(int s=0;s<2;s++)
            foreach(var d in e.EnumerateAudioEndPoints((DataFlow)s,DeviceState.Active|DeviceState.Disabled))
                using(d)
                {
                    string? name=StringProperty(d,ShortName);
                    bool Matches(string? want)=>want!=null&&(string.Equals(name,want,StringComparison.OrdinalIgnoreCase)||
                        string.Equals(d.FriendlyName,want,StringComparison.OrdinalIgnoreCase));
                    if(Matches(rx)||Matches(tx))throw new SarSetupException("name_conflict");
                }
    }
    internal static SarBoundEndpoints ReadBound(MMDeviceEnumerator e,string? rxName,string? txName,string expectedInstance)
    {
        string? Check(int slot,string? name)
        {
            if(name==null)return null;string? found=null;
            foreach(var d in e.EnumerateAudioEndPoints((DataFlow)slot,DeviceState.Active))
                using(d){
                    if(LogicalId(d)!=(slot==0?SarWire.RxId:SarWire.TxId))continue;
                    string? parent=ParentInstance(d);
                    if(parent==null)continue; // MMDevice may enumerate before SWD devnode publication.
                    if(!string.Equals(parent,expectedInstance,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("SAR endpoint parent differs from verified driver instance.");
                    if(found!=null||d.DataFlow!=(DataFlow)slot||
                        (!string.Equals(StringProperty(d,ShortName),name,StringComparison.Ordinal)&&!string.Equals(d.FriendlyName,name,StringComparison.Ordinal)&&!d.FriendlyName.StartsWith(name+" (",StringComparison.Ordinal)))
                        throw new InvalidDataException("SAR endpoint does not match newly confirmed identity.");
                    found=d.ID;
                }
            return found;
        }
        for(int i=0;i<25;i++){
            var rx=Check(0,rxName);var tx=Check(1,txName);
            if((rxName==null||rx!=null)&&(txName==null||tx!=null)){
                if(rx!=null&&string.Equals(rx,tx,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("SAR endpoint identity collision.");
                return new(rx,tx);
            }
            Thread.Sleep(100);
        }
        throw new IOException("Newly created SAR endpoints did not enumerate.");
    }

}
internal sealed class SarDefaultGuard
{
    const int Rx=1,Tx=2;
    int conflicts=Rx|Tx;
    readonly object gate=new();
    int revision;
    internal bool RxBlocked=>(Volatile.Read(ref conflicts)&Rx)!=0;
    internal bool TxBlocked=>(Volatile.Read(ref conflicts)&Tx)!=0;
    internal void Notify(int role,string? id,SarBoundEndpoints binding)
    {
        lock(gate)
        {
            revision++;
            if(role is <0 or >=6){Volatile.Write(ref conflicts,Rx|Tx);return;}
            string? own=role<3?binding.Rx:binding.Tx;
            if(own!=null&&string.Equals(id,own,StringComparison.OrdinalIgnoreCase))
                Volatile.Write(ref conflicts,conflicts|(role<3?Rx:Tx));
        }
    }
    // Only a complete snapshot can clear a conflict. A notification racing the
    // snapshot must never be overwritten by its stale result.
    internal void Refresh(SarBoundEndpoints binding,Func<string?[]> read)
    {
        int start;
        lock(gate)start=revision;
        int mask=0;
        try
        {
            var roles=read();
            if(roles.Length!=6)mask=Rx|Tx;
            else for(int i=0;i<6;i++)
            {
                string? own=i<3?binding.Rx:binding.Tx;
                if(own!=null&&string.Equals(roles[i],own,StringComparison.OrdinalIgnoreCase))
                    mask|=i<3?Rx:Tx;
            }
        }
        catch{mask=Rx|Tx;}
        lock(gate)if(start==revision)Volatile.Write(ref conflicts,mask);
    }
}
internal sealed class SarDefaultWatch : IDisposable
{
    readonly MMDeviceNotificationClient notifications;int enabled,revoked,monitorRevoked;
    volatile SarBoundEndpoints binding=new(null,null);
    internal readonly SarDefaultGuard Defaults=new();
    internal void RefreshDefaults(MMDeviceEnumerator e)=>Defaults.Refresh(binding,()=>SarWindowsIdentity.ReadDefaults(e));
    volatile string? physical;
    internal bool Revoked=>Volatile.Read(ref revoked)!=0;
    internal bool MonitorRevoked=>Volatile.Read(ref monitorRevoked)!=0;
    internal SarDefaultWatch(MMDeviceEnumerator e){
        notifications=e.CreateNotificationClient(false);
        notifications.DefaultDeviceChanged+=(_,a)=>{
            Defaults.Notify((int)a.Flow*3+(int)a.Role,a.DeviceId,binding);
        };
        notifications.DeviceRemoved+=(_,a)=>{RevokeDevice(a.DeviceId);};
        notifications.DeviceStateChanged+=(_,a)=>{if(a.NewState!=DeviceState.Active)RevokeDevice(a.DeviceId);};
        notifications.PropertyValueChanged+=(_,a)=>{if(a.PropertyKey.formatId==new Guid("F4B15B6F-8C3F-48B6-A115-42FDE19EF05B")||a.PropertyKey.formatId==new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"))RevokeDevice(a.DeviceId);};
    }
    void RevokeDevice(string id)
    {
        if(Volatile.Read(ref enabled)==0)return;
        if(string.Equals(binding.Rx,id,StringComparison.OrdinalIgnoreCase)||string.Equals(binding.Tx,id,StringComparison.OrdinalIgnoreCase))
            Revoke();
        else if(!string.IsNullOrEmpty(physical)&&string.Equals(physical,id,StringComparison.OrdinalIgnoreCase))
            Interlocked.Exchange(ref monitorRevoked,1);
    }
    void Revoke(){if(Volatile.Read(ref enabled)!=0)Interlocked.Exchange(ref revoked,1);}
    internal void SetMonitor(string playback){physical=playback;Interlocked.Exchange(ref monitorRevoked,0);}
    internal void Arm(SarBoundEndpoints x,MMDeviceEnumerator e,string playback)
    {
        binding=x;SetMonitor(playback);Volatile.Write(ref enabled,1);
        RefreshDefaults(e);
    }
    public void Dispose(){Volatile.Write(ref enabled,0);notifications.Dispose();}
}

internal sealed class SarSetupException(string code,Exception? inner=null) : IOException(code,inner)
{
    internal string Code {get;}=code;
}
internal enum EndpointVolumeState { Normal, Muted, LowVolume, Unreadable }

internal interface IDefaultAudioPolicy
{
    bool TrySetDefaultEndpoint(string deviceId,Role role);
}

internal sealed class WindowsDefaultAudioPolicy : IDefaultAudioPolicy
{
    internal static readonly WindowsDefaultAudioPolicy Instance=new();
    readonly object serial=new();
    public bool TrySetDefaultEndpoint(string deviceId,Role role)
    {
        lock(serial)
        {
            bool success=false;
            try
            {
                var worker=new Thread(()=>
                {
                    try
                    {
                        var type=Type.GetTypeFromCLSID(new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9"),true)!;
                        object client=Activator.CreateInstance(type)!;
                        try{success=((IPolicyConfig)client).SetDefaultEndpoint(deviceId,(int)role)>=0;}
                        finally{Marshal.FinalReleaseComObject(client);}
                    }
                    catch{success=false;}
                }){IsBackground=true,Name="Wayu default audio policy"};
                worker.SetApartmentState(ApartmentState.STA);
                worker.Start();
                worker.Join();
                return success;
            }
            catch{return false;}
        }
    }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string deviceName, out IntPtr format);
        [PreserveSig] int GetDeviceFormat(string deviceName, [MarshalAs(UnmanagedType.Bool)] bool defaultFormat, out IntPtr format);
        [PreserveSig] int ResetDeviceFormat(string deviceName);
        [PreserveSig] int SetDeviceFormat(string deviceName, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod(string deviceName, [MarshalAs(UnmanagedType.Bool)] bool defaultPeriod, out long defaultVal, out long minVal);
        [PreserveSig] int SetProcessingPeriod(string deviceName, ref long period);
        [PreserveSig] int GetShareMode(string deviceName, out IntPtr mode);
        [PreserveSig] int SetShareMode(string deviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue(string deviceName, [MarshalAs(UnmanagedType.Bool)] bool fxStore, IntPtr key, IntPtr value);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string deviceName, [MarshalAs(UnmanagedType.Bool)] bool fxStore, IntPtr key, IntPtr value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceName, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string deviceName, [MarshalAs(UnmanagedType.Bool)] bool visible);
    }
}

internal sealed class SarDefaultRestorer
{
    readonly string?[] baseline=new string?[6];
    readonly Queue<long>[] attempts=[new(),new()];
    static bool Same(string? a,string? b)=>a!=null&&string.Equals(a,b,StringComparison.OrdinalIgnoreCase);

    internal void CaptureBaseline(string?[] roles,SarBoundEndpoints? exclude=null)
    {
        Array.Clear(baseline);
        Observe(roles,exclude??new(null,null));
    }
    internal void Observe(string?[] roles,SarBoundEndpoints binding)
    {
        if(roles.Length!=6)return;
        for(int i=0;i<6;i++)
            if(!string.IsNullOrWhiteSpace(roles[i])&&!Same(roles[i],binding.Rx)&&!Same(roles[i],binding.Tx))
                baseline[i]=roles[i];
    }

    internal bool TryRestoreConflicts(SarBoundEndpoints binding,Func<string?[]> readDefaults,
        Func<string,DataFlow,bool> isActiveNonSar,Func<DataFlow,string?> uniquePhysical,
        string? preferredPlayback,string? preferredMic,IDefaultAudioPolicy policy,long nowMs,bool bypassRateLimit=false,bool useOtherRoles=true)
    {
        var roles=readDefaults();
        if(roles.Length!=6)return false;
        Observe(roles,binding);
        bool changed=false;
        for(int dir=0;dir<2;dir++)
        {
            var flow=(DataFlow)dir;
            var history=attempts[dir];
            while(history.TryPeek(out long first)&&nowMs-first>=15000)history.Dequeue();
            if(!bypassRateLimit&&(history.Count>=4||history.Count>0&&nowMs-history.Last()<250))continue;

            bool attempted=false;
            for(int i=dir*3;i<dir*3+3;i++)
            {
                string? own=dir==0?binding.Rx:binding.Tx;
                if(!Same(own,roles[i]))continue;
                bool Active(string? id)=>!string.IsNullOrWhiteSpace(id)&&!Same(id,binding.Rx)&&!Same(id,binding.Tx)&&isActiveNonSar(id,flow);
                string? preferred=i<3?preferredPlayback:preferredMic;
                string? target=Active(baseline[i])?baseline[i]:Active(preferred)?preferred:
                    (useOtherRoles?baseline.Skip(i/3*3).Take(3).FirstOrDefault(Active):null)??uniquePhysical(flow);
                if(target==null)continue;
                var current=readDefaults();
                if(current.Length!=6||!Same(own,current[i])||!Active(target))continue;
                attempted=true;
                changed|=policy.TrySetDefaultEndpoint(target,(Role)(i%3));
            }
            if(attempted&&!bypassRateLimit)history.Enqueue(nowMs);
        }
        return changed;
    }
}
