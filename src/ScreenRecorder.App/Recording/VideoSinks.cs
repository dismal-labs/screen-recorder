using ScreenRecorder.App.Capture;
using ScreenRecorder.App.MediaFoundation;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.App.Recording;

/// <summary>Creates the encoder for a video track from its preset.</summary>
public static class VideoSinks
{
    public static IVideoFrameSink Create(RawVideoEncodeJob job, string? ffmpeg, Action<string> log)
    {
        var mov = new MovOutputJob(job.Width, job.Height, job.Rate, job.StartTimecode, job.CreationUtc, job.Title, job.OutputPath);
        return job.Preset.Backend switch
        {
            EncoderBackend.MediaFoundation => new MfEncoderSink(mov, job.Preset, log),
            EncoderBackend.PngMov => new PngMovFrameSink(mov, alpha: false),
            _ => new FfmpegFrameSink(ffmpeg ?? throw new InvalidOperationException(
                $"The encoder preset '{job.Preset.DisplayName}' needs ffmpeg, which isn't installed. Pick a built-in encoder or download ffmpeg."), job, log),
        };
    }
}

/// <summary>Pipes raw BGRA frames into an ffmpeg process (the optional ffmpeg presets).</summary>
public sealed class FfmpegFrameSink(string ffmpeg, RawVideoEncodeJob job, Action<string> log) : IVideoFrameSink
{
    private FfmpegProcess? _process;
    private Stream? _stdin;
    private string? _error;
    private readonly string _name = Path.GetFileName(job.OutputPath);

    public string Description => $"ffmpeg ({job.Preset.DisplayName})";
    public string? Error => _error;
    public long FramesEncoded { get; private set; }

    public void Start()
    {
        _process = new FfmpegProcess(ffmpeg, FfmpegArgs.ForRawBgraEncode(job), stdin: true, stdout: false);
        _stdin = _process.StandardInput;
        log($"[{_name}] {_process.CommandLine}");
    }

    public void WriteFrame(ReadOnlySpan<byte> bgra)
    {
        try { _stdin!.Write(bgra[..(job.Width * job.Height * 4)]); }
        catch (IOException ex)
        {
            _error = $"Encoder pipe failed: {ex.Message}. {_process?.StderrTail}";
            throw new InvalidOperationException(_error, ex);
        }
        FramesEncoded++;
    }

    public bool Complete(TimeSpan timeout)
    {
        if (_process is null) return true;
        bool ok = _process.CloseInputAndWait(timeout);
        if (!ok)
        {
            _error ??= "ffmpeg did not finish in time and was terminated.";
            _process.Kill();
        }
        else if (_process.ExitCode != 0)
        {
            _error ??= $"ffmpeg exited with code {_process.ExitCode}: {_process.StderrTail}";
        }
        var tail = _process.StderrTail;
        if (!string.IsNullOrWhiteSpace(tail)) log($"[{_name}] ffmpeg: {tail}");
        return ok;
    }

    public void Abort() => _process?.Kill();

    public void Dispose() => _process?.Dispose();
}
