using ScreenRecorder.Core.Video;
using ScreenRecorder.Recording.Ffmpeg;

namespace ScreenRecorder.Recording;

/// <summary>Creates the encoder for a video track from its preset.</summary>
public static class VideoSinks
{
    public static IVideoFrameSink Create(RawVideoEncodeJob job, IPlatformBackend platform, string? ffmpeg, Action<string> log)
    {
        var mov = new MovOutputJob(job.Width, job.Height, job.Rate, job.StartTimecode, job.CreationUtc, job.Title, job.OutputPath);
        return job.Preset.Backend switch
        {
            EncoderBackend.Native => platform.CreateNativeEncoder(mov, job.Preset, log),
            EncoderBackend.PngMov => new PngMovFrameSink(mov, alpha: false),
            _ => new FfmpegFrameSink(ffmpeg ?? throw new InvalidOperationException(
                $"The encoder preset '{job.Preset.DisplayName}' needs ffmpeg, which isn't installed. Pick a built-in encoder or download ffmpeg."), job, log),
        };
    }
}

/// <summary>
/// Pipes raw frames into an ffmpeg process (the optional ffmpeg presets). Converting and writing happen on the
/// sink's own thread, so the pacer can already fetch the next frame.
/// </summary>
public sealed class FfmpegFrameSink(string ffmpeg, RawVideoEncodeJob job, Action<string> log)
    : ThreadedFrameSink(job.Width, job.Height, poolSize: 4, $"ffmpeg writer {Path.GetFileName(job.OutputPath)}")
{
    private Thread? _progress;
    private volatile bool _reported;
    private long _piped;
    private readonly string _name = Path.GetFileName(job.OutputPath);
    private readonly byte[]? _nv12 = FfmpegArgs.PipesNv12(job) ? new byte[Nv12Converter.BufferSize(job.Width, job.Height)] : null;
    private volatile FfmpegProcess? _process;

    public override string Description => $"ffmpeg ({job.Preset.DisplayName})";

    protected override void OnStart()
    {
        _process = new FfmpegProcess(ffmpeg, ["-progress", "pipe:1", .. FfmpegArgs.ForRawEncode(job)], stdin: true, stdout: true);
        log($"[{_name}] {_process.CommandLine}");
        var output = _process.StandardOutput!;
        _progress = new Thread(() => ReadProgress(output)) { IsBackground = true, Name = $"ffmpeg progress {_name}" };
        _progress.Start();
    }

    /// <summary>
    /// Counts what ffmpeg has encoded, which can be far behind what was piped into it. It writes blocks of key=value
    /// lines about twice a second, and a last one when it's done.
    /// </summary>
    private void ReadProgress(Stream output)
    {
        try
        {
            using var reader = new StreamReader(output);
            while (reader.ReadLine() is { } line)
                if (line.StartsWith("frame=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(6).Trim(), out var n)) (FramesEncoded, _reported) = (n, true);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { } // the process was killed
    }

    protected override void OnFrame(byte[] bgra)
    {
        try
        {
            if (_nv12 is not null) Nv12Converter.Convert(bgra, Width, Height, _nv12);
            _process!.StandardInput!.Write(_nv12 ?? bgra);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException($"Encoder pipe failed: {ex.Message}. {_process?.StderrTail}", ex);
        }
        finally { Release(bgra); }
        _piped++;
    }

    /// <summary>Lets ffmpeg finish the file. The time limit is the caller's, who aborts when it has passed.</summary>
    protected override void OnComplete()
    {
        _process!.CloseInputAndWait(Timeout.InfiniteTimeSpan);
        _progress!.Join(2000); // for the final count
        if (!_reported) FramesEncoded = _piped;
        var tail = _process.StderrTail;
        if (_process.ExitCode != 0 && !AbortToken.IsCancellationRequested)
            throw new InvalidOperationException($"ffmpeg exited with code {_process.ExitCode}: {tail}");
        if (!string.IsNullOrWhiteSpace(tail)) log($"[{_name}] ffmpeg: {tail}");
    }

    public override void Abort()
    {
        _process?.Kill(); // first, as it ends a blocked write
        base.Abort();
    }

    protected override void OnCleanup() => _process?.Dispose();
}
