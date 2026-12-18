using System.Globalization;

namespace ScreenRecorder.Core.Overlay;

public readonly record struct MouseRow(double Time, string Event, string Button, double X, double Y);

/// <summary>Reads mouse.csv (columns located by header name, so extra/reordered columns are fine).</summary>
public static class MouseTrackReader
{
    public static List<MouseRow> Read(string path) => Parse(File.ReadLines(path));

    public static List<MouseRow> Parse(IEnumerable<string> lines)
    {
        using var e = lines.GetEnumerator();
        if (!e.MoveNext()) return [];
        var header = e.Current.Split(',');
        int Col(string name)
        {
            var i = Array.IndexOf(header, name);
            if (i < 0) throw new FormatException($"mouse.csv has no '{name}' column.");
            return i;
        }
        int ct = Col("time_s"), ce = Col("event"), cb = Col("button"), cx = Col("video_x"), cy = Col("video_y");
        var rows = new List<MouseRow>();
        while (e.MoveNext())
        {
            if (string.IsNullOrWhiteSpace(e.Current)) continue;
            var f = e.Current.Split(',');
            rows.Add(new MouseRow(
                double.Parse(f[ct], CultureInfo.InvariantCulture), f[ce], f[cb],
                double.Parse(f[cx], CultureInfo.InvariantCulture), double.Parse(f[cy], CultureInfo.InvariantCulture)));
        }
        rows.Sort((a, b) => a.Time.CompareTo(b.Time));
        return rows;
    }
}

/// <summary>Cursor position over time plus click events, built from mouse rows.</summary>
public sealed class CursorPath
{
    private readonly double[] _t;
    private readonly double[] _x;
    private readonly double[] _y;

    public IReadOnlyList<(double Time, string Button)> Clicks { get; }
    /// <summary>Intervals during which a button was held: (start, end, button).</summary>
    public IReadOnlyList<(double Start, double End, string Button)> Holds { get; }

    /// <summary>Gaps between samples longer than this are held rather than interpolated.</summary>
    public double MaxInterpolationGap { get; init; } = 0.25;

    public CursorPath(IReadOnlyList<MouseRow> rows)
    {
        var positioned = rows.Where(r => r.Event is "sample" or "move" or "down" or "up" or "wheel" or "hwheel").ToList();
        _t = positioned.Select(r => r.Time).ToArray();
        _x = positioned.Select(r => r.X).ToArray();
        _y = positioned.Select(r => r.Y).ToArray();
        Clicks = rows.Where(r => r.Event == "down").Select(r => (r.Time, r.Button)).ToList();

        var holds = new List<(double, double, string)>();
        var open = new Dictionary<string, double>();
        foreach (var r in rows)
        {
            if (r.Event == "down") open[r.Button] = r.Time;
            else if (r.Event == "up" && open.Remove(r.Button, out var start)) holds.Add((start, r.Time, r.Button));
        }
        foreach (var (b, start) in open) holds.Add((start, double.MaxValue, b));
        Holds = holds;
    }

    public bool IsEmpty => _t.Length == 0;

    public (double X, double Y) PositionAt(double time, bool interpolate = true)
    {
        if (_t.Length == 0) return (double.NaN, double.NaN);
        int i = Array.BinarySearch(_t, time);
        if (i >= 0)
        {
            while (i + 1 < _t.Length && _t[i + 1] == time) i++; // latest row at this instant
            return (_x[i], _y[i]);
        }
        i = ~i; // index of first sample after time
        if (i == 0) return (_x[0], _y[0]);
        if (i >= _t.Length) return (_x[^1], _y[^1]);
        int a = i - 1;
        double gap = _t[i] - _t[a];
        if (!interpolate || gap > MaxInterpolationGap || gap <= 0) return (_x[a], _y[a]);
        double f = (time - _t[a]) / gap;
        return (_x[a] + (_x[i] - _x[a]) * f, _y[a] + (_y[i] - _y[a]) * f);
    }
}
