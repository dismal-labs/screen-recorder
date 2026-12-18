using System.Globalization;
using System.Text.RegularExpressions;

namespace ScreenRecorder.Core.Timing;

/// <summary>SMPTE timecode label (HH:MM:SS:FF, or HH:MM:SS;FF for drop-frame).</summary>
public readonly partial record struct Timecode(int Hours, int Minutes, int Seconds, int Frames, bool DropFrame)
{
    private const int HoursPerDay = 24;

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Hours:00}:{Minutes:00}:{Seconds:00}{(DropFrame ? ';' : ':')}{Frames:00}");

    /// <summary>Total frames in a 24h day for the given base (wrap point).</summary>
    public static long FramesPerDay(int timecodeBase, bool dropFrame)
    {
        if (!dropFrame) return (long)timecodeBase * 3600 * HoursPerDay;
        var drop = DropCount(timecodeBase);
        var per10Min = timecodeBase * 600L - drop * 9L;
        return per10Min * 6 * HoursPerDay;
    }

    /// <summary>Converts a frame count (since 00:00:00:00) into a timecode label.</summary>
    public static Timecode FromFrameCount(long frameCount, int timecodeBase, bool dropFrame)
    {
        if (timecodeBase <= 0) throw new ArgumentOutOfRangeException(nameof(timecodeBase));
        var perDay = FramesPerDay(timecodeBase, dropFrame);
        frameCount %= perDay;
        if (frameCount < 0) frameCount += perDay;

        if (dropFrame)
        {
            if (timecodeBase % 30 != 0) throw new ArgumentException("Drop-frame timecode requires a 30 or 60 base.");
            long drop = DropCount(timecodeBase);
            long per10Min = timecodeBase * 600L - drop * 9;
            long perMin = timecodeBase * 60L - drop;
            long d = frameCount / per10Min;
            long m = frameCount % per10Min;
            frameCount += m > drop
                ? drop * 9 * d + drop * ((m - drop) / perMin)
                : drop * 9 * d;
        }

        var ff = (int)(frameCount % timecodeBase);
        var totalSeconds = frameCount / timecodeBase;
        return new Timecode(
            (int)(totalSeconds / 3600 % HoursPerDay),
            (int)(totalSeconds / 60 % 60),
            (int)(totalSeconds % 60),
            ff,
            dropFrame);
    }

    /// <summary>Frame count since 00:00:00:00 represented by this label.</summary>
    public long ToFrameCount(int timecodeBase)
    {
        long frames = ((Hours * 60L + Minutes) * 60L + Seconds) * timecodeBase + Frames;
        if (DropFrame)
        {
            long totalMinutes = Hours * 60L + Minutes;
            frames -= DropCount(timecodeBase) * (totalMinutes - totalMinutes / 10);
        }
        return frames;
    }

    /// <summary>
    /// Timecode of the frame displayed at <paramref name="seconds"/> after midnight / zero, counting
    /// real frames at <paramref name="rate"/>. Every track computes its start label from the same
    /// origin seconds, so labels of different-rate tracks refer to the same instant.
    /// </summary>
    public static Timecode FromSeconds(double seconds, FrameRate rate, bool dropFrame)
    {
        var frames = (long)Math.Floor(seconds * rate.Numerator / rate.Denominator + 1e-7);
        return FromFrameCount(frames, rate.TimecodeBase, dropFrame && rate.SupportsDropFrame);
    }

    /// <summary>Seconds (real time) represented by this label at <paramref name="rate"/>.</summary>
    public double ToSeconds(FrameRate rate) => (double)ToFrameCount(rate.TimecodeBase) * rate.Denominator / rate.Numerator;

    public static bool TryParse(string? text, out Timecode tc)
    {
        tc = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = TcRegex().Match(text.Trim());
        if (!m.Success) return false;
        int h = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        int mi = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        int s = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        int f = int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture);
        if (h > 23 || mi > 59 || s > 59) return false;
        tc = new Timecode(h, mi, s, f, m.Groups[4].Value is ";" or ",");
        return true;
    }

    private static int DropCount(int timecodeBase) => timecodeBase / 30 * 2; // 30 -> 2, 60 -> 4

    [GeneratedRegex(@"^(\d{1,2}):(\d{2}):(\d{2})([:;.,])(\d{2,3})$")]
    private static partial Regex TcRegex();
}
