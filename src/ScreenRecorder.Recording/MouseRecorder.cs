using System.Collections.Concurrent;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Recording;

/// <summary>
/// Records the mouse as a separate data track: a regular position sample stream (fixed Hz, on the master
/// clock) plus the button / wheel events (and optionally every raw move) of the platform's mouse source.
/// </summary>
public sealed class MouseRecorder : IDisposable
{
    private readonly SessionClock _clock;
    private readonly IMouseSource _source;
    private readonly int _sampleHz;
    private readonly bool _rawMoves;
    private readonly BlockingCollection<MouseEvent> _queue = new(new ConcurrentQueue<MouseEvent>(), 200_000);
    private Thread? _samplerThread, _writerThread;
    private volatile bool _stop;
    private long _dropped;
    private string? _writeError;
    private MouseTrackWriter? _writer;

    public long Rows => _writer?.Rows ?? 0;
    public long Dropped => Interlocked.Read(ref _dropped);
    public string? Error => _source.Error ?? _writeError;
    public string? Warning => _source.Warning;

    public MouseRecorder(SessionClock clock, IMouseSource source, int sampleHz, bool rawMoves)
    {
        _clock = clock;
        _source = source;
        _sampleHz = sampleHz;
        _rawMoves = rawMoves;
    }

    public void Start(MouseTrackWriter writer)
    {
        _writer = writer;
        _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "Mouse writer" };
        _writerThread.Start();
        _source.Start(Enqueue, _rawMoves);
        if (_sampleHz > 0)
        {
            _samplerThread = new Thread(SamplerLoop) { IsBackground = true, Name = "Mouse sampler", Priority = ThreadPriority.Highest };
            _samplerThread.Start();
        }
    }

    private void Enqueue(MouseEvent e)
    {
        if (_stop) return;
        try { if (!_queue.TryAdd(e)) Interlocked.Increment(ref _dropped); }
        catch (InvalidOperationException) { } // completed while stopping
    }

    private void SamplerLoop()
    {
        var rate = new FrameRate(_sampleHz);
        var freq = _clock.Frequency;
        // Samples sit on the session grid: sample k is at T0 + k/Hz.
        long k = Math.Max(0, rate.FrameIndexAt(_clock.Clock.Now - _clock.T0, freq) + 1);
        while (!_stop)
        {
            long target = _clock.T0 + rate.TicksForFrame(k, freq);
            if (_clock.StopTicks is { } stop && target >= stop) break;
            if (!Timing.WaitUntil(_clock.Clock, target, () => _stop)) break;
            if (_source.TryGetPosition(out var x, out var y))
                Enqueue(new MouseEvent(target, MouseEventKind.Sample, x, y));
            k = Math.Max(k + 1, rate.FrameIndexAt(_clock.Clock.Now - _clock.T0, freq) + 1);
        }
    }

    private void WriterLoop()
    {
        foreach (var e in _queue.GetConsumingEnumerable())
        {
            if (_writeError is not null) continue; // keep draining so the sources never block
            try { _writer!.Write(e); }
            catch (Exception ex) { _writeError = "Writing the mouse track failed: " + ex.Message; }
        }
        try { _writer!.Flush(); }
        catch (Exception ex) { _writeError ??= "Writing the mouse track failed: " + ex.Message; }
    }

    public void Stop()
    {
        if (_stop) return;
        _stop = true;
        _source.Stop();
        _samplerThread?.Join(2000);
        _queue.CompleteAdding();
        _writerThread?.Join(10000);
        try { _writer?.Dispose(); } catch (IOException) { }
    }

    public void Dispose()
    {
        Stop();
        _source.Dispose();
        _queue.Dispose();
    }
}
