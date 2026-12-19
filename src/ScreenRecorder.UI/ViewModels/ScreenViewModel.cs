using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Recording;
using ScreenRecorder.UI.Backend;

namespace ScreenRecorder.UI.ViewModels;

public sealed record MonitorOption(MonitorTarget Target)
{
    public string Name => Target.Label ?? Target.DeviceName.Replace(@"\\.\", "") + (Target.IsPrimary ? " (primary)" : "");
    public string Detail => Target.Label is not null ? "" : $"{Target.Bounds.Width} × {Target.Bounds.Height} at {Target.Bounds.X}, {Target.Bounds.Y}";
    public override string ToString() => $"{Name}, {Detail}";
}

public sealed record WindowOption(WindowTarget Target)
{
    public string Name => Target.Label ?? Target.Title;
    public string Detail => Target.Label is not null ? "" : Target.ProcessName;
    public override string ToString() => $"{Name}, {Detail}";
}

public sealed partial class ScreenViewModel(IPlatformBackend backend, IShell shell, EncoderCatalog catalog, Action<string> log) : PageViewModel("Screen", "IconScreen")
{
    private string? _savedMonitor;
    private bool _listed;

    public EncoderCatalog Catalog => catalog;
    public PlatformCapabilities Capabilities => backend.Capabilities;
    public string RegionUnits => Capabilities.RegionInPixels ? "physical pixels" : "points";
    public string PositionHint => $"Left and top, in {RegionUnits}";
    public string SizeHint => $"Width and height, in {RegionUnits}";

    [ObservableProperty] public partial bool IsEnabled { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMonitor), nameof(IsWindow), nameof(IsRegion))]
    public partial CaptureSourceKind Source { get; set; }

    // Each radio button only ever sets its own kind; unchecking is a consequence of another one being checked.
    public bool IsMonitor { get => Source == CaptureSourceKind.Monitor; set { if (value) Source = CaptureSourceKind.Monitor; } }
    public bool IsWindow { get => Source == CaptureSourceKind.Window; set { if (value) Source = CaptureSourceKind.Window; } }
    public bool IsRegion { get => Source == CaptureSourceKind.Region; set { if (value) Source = CaptureSourceKind.Region; } }

    [ObservableProperty] public partial IReadOnlyList<MonitorOption> Monitors { get; set; } = [];
    [ObservableProperty] public partial MonitorOption? Monitor { get; set; }
    [ObservableProperty] public partial IReadOnlyList<WindowOption> Windows { get; set; } = [];
    [ObservableProperty] public partial WindowOption? Window { get; set; }

    [ObservableProperty] public partial int RegionX { get; set; }
    [ObservableProperty] public partial int RegionY { get; set; }
    [ObservableProperty] public partial int RegionWidth { get; set; } = 1280;
    [ObservableProperty] public partial int RegionHeight { get; set; } = 720;

    [ObservableProperty] public partial string? FrameRate { get; set; } = "60";
    [ObservableProperty] public partial EncoderOption? Encoder { get; set; } = catalog.Encoder(null);
    [ObservableProperty] public partial bool BurnInCursor { get; set; }
    [ObservableProperty] public partial bool HideCaptureBorder { get; set; }
    [ObservableProperty] public partial string? ExtraArgs { get; set; }

    public override string Summary => !IsEnabled ? "Off" : Source switch
    {
        CaptureSourceKind.Window => Window?.Name ?? "No window chosen",
        CaptureSourceKind.Region => $"{RegionWidth} × {RegionHeight}, {FrameRate} fps",
        _ => Monitor is null ? "No monitor" : $"{Monitor.Name}, {FrameRate} fps",
    };

    public override IReadOnlyList<string> Details => !IsEnabled ? ["Not recorded"] :
    [
        Source switch
        {
            CaptureSourceKind.Window => Window is null ? "No window chosen" : $"Window: {Window.Name}",
            CaptureSourceKind.Region => $"Region: {RegionWidth} × {RegionHeight} at {RegionX}, {RegionY}",
            _ => Monitor is null ? "No monitor" : $"{Monitor.Name}  {Monitor.Detail}".TrimEnd(),
        },
        $"{FrameRate} fps, {Encoder?.ShortName}",
        BurnInCursor ? "Cursor burned into the video" : "Cursor left out of the video",
    ];

    partial void OnSourceChanged(CaptureSourceKind value)
    {
        // Open windows change all the time, so list them again when the user turns to them.
        if (value == CaptureSourceKind.Window && _listed) _ = RefreshWindowsAsync();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        _listed = true;
        await RefreshMonitorsAsync();
        await RefreshWindowsAsync();
    }

    private async Task RefreshMonitorsAsync()
    {
        IReadOnlyList<MonitorTarget> found;
        try { found = await Task.Run(backend.Monitors); }
        catch (Exception ex) { log("Monitors could not be listed: " + ex.Message); return; }
        var wanted = Monitor?.Target.DeviceName ?? _savedMonitor;
        Monitors = found.Select(m => new MonitorOption(m)).ToList();
        Monitor = Monitors.FirstOrDefault(m => m.Target.DeviceName == wanted) ?? Monitors.FirstOrDefault();
    }

    private async Task RefreshWindowsAsync()
    {
        IReadOnlyList<WindowTarget> found;
        var own = shell.WindowHandle;
        try { found = await Task.Run(() => backend.Windows(own)); }
        catch (Exception ex) { log("Windows could not be listed: " + ex.Message); return; }
        var wanted = Window?.Target.Handle;
        Windows = found.Select(w => new WindowOption(w)).ToList();
        Window = Windows.FirstOrDefault(w => w.Target.Handle == wanted) ?? Windows.FirstOrDefault(w => w.Target.IsBrowser) ?? Windows.FirstOrDefault();
    }

    [RelayCommand]
    private async Task SelectRegionAsync()
    {
        if (await shell.SelectRegionAsync() is not { } r) return;
        (RegionX, RegionY) = (r.X, r.Y);
        (RegionWidth, RegionHeight) = (Math.Clamp(r.Width & ~1, 16, 16384), Math.Clamp(r.Height & ~1, 16, 16384));
    }

    public override void Load(RecordingSettings s)
    {
        var v = s.Screen;
        IsEnabled = v.Enabled;
        _savedMonitor = v.MonitorDevice;
        Source = v.Source switch
        {
            CaptureSourceKind.Region when !Capabilities.RegionCapture => CaptureSourceKind.Monitor,
            var kind => kind,
        };
        (RegionX, RegionY, RegionWidth, RegionHeight) = (v.RegionX, v.RegionY, v.RegionWidth, v.RegionHeight);
        FrameRate = v.FrameRate;
        Encoder = catalog.Encoder(v.EncoderPreset);
        BurnInCursor = v.CaptureCursor;
        HideCaptureBorder = v.HideCaptureBorder;
        ExtraArgs = v.ExtraFfmpegArgs;
    }

    public override void Save(RecordingSettings s)
    {
        var v = s.Screen;
        v.Enabled = IsEnabled;
        v.Source = Source;
        v.MonitorDevice = Monitor?.Target.DeviceName ?? _savedMonitor;
        (v.RegionX, v.RegionY, v.RegionWidth, v.RegionHeight) = (RegionX, RegionY, RegionWidth, RegionHeight);
        v.FrameRate = FrameRate?.Trim() ?? "";
        v.EncoderPreset = (Encoder ?? catalog.Encoders[0]).Preset.Id;
        v.CaptureCursor = BurnInCursor;
        v.HideCaptureBorder = HideCaptureBorder;
        v.ExtraFfmpegArgs = string.IsNullOrWhiteSpace(ExtraArgs) ? null : ExtraArgs.Trim();
    }

    /// <summary>Null when the screen isn't recorded. Throws with a message for the user if the choice can't be recorded.</summary>
    public ScreenTarget? BuildTarget()
    {
        if (!IsEnabled) return null;
        switch (Source)
        {
            case CaptureSourceKind.Window:
                if (Window is null) throw new InvalidOperationException("Choose a window to record.");
                if (!backend.WindowExists(Window.Target)) throw new InvalidOperationException("That window no longer exists. Refresh the list and choose again.");
                return new ScreenTarget(Source, null, Window.Target, null);
            case CaptureSourceKind.Region:
                return new ScreenTarget(Source, null, null, new RectI(RegionX, RegionY, RegionWidth, RegionHeight));
            default:
                if (Monitor is null) throw new InvalidOperationException("Choose a monitor to record.");
                return new ScreenTarget(Source, Monitor.Target, null, null);
        }
    }
}
