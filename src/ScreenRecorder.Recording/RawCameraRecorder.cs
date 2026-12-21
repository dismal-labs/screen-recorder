using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.Recording;

/// <summary>One video track of a session: encoded live, or stored raw and encoded once the recording has stopped.</summary>
public interface IVideoTrack : IDisposable
{
    string Id { get; }
    RawVideoEncodeJob Job { get; }
    FrameRate Rate => Job.Rate;
    bool HasFrame { get; }
    string? SourceError { get; }
    /// <summary>The camera mode used; null for screens.</summary>
    string? ModeDescription { get; }
    long FramesWritten { get; }
    long RepeatedFrames { get; }
    long LateFrames { get; }
    long EncoderRepeats { get; }
    TimeSpan LongestStall { get; }
    string? Stall { get; }
    string? Error { get; }
    string? EncoderDescription { get; }
    /// <summary>How far the file is, once the session's stop time is set.</summary>
    FinishStatus? FinishStatus { get; }
    /// <summary>For a preview that's open during the recording.</summary>
    FrameTap Tap { get; }
    /// <summary>Something that went wrong without ending the track.</summary>
    string? Warning => null;

    /// <summary>The same source with the job's final details (timecode, title), known once the origin is.</summary>
    IVideoTrack WithJob(RawVideoEncodeJob job);
    /// <summary>Opens the output.</summary>
    void Start();
    /// <summary>Starts at the session origin, which is set by now.</summary>
    void Run();
    /// <summary>Waits for the stop time and completes the file.</summary>
    void Finish(TimeSpan encoderTimeout);
    void CloseSource();
    void Abort();
}

/// <summary>
/// Stores a camera's own uncompressed pictures while recording and encodes them afterwards. Live conversion and
/// encoding of 4K60 moves each frame through memory many times, which stalled the camera on a fast PC.
/// </summary>
public sealed class RawCameraRecorder : IVideoTrack
{
    /// <summary>A recording doesn't start without room for this much.</summary>
    private const int MinimumSeconds = 60;

    private readonly IRawCamera _camera;
    private readonly SessionClock _clock;
    private readonly Func<RawVideoEncodeJob, IVideoFrameSink> _createSink;
    private readonly Action<string> _log;
    private volatile RawFrameWriter? _writer;
    private long _last; // arrival of the newest picture
    private long _longestGap;
    private string? _error;
    private double _encoded; // 0 to 1
    private volatile bool _finished;
    private FrameTap? _tap;

    public string Id { get; }
    public RawVideoEncodeJob Job { get; private set; }
    public bool HasFrame => Interlocked.Read(ref _last) != 0;
    public string? SourceError => _camera.Error;
    public string? ModeDescription => _camera.ModeDescription;
    /// <summary>Pictures stored while recording; frames of the video once it's encoded.</summary>
    public long FramesWritten { get; private set; }
    public long RepeatedFrames { get; private set; }
    public long LateFrames => 0;
    public long EncoderRepeats => 0;
    public string? EncoderDescription { get; private set; }
    public string? Error => _error ?? _writer?.Error;
    public string? Warning { get; private set; }

    public TimeSpan LongestStall => Interlocked.Read(ref _longestGap) is var g && g > _clock.Frequency ? TimeSpan.FromSeconds((double)g / _clock.Frequency) : TimeSpan.Zero;
    public string? Stall => _clock.IsStarted && _clock.StopTicks is null && _clock.Clock.Now > _clock.T0
        && _clock.Clock.Now - Math.Max(_clock.T0, Interlocked.Read(ref _last)) > _clock.Frequency
        ? "The camera has stopped delivering pictures; the video is frozen." : null;

    public FinishStatus? FinishStatus
    {
        get
        {
            if (_clock.DurationTicks is not { } d) return null;
            if (_finished) return FinishStatus.Done;
            long total = Job.Rate.FrameCountForDuration(d, _clock.Frequency);
            return FinishStatus.Encoding(0, (long)(Volatile.Read(ref _encoded) * total), total);
        }
    }

    // About 960 pixels wide: a full-size picture would cost what storing raw is there to save.
    private int TapStep => Math.Max(1, _camera.Format!.Width / 960);
    public FrameTap Tap => _tap ??= new FrameTap(_camera.Format!.Width / TapStep, _camera.Format.Height / TapStep);

    private string TakeFile => Path.ChangeExtension(Job.OutputPath, null) + RawTake.Extension;
    private string DataFile => RawTake.DataFile(TakeFile);

    /// <summary><paramref name="camera"/> isn't started yet. It belongs to this track from now on.</summary>
    public RawCameraRecorder(string id, IRawCamera camera, SessionClock clock, RawVideoEncodeJob job, Func<RawVideoEncodeJob, IVideoFrameSink> createSink, Action<string> log)
    {
        (Id, _camera, _clock, Job, _createSink, _log) = (id, camera, clock, job, createSink, log);
    }

    /// <summary>Opens the camera. False if it can't deliver uncompressed pictures; the track is then unusable.</summary>
    public bool TryOpen()
    {
        _camera.Start(OnFrame);
        return _camera.Error is null && _camera.Format is not null;
    }

    /// <summary>Throws if a recording of any use wouldn't fit on the disk.</summary>
    public void CheckSpace()
    {
        var perSecond = RawVideoFormat.BytesPerSecond(_camera.Format!.Width, _camera.Format.Height, _camera.FramesPerSecond);
        double room = RawFrameWriter.FreeBytes(Job.OutputPath) - RawFrameWriter.Reserve;
        if (room < perSecond * MinimumSeconds)
            throw new InvalidOperationException(FormattableString.Invariant(
                $"'{Job.Title}' at this size needs {perSecond * 60 / 1e9:0} GB of disk space per minute until it's encoded, and there isn't enough free. Choose another output folder, or a smaller size or lower frame rate for the camera."));
        _log(FormattableString.Invariant($"[{Id}] stored uncompressed and encoded after the recording: {perSecond * 60 / 1e9:0} GB per minute, room for {room / perSecond / 60:0} minutes."));
    }

    private void OnFrame(nint pixels, int pitch, long ticks)
    {
        long before = Interlocked.Exchange(ref _last, ticks);
        if (_writer is not { } writer) return;
        if (_clock.IsStarted && ticks > _clock.T0)
        {
            if (_clock.StopTicks is { } stop && ticks > stop) return;
            NoteGap(ticks, before);
        }
        if (writer.TryWrite(pixels, pitch, ticks)) FramesWritten = writer.Frames;
        _tap?.Offer((Format: _camera.Format!, pixels, pitch, Step: TapStep), static (p, bgra) => RawConverter.Shrink(p.Format, p.pixels, p.pitch, p.Step, bgra));
    }

    private void NoteGap(long now, long before)
    {
        long gap = now - Math.Max(before, _clock.T0);
        if (gap > Interlocked.Read(ref _longestGap)) Interlocked.Exchange(ref _longestGap, gap);
    }

    public IVideoTrack WithJob(RawVideoEncodeJob job)
    {
        Job = job;
        return this;
    }

    public void Start()
    {
        // From here on, ahead of the origin, so that the picture frame 0 shows is already stored.
        SaveTake();
        _writer = new RawFrameWriter(DataFile, _camera.Format!);
        _log($"[{Id}] raw pictures → {Path.GetFileName(DataFile)}");
    }

    private void SaveTake() => new RawTake
    {
        Format = _camera.Format!,
        Width = Job.Width,
        Height = Job.Height,
        FrameRate = Job.Rate.ToFfmpeg(),
        EncoderPreset = Job.Preset.Id,
        StartTimecode = Job.StartTimecode.ToString(),
        CreationUtc = Job.CreationUtc,
        Title = Job.Title,
        OutputFile = Path.GetFileName(Job.OutputPath),
        T0 = _clock.T0,
        Frequency = _clock.Frequency,
        DurationTicks = _clock.DurationTicks,
    }.Save(TakeFile);

    public void Run() { }

    public void Finish(TimeSpan encoderTimeout)
    {
        while (_clock.Clock.Now < _clock.StopTicks) Thread.Sleep(5);
        CloseSource();
        NoteGap(_clock.StopTicks!.Value, Interlocked.Read(ref _last));
        try
        {
            _writer!.Finish();
            if (_writer.Dropped > 0)
                Warning = $"the disk could not keep up: {_writer.Dropped} of {_writer.Frames + _writer.Dropped} camera pictures were lost, so the video stutters. Use a faster disk or a smaller size.";
            SaveTake();
            var r = RawEncoder.Encode(TakeFile, _createSink, p => Volatile.Write(ref _encoded, p));
            (FramesWritten, RepeatedFrames, EncoderDescription) = (r.Frames, r.Repeated, r.Encoder);
            _log($"[{Id}] encoded with {r.Encoder} → {Path.GetFileName(r.File)}; raw file deleted");
        }
        catch (Exception ex)
        {
            _error = $"The camera was recorded but could not be encoded: {ex.Message} The raw recording is kept as {Path.GetFileName(DataFile)}; use 'Encode a leftover raw recording' on the Cameras page.";
            _log($"[{Id}] {_error}");
        }
        finally { _finished = true; }
    }

    public void CloseSource() => _camera.Dispose();

    public void Abort()
    {
        CloseSource();
        if (_writer is not { } writer) return;
        writer.Finish();
        if (_clock.StopTicks is { } stop && stop > _clock.T0) return; // it had begun: leave the pictures for a later encode
        File.Delete(DataFile);
        File.Delete(TakeFile);
    }

    public void Dispose()
    {
        CloseSource();
        _writer?.Dispose();
    }
}
