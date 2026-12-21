using System.Diagnostics;
using NAudio.CoreAudioApi;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Platform.Windows.Audio;
using ScreenRecorder.Platform.Windows.Capture;
using ScreenRecorder.Platform.Windows.Input;
using ScreenRecorder.Platform.Windows.MediaFoundation;
using ScreenRecorder.Platform.Windows.Native;
using ScreenRecorder.Recording;

namespace ScreenRecorder.Platform.Windows;

/// <summary>
/// Windows 10 2004+: Windows.Graphics.Capture, WASAPI, Media Foundation and a low-level mouse hook.
/// The process must be per-monitor DPI aware (see the app manifest) so coordinates are physical pixels.
/// </summary>
public sealed class WindowsBackend : IPlatformBackend
{
    public string Name => "Windows";

    public PlatformCapabilities Capabilities { get; } = new()
    {
        CaptureBorderOption = true,
        RawCameras = true,
        KeepAliveLoopbackOption = true,
        AudioApi = "WASAPI",
        ClockSource = "QueryPerformanceCounter",
    };

    public IReadOnlyList<MonitorTarget> Monitors() => CaptureTargets.Monitors();
    public IReadOnlyList<WindowTarget> Windows(nint exclude = 0) => CaptureTargets.Windows(exclude);
    public bool WindowExists(WindowTarget window) => NativeMethods.IsWindow(window.Handle);
    public IReadOnlyList<AudioEndpoint> AudioDevices(bool loopback) => Audio.AudioDevices.List(loopback ? DataFlow.Render : DataFlow.Capture);
    public IReadOnlyList<CameraDevice> Cameras() => MfCameras.List();
    public IReadOnlyList<CameraMode> CameraModes(string deviceId) => MfCameras.ListModes(deviceId);

    public IDisposable? RegisterRecordHotkey(nint window, Action pressed) => GlobalHotkey.Register(pressed);

    public void SetExcludedFromCapture(nint window, bool excluded) =>
        NativeMethods.SetWindowDisplayAffinity(window, excluded ? NativeMethods.WDA_EXCLUDEFROMCAPTURE : NativeMethods.WDA_NONE);

    public IReadOnlyList<string> CheckPermissions(RecordingSettings settings) => [];

    public void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true })?.Dispose();
    }

    public IScreenSource OpenScreen(ScreenCaptureRequest request, CancellationToken ct) => ScreenSources.Open(request);

    public ICameraSource OpenCamera(CameraRequest r) =>
        new MfCameraFrameSource(r.Name, r.Id, r.Width, r.Height, r.Rate, r.ModeKey, r.Log);

    public IRawCamera? OpenRawCamera(CameraRequest r) => new MfRawCamera(r);

    public IAudioCapture OpenAudio(AudioRequest request) => new WasapiAudioCapture(request);
    public IMouseSource CreateMouseSource(IScreenSource screen) => new LowLevelMouseSource();

    public IVideoFrameSink CreateNativeEncoder(MovOutputJob job, EncoderPreset preset, Action<string> log) => new MfEncoderSink(job, preset, log);
    public string ProbeNativeEncoder(MovOutputJob job, EncoderPreset preset, Action<string> log) => MfEncoderSink.Probe(job, preset, log);

    /// <summary>1 ms scheduler resolution so frame pacers and the mouse sampler wake on time (default is ~15.6 ms).</summary>
    public IDisposable? RaiseTimerResolution() => NativeMethods.timeBeginPeriod(1) == 0 ? new TimerResolution() : null;

    private sealed class TimerResolution : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) NativeMethods.timeEndPeriod(1);
        }
    }

    public void Dispose() => MfRuntime.Shutdown();
}
