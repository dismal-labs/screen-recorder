using System.Globalization;
using System.Text;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Transcription;

/// <summary>An SRT subtitle file written while recording: every caption is on disk as soon as it's known.</summary>
public sealed class SrtFile : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private readonly StreamWriter _writer;
    private readonly Func<double, double> _time;
    private int _count;

    /// <param name="time">Maps seconds since the session origin to the seconds written in the file. Default: unchanged.</param>
    public SrtFile(string path, Func<double, double>? time = null)
    {
        _writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read), Utf8) { NewLine = "\r\n", AutoFlush = false };
        _time = time ?? (t => t);
    }

    public void Add(Caption c)
    {
        _writer.WriteLine((++_count).ToString(CultureInfo.InvariantCulture));
        _writer.WriteLine($"{Format(_time(c.Start))} --> {Format(_time(c.End))}");
        _writer.WriteLine(c.Text.ReplaceLineEndings("\r\n"));
        _writer.WriteLine();
        _writer.Flush();
    }

    public static string Format(double seconds)
    {
        long ms = (long)Math.Round(Math.Max(0, seconds) * 1000);
        return string.Create(CultureInfo.InvariantCulture, $"{ms / 3600000:00}:{ms / 60000 % 60:00}:{ms / 1000 % 60:00},{ms % 1000:000}");
    }

    /// <summary>
    /// Maps session time to what the timeline's timecode shows then. With rates like 29.97 a timecode second isn't quite
    /// a real second, so adding the start time wouldn't do.
    /// </summary>
    public static Func<double, double> TimecodeTime(Timecode start, FrameRate rate)
    {
        long first = start.ToFrameCount(rate.TimecodeBase);
        return seconds =>
        {
            var frame = first + (long)Math.Round(seconds * rate.Numerator / rate.Denominator);
            var label = Timecode.FromFrameCount(frame, rate.TimecodeBase, start.DropFrame);
            // Past midnight, keep counting up: subtitles can't go back in time.
            long day = frame / Timecode.FramesPerDay(rate.TimecodeBase, start.DropFrame);
            return ((day * 24 + label.Hours) * 60 + label.Minutes) * 60 + label.Seconds + (double)label.Frames / rate.TimecodeBase;
        };
    }

    public void Dispose() => _writer.Dispose();
}
