using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.App.Capture;

/// <summary>
/// Webcam / capture-card source. ffmpeg opens the DirectShow device and emits raw BGRA frames of a fixed
/// size on stdout; a reader thread keeps the most recent one. The camera's own timing is irrelevant: the
/// frame pacer samples it on the master clock, exactly like the screen.
/// </summary>
public sealed class CameraFrameSource : IFrameSource
{
    private readonly string _ffmpeg;
    private readonly string _device;
    private readonly FrameRate _rate;
    private readonly string? _inputFormat;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private byte[] _front, _back;
    private long _counter, _lastRead = -1;
    private FfmpegProcess? _proc;
    private Thread? _reader;
    private volatile bool _stopping;

    public int Width { get; }
    public int Height { get; }
    public bool HasFrame => Interlocked.Read(ref _counter) > 0;
    public string? Error { get; private set; }
    public string? CommandLine => _proc?.CommandLine;

    public CameraFrameSource(string ffmpeg, string device, int width, int height, FrameRate rate, string? inputFormat, Action<string> log)
    {
        _ffmpeg = ffmpeg;
        _device = device;
        Width = width;
        Height = height;
        _rate = rate;
        _inputFormat = inputFormat;
        _log = log;
        _front = new byte[width * height * 4];
        _back = new byte[width * height * 4];
    }

    public void Start()
    {
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = $"Camera reader: {_device}" };
        _reader.Start();
    }

    private void ReadLoop()
    {
        // Attempt 1: request the exact size / rate / format. Attempt 2: let the driver choose and just scale.
        var attempts = new List<(bool size, FrameRate? rate, string? fmt)>
        {
            (true, _rate, _inputFormat),
            (true, null, _inputFormat),
            (false, null, null),
        };
        foreach (var (size, rate, fmt) in attempts)
        {
            if (_stopping) return;
            var args = FfmpegArgs.ForDshowCameraToRaw(_device, Width, Height, rate, size, fmt);
            try { _proc = new FfmpegProcess(_ffmpeg, args, stdin: false, stdout: true); }
            catch (Exception ex) { Error = $"Could not start ffmpeg for camera '{_device}': {ex.Message}"; return; }

            var stream = _proc.StandardOutput!;
            int frameSize = Width * Height * 4;
            bool gotAny = false;
            while (!_stopping)
            {
                if (!ReadExactly(stream, _back, frameSize)) break;
                gotAny = true;
                lock (_lock) (_front, _back) = (_back, _front);
                Interlocked.Increment(ref _counter);
            }
            if (_stopping) return;
            var tail = _proc.StderrTail;
            _proc.Dispose();
            if (gotAny)
            {
                Error = $"Camera '{_device}' stopped delivering frames. {tail}";
                _log(Error);
                return;
            }
            _log($"Camera '{_device}' did not start with {(size ? "requested size" : "default size")}" +
                 $"{(rate is null ? "" : $" @ {rate}")}{(fmt is null ? "" : $" ({fmt})")}; retrying. {tail}");
        }
        Error = $"Camera '{_device}' could not be opened.";
    }

    private static bool ReadExactly(Stream s, byte[] buffer, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n;
            try { n = s.Read(buffer, read, count - read); }
            catch (Exception) { return false; }
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    public bool TryCopyLatest(Span<byte> destination, out bool isNew)
    {
        isNew = false;
        long c = Interlocked.Read(ref _counter);
        if (c == 0) return false;
        lock (_lock) _front.AsSpan(0, Width * Height * 4).CopyTo(destination);
        isNew = c != _lastRead;
        _lastRead = c;
        return true;
    }

    public void Dispose()
    {
        _stopping = true;
        _proc?.Dispose();
        _reader?.Join(3000);
    }
}
