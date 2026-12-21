using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Layout;

namespace ScreenRecorder.Recording;

/// <summary>
/// Lets the preview look at a track's frames while it's being recorded. The recording never waits for the preview:
/// a frame is only copied when one was asked for, and skipped while the preview is reading.
/// </summary>
public sealed class FrameTap(int width, int height)
{
    /// <summary>Size of the pictures, which may be smaller than what's recorded.</summary>
    public int Width => width;
    public int Height => height;

    private readonly object _lock = new();
    private byte[]? _latest;
    private bool _hasFrame;
    private volatile bool _wanted;

    public void Open()
    {
        lock (_lock) _latest ??= new byte[width * height * 4];
        _wanted = true;
    }

    /// <summary>Called by the recording after each frame.</summary>
    public void Offer(ReadOnlySpan<byte> frame)
    {
        if (!_wanted) return;
        Offer(frame, static (f, to) => f[..to.Length].CopyTo(to));
    }

    public delegate void Draw<T>(T source, Span<byte> bgra) where T : allows ref struct;

    /// <summary>For frames that have to be converted first, which only happens when the preview wants one.</summary>
    public void Offer<T>(T source, Draw<T> draw) where T : allows ref struct
    {
        if (!_wanted || !Monitor.TryEnter(_lock)) return;
        try
        {
            if (_latest is null) return;
            draw(source, _latest);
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
internal sealed class SessionPreviewInputs(IVideoTrack? screen, IReadOnlyList<(IVideoTrack Track, string Name)> cameras,
    IReadOnlyList<AudioTrackRecorder> microphones) : IPreviewInputs
{
    public IPreviewPicture? OpenScreen() => screen is null ? null : new Picture(screen, "Screen");
    public int CameraCount => cameras.Count;
    public IPreviewPicture OpenCamera(int index) => new Picture(cameras[index].Track, cameras[index].Name);
    public IReadOnlyList<IPreviewMicrophone> OpenMicrophones() => microphones.Select(m => new Microphone(m)).ToList();
    public IDisposable? RaiseTimerResolution() => null; // the recording has already done that

    private sealed class Picture(IVideoTrack track, string name) : IPreviewPicture
    {
        public string Name => name;
        public int Width => track.Tap.Width;
        public int Height => track.Tap.Height;
        public string? Error => track.Error ?? track.SourceError;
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
