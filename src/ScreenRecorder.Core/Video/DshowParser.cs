using System.Globalization;
using System.Text.RegularExpressions;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Video;

public sealed record DshowDevice(string Name, string Kind, string? AlternativeName);

public sealed record DshowVideoMode(string Format, int Width, int Height, double MinFps, double MaxFps)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{Width}x{Height} @ {(MinFps == MaxFps ? $"{MaxFps:0.##}" : $"{MinFps:0.##}-{MaxFps:0.##}")} fps ({Format})");
}

/// <summary>Parses ffmpeg's DirectShow device and option listings (stderr of -list_devices / -list_options).</summary>
public static partial class DshowParser
{
    public static List<DshowDevice> ParseDevices(string stderr)
    {
        var list = new List<DshowDevice>();
        string section = "video";
        foreach (var raw in stderr.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Contains("DirectShow video devices", StringComparison.OrdinalIgnoreCase)) { section = "video"; continue; }
            if (line.Contains("DirectShow audio devices", StringComparison.OrdinalIgnoreCase)) { section = "audio"; continue; }

            var alt = AltRegex().Match(line);
            if (alt.Success)
            {
                if (list.Count > 0) list[^1] = list[^1] with { AlternativeName = alt.Groups[1].Value };
                continue;
            }

            var m = DeviceRegex().Match(line);
            if (!m.Success) continue;
            var kind = m.Groups[2].Success ? m.Groups[2].Value : section;
            if (kind == "none") continue;
            list.Add(new DshowDevice(m.Groups[1].Value, kind, null));
        }
        return list;
    }

    public static List<DshowVideoMode> ParseVideoModes(string stderr)
    {
        var modes = new List<DshowVideoMode>();
        foreach (var raw in stderr.Split('\n'))
        {
            var m = ModeRegex().Match(raw);
            if (!m.Success) continue;
            var fmt = m.Groups[1].Value;
            var w = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            var h = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            var minFps = double.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
            var maxFps = double.Parse(m.Groups[7].Value, CultureInfo.InvariantCulture);
            var mode = new DshowVideoMode(fmt, w, h, minFps, maxFps);
            if (!modes.Contains(mode)) modes.Add(mode);
        }
        return modes
            .OrderByDescending(x => x.Width * x.Height)
            .ThenByDescending(x => x.MaxFps)
            .ToList();
    }

    /// <summary>Picks the best mode for a requested size and rate (prefers raw formats over mjpeg at equal fit).</summary>
    public static DshowVideoMode? BestMode(IEnumerable<DshowVideoMode> modes, int width, int height, FrameRate rate)
        => modes
            .Where(m => m.Width == width && m.Height == height && m.MaxFps + 0.01 >= rate.Value && m.MinFps - 0.01 <= rate.Value)
            .OrderBy(m => m.Format.StartsWith("vcodec=mjpeg", StringComparison.Ordinal) ? 1 : 0)
            .FirstOrDefault()
           ?? modes.Where(m => m.Width == width && m.Height == height).OrderByDescending(m => m.MaxFps).FirstOrDefault();

    // [dshow @ 000001] "Integrated Camera" (video)      (ffmpeg >= 4.4)
    // [dshow @ 000001]  "Integrated Camera"             (older, sectioned)
    [GeneratedRegex(@"\]\s+""([^""]+)""(?:\s+\((video|audio|none)(?:,\s*(?:video|audio))?\))?\s*$")]
    private static partial Regex DeviceRegex();

    [GeneratedRegex(@"Alternative name\s+""([^""]+)""")]
    private static partial Regex AltRegex();

    // vcodec=mjpeg  min s=1280x720 fps=5 max s=1280x720 fps=30
    // pixel_format=yuyv422  min s=640x480 fps=30 max s=640x480 fps=30
    [GeneratedRegex(@"((?:vcodec|pixel_format)=\S+)\s+min s=(\d+)x(\d+) fps=([\d.]+)\s+max s=(\d+)x(\d+) fps=([\d.]+)")]
    private static partial Regex ModeRegex();
}
