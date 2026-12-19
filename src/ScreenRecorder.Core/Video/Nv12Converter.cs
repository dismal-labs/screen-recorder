namespace ScreenRecorder.Core.Video;

/// <summary>
/// BGRA (full-range sRGB, as captured from the desktop) → NV12 (Y plane + interleaved CbCr at half
/// resolution) using BT.709 coefficients and limited ("TV", 16–235 / 16–240) range — the same
/// conversion and tagging the ffmpeg presets use. Chroma is the average of each 2x2 block.
/// Integer fixed-point; rows are processed in parallel bands.
/// </summary>
public static unsafe class Nv12Converter
{
    private const double CoefR = 0.2126, CoefB = 0.0722, CoefG = 1 - CoefR - CoefB;

    // 16.16 fixed point
    private static readonly int YR = Fix(CoefR * 219 / 255), YG = Fix(CoefG * 219 / 255), YB = Fix(CoefB * 219 / 255);
    private static readonly int UR = Fix(-CoefR / (2 * (1 - CoefB)) * 224 / 255), UB = Fix(0.5 * 224 / 255), UG = -(UR + UB);
    private static readonly int VR = Fix(0.5 * 224 / 255), VB = Fix(-CoefB / (2 * (1 - CoefR)) * 224 / 255), VG = -(VR + VB);

    private static int Fix(double v) => (int)Math.Round(v * 65536);

    /// <summary>Bytes needed for a tightly packed NV12 frame (Y: w*h, CbCr: w*h/2 for even sizes).</summary>
    public static int BufferSize(int width, int height) => width * height + ((width + 1) / 2) * 2 * ((height + 1) / 2);

    /// <summary>Reference (floating point, rounded) BT.709 limited-range conversion of one colour.</summary>
    public static (byte Y, byte Cb, byte Cr) Reference(byte r, byte g, byte b)
    {
        double y = CoefR * r + CoefG * g + CoefB * b;
        return (Clamp(16 + y * 219 / 255), Clamp(128 + (b - y) / (2 * (1 - CoefB)) * 224 / 255), Clamp(128 + (r - y) / (2 * (1 - CoefR)) * 224 / 255));

        static byte Clamp(double v) => (byte)Math.Clamp(Math.Round(v, MidpointRounding.AwayFromZero), 0, 255);
    }

    /// <summary>Converts into a tightly packed NV12 buffer (Y stride = width, CbCr plane right after Y).</summary>
    public static void Convert(ReadOnlySpan<byte> bgra, int width, int height, Span<byte> nv12)
    {
        if (bgra.Length < width * height * 4) throw new ArgumentException("Source too small.", nameof(bgra));
        if (nv12.Length < BufferSize(width, height)) throw new ArgumentException("Destination too small.", nameof(nv12));
        fixed (byte* s = bgra)
        fixed (byte* d = nv12)
            Convert(s, width * 4, width, height, d, width, d + width * height, ((width + 1) / 2) * 2);
    }

    /// <summary>
    /// Converts with explicit strides (e.g. into a locked Media Foundation 2D buffer whose pitch is larger
    /// than the width). Rows are split into bands processed in parallel.
    /// </summary>
    public static void Convert(byte* src, int srcStride, int width, int height, byte* dstY, int yStride, byte* dstUv, int uvStride, bool parallel = true)
    {
        if (width <= 0 || height <= 0) return;
        int pairs = (height + 1) / 2;
        nint s = (nint)src, y = (nint)dstY, uv = (nint)dstUv;
        if (!parallel || width * height < 256 * 256)
        {
            ConvertRows(s, srcStride, width, height, y, yStride, uv, uvStride, 0, pairs);
            return;
        }
        int bands = Math.Min(pairs, Math.Max(1, Environment.ProcessorCount) * 2);
        int per = (pairs + bands - 1) / bands;
        Parallel.For(0, bands, b =>
        {
            int p0 = b * per, p1 = Math.Min(pairs, p0 + per);
            if (p0 < p1) ConvertRows(s, srcStride, width, height, y, yStride, uv, uvStride, p0, p1);
        });
    }

    private static void ConvertRows(nint srcBase, int srcStride, int width, int height, nint yBase, int yStride, nint uvBase, int uvStride, int pairFrom, int pairTo)
    {
        const int Round16 = 1 << 15, Offset16 = 16 << 16;
        const int Round18 = 1 << 17, Offset18 = 128 << 18;
        int yr = YR, yg = YG, yb = YB, ur = UR, ug = UG, ub = UB, vr = VR, vg = VG, vb = VB;
        for (int p = pairFrom; p < pairTo; p++)
        {
            int y0 = p * 2, y1 = Math.Min(y0 + 1, height - 1);
            byte* s0 = (byte*)srcBase + (long)y0 * srcStride;
            byte* s1 = (byte*)srcBase + (long)y1 * srcStride;
            byte* d0 = (byte*)yBase + (long)y0 * yStride;
            byte* d1 = (byte*)yBase + (long)y1 * yStride;
            byte* duv = (byte*)uvBase + (long)p * uvStride;
            bool secondRow = y1 != y0;
            for (int x = 0; x < width; x += 2)
            {
                int x1 = x + 1 < width ? x + 1 : x;
                byte* a = s0 + x * 4; byte* b = s0 + x1 * 4;
                byte* c = s1 + x * 4; byte* e = s1 + x1 * 4;
                int ra = a[2], ga = a[1], ba = a[0];
                int rb = b[2], gb = b[1], bb = b[0];
                int rc = c[2], gc = c[1], bc = c[0];
                int re = e[2], ge = e[1], be = e[0];
                d0[x] = (byte)((yr * ra + yg * ga + yb * ba + Offset16 + Round16) >> 16);
                if (x1 != x) d0[x1] = (byte)((yr * rb + yg * gb + yb * bb + Offset16 + Round16) >> 16);
                if (secondRow)
                {
                    d1[x] = (byte)((yr * rc + yg * gc + yb * bc + Offset16 + Round16) >> 16);
                    if (x1 != x) d1[x1] = (byte)((yr * re + yg * ge + yb * be + Offset16 + Round16) >> 16);
                }
                int rs = ra + rb + rc + re, gs = ga + gb + gc + ge, bs = ba + bb + bc + be;
                duv[x] = (byte)((ur * rs + ug * gs + ub * bs + Offset18 + Round18) >> 18);
                duv[x + 1] = (byte)((vr * rs + vg * gs + vb * bs + Offset18 + Round18) >> 18);
            }
        }
    }
}
