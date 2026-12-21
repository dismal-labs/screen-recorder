using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.Recording;

/// <summary>
/// Everything the app needs from the operating system. There is one implementation per OS
/// (ScreenRecorder.Platform.Windows / .Linux / .MacOS); the UI and <see cref="RecordingSession"/> only use
/// this interface. Listing methods may be slow: call them from a background thread.
/// </summary>
public interface IPlatformBackend : IDisposable
{
    /// <summary>For logs, e.g. "Windows", "Linux (X11)", "Linux (Wayland)", "macOS".</summary>
    string Name { get; }
    PlatformCapabilities Capabilities { get; }

    /// <summary>Encoder presets that can work on this OS (some may still need ffmpeg), best default first.</summary>
    IReadOnlyList<EncoderPreset> EncoderPresets => EncoderPreset.Available;
    /// <summary>Optional ffmpeg: explicit setting, next to the app, the app's own download, then PATH. Null if absent.</summary>
    string? LocateFfmpeg(string? configured) => Ffmpeg.FfmpegTools.Locate(configured);
    Task<string> FfmpegVersionAsync(string ffmpeg) => Ffmpeg.FfmpegTools.VersionAsync(ffmpeg);

    // ── devices and targets ──
    IReadOnlyList<MonitorTarget> Monitors();
    /// <summary>Top-level windows that can be recorded, browsers first. <paramref name="exclude"/> is the app's own window handle.</summary>
    IReadOnlyList<WindowTarget> Windows(nint exclude = 0);
    bool WindowExists(WindowTarget window);
    /// <summary>Output devices to record as system audio (<paramref name="loopback"/>), or inputs.</summary>
    IReadOnlyList<AudioEndpoint> AudioDevices(bool loopback);
    IReadOnlyList<CameraDevice> Cameras();
    IReadOnlyList<CameraMode> CameraModes(string deviceId);

    // ── app integration ──
    /// <summary>Registers Ctrl+Alt+R system-wide. Null if it's unavailable (in use, or not possible on this desktop). The callback may run on any thread.</summary>
    IDisposable? RegisterRecordHotkey(nint window, Action pressed);
    /// <summary>Hides a window of this app from all screen captures, where the OS supports that.</summary>
    void SetExcludedFromCapture(nint window, bool excluded);
    /// <summary>Asks the OS for, or checks, the permissions a recording needs. Returns problems to show the user.</summary>
    IReadOnlyList<string> CheckPermissions(RecordingSettings settings);

    /// <summary>Opens a folder in the file manager.</summary>
    void OpenFolder(string path);

    // ── recording ──
    /// <summary>Creates a take. Nothing is opened until <see cref="IRecordingSession.StartAsync"/>.</summary>
    IRecordingSession CreateSession(RecordingSettings settings, ScreenTarget? target, string? ffmpeg, Action<string> log) =>
        new RecordingSession(this, settings, target, ffmpeg, log);

    /// <summary>
    /// Live sources for a <see cref="Core.Layout.LayoutPreviewEngine"/>, chosen by the same settings as a recording.
    /// Opens nothing yet. Check <see cref="PlatformCapabilities.LayoutPreviewUnavailable"/> first.
    /// </summary>
    Core.Layout.IPreviewInputs CreatePreviewInputs(ScreenTarget? target, RecordingSettings settings, string? ffmpeg, Action<string> log) =>
        new PreviewInputs(this, target, settings, ffmpeg, log);

    // ── used by RecordingSession and PreviewInputs ──
    /// <summary>Opens (but doesn't start) a screen source. May block on a system picker dialog.</summary>
    IScreenSource OpenScreen(ScreenCaptureRequest request, CancellationToken ct);
    ICameraSource OpenCamera(CameraRequest request);
    /// <summary>A camera whose uncompressed pictures are stored as they are. Null where that isn't supported.</summary>
    IRawCamera? OpenRawCamera(CameraRequest request) => null;
    IAudioCapture OpenAudio(AudioRequest request);
    /// <summary>A mouse source reporting positions in the same coordinates as <see cref="IScreenSource.CurrentArea"/>.</summary>
    IMouseSource CreateMouseSource(IScreenSource screen);
    /// <summary>The OS's own H.264/HEVC encoder (presets with <see cref="EncoderBackend.Native"/>).</summary>
    IVideoFrameSink CreateNativeEncoder(MovOutputJob job, EncoderPreset preset, Action<string> log);
    /// <summary>Opens and closes the encoder to surface errors before the session starts. Returns its description.</summary>
    string ProbeNativeEncoder(MovOutputJob job, EncoderPreset preset, Action<string> log);
    /// <summary>Raises the system timer resolution while recording, where that's needed.</summary>
    IDisposable? RaiseTimerResolution();
}

/// <summary>What this OS/desktop can do, so the UI can hide or explain options.</summary>
public sealed record PlatformCapabilities
{
    /// <summary>Large camera formats are stored raw and encoded after the recording (<see cref="IPlatformBackend.OpenRawCamera"/>).</summary>
    public bool RawCameras { get; init; }
    /// <summary>Monitors/windows are chosen in a system dialog when recording starts (Wayland), not in the app's lists.</summary>
    public bool SystemPicker { get; init; }
    public bool RegionCapture { get; init; } = true;
    public bool GlobalHotkey { get; init; } = true;
    /// <summary>There's a yellow capture border that can be hidden (Windows 11).</summary>
    public bool CaptureBorderOption { get; init; }
    /// <summary>The recorder can hide its own window from recordings.</summary>
    public bool ExcludeOwnWindow { get; init; } = true;
    /// <summary>Why the layout preview can't work here, to show to the user. Null where it can.</summary>
    public string? LayoutPreviewUnavailable { get; init; }
    /// <summary>The "keep loopback clocked" option applies (WASAPI).</summary>
    public bool KeepAliveLoopbackOption { get; init; }
    /// <summary>Mouse positions are available.</summary>
    public bool MousePosition { get; init; } = true;
    /// <summary>Clicks and wheel are available.</summary>
    public bool MouseButtons { get; init; } = true;
    /// <summary>True if X/Y/W/H of a region are physical pixels, false if they are points (macOS).</summary>
    public bool RegionInPixels { get; init; } = true;
    /// <summary>Audio API name for file metadata, e.g. "WASAPI".</summary>
    public string AudioApi { get; init; } = "";
    /// <summary>Master clock name for session.json.</summary>
    public string ClockSource { get; init; } = "";
    /// <summary>Things the user should know about this desktop (shown in the log at startup).</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>
/// A display. <paramref name="Bounds"/> is in desktop coordinates: physical pixels on Windows and X11, points on macOS.
/// </summary>
public sealed record MonitorTarget(nint Handle, string DeviceName, RectI Bounds, bool IsPrimary, double Scale = 1)
{
    /// <summary>Text for lists when it isn't derived from the bounds (e.g. "choose when recording starts").</summary>
    public string? Label { get; init; }

    public override string ToString() => Label ??
        $"{(IsPrimary ? "★ " : "")}{DeviceName.Replace(@"\\.\", "")}  {Bounds.Width}x{Bounds.Height} at {Bounds.X},{Bounds.Y}";
}

public sealed record WindowTarget(nint Handle, string Title, string ProcessName, bool IsBrowser)
{
    public string? Label { get; init; }
    public override string ToString() => Label ?? $"{(IsBrowser ? "[Browser] " : "")}{Title}  —  {ProcessName}";

    private static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "arc", "iexplore", "chromium",
        "librewolf", "waterfox", "thorium", "zen", "floorp", "yandex", "msedgewebview2",
        // Linux / macOS process and application names
        "google-chrome", "google chrome", "microsoft-edge", "microsoft edge", "firefox-esr", "firefox-bin",
        "brave-browser", "brave browser", "navigator", "safari", "epiphany", "vivaldi-bin", "chromium-browser",
    };

    public static bool IsBrowserProcess(string name) => Browsers.Contains(name);

    /// <summary>The order used by the window list: browsers first, then by application and title.</summary>
    public static List<WindowTarget> Sort(IEnumerable<WindowTarget> windows) =>
        windows.OrderByDescending(w => w.IsBrowser).ThenBy(w => w.ProcessName).ThenBy(w => w.Title).ToList();
}

/// <summary>What to capture for the screen track, resolved from live handles chosen in the UI.</summary>
public sealed record ScreenTarget(CaptureSourceKind Kind, MonitorTarget? Monitor, WindowTarget? Window, RectI? Region);

public sealed record AudioEndpoint(string Id, string Name, bool IsRender, bool IsDefault)
{
    public override string ToString() => IsDefault ? $"{Name}  (default)" : Name;
}

/// <summary>A camera. <paramref name="Id"/> is stable and stored in <see cref="CameraSettings.SymbolicLink"/>.</summary>
public sealed record CameraDevice(string Name, string Id)
{
    public override string ToString() => Name;

    /// <summary>The device id in saved settings. Settings from older versions only know the name, which is looked up.</summary>
    internal static string IdOf(CameraSettings camera, IPlatformBackend platform) =>
        !string.IsNullOrEmpty(camera.SymbolicLink) ? camera.SymbolicLink
        : platform.Cameras().FirstOrDefault(d => d.Name == camera.DeviceName)?.Id
          ?? throw new InvalidOperationException($"Camera '{camera.DeviceName}' was not found. Refresh the camera list.");

    /// <summary>Makes identical names distinguishable ("USB Camera", "USB Camera (2)").</summary>
    public static List<CameraDevice> Distinguish(IEnumerable<CameraDevice> devices)
    {
        var result = devices.ToList();
        foreach (var group in result.GroupBy(c => c.Name).Where(g => g.Count() > 1).ToList())
        {
            int i = 1;
            foreach (var c in group.Skip(1).ToList())
                result[result.IndexOf(c)] = c with { Name = $"{c.Name} ({++i})" };
        }
        return result;
    }
}

public sealed record ScreenCaptureRequest(ScreenTarget Target, FrameRate Rate, bool CaptureCursor, bool HideBorder, bool ExcludeOwnWindows, Action<string> Log);
public sealed record CameraRequest(string Name, string Id, int Width, int Height, FrameRate Rate, string? ModeKey, string? Ffmpeg, Action<string> Log);
public sealed record AudioRequest(string Id, string Name, bool Loopback, bool KeepAlive, Action<string> Log);
