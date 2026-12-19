namespace ScreenRecorder.Recording.Ffmpeg;

/// <summary>A camera read by an ffmpeg process that writes raw BGRA frames to its stdout; keeps the newest frame.</summary>
public sealed class FfmpegFrameSource : ICameraSource
{
    private readonly string _ffmpeg, _name;
    private readonly IReadOnlyList<string> _args;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private byte[] _front, _back;
    private long _counter, _lastRead = -1;
    private FfmpegProcess? _process;
    private Thread? _thread;
    private volatile bool _stopping;

    public int Width { get; }
    public int Height { get; }
    public bool HasFrame => Interlocked.Read(ref _counter) > 0;
    public string? Error { get; private set; }
    public string? ModeDescription { get; }

    public FfmpegFrameSource(string ffmpeg, IReadOnlyList<string> args, string name, int width, int height, string? modeDescription, Action<string> log)
    {
        (_ffmpeg, _args, _name, _log) = (ffmpeg, args, name, log);
        (Width, Height, ModeDescription) = (width, height, modeDescription);
        _front = new byte[width * height * 4];
        _back = new byte[width * height * 4];
    }

    public void Start()
    {
        _process = new FfmpegProcess(_ffmpeg, _args, stdin: false, stdout: true);
        _log($"Camera '{_name}': {_process.CommandLine}");
        _thread = new Thread(ReadLoop) { IsBackground = true, Name = $"Camera reader: {_name}" };
        _thread.Start();
    }

    private void ReadLoop()
    {
        var stdout = _process!.StandardOutput!;
        try
        {
            while (!_stopping)
            {
                if (stdout.ReadAtLeast(_back, _back.Length, throwOnEndOfStream: false) < _back.Length) break;
                lock (_lock) (_front, _back) = (_back, _front);
                Interlocked.Increment(ref _counter);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        if (_stopping) return;
        _process.WaitForExit(TimeSpan.FromSeconds(2)); // lets the last of stderr arrive
        Error = $"Camera '{_name}' {(HasFrame ? "stopped delivering frames" : "could not be opened")}: {_process.StderrTail}";
        _log(Error);
    }

    public bool TryCopyLatest(Span<byte> destination, out bool isNew)
    {
        isNew = false;
        long c = Interlocked.Read(ref _counter);
        if (c == 0) return false;
        lock (_lock) _front.CopyTo(destination);
        isNew = c != _lastRead;
        _lastRead = c;
        return true;
    }

    public void Dispose()
    {
        _stopping = true;
        _process?.Kill();
        _thread?.Join(3000);
        _process?.Dispose();
        _process = null;
    }
}
