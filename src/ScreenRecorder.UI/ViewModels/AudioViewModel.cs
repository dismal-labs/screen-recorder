using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Recording;
using ScreenRecorder.UI.Backend;

namespace ScreenRecorder.UI.ViewModels;

public sealed partial class AudioDeviceViewModel(AudioEndpoint endpoint, bool enabled) : ObservableObject
{
    public AudioEndpoint Endpoint { get; } = endpoint;
    public string Name => Endpoint.Name;
    public bool IsDefault => Endpoint.IsDefault;
    [ObservableProperty] public partial bool IsEnabled { get; set; } = enabled;
}

public sealed partial class AudioViewModel(IPlatformBackend backend, Action<string> log) : PageViewModel("Audio", "IconAudio")
{
    private List<AudioDeviceSelection> _saved = [];
    private bool _listed;

    public PlatformCapabilities Capabilities => backend.Capabilities;
    public IReadOnlyList<string> SampleFormats { get; } = ["32-bit float", "24-bit PCM", "16-bit PCM"]; // index = OutputSampleFormat

    [ObservableProperty] public partial IReadOnlyList<AudioDeviceViewModel> Outputs { get; set; } = [];
    [ObservableProperty] public partial IReadOnlyList<AudioDeviceViewModel> Inputs { get; set; } = [];
    [ObservableProperty] public partial int SampleFormat { get; set; }
    [ObservableProperty] public partial bool KeepAlive { get; set; }
    [ObservableProperty] public partial double LatencyMs { get; set; }

    private IEnumerable<AudioDeviceViewModel> Enabled => Outputs.Concat(Inputs).Where(d => d.IsEnabled);

    public bool HasMicrophone => Inputs.Any(d => d.IsEnabled);
    public bool HasSystemAudio => Outputs.Any(d => d.IsEnabled);

    public override string Summary
    {
        get
        {
            var on = Enabled.ToList();
            return on.Count switch { 0 => "Off", 1 => on[0].Name, _ => $"{on.Count} devices" };
        }
    }

    public override IReadOnlyList<string> Details
    {
        get
        {
            var on = Enabled.Select(d => Outputs.Contains(d) ? $"{d.Name}, system audio" : d.Name).ToList();
            return on.Count > 0 ? on : ["Not recorded"];
        }
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        try
        {
            Outputs = Merge(await Task.Run(() => backend.AudioDevices(loopback: true)), loopback: true, Outputs);
            Inputs = Merge(await Task.Run(() => backend.AudioDevices(loopback: false)), loopback: false, Inputs);
            _listed = true;
        }
        catch (Exception ex) { log("Audio device enumeration failed: " + ex.Message); }
    }

    private List<AudioDeviceViewModel> Merge(IReadOnlyList<AudioEndpoint> devices, bool loopback, IReadOnlyList<AudioDeviceViewModel> current) =>
        devices.Select(d =>
        {
            var on = current.FirstOrDefault(c => c.Endpoint.Id == d.Id)?.IsEnabled
                     ?? _saved.Any(s => s.DeviceId == d.Id && s.Loopback == loopback);
            var vm = new AudioDeviceViewModel(d, on);
            vm.PropertyChanged += (_, _) => RefreshSummary();
            return vm;
        }).ToList();

    public override void Load(RecordingSettings s)
    {
        _saved = s.Audio.Devices;
        SampleFormat = (int)s.Audio.SampleFormat;
        KeepAlive = s.Audio.KeepAliveLoopback;
        LatencyMs = s.Audio.LatencyCompensationMs;
    }

    public override void Save(RecordingSettings s)
    {
        if (_listed) s.Audio.Devices = Enabled.Select(d => new AudioDeviceSelection { DeviceId = d.Endpoint.Id, Name = d.Name, Loopback = Outputs.Contains(d) }).ToList();
        s.Audio.SampleFormat = (OutputSampleFormat)Math.Max(0, SampleFormat);
        s.Audio.KeepAliveLoopback = KeepAlive;
        s.Audio.LatencyCompensationMs = LatencyMs;
    }
}
