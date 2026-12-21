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
    string? ExtraArgs = null,
    // False when encoding a finished recording: quality then goes before speed.
    bool Live = true);

public static class FfmpegArgs
{
    /// <summary>
    /// p5 up to 4K30 and when not live. Above that p1: at 4K60 an RTX 4090 managed 72 fps with p5 (46 while recording), 98 with p4 and
    /// 184 with p1. The quality target (-cq) stays the same, so the faster preset mostly costs file size.
    /// </summary>
    private static string NvencPreset(RawVideoEncodeJob job) => job.Live && RawVideoFormat.NeededFor(job.Width, job.Height, job.Rate.Value) ? "p1" : "p5";

    /// <summary>
    /// Whether frames are converted to NV12 (<see cref="Nv12Converter"/>) before they're piped to ffmpeg. For 8-bit 4:2:0
    /// presets that is what the encoder needs anyway, at under half the data; ffmpeg's own BGRA conversion can't keep up
    /// with 4K60. Extra arguments that choose a filter or pixel format get the full-colour BGRA frames.
    /// </summary>
    public static bool PipesNv12(RawVideoEncodeJob job)
    {
        var args = job.Preset.Args;
        int i = args.ToList().IndexOf("-pix_fmt");
        return job.Preset.Yuv && i >= 0 && args[i + 1] is ("yuv420p" or "nv12")
            && job.Width % 2 == 0 && job.Height % 2 == 0
            && !SplitCommandLine(job.ExtraArgs ?? "").Any(a =>
                a.StartsWith("-pix_fmt", StringComparison.Ordinal) || a.StartsWith("-vf", StringComparison.Ordinal) || a.StartsWith("-filter", StringComparison.Ordinal));
    }

    /// <summary>
    /// Arguments for an ffmpeg process that reads raw frames (BGRA, or NV12 when <see cref="PipesNv12"/>) from stdin at a
    /// constant frame rate and encodes them, embedding the start timecode (tmcd track for MOV).
    /// </summary>
    public static List<string> ForRawEncode(RawVideoEncodeJob job)
    {
        string[] bt709 = ["-color_range", "tv", "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709"];
        bool nv12 = PipesNv12(job);
        int gop = Math.Max(1, (int)Math.Round(job.Rate.Value));
        var args = new List<string>
        {
            "-hide_banner", "-nostats", "-loglevel", "warning", "-y",
            "-f", "rawvideo", "-pix_fmt", nv12 ? "nv12" : "bgra",
            "-video_size", $"{job.Width}x{job.Height}",
            "-framerate", job.Rate.ToFfmpeg(),
        };
        if (nv12) args.AddRange(bt709); // already converted: tag the input too, so ffmpeg doesn't convert it again
        args.AddRange(["-i", "pipe:0"]);

        if (job.Preset.Yuv)
        {
            // Screen pixels are full-range sRGB; encode as BT.709 limited range and tag it so editors
            // don't shift colours (ffmpeg's default would be BT.601).
            if (!nv12) args.AddRange(["-vf", "scale=out_color_matrix=bt709:out_range=tv:flags=lanczos+accurate_rnd+full_chroma_int"]);
            args.AddRange(bt709);
        }

        args.AddRange(job.Preset.Args.Select(a => nv12 && a == "yuv420p" ? "nv12"
            : a.Replace("{gop}", gop.ToString(CultureInfo.InvariantCulture)).Replace("{nvenc}", NvencPreset(job))));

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

    /// <summary>Arguments for reading a V4L2 camera in a given mode and emitting raw BGRA frames of a fixed size on stdout.</summary>
    public static List<string> ForV4l2CameraToRaw(string device, CameraMode? mode, int width, int height)
    {
        var args = new List<string> { "-hide_banner", "-nostats", "-loglevel", "error", "-fflags", "nobuffer", "-f", "v4l2" };
        if (mode is not null)
        {
            if (V4l2InputFormat(mode.Subtype) is { } f) args.AddRange(["-input_format", f]);
            args.AddRange(["-video_size", $"{mode.Width}x{mode.Height}", "-framerate", $"{mode.FpsNumerator}/{mode.FpsDenominator}"]);
        }
        args.AddRange(["-i", device]);
        if (mode is null || mode.Width != width || mode.Height != height)
            args.AddRange(["-vf", $"scale={width}:{height}:force_original_aspect_ratio=decrease,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2"]);
        args.AddRange(["-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1"]);
        return args;
    }

    /// <summary>ffmpeg's name for a V4L2 FourCC, or null to let ffmpeg choose.</summary>
    private static string? V4l2InputFormat(string fourcc) => fourcc.ToUpperInvariant() switch
    {
        "MJPG" or "JPEG" => "mjpeg",
        "H264" => "h264",
        "HEVC" => "hevc",
        "YUYV" => "yuyv422",
        "UYVY" => "uyvy422",
        "NV12" => "nv12",
        "YU12" => "yuv420p",
        "RGB3" => "rgb24",
        "BGR3" => "bgr24",
        "GREY" => "gray",
        _ => null,
    };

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
