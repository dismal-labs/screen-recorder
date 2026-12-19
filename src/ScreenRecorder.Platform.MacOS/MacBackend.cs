using System.Diagnostics;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Platform.MacOS.Audio;
using ScreenRecorder.Platform.MacOS.Capture;
using ScreenRecorder.Platform.MacOS.Input;
using ScreenRecorder.Platform.MacOS.Native;
using ScreenRecorder.Platform.MacOS.Video;
using ScreenRecorder.Recording;

namespace ScreenRecorder.Platform.MacOS;

/// <summary>macOS 13+: ScreenCaptureKit, CoreAudio, AVFoundation and VideoToolbox, called directly from .NET.</summary>
public sealed class MacBackend : IPlatformBackend
{
    public string Name => "macOS";

    public PlatformCapabilities Capabilities { get; } = new()
    {
        RegionInPixels = false,
        AudioApi = "CoreAudio",
        ClockSource = "mach_absolute_time",
    };

    public IReadOnlyList<MonitorTarget> Monitors() => MacTargets.Monitors();
    public IReadOnlyList<WindowTarget> Windows(nint exclude = 0) => MacTargets.Windows(); // never lists this app's own
    public bool WindowExists(WindowTarget window) => MacTargets.TryGetWindowArea((uint)window.Handle, out _);
    public IReadOnlyList<AudioEndpoint> AudioDevices(bool loopback) => MacAudio.List(loopback);
    public IReadOnlyList<CameraDevice> Cameras() => MacCamera.List();
    public IReadOnlyList<CameraMode> CameraModes(string deviceId) => MacCamera.ListModes(deviceId);

    public IDisposable? RegisterRecordHotkey(nint window, Action pressed) => MacHotkey.Register(pressed);

    /// <summary>Nothing to do: the capture itself leaves this app out (<see cref="ScreenCaptureRequest.ExcludeOwnWindows"/>).</summary>
    public void SetExcludedFromCapture(nint window, bool excluded) { }

    public IReadOnlyList<string> CheckPermissions(RecordingSettings settings)
    {
        const string where = "System Settings → Privacy & Security → ";
        var problems = new List<string>();
        bool systemAudio = settings.Audio.Devices.Any(d => d.Loopback);
        if ((settings.Screen.Enabled || systemAudio) && Mac.CGPreflightScreenCaptureAccess() == 0 && Mac.CGRequestScreenCaptureAccess() == 0)
            problems.Add($"ScreenRecorder may not record the screen. Allow it in {where}Screen & System Audio Recording, then restart it.");
        if (settings.Audio.Devices.Any(d => !d.Loopback) && !Allowed("AVMediaTypeAudio"))
            problems.Add($"ScreenRecorder may not use the microphone. Allow it in {where}Microphone.");
        if (settings.Cameras.Count > 0 && !Allowed("AVMediaTypeVideo"))
            problems.Add($"ScreenRecorder may not use the camera. Allow it in {where}Camera.");
        // Only the wheel depends on this one, so it's asked for but isn't a problem.
        if (settings.Mouse.Enabled && settings.Screen.Enabled && Mac.CGPreflightListenEventAccess() == 0) Mac.CGRequestListenEventAccess();
        return problems;
    }

    /// <summary>Checks a capture permission, asking the user the first time.</summary>
    private static bool Allowed(string mediaType)
    {
        using var pool = new ObjC.Pool();
        var cls = ObjC.Class("AVCaptureDevice");
        var type = Mac.AvKey(mediaType);
        const int notDetermined = 0, authorized = 3;
        nint status = ObjC.Send(cls, "authorizationStatusForMediaType:", type);
        if (status != notDetermined) return status == authorized;
        try
        {
            var (granted, _) = ObjC.Await(block => ObjC.Send(cls, "requestAccessForMediaType:completionHandler:", type, block), TimeSpan.FromMinutes(2), "The permission dialog", objects: false);
            return (byte)granted != 0;
        }
        catch (TimeoutException) { return false; }
    }

    public void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("/usr/bin/open") { ArgumentList = { path }, UseShellExecute = false })?.Dispose();
    }

    public IScreenSource OpenScreen(ScreenCaptureRequest request, CancellationToken ct) => new MacScreenSource(request);
    public ICameraSource OpenCamera(CameraRequest request) => new MacCamera(request);
    public IAudioCapture OpenAudio(AudioRequest request) => request.Loopback ? new MacAudio.SystemMix(request) : new MacAudio.Input(request);
    public IMouseSource CreateMouseSource(IScreenSource screen) => new MacMouseSource();

    public IVideoFrameSink CreateNativeEncoder(MovOutputJob job, EncoderPreset preset, Action<string> log) => new VtEncoderSink(job, preset, log);
    public string ProbeNativeEncoder(MovOutputJob job, EncoderPreset preset, Action<string> log) => VtEncoderSink.Probe(job, preset, log);

    public IDisposable? RaiseTimerResolution() => null;
    public void Dispose() { }
}
