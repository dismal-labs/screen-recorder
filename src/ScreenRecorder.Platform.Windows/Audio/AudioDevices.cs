using NAudio.CoreAudioApi;

namespace ScreenRecorder.App.Audio;

public sealed record AudioEndpoint(string Id, string Name, bool IsRender, bool IsDefault)
{
    public override string ToString() => IsDefault ? $"{Name}  (default)" : Name;
}

public static class AudioDevices
{
    public static List<AudioEndpoint> List(DataFlow flow)
    {
        using var en = new MMDeviceEnumerator();
        string? defaultId = null;
        try
        {
            if (en.HasDefaultAudioEndpoint(flow, Role.Multimedia))
                defaultId = en.GetDefaultAudioEndpoint(flow, Role.Multimedia).ID;
        }
        catch (Exception) { }
        var list = new List<AudioEndpoint>();
        foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (d) list.Add(new AudioEndpoint(d.ID, d.FriendlyName, flow == DataFlow.Render, d.ID == defaultId));
        }
        return list.OrderByDescending(x => x.IsDefault).ThenBy(x => x.Name).ToList();
    }
}
