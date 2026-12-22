using System.Globalization;
using System.Text;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Overlay;

/// <summary>A spline keyframe. Slopes are in value per frame, on the way in and on the way out.</summary>
public readonly record struct SplineKey(long Frame, double Value, double SlopeIn = 0, double SlopeOut = 0);

/// <summary>
/// Writes the cursor as a native Fusion composition: a polygon arrow whose Center is animated with ordinary keyframes,
/// plus a ring per mouse button for the clicks. Everything can be edited in DaVinci Resolve's Fusion page.
///
/// Shapes are drawn on small square canvases with the hotspot in the middle, and merged at the cursor position: Merge
/// scales its foreground around the middle, so changing "Size" keeps the tip in place.
/// </summary>
public static class FusionCursorWriter
{
    public const string FileName = "cursor.comp";

    // The shapes are drawn at twice their size, so the cursor can be enlarged to 200% without getting soft.
    private const int PixelsPerUnit = 2;
    private const int ArrowCanvas = 48, RingCanvas = 72; // in cursor units (1 = a pixel at 100% display scaling)
    private const double RingStart = 6, RingEnd = 28, RingThickness = 3.5, RingOpacity = 0.9;
    private const double RestSeconds = 0.15, RestPixels = 1;

    /// <summary>
    /// Frames that get a position keyframe: one per <paramref name="interval"/> seconds, plus every press and release
    /// and every place where the cursor comes to rest or sets off. Without those it would drift past click targets.
    /// </summary>
    public static IReadOnlyList<long> KeyFrames(CursorPath path, FrameRate rate, long frames, double interval)
    {
        if (!(interval > 0)) throw new ArgumentOutOfRangeException(nameof(interval), "The keyframe interval must be above 0 seconds.");
        long last = Math.Max(0, frames - 1);
        var keys = new SortedSet<long> { 0, last };
        for (long i = 1; i * interval * rate.Value < last; i++) keys.Add((long)Math.Round(i * interval * rate.Value));
        foreach (var c in path.Clicks) Add(FrameAt(c.Time, rate));
        foreach (var h in path.Holds.Where(h => h.End < double.MaxValue)) Add(FrameAt(h.End, rate));

        long minimum = Math.Max(2, (long)Math.Round(RestSeconds * rate.Value));
        for (long start = 0; start < last;)
        {
            var (x, y) = At(start);
            long end = start;
            while (end < last && At(end + 1) is var p && Math.Abs(p.X - x) <= RestPixels && Math.Abs(p.Y - y) <= RestPixels) end++;
            if (end - start >= minimum) { keys.Add(start); keys.Add(end); }
            start = Math.Max(end, start + 1);
        }
        return keys.ToList();

        void Add(long f) { if (f >= 0 && f <= last) keys.Add(f); }
        (double X, double Y) At(long f) => path.PositionAt(CursorOverlayRenderer.FrameTime(f, rate));
    }

    /// <summary>Smooth curve through the points that never overshoots them (monotone cubic), so a resting cursor stays put.</summary>
    public static IReadOnlyList<SplineKey> Smooth(IReadOnlyList<long> frames, IReadOnlyList<double> values)
    {
        var keys = new SplineKey[frames.Count];
        for (int i = 0; i < keys.Length; i++)
        {
            double before = i > 0 ? Secant(i - 1) : 0, after = i < keys.Length - 1 ? Secant(i) : 0;
            double slope;
            if (i == 0) slope = after;
            else if (i == keys.Length - 1) slope = before;
            else if (before * after <= 0) slope = 0;
            else
            {
                double h0 = frames[i] - frames[i - 1], h1 = frames[i + 1] - frames[i];
                double w0 = 2 * h1 + h0, w1 = h1 + 2 * h0;
                slope = (w0 + w1) / (w0 / before + w1 / after);
            }
            keys[i] = new SplineKey(frames[i], values[i], slope, slope);
        }
        return keys;

        double Secant(int i) => (values[i + 1] - values[i]) / (frames[i + 1] - frames[i]);
    }

    public static string Build(OverlaySource src, CursorPath path, CursorOverlayOptions options)
    {
        if (path.IsEmpty) throw new InvalidOperationException("The mouse track has no positions.");
        var o = src.Resolve(options);
        double size = o.Scale / PixelsPerUnit;
        var frames = KeyFrames(path, src.Rate, src.Frames, o.KeyframeSeconds);
        var positions = frames.Select(f => Position(f)).ToList();

        var tools = new StringBuilder();
        Background("Canvas", src.Width, src.Height, 0, null, (0, 0));
        string below = "Canvas";
        int row = 0;
        if (o.ShowClicks)
        {
            foreach (var group in path.Clicks.GroupBy(c => c.Button is "left" or "right" ? c.Button : "other").OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var color = group.Key switch { "left" => o.LeftClickColor, "right" => o.RightClickColor, _ => o.OtherClickColor };
                if (Ring(char.ToUpperInvariant(group.Key[0]) + group.Key[1..] + "Click", color, group.Select(c => FrameAt(c.Time, src.Rate)), ++row))
                    below = char.ToUpperInvariant(group.Key[0]) + group.Key[1..] + "Click";
            }
        }

        int arrow = ArrowCanvas * PixelsPerUnit, x = 110 * (row + 1);
        Polygon("ArrowOutlineShape", 2.2 / ArrowCanvas, (x - 110, 165));
        Background("ArrowOutline", arrow, arrow, 0xFF000000, "ArrowOutlineShape", (x - 110, 132));
        Polygon("ArrowShape", 0, (x, 165));
        Background("ArrowFill", arrow, arrow, 0xFFFFFFFF, "ArrowShape", (x, 132));
        Merge("Arrow", "ArrowOutline", "ArrowFill", "", (x, 66));
        Merge("Cursor", below, "Arrow", $"Center = {From("CursorPosition")}, Size = {Value(size)}, ", (x, 0));
        Path("CursorPosition", Smooth(frames, positions.Select(p => p.X).ToList()), Smooth(frames, positions.Select(p => p.Y).ToList()));
        tools.Append($"\t\tMediaOut1 = MediaOut {{ Inputs = {{ Index = Input {{ Value = \"0\", }}, Input = {From("Cursor", "Output")}, }}, ViewInfo = OperatorInfo {{ Pos = {{ {x + 110}, 0 }} }}, }},\n");

        long last = Math.Max(0, src.Frames - 1);
        return $$"""
            Composition {
            	CurrentTime = 0,
            	RenderRange = { 0, {{last}} },
            	GlobalRange = { 0, {{last}} },
            	HiQ = true,
            	Version = "DaVinci Resolve Fusion",
            	Prefs = { Comp = { FrameFormat = { Width = {{src.Width}}, Height = {{src.Height}}, Rate = {{N(src.Rate.Value)}}, }, }, },
            	Tools = ordered() {
            {{tools}}	},
            }

            """.ReplaceLineEndings("\n");

        // Normalised like every Fusion position: 0..1, origin bottom left.
        (double X, double Y) Position(long frame)
        {
            var (px, py) = path.PositionAt(CursorOverlayRenderer.FrameTime(frame, src.Rate));
            return (px / src.Width, 1 - py / src.Height);
        }

        void Tool(string name, string type, string inputs, (int X, int Y) pos) =>
            tools.Append($"\t\t{name} = {type} {{ NameSet = true, Inputs = {{ {inputs}}}, ViewInfo = OperatorInfo {{ Pos = {{ {pos.X}, {pos.Y} }} }}, }},\n");

        void Background(string name, int w, int h, uint argb, string? mask, (int, int) pos) => Tool(name, "Background",
            (mask is null ? "" : $"EffectMask = {From(mask, "Mask")}, ") +
            $"GlobalOut = {Value(Math.Max(0, src.Frames - 1))}, Width = {Value(w)}, Height = {Value(h)}, UseFrameFormatSettings = {Value(0)}, " +
            $"TopLeftRed = {Channel(argb, 16)}, TopLeftGreen = {Channel(argb, 8)}, TopLeftBlue = {Channel(argb, 0)}, TopLeftAlpha = {Channel(argb, 24)}, ", pos);

        void Merge(string name, string background, string foreground, string extra, (int, int) pos) => Tool(name, "Merge",
            $"Background = {From(background, "Output")}, Foreground = {From(foreground, "Output")}, {extra}PerformDepthMerge = {Value(0)}, ", pos);

        string Mask(int canvas, double border) =>
            $"Filter = Input {{ Value = FuID {{ \"Fast Gaussian\" }}, }}, BorderWidth = {Value(border)}, MaskWidth = {Value(canvas)}, MaskHeight = {Value(canvas)}, " +
            $"PixelAspect = Input {{ Value = {{ 1, 1 }}, }}, UseFrameFormatSettings = {Value(0)}, ClippingMode = Input {{ Value = FuID {{ \"None\" }}, }}, ";

        void Polygon(string name, double border, (int, int) pos)
        {
            // Points are relative to the middle of the canvas, where the hotspot is, with y pointing up.
            var points = string.Concat(CursorOverlayRenderer.Arrow.Select(p => $"{{ Linear = true, X = {N(p.X / ArrowCanvas)}, Y = {N(-p.Y / ArrowCanvas)} }}, "));
            Tool(name, "PolylineMask", Mask(arrow, border) + $"Polyline = Input {{ Value = Polyline {{ Closed = true, Points = {{ {points}}}, }}, }}, ", pos);
        }

        void Spline(string name, IReadOnlyList<SplineKey> keys)
        {
            tools.Append($"\t\t{name} = BezierSpline {{ SplineColor = {{ Red = 225, Green = 180, Blue = 40 }}, NameSet = true, KeyFrames = {{\n");
            for (int i = 0; i < keys.Count; i++)
            {
                var k = keys[i];
                tools.Append($"\t\t\t[{k.Frame}] = {{ {N(k.Value)}");
                // Handles a third of the way to the neighbour keep time linear, which makes this exactly the cubic described by the slopes.
                if (i > 0) tools.Append(Handle("LH", k, (keys[i - 1].Frame - k.Frame) / 3.0, k.SlopeIn));
                if (i < keys.Count - 1) tools.Append(Handle("RH", k, (keys[i + 1].Frame - k.Frame) / 3.0, k.SlopeOut));
                tools.Append(" },\n");
            }
            tools.Append("\t\t}, },\n");
        }

        void Path(string name, IReadOnlyList<SplineKey> xs, IReadOnlyList<SplineKey> ys)
        {
            tools.Append($"\t\t{name} = XYPath {{ ShowKeyPoints = false, DrawMode = \"ModifyOnly\", NameSet = true, Inputs = {{ X = {From(name + "X")}, Y = {From(name + "Y")}, }}, }},\n");
            Spline(name + "X", xs);
            Spline(name + "Y", ys);
        }

        // One ring that every click of a button reuses: it is invisible while it travels to the next click.
        bool Ring(string name, uint color, IEnumerable<long> clicks, int column)
        {
            var starts = clicks.Where(f => f < src.Frames - 1).Distinct().Order().ToList();
            long duration = Math.Max(2, (long)Math.Round(o.ClickDurationSeconds * src.Rate.Value));
            List<SplineKey> opacity = [], diameter = [], xs = [], ys = [];
            for (int i = 0; i < starts.Count; i++)
            {
                long start = starts[i], end = Math.Min(start + duration, i + 1 < starts.Count ? starts[i + 1] - 1 : long.MaxValue);
                if (end <= start) continue; // clicks on neighbouring frames: only the last is visible
                if (start > 0 && (opacity.Count == 0 || opacity[^1].Frame < start - 1)) opacity.Add(new(start - 1, 0));
                double fade = -RingOpacity / (end - start), grow = 2 * (RingEnd - RingStart) / RingCanvas;
                opacity.Add(new(start, RingOpacity, 0, fade));
                opacity.Add(new(end, 0, fade));
                diameter.Add(new(start, 2 * RingStart / RingCanvas, 0, 2 * grow / (end - start))); // fast at first, then slowing down
                diameter.Add(new(end, 2 * RingEnd / RingCanvas));
                var (px, py) = Position(start);
                xs.AddRange([new(start, px), new(end, px)]);
                ys.AddRange([new(start, py), new(end, py)]);
            }
            if (opacity.Count == 0) return false;

            int canvas = RingCanvas * PixelsPerUnit, left = 110 * column;
            Tool(name + "Shape", "EllipseMask", Mask(canvas, RingThickness / RingCanvas) +
                $"Solid = {Value(0)}, Width = {From(name + "Diameter")}, Height = {From(name + "Diameter")}, ", (left, -132));
            Background(name + "Color", canvas, canvas, color, name + "Shape", (left, -66));
            Merge(name, below, name + "Color", $"Center = {From(name + "Position")}, Size = {Value(size)}, Blend = {From(name + "Opacity")}, ", (left, 0));
            Path(name + "Position", xs, ys);
            Spline(name + "Diameter", diameter);
            Spline(name + "Opacity", opacity);
            return true;
        }
    }

    /// <summary>First frame shown at or after <paramref name="time"/>.</summary>
    private static long FrameAt(double time, FrameRate rate) => Math.Max(0, (long)Math.Ceiling(time * rate.Value - 1e-6));

    private static string N(double v) => v.ToString("0.########", CultureInfo.InvariantCulture);
    private static string Value(double v) => $"Input {{ Value = {N(v)}, }}";
    private static string From(string tool, string output = "Value") => $"Input {{ SourceOp = \"{tool}\", Source = \"{output}\", }}";
    private static string Channel(uint argb, int shift) => Value((argb >> shift & 0xFF) / 255.0);
    private static string Handle(string side, SplineKey k, double dt, double slope) => $", {side} = {{ {N(k.Frame + dt)}, {N(k.Value + slope * dt)} }}";
}
