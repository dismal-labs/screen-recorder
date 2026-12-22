using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Overlay;

public sealed class CursorOverlayOptions
{
    /// <summary>Cursor size multiplier (1.0 ≈ the standard Windows arrow at 100% display scaling).</summary>
    public double Scale { get; set; } = 1.0;
    public bool ShowClicks { get; set; } = true;
    /// <summary>Show a soft disc under the cursor while a button is held (drags).</summary>
    public bool ShowHeld { get; set; } = true;
    public double ClickDurationSeconds { get; set; } = 0.45;
    /// <summary>ARGB colours.</summary>
    public uint LeftClickColor { get; set; } = 0xFFFFB300;
    public uint RightClickColor { get; set; } = 0xFF2F8CFF;
    public uint OtherClickColor { get; set; } = 0xFF2ECC71;
    public bool Interpolate { get; set; } = true;
    /// <summary>Seconds between position keyframes of a Fusion composition (clicks and stops always get one).</summary>
    public double KeyframeSeconds { get; set; } = 1;
}

/// <summary>
/// Renders the cursor track as transparent BGRA frames (straight alpha), one per video frame, so the
/// result can be laid over the screen recording in an editor. Pure managed code: an anti-aliased
/// vector arrow sprite and click ripples, drawn only inside dirty rectangles for speed.
/// </summary>
public sealed class CursorOverlayRenderer
{
    // Classic arrow outline, tip (hotspot) at the origin, ~1x Windows size.
    internal static readonly (double X, double Y)[] Arrow =
    [
        (0, 0), (0, 17), (4.1, 13.1), (6.9, 19.6), (9.6, 18.4), (6.9, 12.1), (12.2, 12.1),
    ];

    private readonly int _width, _height;
    private readonly CursorPath _path;
    private readonly CursorOverlayOptions _o;
    private readonly byte[] _sprite;
    private readonly int _spriteW, _spriteH, _spritePad;
    private readonly List<(int X0, int Y0, int X1, int Y1)> _dirty = [];

    public int Width => _width;
    public int Height => _height;

    public CursorOverlayRenderer(int width, int height, CursorPath path, CursorOverlayOptions? options = null)
    {
        _width = width;
        _height = height;
        _path = path;
        _o = options ?? new CursorOverlayOptions();
        (_sprite, _spriteW, _spriteH, _spritePad) = BuildSprite(_o.Scale);
    }

    /// <summary>Renders the frame displayed at <paramref name="time"/> seconds into <paramref name="bgra"/> (Width*Height*4).</summary>
    public void RenderFrame(double time, Span<byte> bgra)
    {
        // Clear what we drew last time (the rest of the buffer is already transparent).
        foreach (var r in _dirty) ClearRect(bgra, r);
        _dirty.Clear();
        if (_path.IsEmpty) return;

        var (cx, cy) = _path.PositionAt(time, _o.Interpolate);
        double s = _o.Scale;

        if (_o.ShowHeld)
        {
            foreach (var h in _path.Holds)
            {
                if (time < h.Start || time >= h.End) continue;
                DrawDisc(bgra, cx, cy, 11 * s, WithAlpha(ColorFor(h.Button), 0.30));
                break;
            }
        }

        if (_o.ShowClicks)
        {
            double dur = _o.ClickDurationSeconds;
            foreach (var c in _path.Clicks)
            {
                double age = time - c.Time;
                if (age < 0 || age >= dur) continue;
                double p = age / dur;
                double eased = 1 - (1 - p) * (1 - p);
                var (clickX, clickY) = _path.PositionAt(c.Time, _o.Interpolate);
                DrawRing(bgra, clickX, clickY, (6 + 22 * eased) * s, Math.Max(1.5, 3.5 * s * (1 - 0.5 * p)),
                    WithAlpha(ColorFor(c.Button), 0.9 * (1 - p)));
            }
        }

        BlitSprite(bgra, (int)Math.Round(cx), (int)Math.Round(cy));
    }

    private uint ColorFor(string button) => button switch
    {
        "left" => _o.LeftClickColor,
        "right" => _o.RightClickColor,
        _ => _o.OtherClickColor,
    };

    private static uint WithAlpha(uint argb, double alpha) =>
        ((uint)Math.Clamp((int)Math.Round(((argb >> 24) & 0xFF) * alpha), 0, 255) << 24) | (argb & 0x00FFFFFF);

    // ───────────── sprite ─────────────

    private static (byte[] Sprite, int W, int H, int Pad) BuildSprite(double scale)
    {
        const int ss = 4; // 4x4 supersampling
        double outline = Math.Max(1.0, 1.1 * scale);
        int pad = (int)Math.Ceiling(outline) + 2;
        int w = (int)Math.Ceiling(12.2 * scale) + pad * 2 + 2;
        int h = (int)Math.Ceiling(19.6 * scale) + pad * 2 + 2;
        var poly = Arrow.Select(p => (p.X * scale, p.Y * scale)).ToArray();
        var sprite = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            double a = 0, white = 0;
            for (int sy = 0; sy < ss; sy++)
            for (int sx = 0; sx < ss; sx++)
            {
                double px = x - pad + (sx + 0.5) / ss, py = y - pad + (sy + 0.5) / ss;
                bool inside = PointInPolygon(poly, px, py);
                double d = DistanceToEdges(poly, px, py);
                if (inside || d < outline)
                {
                    a++;
                    if (inside && d >= outline) white++;
                }
            }
            if (a == 0) continue;
            int o = (y * w + x) * 4;
            byte c = (byte)Math.Round(255 * white / a); // straight colour: fraction of covered area that's white
            sprite[o] = sprite[o + 1] = sprite[o + 2] = c;
            sprite[o + 3] = (byte)Math.Round(255 * a / (ss * ss));
        }
        return (sprite, w, h, pad);
    }

    private static bool PointInPolygon((double X, double Y)[] p, double x, double y)
    {
        bool inside = false;
        for (int i = 0, j = p.Length - 1; i < p.Length; j = i++)
        {
            if ((p[i].Y > y) != (p[j].Y > y) &&
                x < (p[j].X - p[i].X) * (y - p[i].Y) / (p[j].Y - p[i].Y) + p[i].X)
                inside = !inside;
        }
        return inside;
    }

    private static double DistanceToEdges((double X, double Y)[] p, double x, double y)
    {
        double best = double.MaxValue;
        for (int i = 0, j = p.Length - 1; i < p.Length; j = i++)
        {
            double ax = p[j].X, ay = p[j].Y, bx = p[i].X, by = p[i].Y;
            double dx = bx - ax, dy = by - ay;
            double t = Math.Clamp(((x - ax) * dx + (y - ay) * dy) / (dx * dx + dy * dy), 0, 1);
            double ex = ax + t * dx - x, ey = ay + t * dy - y;
            best = Math.Min(best, Math.Sqrt(ex * ex + ey * ey));
        }
        return best;
    }

    // ───────────── drawing ─────────────

    private bool Clip(ref int x0, ref int y0, ref int x1, ref int y1)
    {
        x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
        x1 = Math.Min(_width, x1); y1 = Math.Min(_height, y1);
        return x0 < x1 && y0 < y1;
    }

    private void ClearRect(Span<byte> bgra, (int X0, int Y0, int X1, int Y1) r)
    {
        for (int y = r.Y0; y < r.Y1; y++)
            bgra.Slice((y * _width + r.X0) * 4, (r.X1 - r.X0) * 4).Clear();
    }

    private void BlitSprite(Span<byte> dst, int hotX, int hotY)
    {
        int x0 = hotX - _spritePad, y0 = hotY - _spritePad, x1 = x0 + _spriteW, y1 = y0 + _spriteH;
        int cx0 = x0, cy0 = y0, cx1 = x1, cy1 = y1;
        if (!Clip(ref cx0, ref cy0, ref cx1, ref cy1)) return;
        _dirty.Add((cx0, cy0, cx1, cy1));
        for (int y = cy0; y < cy1; y++)
        for (int x = cx0; x < cx1; x++)
        {
            int so = ((y - y0) * _spriteW + (x - x0)) * 4;
            byte sa = _sprite[so + 3];
            if (sa == 0) continue;
            Over(dst, (y * _width + x) * 4, _sprite[so + 2], _sprite[so + 1], _sprite[so], sa / 255.0);
        }
    }

    private void DrawRing(Span<byte> dst, double cx, double cy, double radius, double thickness, uint argb)
    {
        double half = thickness / 2;
        int ext = (int)Math.Ceiling(radius + half + 1);
        DrawRadial(dst, cx, cy, ext, argb, d => Math.Clamp(half + 0.5 - Math.Abs(d - radius), 0, 1));
    }

    private void DrawDisc(Span<byte> dst, double cx, double cy, double radius, uint argb)
    {
        int ext = (int)Math.Ceiling(radius + 1);
        DrawRadial(dst, cx, cy, ext, argb, d => Math.Clamp(radius + 0.5 - d, 0, 1));
    }

    private void DrawRadial(Span<byte> dst, double cx, double cy, int ext, uint argb, Func<double, double> coverage)
    {
        double alpha = ((argb >> 24) & 0xFF) / 255.0;
        if (alpha <= 0 || double.IsNaN(cx)) return;
        byte r = (byte)(argb >> 16), g = (byte)(argb >> 8), b = (byte)argb;
        int x0 = (int)Math.Floor(cx) - ext, y0 = (int)Math.Floor(cy) - ext, x1 = (int)Math.Ceiling(cx) + ext + 1, y1 = (int)Math.Ceiling(cy) + ext + 1;
        if (!Clip(ref x0, ref y0, ref x1, ref y1)) return;
        _dirty.Add((x0, y0, x1, y1));
        for (int y = y0; y < y1; y++)
        for (int x = x0; x < x1; x++)
        {
            double dx = x + 0.5 - cx, dy = y + 0.5 - cy;
            double c = coverage(Math.Sqrt(dx * dx + dy * dy));
            if (c > 0) Over(dst, (y * _width + x) * 4, r, g, b, c * alpha);
        }
    }

    /// <summary>Straight-alpha "source over destination" on a BGRA pixel.</summary>
    private static void Over(Span<byte> d, int o, byte r, byte g, byte b, double sa)
    {
        double da = d[o + 3] / 255.0;
        double oa = sa + da * (1 - sa);
        if (oa <= 0) return;
        double k = da * (1 - sa);
        d[o] = (byte)Math.Round((b * sa + d[o] * k) / oa);
        d[o + 1] = (byte)Math.Round((g * sa + d[o + 1] * k) / oa);
        d[o + 2] = (byte)Math.Round((r * sa + d[o + 2] * k) / oa);
        d[o + 3] = (byte)Math.Round(oa * 255);
    }

    /// <summary>Time (s) at which frame <paramref name="index"/> is displayed.</summary>
    public static double FrameTime(long index, FrameRate rate) => (double)index * rate.Denominator / rate.Numerator;
}
