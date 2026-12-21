using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Recording;
using ScreenRecorder.UI.Backend;

namespace ScreenRecorder.UI.ViewModels;

public sealed record CameraModeOption(CameraMode? Mode)
{
    public static readonly CameraModeOption Auto = new((CameraMode?)null);
    public string Name => Mode?.ToString() ?? "Auto (best match for the size and fps)";
    public override string ToString() => Name;
}

public sealed partial class CameraViewModel : ObservableObject
{
    private readonly IPlatformBackend _backend;
    private readonly Action<string> _log;
    private string? _savedModeKey;
    private Task? _loadingModes;

    public CameraDevice Device { get; }
    public EncoderCatalog Catalog { get; }
    public string Name => Device.Name;

    [ObservableProperty] public partial bool IsEnabled { get; set; }
    [ObservableProperty] public partial IReadOnlyList<CameraModeOption> Modes { get; set; } = [CameraModeOption.Auto];
    [ObservableProperty] public partial CameraModeOption? Mode { get; set; } = CameraModeOption.Auto;
    [ObservableProperty] public partial string ModeStatus { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RawNote))] public partial int Width { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RawNote))] public partial int Height { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RawNote))] public partial string? FrameRate { get; set; }
    [ObservableProperty] public partial EncoderOption? Encoder { get; set; }

    /// <summary>What to expect from a format that is stored raw first; null for the others.</summary>
    public string? RawNote =>
        _backend.Capabilities.RawCameras && Core.Timing.FrameRate.TryParse(FrameRate, out var rate) && RawVideoFormat.NeededFor(Width, Height, rate.Value)
            ? $"At this size the camera is stored uncompressed while recording and encoded when you stop, which can take longer than the recording. It needs about {RawVideoFormat.BytesPerSecond(Width, Height, rate.Value) * 60 / 1e9:0} GB of free disk space per minute until then, and a fast SSD."
            : null;

    public CameraViewModel(CameraDevice device, CameraSettings settings, bool enabled, EncoderCatalog catalog, IPlatformBackend backend, Action<string> log)
    {
        (Device, Catalog, _backend, _log) = (device, catalog, backend, log);
        (Width, Height, FrameRate) = (settings.Width, settings.Height, settings.FrameRate);
        Encoder = catalog.Encoder(settings.EncoderPreset);
        _savedModeKey = settings.ModeKey;
        IsEnabled = enabled;
    }

    // Reading the modes opens the device, so only do it for cameras that are going to be used.
    partial void OnIsEnabledChanged(bool value)
    {
        if (value) _loadingModes ??= LoadModesAsync();
    }

    private async Task LoadModesAsync()
    {
        ModeStatus = "Reading camera modes…";
        try
        {
            var modes = await Task.Run(() => _backend.CameraModes(Device.Id));
            var options = new List<CameraModeOption> { CameraModeOption.Auto };
            options.AddRange(modes.Select(m => new CameraModeOption(m)));
            var key = _savedModeKey;
            Modes = options;
            // Set the saved choice without overwriting the saved size and fps.
            _savedModeKey = null;
            _applyingSaved = true;
            Mode = options.FirstOrDefault(o => o.Mode is not null && o.Mode.Key == key) ?? CameraModeOption.Auto;
            _applyingSaved = false;
            ModeStatus = $"{modes.Count} modes available";
        }
        catch (Exception ex)
        {
            ModeStatus = "The camera's modes could not be read. It may be in use by another app.";
            _log($"Could not read modes of '{Name}': {ex.Message}");
            _loadingModes = null; // try again next time it's switched on
        }
    }

    private bool _applyingSaved;

    partial void OnModeChanged(CameraModeOption? value)
    {
        if (_applyingSaved || value?.Mode is not { } m) return;
        (Width, Height, FrameRate) = (Math.Max(16, m.Width & ~1), Math.Max(16, m.Height & ~1), m.FpsText);
    }

    public CameraSettings ToSettings() => new()
    {
        DeviceName = Device.Name,
        SymbolicLink = Device.Id,
        Width = Width & ~1,
        Height = Height & ~1,
        FrameRate = FrameRate?.Trim() ?? "",
        EncoderPreset = (Encoder ?? Catalog.Encoders[0]).Preset.Id,
        ModeKey = Mode?.Mode?.Key ?? _savedModeKey, // saved key until the modes have been read
    };
}

public sealed partial class CamerasViewModel(IPlatformBackend backend, EncoderCatalog catalog, Action<string> log) : PageViewModel("Cameras", "IconCamera")
{
    private List<CameraSettings> _saved = [];

    public bool HasRawCameras => backend.Capabilities.RawCameras;

    [ObservableProperty] public partial IReadOnlyList<CameraViewModel> Cameras { get; set; } = [];
    [ObservableProperty] public partial string Status { get; set; } = "Looking for cameras…";

    public override string Summary
    {
        get
        {
            var on = Cameras.Where(c => c.IsEnabled).ToList();
            return on.Count switch { 0 => "Off", 1 => on[0].Name, _ => $"{on.Count} cameras" };
        }
    }

    public override IReadOnlyList<string> Details
    {
        get
        {
            var on = Cameras.Where(c => c.IsEnabled).Select(c => $"{c.Name}: {c.Width} × {c.Height}, {c.FrameRate} fps, {c.Encoder?.ShortName}").ToList();
            return on.Count > 0 ? on : ["Not recorded"];
        }
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        Status = "Looking for cameras…";
        try
        {
            var devices = await Task.Run(backend.Cameras);
            var list = new List<CameraViewModel>();
            foreach (var d in devices)
            {
                var existing = Cameras.FirstOrDefault(c => c.Device.Id == d.Id);
                if (existing is null)
                {
                    // Settings from older versions only stored the name.
                    var saved = _saved.FirstOrDefault(c => c.SymbolicLink == d.Id)
                                ?? _saved.FirstOrDefault(c => string.IsNullOrEmpty(c.SymbolicLink) && c.DeviceName == d.Name);
                    existing = new CameraViewModel(d, saved ?? new CameraSettings(), saved is not null, catalog, backend, log);
                    existing.PropertyChanged += (_, _) => RefreshSummary();
                }
                list.Add(existing);
            }
            Cameras = list;
            Status = list.Count == 0 ? "No cameras found. Plug one in, then refresh." : "";
        }
        catch (Exception ex)
        {
            Status = "Cameras could not be listed: " + ex.Message;
            log("Camera listing failed: " + ex);
        }
    }

    public override void Load(RecordingSettings s) => _saved = s.Cameras;

    public override void Save(RecordingSettings s)
    {
        // Before the first listing there is nothing to show for the saved cameras, so leave them as they are.
        if (!_listed) return;
        s.Cameras = Cameras.Where(c => c.IsEnabled).Select(c => c.ToSettings()).ToList();
    }

    private bool _listed;
    partial void OnCamerasChanged(IReadOnlyList<CameraViewModel> value) => _listed = true;
}
