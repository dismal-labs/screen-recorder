using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Recording;
using ScreenRecorder.UI.Backend;

namespace ScreenRecorder.UI.ViewModels;

public sealed partial class OutputViewModel(IPlatformBackend backend, IShell shell, FfmpegViewModel ffmpeg) : PageViewModel("Output", "IconFolder")
{
    public FfmpegViewModel Ffmpeg => ffmpeg;
    public PlatformCapabilities Capabilities => backend.Capabilities;

    [ObservableProperty] public partial string? Folder { get; set; }
    [ObservableProperty] public partial string? Project { get; set; }
    [ObservableProperty] public partial bool WriteOtio { get; set; }
    [ObservableProperty] public partial bool ExcludeWindow { get; set; }

    public override string Summary => string.IsNullOrWhiteSpace(Folder) ? "No folder chosen" : Folder.TrimEnd('/', '\\').Split('/', '\\')[^1];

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

    public void ApplyExclusion()
    {
        if (Capabilities.ExcludeOwnWindow && shell.WindowHandle != 0) backend.SetExcludedFromCapture(shell.WindowHandle, ExcludeWindow);
    }

    public override void Load(RecordingSettings s)
    {
        Folder = s.OutputFolder;
        Project = s.Project;
        WriteOtio = s.WriteOtioTimeline;
        ExcludeWindow = s.ExcludeRecorderWindowFromCapture;
        ffmpeg.ConfiguredPath = s.FfmpegPath;
        ApplyExclusion();
    }

    public override void Save(RecordingSettings s)
    {
        s.OutputFolder = Folder?.Trim() ?? "";
        s.Project = Project?.Trim() ?? "";
        s.WriteOtioTimeline = WriteOtio;
        s.ExcludeRecorderWindowFromCapture = ExcludeWindow;
        s.FfmpegPath = ffmpeg.ConfiguredPath?.Trim() ?? "";
    }
}
