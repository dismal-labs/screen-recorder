using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Recording;
using ScreenRecorder.UI.Backend;

namespace ScreenRecorder.UI.ViewModels;

public sealed partial class OutputViewModel(IPlatformBackend backend, IShell shell, FfmpegViewModel ffmpeg, UpdateViewModel updates) : PageViewModel("Output", "IconFolder")
{
    public FfmpegViewModel Ffmpeg => ffmpeg;
    public UpdateViewModel Updates => updates;
    public PlatformCapabilities Capabilities => backend.Capabilities;

    [ObservableProperty] public partial string? Folder { get; set; }
    [ObservableProperty] public partial string? Project { get; set; }
    [ObservableProperty] public partial bool WriteOtio { get; set; }
    /// <summary>Index into <see cref="CameraLayouts"/>, which is in the order of <see cref="CameraOverlayStyle"/>.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsCameraCircle))] public partial int CameraLayout { get; set; }
    [ObservableProperty] public partial decimal? CameraCircleSize { get; set; }
    public IReadOnlyList<string> CameraLayouts { get; } = ["Full frame", "Circle, bottom right (Resolve)"];
    public bool IsCameraCircle => CameraLayout == (int)CameraOverlayStyle.CircleBottomRight;
    [ObservableProperty] public partial bool ExcludeWindow { get; set; }

    public override string Summary => string.IsNullOrWhiteSpace(Folder) ? "No folder chosen" : Folder.TrimEnd('/', '\\').Split('/', '\\')[^1];

    public override IReadOnlyList<string> Details
    {
        get
        {
            var lines = new List<string> { string.IsNullOrWhiteSpace(Folder) ? "No folder chosen" : Folder };
            if (!string.IsNullOrWhiteSpace(Project)) lines.Add($"Project: {Project}");
            lines.Add(WriteOtio ? "With an editor timeline" : "No editor timeline");
            return lines;
        }
    }

    [RelayCommand]
    private async Task BrowseAsync()
    {
        if (await shell.PickFolderAsync("Choose where recordings are saved", Folder) is { } f) Folder = f;
    }

    [RelayCommand]
    private void Open()
    {
        if (!string.IsNullOrWhiteSpace(Folder)) backend.OpenFolder(Folder.Trim());
    }

    partial void OnExcludeWindowChanged(bool value) => ApplyExclusion();

    /// <summary>
    /// Whether this app is capturing an area its own window could be in. The window is only hidden then: the
    /// exclusion affects every program, so otherwise screenshot tools couldn't see it either.
    /// </summary>
    public bool CapturingScreen
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            ApplyExclusion();
        }
    }

    private void ApplyExclusion()
    {
        if (Capabilities.ExcludeOwnWindow && shell.WindowHandle != 0) backend.SetExcludedFromCapture(shell.WindowHandle, ExcludeWindow && CapturingScreen);
    }

    public override void Load(RecordingSettings s)
    {
        Folder = s.OutputFolder;
        Project = s.Project;
        WriteOtio = s.WriteOtioTimeline;
        CameraLayout = (int)s.CameraOverlay.Style;
        CameraCircleSize = (decimal)Math.Clamp(s.CameraOverlay.SizePercent, 5, 90);
        ExcludeWindow = s.ExcludeRecorderWindowFromCapture;
        ffmpeg.ConfiguredPath = s.FfmpegPath;
        updates.CheckOnStartup = s.CheckForUpdates;
    }

    public override void Save(RecordingSettings s)
    {
        s.OutputFolder = Folder?.Trim() ?? "";
        s.Project = Project?.Trim() ?? "";
        s.WriteOtioTimeline = WriteOtio;
        s.CameraOverlay.Style = (CameraOverlayStyle)Math.Max(0, CameraLayout);
        if (CameraCircleSize is { } size) s.CameraOverlay.SizePercent = (double)size;
        s.ExcludeRecorderWindowFromCapture = ExcludeWindow;
        s.FfmpegPath = ffmpeg.ConfiguredPath?.Trim() ?? "";
        s.CheckForUpdates = updates.CheckOnStartup;
    }
}
