using System.Collections.Concurrent;
using System.IO.Compression;
using ScreenRecorder.Core.Mov;
using ScreenRecorder.Core.Overlay;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Video;

/// <summary>
/// Destination for the constant-frame-rate pacer: receives frame 0, 1, 2… as tightly packed BGRA and
/// produces a file. Frame N is presented at N/fps; implementations must not drop or reorder frames.
/// </summary>
public interface IVideoFrameSink : IDisposable
{
    /// <summary>Human-readable encoder description for logs and session.json.</summary>
    string Description { get; }
    /// <summary>Opens the encoder/file. Throws if it can't be used.</summary>
    void Start();
    /// <summary>Queues one frame (copied). Blocks when the encoder is behind; throws if the encoder failed.</summary>
    void WriteFrame(ReadOnlySpan<byte> bgra);
    /// <summary>
    /// Queues one frame (copied) without waiting for the encoder. False when the buffers are full; the caller then
    /// repeats the previous frame instead. Throws if the encoder failed.
    /// </summary>
    bool TryWriteFrame(ReadOnlySpan<byte> bgra);
    /// <summary>Queues the previous frame once more. Needs no buffer and never waits.</summary>
    void RepeatFrame();
    /// <summary>Frames queued but not yet taken by the encoder.</summary>
    int Pending { get; }
    /// <summary>Flushes and finalises the file. Returns false if it didn't finish within <paramref name="timeout"/>.</summary>
    bool Complete(TimeSpan timeout);
    /// <summary>Stops as quickly as possible (the file may be unusable).</summary>
    void Abort();
    string? Error { get; }
    /// <summary>Frames that reached the file.</summary>
    long FramesEncoded { get; }
}

/// <summary>
/// Base class for in-process encoders: the pacer thread copies each frame into a pooled buffer and a
/// dedicated worker thread (MTA on Windows, for COM/Media Foundation) consumes them. <see cref="WriteFrame"/> waits for
/// a buffer from a small pool. Live recordings use <see cref="TryWriteFrame"/>, for which the pool grows up to
/// <see cref="MaxLiveBytes"/>, so memory stays bounded however long the recording is.
/// </summary>
public abstract class ThreadedFrameSink : IVideoFrameSink
{
    private readonly BlockingCollection<byte[]> _free;
    private readonly BlockingCollection<byte[]?> _queue; // null repeats the frame before it
    private readonly Dictionary<byte[], int> _uses = []; // by reference; guarded by itself
    private readonly int _maxBuffers;
    private int _buffers; // changed by the writing thread only
    private bool _any;
    private readonly CancellationTokenSource _abort = new();
    private readonly ManualResetEventSlim _started = new();
    private readonly string _name;
    private Thread? _thread;
    private Exception? _startError;
    private volatile string? _error;

    /// <summary>Limit for the frames of one live track that wait for the encoder.</summary>
    private const long MaxLiveBytes = 768L << 20;

    protected int Width { get; }
    protected int Height { get; }
    protected int FrameBytes => Width * Height * 4;
    protected CancellationToken AbortToken => _abort.Token;

    public abstract string Description { get; }
    public string? Error => _error;
    public long FramesEncoded { get; protected set; }

    protected ThreadedFrameSink(int width, int height, int poolSize, string name)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        Width = width;
        Height = height;
        _name = name;
        _free = new BlockingCollection<byte[]>(new ConcurrentBag<byte[]>());
        _buffers = Math.Max(2, poolSize) + 1; // the worker keeps the last frame for repeats
        for (int i = 0; i < _buffers; i++) _free.Add(new byte[width * height * 4]);
        _maxBuffers = (int)Math.Clamp(MaxLiveBytes / FrameBytes, _buffers, 120);
        _queue = new BlockingCollection<byte[]?>(new ConcurrentQueue<byte[]?>());
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = _name, Priority = ThreadPriority.AboveNormal };
        if (OperatingSystem.IsWindows()) _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        _started.Wait();
        if (_startError is not null)
        {
            _thread.Join();
            throw new InvalidOperationException(_startError.Message, _startError);
        }
    }

    public void WriteFrame(ReadOnlySpan<byte> bgra)
    {
        if (_error is not null) throw new InvalidOperationException(_error);
        byte[] buf;
        try { buf = _free.Take(_abort.Token); }
        catch (OperationCanceledException) { throw new InvalidOperationException(_error ?? "Encoder stopped."); }
        Enqueue(bgra, buf);
    }

    public bool TryWriteFrame(ReadOnlySpan<byte> bgra)
    {
        if (_error is not null) throw new InvalidOperationException(_error);
        if (!_free.TryTake(out var buf))
        {
            if (_buffers >= _maxBuffers) return false;
            buf = GC.AllocateUninitializedArray<byte>(FrameBytes);
            _buffers++;
        }
        Enqueue(bgra, buf);
        return true;
    }

    public void RepeatFrame()
    {
        if (_error is not null) throw new InvalidOperationException(_error);
        if (!_any) throw new InvalidOperationException("There is no frame to repeat.");
        Enqueue(null);
    }

    public int Pending => _queue.Count;

    private void Enqueue(ReadOnlySpan<byte> bgra, byte[] buffer)
    {
        bgra[..FrameBytes].CopyTo(buffer);
        Enqueue(buffer);
        _any = true;
    }

    private void Enqueue(byte[]? item)
    {
        try { _queue.Add(item, _abort.Token); }
        catch (OperationCanceledException) { throw new InvalidOperationException(_error ?? "Encoder stopped."); }
        catch (InvalidOperationException) { throw new InvalidOperationException("Encoder already completed."); }
    }

    /// <summary>Ends one use of a frame buffer: call it once for each <see cref="OnFrame"/>, from any thread.</summary>
    protected void Release(byte[] buffer)
    {
        lock (_uses)
        {
            if (--_uses[buffer] > 0) return;
            _uses.Remove(buffer);
        }
        _free.Add(buffer);
    }

    private void Use(byte[] buffer)
    {
        lock (_uses) _uses[buffer] = _uses.GetValueOrDefault(buffer) + 1;
    }

    public bool Complete(TimeSpan timeout)
    {
        _queue.CompleteAdding();
        if (_thread is null) return true;
        return _thread.Join(timeout);
    }

    public virtual void Abort()
    {
        _abort.Cancel();
        _queue.CompleteAdding();
        _thread?.Join(TimeSpan.FromSeconds(5));
    }

    private void Run()
    {
        try
        {
            OnStart();
        }
        catch (Exception ex)
        {
            _startError = ex;
            _error = ex.Message;
            _started.Set();
            SafeCleanup();
            return;
        }
        _started.Set();
        try
        {
            byte[]? last = null;
            foreach (var frame in _queue.GetConsumingEnumerable(_abort.Token))
            {
                if (frame is not null)
                {
                    Use(frame);
                    if (last is not null) Release(last);
                    last = frame;
                }
                Use(last!);
                OnFrame(last!);
            }
            OnComplete();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _error = $"{Description}: {ex.Message}";
            _abort.Cancel(); // unblock the pacer
        }
        finally
        {
            SafeCleanup();
        }
    }

    private void SafeCleanup()
    {
        try { OnCleanup(); }
        catch (Exception ex) { _error ??= ex.Message; }
    }

    /// <summary>Runs on the worker thread before any frame; throw to make <see cref="Start"/> fail.</summary>
    protected abstract void OnStart();
    /// <summary>
    /// Encodes one frame. Call <see cref="Release"/> when done with the buffer. It must not be changed, as a repeat passes it again.
    /// </summary>
    protected abstract void OnFrame(byte[] bgra);
    /// <summary>Drains the encoder and finalises the file.</summary>
    protected abstract void OnComplete();
    /// <summary>Releases native resources (always called on the worker thread).</summary>
    protected virtual void OnCleanup() { }

    public virtual void Dispose()
    {
        if (_thread is { IsAlive: true }) Abort();
        _abort.Dispose();
        _started.Dispose();
    }
}

/// <summary>Everything a built-in sink needs to write a .mov with a timecode track.</summary>
public sealed record MovOutputJob(int Width, int Height, FrameRate Rate, Timecode StartTimecode, DateTime CreationUtc, string Title, string OutputPath);

/// <summary>
/// Lossless PNG-in-MOV encoder ('png ' sample entry) with the managed muxer. Frames are compressed in
/// parallel and written in order. With <c>alpha</c> the PNGs are RGBA (depth 32), e.g. for the
/// transparent cursor overlay.
/// </summary>
public sealed class PngMovFrameSink : ThreadedFrameSink
{
    private readonly MovOutputJob _job;
    private readonly bool _alpha;
    private readonly CompressionLevel _level;
    private readonly PngFilter _filter;
    private readonly int _maxInFlight;
    private readonly Queue<Task<byte[]>> _inFlight = new();
    private MovWriter? _writer;

    public PngMovFrameSink(MovOutputJob job, bool alpha, CompressionLevel level = CompressionLevel.Optimal, PngFilter filter = PngFilter.Sub, int? threads = null)
        : base(job.Width, job.Height, (threads ?? DefaultThreads) + 3, "PNG-in-MOV encoder")
    {
        _job = job;
        _alpha = alpha;
        _level = level;
        _filter = filter;
        _maxInFlight = threads ?? DefaultThreads;
    }

    private static int DefaultThreads => Math.Clamp(Environment.ProcessorCount - 1, 1, 8);

    public override string Description => $"PNG-in-MOV (built-in, lossless{(_alpha ? ", alpha" : "")})";

    protected override void OnStart()
    {
        _writer = MovWriter.Create(_job.OutputPath,
            new MovVideoFormat(MovVideoCodec.Png, _job.Width, _job.Height, _job.Rate, _alpha ? 32 : 24),
            _job.StartTimecode, _job.Title, _job.CreationUtc);
    }

    protected override void OnFrame(byte[] bgra)
    {
        int w = Width, h = Height;
        _inFlight.Enqueue(Task.Run(() =>
        {
            try { return PngWriter.EncodeBgra(w, h, bgra, _alpha, _level, _filter); }
            finally { Release(bgra); }
        }));
        while (_inFlight.Count >= _maxInFlight) WriteOldest();
    }

    private void WriteOldest()
    {
        var png = _inFlight.Dequeue().GetAwaiter().GetResult();
        _writer!.AddSample(png, keyframe: true);
        FramesEncoded++;
    }

    protected override void OnComplete()
    {
        while (_inFlight.Count > 0) WriteOldest();
        _writer!.Finish();
    }

    protected override void OnCleanup()
    {
        try { Task.WaitAll(_inFlight.ToArray()); } catch (AggregateException) { }
        _writer?.Dispose();
        _writer = null;
    }
}
