using System.Globalization;
using System.Text;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Mouse;

public enum MouseEventKind { Sample, Move, Down, Up, Wheel, HWheel }

public enum MouseButton { None, Left, Right, Middle, X1, X2 }

/// <summary>
/// A mouse event in desktop coordinates (physical pixels on Windows/X11, points on macOS, which can be
/// fractional), timestamped with the master clock.
/// </summary>
public readonly record struct MouseEvent(long Ticks, MouseEventKind Kind, double X, double Y, MouseButton Button = MouseButton.None, int WheelDelta = 0);

public readonly record struct RectI(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool Contains(int x, int y) => x >= X && y >= Y && x < Right && y < Bottom;
    public override string ToString() => $"{X},{Y} {Width}x{Height}";
}

/// <summary>
/// Writes the mouse track as CSV. Each row carries: seconds since the session origin, the frame index and
/// timecode on the screen video track, absolute screen coordinates, coordinates relative to the captured
/// area (top-left of the video frame) and normalised 0..1 coordinates, so an editor can re-render or
/// zoom on the cursor without any further alignment.
/// </summary>
public sealed class MouseTrackWriter : IDisposable
{
    public const string Header =
        "time_s,frame,timecode,event,button,wheel_delta,screen_x,screen_y,video_x,video_y,norm_x,norm_y,inside,buttons_down";

    private readonly TextWriter _w;
    private readonly SessionClock _clock;
    private readonly FrameRate _videoRate;
    private readonly long _tcStartFrames;
    private readonly int _tcBase;
    private readonly bool _dropFrame;
    private readonly Func<RectI> _captureArea;
    private readonly int _videoWidth;
    private readonly int _videoHeight;
    private int _buttonsDown;

    public long Rows { get; private set; }

    public MouseTrackWriter(TextWriter writer, SessionClock clock, FrameRate videoRate, Timecode videoStartTc,
        Func<RectI> captureArea, int videoWidth, int videoHeight)
    {
        _w = writer;
        _clock = clock;
        _videoRate = videoRate;
        _tcBase = videoRate.TimecodeBase;
        _dropFrame = videoStartTc.DropFrame;
        _tcStartFrames = videoStartTc.ToFrameCount(_tcBase);
        _captureArea = captureArea;
        _videoWidth = Math.Max(1, videoWidth);
        _videoHeight = Math.Max(1, videoHeight);
        _w.WriteLine(Header);
    }

    /// <summary>Writes an event; returns false if it lies outside [T0, stop).</summary>
    public bool Write(in MouseEvent e)
    {
        var elapsed = e.Ticks - _clock.T0;
        if (elapsed < 0) return false;
        if (_clock.StopTicks is { } stop && e.Ticks >= stop) return false;

        switch (e.Kind)
        {
            case MouseEventKind.Down: _buttonsDown |= ButtonBit(e.Button); break;
            case MouseEventKind.Up: _buttonsDown &= ~ButtonBit(e.Button); break;
        }

        var seconds = (double)elapsed / _clock.Frequency;
        var frame = _videoRate.FrameIndexAt(elapsed, _clock.Frequency);
        var tc = Timecode.FromFrameCount(_tcStartFrames + frame, _tcBase, _dropFrame);
        var area = _captureArea();
        // Desktop units can differ from video pixels (macOS points, scaled Wayland outputs).
        double px = (e.X - area.X) * (area.Width > 0 ? (double)_videoWidth / area.Width : 1);
        double py = (e.Y - area.Y) * (area.Height > 0 ? (double)_videoHeight / area.Height : 1);
        int vx = (int)Math.Floor(px + 1e-6), vy = (int)Math.Floor(py + 1e-6);
        bool inside = vx >= 0 && vy >= 0 && vx < _videoWidth && vy < _videoHeight;

        var sb = new StringBuilder(128);
        var ci = CultureInfo.InvariantCulture;
        sb.Append(seconds.ToString("0.000000", ci)).Append(',')
          .Append(frame.ToString(ci)).Append(',')
          .Append(tc.ToString()).Append(',')
          .Append(KindName(e.Kind)).Append(',')
          .Append(e.Button == MouseButton.None ? "" : e.Button.ToString().ToLowerInvariant()).Append(',')
          .Append(e.WheelDelta.ToString(ci)).Append(',')
          .Append(Math.Floor(e.X).ToString("0", ci)).Append(',')
          .Append(Math.Floor(e.Y).ToString("0", ci)).Append(',')
          .Append(vx.ToString(ci)).Append(',')
          .Append(vy.ToString(ci)).Append(',')
          .Append(((double)vx / _videoWidth).ToString("0.000000", ci)).Append(',')
          .Append(((double)vy / _videoHeight).ToString("0.000000", ci)).Append(',')
          .Append(inside ? '1' : '0').Append(',')
          .Append(ButtonsString(_buttonsDown));
        _w.WriteLine(sb.ToString());
        Rows++;
        return true;
    }

    private static string KindName(MouseEventKind k) => k switch
    {
        MouseEventKind.Sample => "sample",
        MouseEventKind.Move => "move",
        MouseEventKind.Down => "down",
        MouseEventKind.Up => "up",
        MouseEventKind.Wheel => "wheel",
        MouseEventKind.HWheel => "hwheel",
        _ => "unknown",
    };

    private static int ButtonBit(MouseButton b) => b == MouseButton.None ? 0 : 1 << ((int)b - 1);

    private static string ButtonsString(int mask)
    {
        if (mask == 0) return "";
        var parts = new List<string>(2);
        foreach (var b in new[] { MouseButton.Left, MouseButton.Right, MouseButton.Middle, MouseButton.X1, MouseButton.X2 })
            if ((mask & ButtonBit(b)) != 0) parts.Add(b.ToString().ToLowerInvariant());
        return string.Join('|', parts);
    }

    public void Flush() => _w.Flush();

    public void Dispose() => _w.Dispose();
}

public static class MouseTrackFile
{
    /// <summary>
    /// Stable-sorts a mouse CSV by its time column. Hook events and fixed-rate samples are produced on
    /// different threads, so they can be written a millisecond or so out of order.
    /// </summary>
    public static void SortByTime(string path)
    {
        var lines = File.ReadAllLines(path);
        if (lines.Length <= 2) return;
        var body = lines.Skip(1)
            .Where(l => l.Length > 0)
            .Select((line, index) => (line, index, t: double.Parse(line.AsSpan(0, line.IndexOf(',')), CultureInfo.InvariantCulture)))
            .OrderBy(x => x.t).ThenBy(x => x.index)
            .Select(x => x.line);
        var tmp = path + ".tmp";
        File.WriteAllLines(tmp, new[] { lines[0] }.Concat(body));
        File.Move(tmp, path, overwrite: true);
    }
}
