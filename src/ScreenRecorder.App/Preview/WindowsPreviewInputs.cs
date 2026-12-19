using ScreenRecorder.App.Audio;
using ScreenRecorder.App.Capture;
using ScreenRecorder.App.MediaFoundation;
using ScreenRecorder.App.Native;
using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Layout;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.App.Preview;

/// <summary>Feeds the layout preview from the same capture classes the recorder uses.</summary>
public sealed class WindowsPreviewInputs(ScreenTarget? screen, bool showCursor, bool hideBorder,
    IReadOnlyList<CameraSettings> cameras, IReadOnlyList<AudioDeviceSelection> microphones, Action<string> log) : IPreviewInputs
{
    public IReadOnlyList<CameraSettings> Cameras => cameras;
    public int CameraCount => cameras.Count;

    public IPreviewPicture? OpenScreen() =>
        screen is null ? null : new Picture("Screen", ScreenCapture.Create(screen, showCursor, hideBorder).Source);

    public IPreviewPicture OpenCamera(int index)
    {
        var c = cameras[index];
        var rate = FrameRate.TryParse(c.FrameRate, out var r) ? r : FrameRate.Fps30;
        return new Picture(c.DeviceName, new MfCameraFrameSource(c.DeviceName, c.SymbolicLink ?? "", c.Width, c.Height, rate, c.ModeKey, log));
    }

    public IReadOnlyList<IPreviewMicrophone> OpenMicrophones() => microphones.Select(m => new Microphone(m, log)).ToList();

    public IDisposable? RaiseTimerResolution() => NativeMethods.timeBeginPeriod(1) == 0 ? new TimerResolution() : null;

    private sealed class TimerResolution : IDisposable
    {
        public void Dispose() => NativeMethods.timeEndPeriod(1);
    }

    private sealed class Picture(string name, IFrameSource source) : IPreviewPicture
    {
        public string Name => name;
        public int Width => source.Width;
        public int Height => source.Height;
        public string? Error => source.Error;
        public void Start() => source.Start();
        public bool TryCopyLatest(Span<byte> destination) => source.TryCopyLatest(destination, out _);
        public void Dispose() => source.Dispose();
    }

    private sealed class Microphone : IPreviewMicrophone
    {
        private readonly PeakTap _tap = new();
        private readonly AudioTrackRecorder _recorder;

        public Microphone(AudioDeviceSelection device, Action<string> log)
        {
            // The clock is never started and Begin is never called: the signal is metered, not recorded.
            _recorder = new AudioTrackRecorder("preview", device.DeviceId, device.Name, device.Loopback, keepAlive: false,
                new SessionClock(StopwatchClock.Instance), new AudioAlignerOptions(), log) { Level = _tap };
            _recorder.Arm(TimeSpan.Zero); // opens in the background
        }

        public string Name => _recorder.DeviceName;
        public string? Error => _recorder.Error;
        public float TakePeak() => _tap.Take();
        public void Dispose() => _recorder.Dispose();
    }
}
