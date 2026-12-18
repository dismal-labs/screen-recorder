using System.Globalization;

namespace ScreenRecorder.Core.Timing;

/// <summary>
/// An exact rational frame rate (e.g. 60/1, 30000/1001). All frame scheduling uses integer
/// arithmetic on this ratio so long recordings never accumulate floating point drift.
/// </summary>
public readonly record struct FrameRate
{
    public int Numerator { get; }
    public int Denominator { get; }

    public FrameRate(int numerator, int denominator = 1)
    {
        if (numerator <= 0) throw new ArgumentOutOfRangeException(nameof(numerator));
        if (denominator <= 0) throw new ArgumentOutOfRangeException(nameof(denominator));
        var g = Gcd(numerator, denominator);
        Numerator = numerator / g;
        Denominator = denominator / g;
    }

    public double Value => (double)Numerator / Denominator;

    /// <summary>Integer frame rate used for timecode labels (29.97 -> 30, 23.976 -> 24).</summary>
    public int TimecodeBase => (int)Math.Round(Value);

    /// <summary>True for the NTSC rates where SMPTE drop-frame timecode is defined (29.97, 59.94).</summary>
    public bool SupportsDropFrame => Denominator == 1001 && (Numerator == 30000 || Numerator == 60000);

    public bool IsFractional => Denominator != 1;

    /// <summary>Zero-based index of the frame whose display interval contains <paramref name="elapsedTicks"/>.</summary>
    public long FrameIndexAt(long elapsedTicks, long ticksPerSecond)
    {
        if (elapsedTicks < 0) return -1;
        var v = (Int128)elapsedTicks * Numerator / ((Int128)ticksPerSecond * Denominator);
        return (long)v;
    }

    /// <summary>Start time (in ticks relative to the track origin) of frame <paramref name="frameIndex"/>.</summary>
    public long TicksForFrame(long frameIndex, long ticksPerSecond)
    {
        var v = ((Int128)frameIndex * Denominator * ticksPerSecond + Numerator - 1) / Numerator; // ceiling
        return (long)v;
    }

    /// <summary>Number of frames whose start time is strictly before <paramref name="durationTicks"/>.</summary>
    public long FrameCountForDuration(long durationTicks, long ticksPerSecond)
        => durationTicks <= 0 ? 0 : FrameIndexAt(durationTicks - 1, ticksPerSecond) + 1;

    /// <summary>ffmpeg-style rational, e.g. "60/1" or "30000/1001".</summary>
    public string ToFfmpeg() => $"{Numerator}/{Denominator}";

    public override string ToString() => Denominator == 1
        ? Numerator.ToString(CultureInfo.InvariantCulture)
        : Value.ToString("0.###", CultureInfo.InvariantCulture);

    public static readonly FrameRate Fps24 = new(24);
    public static readonly FrameRate Fps25 = new(25);
    public static readonly FrameRate Fps30 = new(30);
    public static readonly FrameRate Fps60 = new(60);

    /// <summary>
    /// Parses "60", "29.97", "23.976", "59.94", "30000/1001", "12.5". Decimal values that are
    /// within 0.01 of an N*1000/1001 NTSC rate are snapped to the exact NTSC rational.
    /// </summary>
    public static FrameRate Parse(string text)
    {
        if (!TryParse(text, out var rate))
            throw new FormatException($"'{text}' is not a valid frame rate.");
        return rate;
    }

    public static bool TryParse(string? text, out FrameRate rate)
    {
        rate = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim().ToLowerInvariant().Replace("fps", "").Trim();

        var slash = text.IndexOf('/');
        if (slash > 0)
        {
            if (int.TryParse(text[..slash], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) &&
                int.TryParse(text[(slash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) &&
                n > 0 && d > 0)
            {
                rate = new FrameRate(n, d);
                return true;
            }
            return false;
        }

        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var dec) || dec <= 0 || dec > 1000)
            return false;

        if (dec == decimal.Truncate(dec))
        {
            rate = new FrameRate((int)dec);
            return true;
        }

        // Snap to NTSC rationals (23.976, 29.97, 47.952, 59.94, 119.88 ...).
        var nominal = (int)Math.Round(dec * 1.001m);
        var ntsc = nominal * 1000m / 1001m;
        if (nominal > 0 && Math.Abs(ntsc - dec) < 0.01m)
        {
            rate = new FrameRate(nominal * 1000, 1001);
            return true;
        }

        // Generic exact decimal, e.g. 12.5 -> 25/2.
        var den = 1;
        while (dec != decimal.Truncate(dec) && den < 100000) { dec *= 10; den *= 10; }
        rate = new FrameRate((int)dec, den);
        return true;
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }
}
