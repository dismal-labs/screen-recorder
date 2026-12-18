using System.Globalization;
using System.Text;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Video;

public sealed record RawVideoEncodeJob(
    int Width,
    int Height,
    FrameRate Rate,
    EncoderPreset Preset,
    Timecode StartTimecode,
    DateTime CreationUtc,
    string Title,
    string OutputPath,
    string? ExtraArgs = null);

public static class FfmpegArgs
{
    /// <summary>
    /// Arguments for an ffmpeg process that reads raw BGRA frames from stdin at a constant frame rate
    /// and encodes them, embedding the start timecode (tmcd track for MOV).
    /// </summary>
    public static List<string> ForRawBgraEncode(RawVideoEncodeJob job)
    {
        int gop = Math.Max(1, (int)Math.Round(job.Rate.Value));
        var args = new List<string>
        {
            "-hide_banner", "-nostats", "-loglevel", "warning", "-y",
            "-f", "rawvideo", "-pix_fmt", "bgra",
            "-video_size", $"{job.Width}x{job.Height}",
            "-framerate", job.Rate.ToFfmpeg(),
            "-i", "pipe:0",
        };

        if (job.Preset.Yuv)
        {
            // Screen pixels are full-range sRGB; encode as BT.709 limited range and tag it so editors
            // don't shift colours (ffmpeg's default would be BT.601).
            args.AddRange(["-vf", "scale=out_color_matrix=bt709:out_range=tv:flags=lanczos+accurate_rnd+full_chroma_int"]);
            args.AddRange(["-color_range", "tv", "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709"]);
        }

        args.AddRange(job.Preset.Args.Select(a => a.Replace("{gop}", gop.ToString(CultureInfo.InvariantCulture))));

        if (!string.IsNullOrWhiteSpace(job.ExtraArgs))
            args.AddRange(SplitCommandLine(job.ExtraArgs));

        args.AddRange(["-r", job.Rate.ToFfmpeg()]);
        args.AddRange(["-timecode", job.StartTimecode.ToString()]);
        args.AddRange(["-metadata", $"creation_time={job.CreationUtc:yyyy-MM-ddTHH:mm:ss.ffffffZ}"]);
        args.AddRange(["-metadata", $"title={job.Title}"]);
        if (job.Preset.Container == "mov")
            args.AddRange(["-movflags", "+write_colr"]);
        args.Add(job.OutputPath);
        return args;
    }

    /// <summary>Arguments for reading a DirectShow camera and emitting raw BGRA frames of a fixed size on stdout.</summary>
    public static List<string> ForDshowCameraToRaw(string deviceName, int width, int height, FrameRate? requestRate,
        bool requestSize, string? pixelFormatOrCodec = null)
    {
        var args = new List<string> { "-hide_banner", "-nostats", "-loglevel", "error", "-f", "dshow", "-rtbufsize", "512M" };
        if (requestSize) args.AddRange(["-video_size", $"{width}x{height}"]);
        if (requestRate is { } r) args.AddRange(["-framerate", r.ToFfmpeg()]);
        if (!string.IsNullOrEmpty(pixelFormatOrCodec))
        {
            if (pixelFormatOrCodec.StartsWith("vcodec=", StringComparison.Ordinal))
                args.AddRange(["-vcodec", pixelFormatOrCodec["vcodec=".Length..]]);
            else if (pixelFormatOrCodec.StartsWith("pixel_format=", StringComparison.Ordinal))
                args.AddRange(["-pixel_format", pixelFormatOrCodec["pixel_format=".Length..]]);
        }
        args.AddRange(["-i", $"video={deviceName}"]);
        args.AddRange(["-vf", $"scale={width}:{height}:force_original_aspect_ratio=decrease,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2"]);
        args.AddRange(["-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1"]);
        return args;
    }

    /// <summary>Joins arguments into a Windows command line using the MSVCRT quoting rules.</summary>
    public static string ToCommandLine(IEnumerable<string> args) => string.Join(' ', args.Select(Quote));

    public static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"', '\n']) < 0) return arg;
        var sb = new StringBuilder("\"");
        int backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') { sb.Append('\\', backslashes * 2 + 1); sb.Append('"'); }
            else { sb.Append('\\', backslashes); sb.Append(c); }
            backslashes = 0;
        }
        sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>Splits a user-entered argument string (supports double quotes).</summary>
    public static List<string> SplitCommandLine(string text)
    {
        var result = new List<string>();
        var cur = new StringBuilder();
        bool inQuotes = false, any = false;
        foreach (var c in text)
        {
            if (c == '"') { inQuotes = !inQuotes; any = true; continue; }
            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (any || cur.Length > 0) { result.Add(cur.ToString()); cur.Clear(); any = false; }
                continue;
            }
            cur.Append(c);
        }
        if (any || cur.Length > 0) result.Add(cur.ToString());
        return result;
    }
}
