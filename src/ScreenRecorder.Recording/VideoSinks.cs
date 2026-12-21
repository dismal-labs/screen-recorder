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

/// <summary>Pipes raw BGRA frames into an ffmpeg process (the optional ffmpeg presets).</summary>
public sealed class FfmpegFrameSink(string ffmpeg, RawVideoEncodeJob job, Action<string> log) : IVideoFrameSink
{
    private FfmpegProcess? _process;
    private Stream? _stdin;
    private string? _error;
    private Thread? _progress;
    private long _encoded;
    private readonly string _name = Path.GetFileName(job.OutputPath);

    public string Description => $"ffmpeg ({job.Preset.DisplayName})";
    public string? Error => _error;
    /// <summary>As reported by ffmpeg, which can be far behind what was piped into it.</summary>
    public long FramesEncoded => Interlocked.Read(ref _encoded);

    public void Start()
    {
        _process = new FfmpegProcess(ffmpeg, ["-progress", "pipe:1", .. FfmpegArgs.ForRawBgraEncode(job)], stdin: true, stdout: true);
        _stdin = _process.StandardInput;
        log($"[{_name}] {_process.CommandLine}");
        var output = _process.StandardOutput!;
        _progress = new Thread(() => ReadProgress(output)) { IsBackground = true, Name = $"ffmpeg progress {_name}" };
        _progress.Start();
    }

    /// <summary>ffmpeg writes blocks of key=value lines about twice a second, and a last one when it's done.</summary>
    private void ReadProgress(Stream output)
    {
        try
        {
            using var reader = new StreamReader(output);
            while (reader.ReadLine() is { } line)
                if (line.StartsWith("frame=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(6).Trim(), out var n)) Interlocked.Exchange(ref _encoded, n);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { } // the process was killed
    }

    public void WriteFrame(ReadOnlySpan<byte> bgra)
    {
        try { _stdin!.Write(bgra[..(job.Width * job.Height * 4)]); }
        catch (IOException ex)
        {
            _error = $"Encoder pipe failed: {ex.Message}. {_process?.StderrTail}";
            throw new InvalidOperationException(_error, ex);
        }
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
        _progress?.Join(2000); // for the final count
        var tail = _process.StderrTail;
        if (!string.IsNullOrWhiteSpace(tail)) log($"[{_name}] ffmpeg: {tail}");
        return ok;
    }

    public void Abort() => _process?.Kill();

    public void Dispose() => _process?.Dispose();
}
