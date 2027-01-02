namespace Wayu;

// Candidates have already passed physical bus and direction checks during enumeration.
internal static class AudioDeviceResolver
{
    internal static (PlaybackChoice? Fill,PlaybackChoice? Switch) Playback(
        string selected,IReadOnlyList<PlaybackChoice> devices,bool explicitAction)
    {
        var current=devices.FirstOrDefault(d=>d.IsDefault);
        if(string.IsNullOrEmpty(selected))
            return (explicitAction?current??(devices.Count==1?devices[0]:null):null,null);
        return (null,devices.Any(d=>string.Equals(d.Id,selected,StringComparison.OrdinalIgnoreCase))?null:current);
    }

    internal static AudioChoice? Microphone(string selected,IEnumerable<AudioChoice> devices)=>
        devices.FirstOrDefault(d=>string.Equals(d.Id,selected,StringComparison.OrdinalIgnoreCase));
}
