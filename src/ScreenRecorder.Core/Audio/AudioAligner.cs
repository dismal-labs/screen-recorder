using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Audio;

public sealed class AudioAlignerOptions
{
    /// <summary>Timeline errors larger than this are corrected immediately (gap fill / trim).</summary>
    public double HardThresholdSeconds { get; set; } = 0.050;

    /// <summary>Smoothed errors larger than this are corrected gradually, one sample frame per packet.</summary>
    public double SoftThresholdSeconds { get; set; } = 0.003;

    /// <summary>Constant offset applied to packet timestamps (positive = audio is treated as later).</summary>
    public double LatencyCompensationSeconds { get; set; }
}

public sealed record AudioAlignerStats(
    long FramesWritten,
    long LeadingSilenceFrames,
    long LeadingTrimmedFrames,
    long GapsFilled,
    long GapFrames,
    long OverrunsTrimmed,
    long OverrunFrames,
    long DriftFramesInserted,
    long DriftFramesDropped,
    long TailPaddedFrames,
    long TailTrimmedFrames);

/// <summary>
/// Places device audio onto the master session timeline. Every packet carries the master-clock time of
/// its first sample frame. The aligner:
/// <list type="bullet">
/// <item>pads silence before the first packet (or trims) so sample 0 is exactly at T0,</item>
/// <item>fills gaps (e.g. WASAPI loopback stops delivering packets while nothing plays),</item>
/// <item>slowly inserts/drops single frames to absorb device-clock vs. system-clock drift,</item>
/// <item>pads or trims the tail so the file ends exactly at the session stop time.</item>
/// </list>
/// The result: frame N of the WAV is always at T0 + N / sampleRate, matching the video tracks.
/// </summary>
public sealed class AudioAligner
{
    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly IAudioSink _sink;
    private readonly AudioAlignerOptions _opts;
    private readonly SessionClock _clock;
    private readonly object _lock = new();

    private bool _first = true;
    private bool _finished;
    private double _ema;
    private float[] _scratch = Array.Empty<float>();

    private long _leadSilence, _leadTrim, _gaps, _gapFrames, _overruns, _overrunFrames,
        _driftIns, _driftDrop, _tailPad, _tailTrim;

    public AudioAligner(SessionClock clock, int sampleRate, int channels, IAudioSink sink, AudioAlignerOptions? options = null)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        _clock = clock;
        _sampleRate = sampleRate;
        _channels = channels;
        _sink = sink;
        _opts = options ?? new AudioAlignerOptions();
    }

    public int SampleRate => _sampleRate;
    public int Channels => _channels;

    /// <summary>Expected frame position on the session timeline for master-clock time <paramref name="ticks"/>.</summary>
    private long ExpectedFrame(long ticks)
    {
        var elapsed = ticks - _clock.T0 + (long)Math.Round(_opts.LatencyCompensationSeconds * _clock.Frequency);
        return (long)Math.Round((double)elapsed * _sampleRate / _clock.Frequency);
    }

    /// <summary>
    /// Pushes a packet of interleaved samples whose first frame was captured at master-clock time
    /// <paramref name="firstFrameTicks"/>. Packets that arrive before the session origin is set are discarded.
    /// </summary>
    public void Push(ReadOnlySpan<float> interleaved, long firstFrameTicks)
    {
        lock (_lock)
        {
            if (!_clock.IsStarted || _finished) return;
            int frames = interleaved.Length / _channels;
            if (frames == 0) return;

            long expected = ExpectedFrame(firstFrameTicks);
            long hard = (long)(_opts.HardThresholdSeconds * _sampleRate);

            // Never write audio beyond the stop point.
            if (_clock.StopTicks is { } stop)
            {
                long stopFrame = (long)Math.Round((double)(stop - _clock.T0) * _sampleRate / _clock.Frequency);
                long maxFrames = stopFrame - expected;
                if (maxFrames <= 0) return;
                if (frames > maxFrames)
                {
                    frames = (int)maxFrames;
                    interleaved = interleaved[..(frames * _channels)];
                }
            }

            if (_first)
            {
                if (expected + frames <= 0) return; // packet entirely before T0: pre-roll, discard
                _first = false;
                if (expected > 0)
                {
                    _sink.WriteSilence(expected);
                    _leadSilence = expected;
                }
                else if (expected < 0)
                {
                    int trim = (int)-expected;
                    interleaved = interleaved[(trim * _channels)..];
                    _leadTrim = trim;
                }
                _sink.Write(interleaved);
                return;
            }

            long error = _sink.FramesWritten - expected; // >0: we are ahead (too much audio), <0: behind (gap)

            if (error < -hard)
            {
                _sink.WriteSilence(-error);
                _gaps++;
                _gapFrames += -error;
                _ema = 0;
            }
            else if (error > hard)
            {
                int drop = (int)Math.Min(error, frames);
                interleaved = interleaved[(drop * _channels)..];
                _overruns++;
                _overrunFrames += drop;
                _ema = 0;
            }
            else
            {
                const double alpha = 0.05;
                _ema = _ema * (1 - alpha) + error * alpha;
                double soft = _opts.SoftThresholdSeconds * _sampleRate;
                if (_ema > soft && frames > 1)
                {
                    // Ahead: drop the last frame of this packet.
                    interleaved = interleaved[..((frames - 1) * _channels)];
                    _driftDrop++;
                    _ema -= 1;
                }
                else if (_ema < -soft)
                {
                    // Behind: duplicate the last frame of this packet.
                    int n = interleaved.Length + _channels;
                    if (_scratch.Length < n) _scratch = new float[n];
                    interleaved.CopyTo(_scratch);
                    interleaved[^_channels..].CopyTo(_scratch.AsSpan(interleaved.Length));
                    interleaved = _scratch.AsSpan(0, n);
                    _driftIns++;
                    _ema += 1;
                }
            }

            if (!interleaved.IsEmpty) _sink.Write(interleaved);
        }
    }

    /// <summary>Pads or trims so the track is exactly the session duration. Call after the stop time has passed.</summary>
    public void Finish()
    {
        lock (_lock)
        {
            if (_finished) return;
            _finished = true;
            if (_clock.StopTicks is not { } stop) return;
            long target = (long)Math.Round((double)(stop - _clock.T0) * _sampleRate / _clock.Frequency);
            long written = _sink.FramesWritten;
            if (written < target)
            {
                _sink.WriteSilence(target - written);
                _tailPad = target - written;
            }
            else if (written > target)
            {
                _sink.TruncateTo(target);
                _tailTrim = written - target;
            }
        }
    }

    public AudioAlignerStats Stats
    {
        get
        {
            lock (_lock)
            {
                return new AudioAlignerStats(_sink.FramesWritten, _leadSilence, _leadTrim, _gaps, _gapFrames,
                    _overruns, _overrunFrames, _driftIns, _driftDrop, _tailPad, _tailTrim);
            }
        }
    }
}
