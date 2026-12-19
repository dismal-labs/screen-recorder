using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.UI.Backend;

public sealed record MonitorTarget(nint Handle, string DeviceName, RectI Bounds, bool IsPrimary);

public sealed record WindowTarget(nint Handle, string Title, string ProcessName, bool IsBrowser);

public sealed record AudioEndpoint(string Id, string Name, bool IsRender, bool IsDefault);

public sealed record CameraDevice(string Name, string SymbolicLink);

/// <summary>What to capture for the screen track, resolved from live handles chosen in the UI.</summary>
public sealed record ScreenTarget(CaptureSourceKind Kind, MonitorTarget? Monitor, WindowTarget? Window, RectI? Region);

/// <summary>What the current OS can do; the UI hides options that have no effect.</summary>
public sealed record BackendCapabilities(
    bool WindowCapture = true,
    bool RegionCapture = true,
    bool SystemAudio = true,
    bool HideCaptureBorder = true,
    bool ExcludeFromCapture = true,
    bool DownloadFfmpeg = true);

public enum RecordingPhase { Arming, Countdown, Recording }

public sealed record TrackStatus(string Id, string Progress, long LateFrames = 0, string? Error = null);

/// <param name="Countdown">Seconds until the session origin (Countdown phase only).</param>
public sealed record RecordingStatus(RecordingPhase Phase, double Countdown, TimeSpan Elapsed, string Timecode, IReadOnlyList<TrackStatus> Tracks);

public interface IRecordingSession : IDisposable
{
    string Folder { get; }
    Task StartAsync(CancellationToken ct);
    Task<SessionManifest> StopAsync(IProgress<string>? progress = null);
    RecordingStatus Status();
}

/// <summary>Everything the UI needs from the operating system.</summary>
public interface IPlatformBackend
{
    BackendCapabilities Capabilities { get; }
    IReadOnlyList<EncoderPreset> EncoderPresets { get; }

    IReadOnlyList<MonitorTarget> Monitors();
    IReadOnlyList<WindowTarget> Windows(nint ownWindow);
    bool WindowExists(WindowTarget window);
    IReadOnlyList<AudioEndpoint> AudioDevices(bool render);
    /// <summary>Slow; called on a thread-pool thread.</summary>
    IReadOnlyList<CameraDevice> Cameras();
    /// <summary>Slow; called on a thread-pool thread.</summary>
    IReadOnlyList<CameraMode> CameraModes(CameraDevice camera);

    string? LocateFfmpeg(string? configured);
    Task<string> FfmpegVersionAsync(string ffmpeg);
    void OpenFolder(string path);

    IRecordingSession CreateSession(RecordingSettings settings, ScreenTarget? target, string? ffmpeg, Action<string> log);

    /// <summary>Registers Ctrl+Alt+R. The callback may run on any thread. Null if the key is taken or unsupported.</summary>
    IDisposable? RegisterHotkey(nint ownWindow, Action pressed);
    void ExcludeFromCapture(nint ownWindow, bool exclude);
}
