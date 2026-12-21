using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Layout;

namespace ScreenRecorder.Recording;

/// <summary>
/// Lets the preview look at a track's frames while it's being recorded. The recording never waits for the preview:
/// a frame is only copied when one was asked for, and skipped while the preview is reading.
/// </summary>
public sealed class FrameTap(int frameBytes)
{
    private readonly object _lock = new();
    private byte[]? _latest;
    private bool _hasFrame;
    private volatile bool _wanted;

    public void Open()
    {
        lock (_lock) _latest ??= new byte[frameBytes];
        _wanted = true;
    }

    /// <summary>Called by the recording after each frame.</summary>
    public void Offer(ReadOnlySpan<byte> frame)
    {
        if (!_wanted || !Monitor.TryEnter(_lock)) return;
        try
        {
            if (_latest is null) return;
            frame[..frameBytes].CopyTo(_latest);
            _hasFrame = true;
            _wanted = false;
        }
        finally { Monitor.Exit(_lock); }
    }

    public bool TryCopyLatest(Span<byte> destination)
    {
        lock (_lock)
        {
            _wanted = _latest is not null;
            if (!_hasFrame) return false;
            _latest.CopyTo(destination);
            return true;
        }
    }

    public void Close()
    {
        lock (_lock)
        {
            _wanted = _hasFrame = false;
            _latest = null;
        }
    }
}

/// <summary>
/// Feeds the layout preview from a running recording, as most cameras can be opened only once. Closing the preview
/// leaves the recording's devices alone, and it stays valid (without new pictures) after the recording has ended.
/// </summary>
internal sealed class SessionPreviewInputs(VideoTrackRecorder? screen, IReadOnlyList<(VideoTrackRecorder Track, string Name)> cameras,
    IReadOnlyList<AudioTrackRecorder> microphones) : IPreviewInputs
{
    public IPreviewPicture? OpenScreen() => screen is null ? null : new Picture(screen, "Screen");
    public int CameraCount => cameras.Count;
    public IPreviewPicture OpenCamera(int index) => new Picture(cameras[index].Track, cameras[index].Name);
    public IReadOnlyList<IPreviewMicrophone> OpenMicrophones() => microphones.Select(m => new Microphone(m)).ToList();
    public IDisposable? RaiseTimerResolution() => null; // the recording has already done that

    private sealed class Picture(VideoTrackRecorder track, string name) : IPreviewPicture
    {
        public string Name => name;
        public int Width => track.Job.Width;
        public int Height => track.Job.Height;
        public string? Error => track.Error ?? track.Source.Error;
        public void Start(CancellationToken ct) => track.Tap.Open();
        public bool TryCopyLatest(Span<byte> destination) => track.Tap.TryCopyLatest(destination);
        public void Dispose() => track.Tap.Close();
    }

    private sealed class Microphone : IPreviewMicrophone
    {
        private readonly AudioTrackRecorder _track;
        private readonly PeakTap _tap = new();

        public Microphone(AudioTrackRecorder track) => (_track = track).Meter = _tap;
        public string Name => _track.DeviceName;
        public string? Error => _track.Error;
        public float TakePeak() => _tap.Take();
        public void Dispose() => _track.Meter = null;
    }
}
