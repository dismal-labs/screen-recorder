using ScreenRecorder.Core.Mouse;

namespace ScreenRecorder.Core.Session;

public static class CaptureGeometry
{
    /// <summary>Rounds dimensions down to even numbers (required by 4:2:0 encoders).</summary>
    public static (int Width, int Height) EvenSize(int width, int height)
        => (Math.Max(2, width & ~1), Math.Max(2, height & ~1));

    /// <summary>Intersects a region with a monitor's bounds and makes the size even. Returns null if they don't overlap.</summary>
    public static RectI? ClampRegionToMonitor(RectI region, RectI monitor)
    {
        int x1 = Math.Max(region.X, monitor.X), y1 = Math.Max(region.Y, monitor.Y);
        int x2 = Math.Min(region.Right, monitor.Right), y2 = Math.Min(region.Bottom, monitor.Bottom);
        if (x2 - x1 < 2 || y2 - y1 < 2) return null;
        var (w, h) = EvenSize(x2 - x1, y2 - y1);
        return new RectI(x1, y1, w, h);
    }

    public static string ClippedWarning(RectI region, RectI clipped) =>
        $"Region {region} was clipped to {clipped} (regions must lie on a single monitor; sizes must be even).";

    /// <summary>Picks the monitor with the largest overlap with <paramref name="region"/>.</summary>
    public static int BestMonitorIndex(RectI region, IReadOnlyList<RectI> monitors)
    {
        int best = -1;
        long bestArea = 0;
        for (int i = 0; i < monitors.Count; i++)
        {
            var m = monitors[i];
            long w = Math.Min(region.Right, m.Right) - Math.Max(region.X, m.X);
            long h = Math.Min(region.Bottom, m.Bottom) - Math.Max(region.Y, m.Y);
            if (w > 0 && h > 0 && w * h > bestArea) { bestArea = w * h; best = i; }
        }
        return best;
    }
}

public static class FileNames
{
    public static string Sanitize(string name, int maxLength = 48)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        var chars = name.Trim().Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray();
        var s = new string(chars).Replace(' ', '_');
        while (s.Contains("__", StringComparison.Ordinal)) s = s.Replace("__", "_", StringComparison.Ordinal);
        s = s.Trim('_', '.');
        if (s.Length > maxLength) s = s[..maxLength].TrimEnd('_', '.');
        return s.Length == 0 ? "untitled" : s;
    }

    /// <summary>
    /// Starts the name of every file of a take except session.json (which tools look for), so no two takes share one. DaVinci Resolve takes files of the
    /// same name and start timecode for the same media, whatever folder they are in, and would show an older take.
    /// At the front, because a number at the end of a still's name makes it part of an image sequence.
    /// </summary>
    public static string TakePrefix(DateTime local) => local.ToString("yyyyMMdd_HHmmss_", System.Globalization.CultureInfo.InvariantCulture);

    public static string SessionFolderName(DateTime local, string? project)
    {
        var stamp = local.ToString("yyyy-MM-dd_HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(project) ? stamp : $"{Sanitize(project)}_{stamp}";
    }
}
