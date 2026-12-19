using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScreenRecorder.Core.Tools;
using ScreenRecorder.UI.Backend;

namespace ScreenRecorder.UI.ViewModels;

/// <summary>Finds and (optionally) downloads ffmpeg, which only adds extra encoders.</summary>
public sealed partial class FfmpegViewModel(IPlatformBackend backend, IShell shell, EncoderCatalog catalog, Action<string> log) : ObservableObject
{
    private CancellationTokenSource? _download;
    private string? _detectedFor;

    /// <summary>The working ffmpeg executable, or null.</summary>
    public string? Path { get; private set; }
    /// <summary>The latest detection, so a recording started right after launch waits for its result.</summary>
    public Task Detection { get; private set; } = Task.CompletedTask;

    [ObservableProperty] public partial string? ConfiguredPath { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "Looking for ffmpeg…";
    [ObservableProperty] public partial bool HasProblem { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDownload))]
    public partial bool IsInstalled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDownload))]
    public partial bool IsDownloading { get; set; }

    [ObservableProperty] public partial double Progress { get; set; }
    [ObservableProperty] public partial bool IsProgressUnknown { get; set; }

    public bool CanDownload => backend.Capabilities.DownloadFfmpeg && !IsInstalled && !IsDownloading;

    /// <summary>Detects again if the path box was edited since the last look.</summary>
    public Task DetectIfChangedAsync() => (ConfiguredPath ?? "") == _detectedFor || IsDownloading ? Detection : DetectAsync();

    public Task DetectAsync() => Detection = DetectCoreAsync(Detection);

    private async Task DetectCoreAsync(Task previous)
    {
        await previous;
        _detectedFor = ConfiguredPath ?? "";
        string? found = null, version = null, failure = null;
        try
        {
            found = backend.LocateFfmpeg(_detectedFor.Trim());
            if (found is not null) version = await backend.FfmpegVersionAsync(found);
        }
        catch (Exception ex)
        {
            failure = ex.Message;
            found = null;
        }
        Path = found;
        IsInstalled = found is not null;
        HasProblem = failure is not null;
        var builtIn = catalog.BuiltInEncoder is not null;
        Status = found is not null ? $"ffmpeg {version} is installed at {found}"
            : failure is not null ? $"ffmpeg failed to run: {failure}" + (builtIn ? ". The built-in encoders still work." : "")
            : builtIn ? "Not installed. Recording works without it; it adds the ProRes, FFV1, x264 and NVENC encoders."
            : "Not installed. It is needed to encode video on this system.";
        catalog.SetFfmpegAvailable(IsInstalled);
    }

    [RelayCommand]
    private async Task BrowseAsync()
    {
        if (await shell.PickFileAsync("Choose the ffmpeg executable") is not { } f) return;
        ConfiguredPath = f;
        await DetectAsync();
    }

    [RelayCommand]
    private async Task DownloadAsync()
    {
        if (IsDownloading) return;
        using var cts = _download = new CancellationTokenSource();
        IsDownloading = true;
        IsProgressUnknown = true;
        HasProblem = false;
        Status = "Starting download…";
        log("ffmpeg download: installing to " + FfmpegInstaller.DefaultInstallDir);
        string? problem = null;
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }; // per-step timeouts are in the installer
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) ScreenRecorder/1.0");
            var progress = new Progress<(long Done, long? Total, string Source)>(p =>
            {
                if (!IsDownloading) return; // late report
                IsProgressUnknown = p.Total is not > 0;
                Progress = p.Total is > 0 ? Math.Clamp(p.Done * 100.0 / p.Total.Value, 0, 100) : 0;
                Status = p.Total is > 0
                    ? $"Downloading from {p.Source}: {p.Done / 1048576.0:F1} of {p.Total.Value / 1048576.0:F1} MB"
                    : $"Downloading from {p.Source}: {p.Done / 1048576.0:F1} MB";
            });
            var status = new Progress<string>(s =>
            {
                log("ffmpeg download: " + s);
                if (IsDownloading && !s.StartsWith("Size")) Status = s;
            });
            var path = await FfmpegInstaller.InstallAsync(http, progress: progress, ct: cts.Token, status: status);
            log("ffmpeg installed: " + path);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { log("ffmpeg download cancelled."); }
        catch (Exception ex)
        {
            problem = ex.Message;
            log("ffmpeg download error: " + ex);
        }
        finally
        {
            _download = null;
            IsDownloading = false;
        }
        await DetectAsync();
        if (problem is null || IsInstalled) return;
        HasProblem = true;
        Status = $"ffmpeg was not installed: {problem}" +
                 (OperatingSystem.IsWindows() ? "\nAlternatively, run “winget install Gyan.FFmpeg” in a terminal and restart ScreenRecorder." : "");
    }

    [RelayCommand]
    public void CancelDownload() => _download?.Cancel();
}
