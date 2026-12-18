using ScreenRecorder.App.Capture;
using ScreenRecorder.App.Native;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.App.Recording;

/// <summary>
/// Constant-frame-rate pacer + encoder for one video track. Frame N is emitted for master-clock time
/// T0 + N/fps using the source's most recent frame, so the file's timeline is locked to the session clock
/// regardless of how irregularly the source delivers frames (static screens, 144 Hz monitors, webcams
/// dropping frames, encoder stalls). The track ends exactly at the session stop time.
/// </summary>
public sealed class VideoTrackRecorder : IDisposable
{
    private readonly IFrameSource _source;
    private readonly SessionClock _clock;
    private readonly RawVideoEncodeJob _job;
    private readonly string _ffmpeg;
    private readonly Action<string> _log;
    private FfmpegProcess? _encoder;
    private Thread? _thread;
    private volatile bool _abort;

    public string Id { get; }
    public FrameRate Rate => _job.Rate;
    public RawVideoEncodeJob Job => _job;
    public IFrameSource Source => _source;
    public long FramesWritten { get; private set; }
    /// <summary>Frames where the source had no new image (static screen, slow camera).</summary>
    public long RepeatedFrames { get; private set; }
    /// <summary>Frames emitted late as catch-up after the pacer/encoder stalled.</summary>
    public long LateFrames { get; private set; }
    public string? Error { get; private set; }
    public string? EncoderCommandLine => _encoder?.CommandLine;

    public VideoTrackRecorder(string id, IFrameSource source, SessionClock clock, RawVideoEncodeJob job, string ffmpeg, Action<string> log)
    {
        Id = id;
        _source = source;
        _clock = clock;
        _job = job;
        _ffmpeg = ffmpeg;
        _log = log;
    }

    public void StartEncoder()
    {
        _encoder = new FfmpegProcess(_ffmpeg, FfmpegArgs.ForRawBgraEncode(_job), stdin: true, stdout: false);
        _log($"[{Id}] {_encoder.CommandLine}");
    }

    public void StartPacer()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = $"Video pacer {Id}" };
        _thread.Start();
    }

    private void Run()
    {
        NativeMethods.SetThreadPriority(NativeMethods.GetCurrentThread(), NativeMethods.THREAD_PRIORITY_HIGHEST);
        var freq = _clock.Frequency;
        var rate = _job.Rate;
        var buffer = new byte[_job.Width * _job.Height * 4];
        var stdin = _encoder!.StandardInput!;
        long next = 0;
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

                if (_source.TryCopyLatest(buffer, out var isNew))
                {
                    if (!isNew) RepeatedFrames++;
                }
                else
                {
                    RepeatedFrames++; // black until the first frame arrives
                }

                for (long n = next; n < due; n++)
                {
                    stdin.Write(buffer, 0, buffer.Length);
                    if (n > next) LateFrames++;
                    FramesWritten++;
                }
                next = due;
            }
        }
        catch (Exception ex)
        {
            Error = $"Encoder pipe failed: {ex.Message}. {_encoder.StderrTail}";
            _log($"[{Id}] {Error}");
        }
    }

    /// <summary>Waits for the pacer to reach the stop point, then lets ffmpeg finalise the file.</summary>
    public void Finish(TimeSpan encoderTimeout)
    {
        _thread?.Join();
        if (_encoder is null) return;
        if (!_encoder.CloseInputAndWait(encoderTimeout))
        {
            Error ??= "Encoder did not finish in time and was terminated.";
            _encoder.Kill();
        }
        else if (_encoder.ExitCode != 0)
        {
            Error ??= $"ffmpeg exited with code {_encoder.ExitCode}: {_encoder.StderrTail}";
        }
        var tail = _encoder.StderrTail;
        if (!string.IsNullOrWhiteSpace(tail)) _log($"[{Id}] ffmpeg: {tail}");
    }

    public void Abort()
    {
        _abort = true;
        _thread?.Join(2000);
        _encoder?.Kill();
    }

    public void Dispose()
    {
        _abort = true;
        _encoder?.Dispose();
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
