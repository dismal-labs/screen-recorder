using System.Buffers;
using ScreenRecorder.Core.Audio;

namespace ScreenRecorder.Core.Layout;

/// <summary>
/// Draws a <see cref="LayoutPreset"/> from live pictures, in software: anti-aliased rounded shapes and
/// area-averaged scaling, so a 4K desktop stays readable in a small preview.
/// </summary>
public static class LayoutCompositor
{
    private static readonly Rgb Background = new(18, 20, 26), Panel = new(16, 18, 24), White = new(255, 255, 255);
    private static readonly Rgb Green = new(52, 211, 153), Amber = new(251, 191, 36), Red = new(248, 81, 73);

    /// <summary>Renders into <paramref name="canvas"/>. Missing sources are drawn as placeholders.</summary>
    public static void Render(LayoutPreset preset, BgraImage canvas, BgraImage? screen, BgraImage? camera, VoiceMeter voice)
    {
        screen ??= ScreenPlaceholder;
        camera ??= CameraPlaceholder;
        var plan = preset.Arrange(canvas.Width, canvas.Height, screen.Aspect);
        canvas.Fill(Background);
        if (plan.CameraBehindScreen)
        {
            DrawPicture(canvas, camera, plan.Camera);
            DrawPicture(canvas, screen, plan.Screen);
        }
        else
        {
            DrawPicture(canvas, screen, plan.Screen);
            if (plan.VoiceRing) DrawRing(canvas, plan.Camera, voice.Level);
            DrawPicture(canvas, camera, plan.Camera);
        }
        if (plan.Meter is { } m) DrawMeter(canvas, m, voice);
    }

    /// <summary>Green for normal speech, amber above -12 dBFS, red close to clipping.</summary>
    public static Rgb LevelColor(float level) => level >= DbLevel(-2) ? Red : level >= DbLevel(-12) ? Amber : Green;

    private static float DbLevel(double db) => (float)((db - VoiceMeter.FloorDb) / -VoiceMeter.FloorDb);

    // ───────────────────────── pictures ─────────────────────────

    private static void DrawPicture(BgraImage canvas, BgraImage src, PicturePlacement p)
    {
        double u = Math.Min(canvas.Width, canvas.Height);
        if (p.Framed) Shadow(canvas, p.Box, p.Radius, u * 0.02);
        DrawScaled(canvas, src, p.Box, p.Radius);
        if (p.Framed)
        {
            double t = Math.Max(1, u * 0.004);
            FillRounded(canvas, p.Box, p.Radius, White, 0.85, stroke: t);
        }
    }

    private static void DrawRing(BgraImage canvas, PicturePlacement cam, float level)
    {
        double d = cam.Box.Width, width = d * (0.015 + 0.11 * level);
        var color = LevelColor(level);
        FillRounded(canvas, Inflate(cam.Box, width * 1.5), cam.Radius + width * 1.5, color, 0.3);
        FillRounded(canvas, Inflate(cam.Box, width), cam.Radius + width, color, 0.95);
    }

    private static void DrawMeter(BgraImage canvas, Box box, VoiceMeter voice)
    {
        FillRounded(canvas, box, box.Height / 2, Panel, 0.72);
        double barW = Math.Max(2, box.Height * 0.09), pitch = barW * 1.9, inset = box.Height * 0.42;
        double maxH = box.Height * 0.68;
        int count = Math.Min((int)((box.Width - 2 * inset + pitch - barW) / pitch), VoiceMeter.HistoryLength);
        double x = box.X + (box.Width - (count * pitch - (pitch - barW))) / 2;
        var levels = voice.History[^Math.Max(0, count)..];
        for (int i = 0; i < count; i++, x += pitch)
        {
            double h = Math.Max(barW, maxH * levels[i]);
            FillRounded(canvas, new Box(x, box.Y + (box.Height - h) / 2, barW, h), barW / 2, LevelColor(levels[i]), levels[i] > 0 ? 1 : 0.5);
        }
    }

    // ───────────────────────── shapes ─────────────────────────

    private static Box Inflate(Box b, double by) => new(b.X - by, b.Y - by, b.Width + 2 * by, b.Height + 2 * by);

    /// <summary>Signed distance from a pixel centre to a rounded rectangle (negative inside).</summary>
    private static double Distance(int x, int y, in Box b, double r)
    {
        double qx = Math.Abs(x + 0.5 - (b.X + b.Width / 2)) - b.Width / 2 + r;
        double qy = Math.Abs(y + 0.5 - (b.Y + b.Height / 2)) - b.Height / 2 + r;
        return Math.Min(Math.Max(qx, qy), 0) + Math.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0)) - r;
    }

    private static (int X0, int Y0, int X1, int Y1) PixelBounds(BgraImage canvas, in Box b) =>
        (Math.Clamp((int)Math.Floor(b.X), 0, canvas.Width), Math.Clamp((int)Math.Floor(b.Y), 0, canvas.Height),
         Math.Clamp((int)Math.Ceiling(b.Right), 0, canvas.Width), Math.Clamp((int)Math.Ceiling(b.Bottom), 0, canvas.Height));

    /// <summary>Runs a row loop, on several threads when the shape is large enough to be worth it.</summary>
    private static void Rows(int y0, int y1, int width, Action<int> row)
    {
        if ((long)(y1 - y0) * width > 20_000) Parallel.For(y0, y1, row);
        else for (int y = y0; y < y1; y++) row(y);
    }

    private static void Blend(byte[] dst, int o, int r, int g, int b, double alpha)
    {
        int a = (int)(alpha * 256 + 0.5);
        if (a <= 0) return;
        dst[o] += (byte)((b - dst[o]) * a >> 8);
        dst[o + 1] += (byte)((g - dst[o + 1]) * a >> 8);
        dst[o + 2] += (byte)((r - dst[o + 2]) * a >> 8);
    }

    /// <summary>Fills a rounded rectangle, or only its inner edge when <paramref name="stroke"/> is set.</summary>
    private static void FillRounded(BgraImage canvas, Box box, double radius, Rgb c, double alpha, double stroke = 0)
    {
        var (x0, y0, x1, y1) = PixelBounds(canvas, box);
        Rows(y0, y1, x1 - x0, y =>
        {
            for (int x = x0; x < x1; x++)
            {
                double d = Distance(x, y, box, radius);
                double cover = Math.Clamp(0.5 - d, 0, 1);
                if (stroke > 0) cover = Math.Min(cover, Math.Clamp(d + stroke + 0.5, 0, 1));
                if (cover > 0) Blend(canvas.Pixels, (y * canvas.Width + x) * 4, c.R, c.G, c.B, cover * alpha);
            }
        });
    }

    private static void Shadow(BgraImage canvas, Box box, double radius, double size)
    {
        var shape = box with { Y = box.Y + size * 0.3 };
        var (x0, y0, x1, y1) = PixelBounds(canvas, Inflate(shape, size));
        Rows(y0, y1, x1 - x0, y =>
        {
            for (int x = x0; x < x1; x++)
            {
                double t = 1 - Math.Clamp(Distance(x, y, shape, radius) / size, 0, 1);
                if (t > 0) Blend(canvas.Pixels, (y * canvas.Width + x) * 4, 0, 0, 0, 0.45 * t * t);
            }
        });
    }

    // ───────────────────────── scaling ─────────────────────────

    /// <summary>Scales <paramref name="src"/> to cover <paramref name="box"/> (centre crop) and clips it to rounded corners.</summary>
    public static void DrawScaled(BgraImage canvas, BgraImage src, Box box, double radius)
    {
        var (x0, y0, x1, y1) = PixelBounds(canvas, box);
        if (x1 <= x0 || y1 <= y0) return;
        double scale = Math.Min(src.Width / box.Width, src.Height / box.Height); // source pixels per canvas pixel
        var ax = new Axis(x0, x1, box.X + box.Width / 2, src.Width, scale);
        var ay = new Axis(y0, y1, box.Y + box.Height / 2, src.Height, scale);
        int first = ax.Start[0], columns = ax.Start[^1] + ax.Taps - first;

        Parallel.For(y0, y1, () => ArrayPool<int>.Shared.Rent(columns * 3), (y, _, row) =>
        {
            // Vertical pass: weighted sum of the source rows, kept at 8.4 fixed point.
            var acc = row.AsSpan(0, columns * 3);
            acc.Clear();
            int vy = y - y0;
            for (int t = 0; t < ay.Taps; t++)
            {
                int w = ay.Weights[vy * ay.Taps + t];
                if (w == 0) continue;
                var line = src.Pixels.AsSpan(((ay.Start[vy] + t) * src.Width + first) * 4, columns * 4);
                for (int i = 0, s = 0; i < acc.Length; i += 3, s += 4)
                {
                    acc[i] += line[s] * w;
                    acc[i + 1] += line[s + 1] * w;
                    acc[i + 2] += line[s + 2] * w;
                }
            }
            for (int i = 0; i < acc.Length; i++) acc[i] >>= 8;

            // Horizontal pass, then clip to the shape.
            for (int x = x0; x < x1; x++)
            {
                double cover = Math.Clamp(0.5 - Distance(x, y, box, radius), 0, 1);
                if (cover <= 0) continue;
                int hx = x - x0, b = 1 << 15, g = 1 << 15, r = 1 << 15;
                int o = (ax.Start[hx] - first) * 3;
                for (int t = 0; t < ax.Taps; t++, o += 3)
                {
                    int w = ax.Weights[hx * ax.Taps + t];
                    b += acc[o] * w;
                    g += acc[o + 1] * w;
                    r += acc[o + 2] * w;
                }
                Blend(canvas.Pixels, (y * canvas.Width + x) * 4, r >> 16, g >> 16, b >> 16, cover);
            }
            return row;
        }, row => ArrayPool<int>.Shared.Return(row));
    }

    /// <summary>
    /// Resampling weights for one axis: the area each canvas pixel covers when shrinking, linear
    /// interpolation when enlarging. Weights of a pixel add up to 4096.
    /// </summary>
    private sealed class Axis
    {
        private const int One = 4096;
        public int Taps { get; }
        public int[] Start { get; }
        public int[] Weights { get; }

        public Axis(int from, int to, double boxCenter, int srcLength, double scale)
        {
            double half = Math.Max(scale, 1) / 2;
            Taps = Math.Min((int)Math.Ceiling(2 * half) + 1, srcLength);
            Start = new int[to - from];
            Weights = new int[(to - from) * Taps];
            for (int i = 0; i < Start.Length; i++)
            {
                double center = (from + i + 0.5 - boxCenter) * scale + srcLength / 2.0;
                double lo = center - half, hi = center + half;
                int start = Start[i] = Math.Clamp((int)Math.Floor(lo), 0, srcLength - Taps);
                // Cumulative rounding makes the weights add up exactly; pixels past an edge count to the edge pixel.
                int given = 0;
                for (int t = 0; t < Taps; t++)
                {
                    int sum = t == Taps - 1 ? One : (int)Math.Round(Math.Clamp((start + t + 1 - lo) / (hi - lo), 0, 1) * One);
                    Weights[i * Taps + t] = sum - given;
                    given = sum;
                }
            }
        }
    }

    // ───────────────────────── placeholders ─────────────────────────

    private static readonly BgraImage ScreenPlaceholder = Make(1280, 720, img =>
    {
        img.Fill(new(44, 50, 64));
        FillRounded(img, new Box(90, 80, 1100, 560), 14, new(62, 70, 88), 1);
        FillRounded(img, new Box(90, 80, 1100, 44), 14, new(80, 89, 110), 1);
        for (int i = 0; i < 8; i++)
            FillRounded(img, new Box(130, 170 + i * 54, 420 + i * 173 % 460, 16), 8, new(96, 106, 130), 1);
    });

    private static readonly BgraImage CameraPlaceholder = Make(1280, 720, img =>
    {
        img.Fill(new(58, 66, 92));
        Rgb person = new(140, 152, 186);
        FillRounded(img, new Box(525, 170, 230, 230), 115, person, 1);
        FillRounded(img, new Box(410, 450, 460, 500), 200, person, 1);
    });

    private static BgraImage Make(int w, int h, Action<BgraImage> draw)
    {
        var img = new BgraImage(w, h);
        draw(img);
        return img;
    }
}
