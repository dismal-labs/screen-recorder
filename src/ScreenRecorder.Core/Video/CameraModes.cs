using System.Globalization;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Video;

/// <summary>A camera capture format as reported by the driver (Media Foundation native media type).</summary>
public sealed record CameraMode(string Subtype, int Width, int Height, int FpsNumerator, int FpsDenominator)
{
    public double Fps => FpsDenominator == 0 ? 0 : (double)FpsNumerator / FpsDenominator;

    public bool IsCompressed => CameraModes.IsCompressed(Subtype);

    /// <summary>Frame rate in the app's notation ("30", "29.97", "7.5").</summary>
    public string FpsText => Fps.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Stable key stored in settings to find the same mode again.</summary>
    public string Key => string.Create(CultureInfo.InvariantCulture, $"{Subtype}:{Width}x{Height}@{FpsNumerator}/{FpsDenominator}");

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Width}x{Height} @ {FpsText} fps ({Subtype})");
}

public static class CameraModes
{
    private static readonly string[] Uncompressed = ["NV12", "YUY2", "YUYV", "UYVY", "I420", "IYUV", "YV12", "RGB24", "RGB32", "ARGB32", "RGB565", "RGB555", "NV21", "Y800", "L8", "YU12", "RGB3", "BGR3", "GREY"];

    public static bool IsCompressed(string subtype) => Array.IndexOf(Uncompressed, subtype.ToUpperInvariant()) < 0;

    /// <summary>
    /// Name of a Media Foundation video subtype from the first field (Data1) of its GUID: a FourCC such as
    /// NV12/YUY2/MJPG/H264, or a D3DFORMAT number for the RGB formats.
    /// </summary>
    public static string SubtypeName(uint data1) => data1 switch
    {
        20 => "RGB24",
        21 => "ARGB32",
        22 => "RGB32",
        23 => "RGB565",
        24 => "RGB555",
        50 => "L8",
        _ => FourCc(data1),
    };

    private static string FourCc(uint v)
    {
        Span<char> c = stackalloc char[4];
        for (int i = 0; i < 4; i++)
        {
            var b = (byte)(v >> (8 * i));
            if (b < 0x20 || b > 0x7E) return "0x" + v.ToString("X8", CultureInfo.InvariantCulture);
            c[i] = (char)b;
        }
        return new string(c).TrimEnd();
    }

    /// <summary>Largest first, then fastest, uncompressed before compressed; duplicates removed.</summary>
    public static List<CameraMode> Sort(IEnumerable<CameraMode> modes) => modes
        .Distinct()
        .OrderByDescending(m => (long)m.Width * m.Height)
        .ThenByDescending(m => m.Fps)
        .ThenBy(Rank)
        .ToList();

    private static int Rank(CameraMode m) => m.Subtype.ToUpperInvariant() switch
    {
        "NV12" => 0,
        "YUY2" or "YUYV" or "UYVY" or "I420" or "IYUV" or "YV12" or "YU12" => 1,
        "RGB32" or "ARGB32" or "RGB24" => 2,
        "MJPG" => 3,
        _ when !m.IsCompressed => 2,
        _ => 4,
    };

    /// <summary>
    /// Best native mode for an output size and rate: exact size with a frame rate ≥ the requested one
    /// (closest first), preferring uncompressed formats; otherwise the fastest mode of that size; otherwise
    /// the smallest mode that is at least as large, else the largest one.
    /// </summary>
    public static CameraMode? Best(IReadOnlyList<CameraMode> modes, int width, int height, FrameRate rate)
    {
        if (modes.Count == 0) return null;
        var sameSize = modes.Where(m => m.Width == width && m.Height == height).ToList();
        var fast = sameSize.Where(m => m.Fps + 0.01 >= rate.Value).OrderBy(m => m.Fps).ThenBy(Rank).FirstOrDefault();
        if (fast is not null) return fast;
        if (sameSize.Count > 0) return sameSize.OrderByDescending(m => m.Fps).ThenBy(Rank).First();
        var larger = modes.Where(m => m.Width >= width && m.Height >= height && m.Fps + 0.01 >= rate.Value)
            .OrderBy(m => (long)m.Width * m.Height).ThenBy(m => m.Fps).ThenBy(Rank).FirstOrDefault();
        return larger ?? modes.OrderByDescending(m => (long)m.Width * m.Height).ThenByDescending(m => m.Fps).ThenBy(Rank).First();
    }

    /// <summary>Finds a mode by <see cref="CameraMode.Key"/>.</summary>
    public static CameraMode? ByKey(IEnumerable<CameraMode> modes, string? key) =>
        key is null ? null : modes.FirstOrDefault(m => m.Key == key);
}

/// <summary>Resizes BGRA frames (bilinear), keeping the aspect ratio and padding with black bars.</summary>
public static unsafe class BgraScaler
{
    /// <summary>
    /// Scales <paramref name="src"/> (rows <paramref name="srcStride"/> bytes apart, may be negative for
    /// bottom-up images when using the pointer overload) to fit inside dw×dh, centred, with opaque black bars.
    /// Alpha is forced to 255 (camera formats have none).
    /// </summary>
    public static void Letterbox(ReadOnlySpan<byte> src, int sw, int sh, int srcStride, Span<byte> dst, int dw, int dh)
    {
        if (src.Length < (long)(sh - 1) * srcStride + sw * 4) throw new ArgumentException("Source too small.", nameof(src));
        if (dst.Length < dw * dh * 4) throw new ArgumentException("Destination too small.", nameof(dst));
        fixed (byte* s = src)
        fixed (byte* d = dst)
            Letterbox(s, sw, sh, srcStride, d, dw, dh);
    }

    public static void Letterbox(byte* src, int sw, int sh, int srcStride, byte* dst, int dw, int dh)
    {
        // Fit rectangle
        int fw, fh;
        if ((long)sw * dh > (long)sh * dw) { fw = dw; fh = (int)Math.Max(1, Math.Round((double)sh * dw / sw)); }
        else { fh = dh; fw = (int)Math.Max(1, Math.Round((double)sw * dh / sh)); }
        fw = Math.Min(fw, dw); fh = Math.Min(fh, dh);
        int ox = (dw - fw) / 2, oy = (dh - fh) / 2;

        nint srcBase = (nint)src, dstBase = (nint)dst; // lambdas can't capture pointers
        if ((long)dw * dh < 256 * 256) for (int y = 0; y < dh; y++) Row(y);
        else Parallel.For(0, dh, Row);

        void Row(int y)
        {
            byte* src = (byte*)srcBase, dst = (byte*)dstBase;
            uint* row = (uint*)(dst + (long)y * dw * 4);
            if (y < oy || y >= oy + fh)
            {
                for (int x = 0; x < dw; x++) row[x] = 0xFF000000;
                return;
            }
            for (int x = 0; x < ox; x++) row[x] = 0xFF000000;
            for (int x = ox + fw; x < dw; x++) row[x] = 0xFF000000;

            if (fw == sw && fh == sh)
            {
                uint* s = (uint*)(src + (long)(y - oy) * srcStride);
                for (int x = 0; x < fw; x++) row[ox + x] = s[x] | 0xFF000000;
                return;
            }

            double syf = Math.Max(0, ((y - oy) + 0.5) * sh / fh - 0.5);
            int sy0 = Math.Min((int)syf, sh - 1), sy1 = Math.Min(sy0 + 1, sh - 1);
            int wy = (int)((syf - sy0) * 256);
            byte* r0 = src + (long)sy0 * srcStride, r1 = src + (long)sy1 * srcStride;
            for (int x = 0; x < fw; x++)
            {
                double sxf = Math.Max(0, (x + 0.5) * sw / fw - 0.5);
                int sx0 = Math.Min((int)sxf, sw - 1), sx1 = Math.Min(sx0 + 1, sw - 1);
                int wx = (int)((sxf - sx0) * 256);
                byte* o = (byte*)(row + ox + x);
                for (int c = 0; c < 3; c++)
                {
                    int top = r0[sx0 * 4 + c] * (256 - wx) + r0[sx1 * 4 + c] * wx;
                    int bot = r1[sx0 * 4 + c] * (256 - wx) + r1[sx1 * 4 + c] * wx;
                    o[c] = (byte)((top * (256 - wy) + bot * wy + 32768) >> 16);
                }
                o[3] = 255;
            }
        }
    }
}
