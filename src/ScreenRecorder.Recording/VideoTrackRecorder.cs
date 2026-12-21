using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.Recording;

/// <summary>
/// Constant-frame-rate pacer + encoder for one video track. Frame N is emitted for master-clock time
/// T0 + N/fps using the source's most recent frame, so the file's timeline is locked to the session clock
/// regardless of how irregularly the source delivers frames (static screens, 144 Hz monitors, webcams
/// dropping frames, encoder stalls). It never waits for the encoder: one that is too slow gets fewer different
/// pictures and finishes later, but the timing holds. The track ends exactly at the session stop time. The encoder is an
/// <see cref="IVideoFrameSink"/>: built in (the OS's H.264/HEVC encoder, PNG) or an ffmpeg process.
/// </summary>
public sealed class VideoTrackRecorder : IVideoTrack
{
    private readonly IFrameSource _source;
    private readonly SessionClock _clock;
    private readonly RawVideoEncodeJob _job;
    private readonly IPlatformBackend _platform;
    private readonly string? _ffmpeg;
    private readonly Action<string> _log;
    private IVideoFrameSink? _sink;
    private Thread? _thread;
    private volatile bool _abort, _finished;
    private long _encodedAtStop = -1;
    private string? _error;
    private bool _fallingBehind;

    public string Id { get; }
    public FrameRate Rate => _job.Rate;
    public RawVideoEncodeJob Job => _job;
    public IFrameSource Source => _source;
    public bool HasFrame => _source.HasFrame;
    public string? SourceError => _source.Error;
    public string? ModeDescription => (_source as ICameraSource)?.ModeDescription;
    /// <summary>For a preview that's open during the recording.</summary>
    public FrameTap Tap { get; }
    public long FramesWritten { get; private set; }
    /// <summary>Frames where the source had no new image (static screen, slow camera).</summary>
    public long RepeatedFrames { get; private set; }
    /// <summary>Frames that repeat an earlier picture because the pacer or the encoder didn't keep up.</summary>
    public long LateFrames { get; private set; }
    /// <summary>How far the file is, once the session's stop time is set.</summary>
    public FinishStatus? FinishStatus
    {
        get
        {
            if (_clock.DurationTicks is not { } d) return null;
            if (_finished) return FinishStatus.Done;
            long encoded = _sink?.FramesEncoded ?? 0, atStop = Interlocked.Read(ref _encodedAtStop);
            return FinishStatus.Encoding(atStop < 0 ? encoded : atStop, encoded, Rate.FrameCountForDuration(d, _clock.Frequency));
        }
    }
    /// <summary>The part of <see cref="LateFrames"/> where the encoder had no room for a new picture.</summary>
    public long EncoderRepeats { get; private set; }
    /// <summary>Longest time a camera delivered nothing new. Screens are allowed to be still, so it stays 0 for them.</summary>
    public TimeSpan LongestStall { get; private set; }
    /// <summary>Set while a camera delivers nothing.</summary>
    public string? Stall { get; private set; }
    public string? Error => _error ?? _sink?.Error;
    /// <summary>The encoder that actually runs (which OS encoder, PNG, or ffmpeg).</summary>
    public string? EncoderDescription => _sink?.Description;

    public VideoTrackRecorder(string id, IFrameSource source, SessionClock clock, RawVideoEncodeJob job, IPlatformBackend platform, string? ffmpeg, Action<string> log)
    {
        Id = id;
        _source = source;
        _clock = clock;
        _job = job;
        Tap = new FrameTap(job.Width, job.Height);
        _platform = platform;
        _ffmpeg = ffmpeg;
        _log = log;
    }

    public IVideoTrack WithJob(RawVideoEncodeJob job) => new VideoTrackRecorder(Id, _source, _clock, job, _platform, _ffmpeg, _log);
    public void CloseSource() => _source.Dispose();

    /// <summary>Creates and opens the encoder. Throws if it can't be used (e.g. no encoder for this size).</summary>
    public void Start()
    {
        _sink = VideoSinks.Create(_job, _platform, _ffmpeg, _log);
        try { _sink.Start(); }
        catch
        {
            _sink.Dispose();
            _sink = null;
            throw;
        }
        _log($"[{Id}] encoder: {_sink.Description} → {Path.GetFileName(_job.OutputPath)}");
    }

    public void Run()
    {
        _thread = new Thread(Pace) { IsBackground = true, Name = $"Video pacer {Id}", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private void Pace()
    {
        var freq = _clock.Frequency;
        var rate = _job.Rate;
        var buffer = new byte[_job.Width * _job.Height * 4];
        var sink = _sink!;
        long next = 0;
        long lastPicture = 0; // frame index
        bool waiting = true; // the buffer holds a picture the encoder hasn't got yet (black at first)
        try
        {
            while (!_abort)
            {
                long stopCount = _clock.DurationTicks is { } d ? rate.FrameCountForDuration(d, freq) : long.MaxValue;
                if (next >= stopCount) break;

                long target = _clock.T0 + rate.TicksForFrame(next, freq);
                if (!Timing.WaitUntil(_clock.Clock, target, () => _abort || (_clock.DurationTicks is { } dd && next >= rate.FrameCountForDuration(dd, freq))))
                    continue;

                long due = rate.FrameIndexAt(_clock.Clock.Now - _clock.T0, freq) + 1;
                if (_clock.DurationTicks is { } d2) due = Math.Min(due, rate.FrameCountForDuration(d2, freq));
                if (due <= next) continue;

                bool hasFrame = _source.TryCopyLatest(buffer, out var isNew);
                if (hasFrame)
                {
                    if (isNew) (waiting, lastPicture) = (true, due);
                    else RepeatedFrames++;
                }
                else
                {
                    RepeatedFrames++; // black until the first frame arrives
                }

                for (long n = next; n < due; n++)
                {
                    if (waiting && sink.TryWriteFrame(buffer)) waiting = false;
                    else
                    {
                        sink.RepeatFrame();
                        if (waiting || n > next) LateFrames++;
                        if (waiting) EncoderRepeats++;
                    }
                    FramesWritten++;
                }
                if (hasFrame && due == next + 1) Tap.Offer(buffer); // not while catching up
                next = due;
                if (_source is ICameraSource) CheckCamera((next - lastPicture) / rate.Value);

                if (!_fallingBehind && waiting)
                {
                    _fallingBehind = true;
                    _log($"[{Id}] the encoder can't keep up with {_job.Width}x{_job.Height} @ {rate} fps: the video will stutter. Use a smaller size, a lower frame rate or a faster encoder.");
                }
            }
        }
        catch (Exception ex)
        {
            _error = sink.Error ?? $"Encoder failed: {ex.Message}";
            _log($"[{Id}] {_error}");
        }
    }

    private void CheckCamera(double still)
    {
        if (still < 1)
        {
            if (Stall is not null) _log($"[{Id}] the camera delivers pictures again.");
            Stall = null;
            return;
        }
        if (still > LongestStall.TotalSeconds) LongestStall = TimeSpan.FromSeconds(still);
        if (Stall is null) _log($"[{Id}] {Stall = "The camera has stopped delivering pictures; the video is frozen."}");
    }

    /// <summary>Waits for the pacer to reach the stop point, then lets the encoder finalise the file.</summary>
    public void Finish(TimeSpan encoderTimeout)
    {
        Interlocked.Exchange(ref _encodedAtStop, _sink?.FramesEncoded ?? 0);
        try { Complete(encoderTimeout); }
        finally { _finished = true; }
    }

    private void Complete(TimeSpan encoderTimeout)
    {
        _thread?.Join();
        if (_sink is null) return;
        if (!_sink.Complete(encoderTimeout))
        {
            _error ??= "Encoder did not finish in time and was stopped.";
            _sink.Abort();
        }
        if (_sink.Error is { } e) _error ??= e;
        if (_sink.FramesEncoded != FramesWritten && _error is null)
            _log($"[{Id}] {FramesWritten} frames paced, {_sink.FramesEncoded} written by the encoder.");
    }

    public void Abort()
    {
        _abort = true;
        _thread?.Join(2000);
        _sink?.Abort();
    }

    public void Dispose()
    {
        _abort = true;
        _sink?.Dispose();
        _source.Dispose();
    }
}

internal static class Timing
{
    /// <summary>Sleeps until <paramref name="target"/> with ~0.1 ms precision. Returns false if cancelled.</summary>
    public static bool WaitUntil(IClock clock, long target, Func<bool> cancelled)
    {
        long oneMs = clock.Frequency / 1000;
        while (true)
        {
            if (cancelled()) return false;
            long remaining = target - clock.Now;
            if (remaining <= 0) return true;
            if (remaining > 2 * oneMs) Thread.Sleep(1);
            else if (remaining > oneMs / 5) Thread.Yield();
            else Thread.SpinWait(50);
        }
    }
}
