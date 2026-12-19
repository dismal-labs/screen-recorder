using System.Diagnostics;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Platform.Linux.Audio;
using ScreenRecorder.Platform.Linux.Input;
using ScreenRecorder.Platform.Linux.Video;
using ScreenRecorder.Platform.Linux.Wayland;
using ScreenRecorder.Platform.Linux.X11;
using ScreenRecorder.Recording;
using ScreenRecorder.Recording.Ffmpeg;

namespace ScreenRecorder.Platform.Linux;

/// <summary>
/// Linux: X11 (XShm/XComposite/XInput2) or Wayland (desktop portal + PipeWire) for the screen and mouse,
/// PulseAudio/PipeWire for audio and V4L2 (read through ffmpeg) for cameras.
/// </summary>
public sealed class LinuxBackend : IPlatformBackend
{
    private readonly bool _wayland;

    public string Name => _wayland ? "Linux (Wayland)" : "Linux (X11)";
    public PlatformCapabilities Capabilities { get; }

    public LinuxBackend() : this(IsWaylandSession()) { }

    public LinuxBackend(bool wayland)
    {
        _wayland = wayland;
        bool buttons = !wayland || EvdevButtons.IsAvailable();
        Capabilities = new PlatformCapabilities
        {
            SystemPicker = wayland,
            RegionCapture = !wayland,
            GlobalHotkey = !wayland,
            ExcludeOwnWindow = false,
            MouseButtons = buttons,
            AudioApi = "PulseAudio",
            ClockSource = "CLOCK_MONOTONIC",
            Notes = !wayland ? [] :
            [
                "Wayland: the desktop asks which screen or window to share each time a recording starts.",
                .. buttons ? Array.Empty<string>() : ["Wayland: mouse clicks can only be recorded if your user is in the 'input' group."],
            ],
        };
    }

    /// <summary>SCREENRECORDER_BACKEND=x11|wayland overrides the detection.</summary>
    private static bool IsWaylandSession() => Environment.GetEnvironmentVariable("SCREENRECORDER_BACKEND")?.ToLowerInvariant() switch
    {
        "wayland" => true,
        "x11" => false,
        _ => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
             || Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland",
    };

    public IReadOnlyList<MonitorTarget> Monitors() => _wayland
        ? [new MonitorTarget(0, "portal", default, true) { Label = "Monitor – chosen in the system dialog at start" }]
        : X11Targets.Monitors();

    public IReadOnlyList<WindowTarget> Windows(nint exclude = 0) => _wayland
        ? [new WindowTarget(0, "portal", "", false) { Label = "Window – chosen in the system dialog at start" }]
        : X11Targets.Windows(exclude);

    public bool WindowExists(WindowTarget window) => _wayland || X11Targets.Exists(window.Handle);

    public IReadOnlyList<AudioEndpoint> AudioDevices(bool loopback) => PulseAudio.List(loopback);
    public IReadOnlyList<CameraDevice> Cameras() => V4l2Cameras.List();
    public IReadOnlyList<CameraMode> CameraModes(string deviceId) => V4l2Cameras.ListModes(deviceId);

    public IDisposable? RegisterRecordHotkey(nint window, Action pressed) => _wayland ? null : X11Hotkey.Register(pressed);

    public void SetExcludedFromCapture(nint window, bool excluded) { } // neither X11 nor the portal can do this

    public IReadOnlyList<string> CheckPermissions(RecordingSettings settings)
    {
        var problems = new List<string>();
        if (_wayland && settings.Screen.Enabled && Task.Run(ScreenCastPortal.ProbeAsync).GetAwaiter().GetResult() is null)
            problems.Add("No screen-sharing portal is running. Install PipeWire and the xdg-desktop-portal package for your desktop (e.g. xdg-desktop-portal-gnome, -kde or -wlr).");
        return problems;
    }

    public void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { path }, UseShellExecute = false })?.Dispose();
    }

    public IScreenSource OpenScreen(ScreenCaptureRequest request, CancellationToken ct) =>
        _wayland ? WaylandScreenSource.Open(request, ct) : new X11ScreenSource(request);

    public ICameraSource OpenCamera(CameraRequest r)
    {
        if (r.Ffmpeg is null)
            throw new InvalidOperationException($"Recording the camera '{r.Name}' needs ffmpeg on Linux. Install it with your package manager, or use 'Download ffmpeg' under Output.");
        var modes = V4l2Cameras.ListModes(r.Id);
        var mode = Core.Video.CameraModes.ByKey(modes, r.ModeKey) ?? Core.Video.CameraModes.Best(modes, r.Width, r.Height, r.Rate);
        return new FfmpegFrameSource(r.Ffmpeg, FfmpegArgs.ForV4l2CameraToRaw(r.Id, mode, r.Width, r.Height), r.Name, r.Width, r.Height, mode?.ToString(), r.Log);
    }

    public IAudioCapture OpenAudio(AudioRequest request) => new PulseAudio.Capture(request);

    public IMouseSource CreateMouseSource(IScreenSource screen) =>
        screen is WaylandScreenSource w ? new WaylandMouseSource(w) : new X11MouseSource();

    public IVideoFrameSink CreateNativeEncoder(MovOutputJob job, EncoderPreset preset, Action<string> log) =>
        throw new PlatformNotSupportedException("Linux has no built-in H.264 encoder; use an ffmpeg preset or PNG.");

    public string ProbeNativeEncoder(MovOutputJob job, EncoderPreset preset, Action<string> log) =>
        throw new PlatformNotSupportedException("Linux has no built-in H.264 encoder; use an ffmpeg preset or PNG.");

    public IDisposable? RaiseTimerResolution() => null; // Linux timers already have sub-millisecond resolution

    public void Dispose() { }
}
