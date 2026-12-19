using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Layout;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Recording;

/// <summary>
/// Feeds the layout preview from the same capture sources a recording uses, on every OS. Devices are opened in the
/// background, so a slow one (or the system's picker on Wayland) doesn't hold up the others.
/// </summary>
public sealed class PreviewInputs(IPlatformBackend platform, ScreenTarget? target, RecordingSettings settings, string? ffmpeg, Action<string> log) : IPreviewInputs
{
    // A copy, as the user may go on changing settings while the preview is open.
    private readonly CameraSettings[] _cameras = [.. settings.Cameras];
    private readonly AudioDeviceSelection[] _microphones = [.. settings.Audio.Devices.Where(d => !d.Loopback)];
    // The recorded cursor is usually a separate overlay; show the live one so the picture looks finished.
    private readonly bool _cursor = settings.Screen.CaptureCursor || settings.Mouse.Enabled;
    private readonly bool _hideBorder = settings.Screen.HideCaptureBorder;
    private readonly ScreenTarget? _target = settings.Screen.Enabled ? target : null;

    public int CameraCount => _cameras.Length;

    /// <summary>The app's own windows are always left out where the OS can do that, or the preview would film itself.</summary>
    public IPreviewPicture? OpenScreen() => _target is null ? null
        : new Picture("Screen", ct => platform.OpenScreen(new ScreenCaptureRequest(_target, FrameRate.Fps30, _cursor, _hideBorder, ExcludeOwnWindows: true, log), ct));

    public IPreviewPicture OpenCamera(int index)
    {
        var c = _cameras[index];
        var rate = FrameRate.TryParse(c.FrameRate, out var r) ? r : FrameRate.Fps30;
        return new Picture(c.DeviceName, _ => platform.OpenCamera(
            new CameraRequest(c.DeviceName, CameraDevice.IdOf(c, platform), c.Width, c.Height, rate, c.ModeKey, ffmpeg, log)));
    }

    public IReadOnlyList<IPreviewMicrophone> OpenMicrophones() => _microphones.Select(m => new Microphone(m, platform, log)).ToList();

    public IDisposable? RaiseTimerResolution() => platform.RaiseTimerResolution();

    private sealed class Picture(string name, Func<CancellationToken, IFrameSource> open) : IPreviewPicture
    {
        private IFrameSource? _source;
        public string Name => name;
        public int Width => _source!.Width;
        public int Height => _source!.Height;
        public string? Error => Volatile.Read(ref _source)?.Error;

        public void Start(CancellationToken ct)
        {
            var source = open(ct);
            Volatile.Write(ref _source, source); // first, so that it's disposed if it fails to start
            ct.ThrowIfCancellationRequested();
            source.Start();
        }

        public bool TryCopyLatest(Span<byte> destination) => _source!.TryCopyLatest(destination, out _);
        public void Dispose() => _source?.Dispose();
    }

    /// <summary>Metered, not recorded.</summary>
    private sealed class Microphone : IPreviewMicrophone
    {
        private readonly PeakTap _tap = new();
        private readonly Task _opening;
        private IAudioCapture? _capture;

        public Microphone(AudioDeviceSelection device, IPlatformBackend platform, Action<string> log)
        {
            Name = device.Name;
            _opening = Task.Run(() =>
            {
                _capture = platform.OpenAudio(new AudioRequest(device.DeviceId, device.Name, Loopback: false, KeepAlive: false, log));
                _capture.Start((samples, _) => _tap.Push(samples), TimeSpan.FromSeconds(5));
            });
        }

        public string Name { get; }
        public string? Error => _opening.Exception?.GetBaseException().Message ?? (_opening.IsCompleted ? _capture?.Error : null);
        public float TakePeak() => _tap.Take();

        public void Dispose()
        {
            try { _opening.Wait(); } catch (AggregateException) { } // a device that's still opening can't be released
            _capture?.Stop();
            _capture?.Dispose();
        }
    }
}
