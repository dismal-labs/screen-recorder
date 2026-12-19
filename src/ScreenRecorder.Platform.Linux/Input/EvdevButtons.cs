using System.Buffers.Binary;
using System.Diagnostics;
using ScreenRecorder.Core.Mouse;

namespace ScreenRecorder.Platform.Linux.Input;

/// <summary>
/// Mouse buttons and wheel straight from the kernel, for Wayland, which doesn't tell apps about clicks elsewhere.
/// Only works if the user may read /dev/input (usually the 'input' group).
/// </summary>
internal sealed class EvdevButtons : IDisposable
{
    private readonly List<FileStream> _devices = [];
    private volatile bool _stop;

    /// <summary>Readable event devices that have a left mouse button.</summary>
    private static IEnumerable<string> Mice()
    {
        if (!Directory.Exists("/sys/class/input")) yield break;
        foreach (var dir in Directory.EnumerateDirectories("/sys/class/input", "event*"))
        {
            string keys;
            try { keys = File.ReadAllText(Path.Combine(dir, "device/capabilities/key")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (HasKey(keys, 0x110)) yield return "/dev/input/" + Path.GetFileName(dir);
        }
    }

    /// <summary>Capability bitmaps are 64-bit hex words, most significant word first.</summary>
    internal static bool HasKey(string bitmap, int code)
    {
        var words = bitmap.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries);
        int i = words.Length - 1 - code / 64;
        return i >= 0 && ulong.TryParse(words[i], System.Globalization.NumberStyles.HexNumber, null, out var w) && (w >> (code % 64) & 1) != 0;
    }

    private static FileStream? TryOpen(string path)
    {
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static bool IsAvailable()
    {
        foreach (var m in Mice())
            if (TryOpen(m) is { } f) { f.Dispose(); return true; }
        return false;
    }

    /// <summary>Starts reading; events are passed on with the position that <paramref name="position"/> returns.</summary>
    public void Start(Action<MouseEvent> onEvent, Func<(double X, double Y)?> position)
    {
        foreach (var path in Mice())
        {
            if (TryOpen(path) is not { } f) continue;
            _devices.Add(f);
            new Thread(() => Read(f, onEvent, position)) { IsBackground = true, Name = "evdev " + path }.Start();
        }
    }

    private void Read(FileStream f, Action<MouseEvent> onEvent, Func<(double X, double Y)?> position)
    {
        var buf = new byte[24 * 64]; // struct input_event: timeval (16), type, code (u16), value (s32)
        try
        {
            while (!_stop)
            {
                int n = f.Read(buf);
                if (n <= 0) return;
                long now = Stopwatch.GetTimestamp();
                for (int o = 0; o + 24 <= n; o += 24)
                {
                    var e = buf.AsSpan(o, 24);
                    if (_stop || Translate(BinaryPrimitives.ReadUInt16LittleEndian(e[16..]), BinaryPrimitives.ReadUInt16LittleEndian(e[18..]),
                            BinaryPrimitives.ReadInt32LittleEndian(e[20..])) is not { } t) continue;
                    if (position() is { } p) onEvent(t with { Ticks = now, X = p.X, Y = p.Y });
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } // unplugged, or stopped
    }

    internal static MouseEvent? Translate(int type, int code, int value)
    {
        const int EvKey = 1, EvRel = 2, RelHWheel = 6, RelWheel = 8;
        if (type == EvRel && code is RelWheel or RelHWheel)
            return new MouseEvent(0, code == RelWheel ? MouseEventKind.Wheel : MouseEventKind.HWheel, 0, 0, WheelDelta: value * 120);
        if (type != EvKey || value is not (0 or 1)) return null;
        var b = code switch
        {
            0x110 => MouseButton.Left, 0x111 => MouseButton.Right, 0x112 => MouseButton.Middle,
            0x113 or 0x116 => MouseButton.X1, 0x114 or 0x115 => MouseButton.X2,
            _ => MouseButton.None,
        };
        return b == MouseButton.None ? null : new MouseEvent(0, value == 1 ? MouseEventKind.Down : MouseEventKind.Up, 0, 0, b);
    }

    public void Dispose()
    {
        _stop = true;
        // The reader threads are background threads blocked in read(); they end with the next event.
        foreach (var d in _devices) try { d.Dispose(); } catch (IOException) { }
        _devices.Clear();
    }
}
