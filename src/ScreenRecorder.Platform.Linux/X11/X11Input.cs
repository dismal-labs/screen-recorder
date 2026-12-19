using System.Diagnostics;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Recording;
using static ScreenRecorder.Platform.Linux.X11.Xlib;

namespace ScreenRecorder.Platform.Linux.X11;

/// <summary>Buttons, wheel and raw moves from XInput2 raw events, positions from XQueryPointer (root pixels).</summary>
internal sealed unsafe class X11MouseSource : IMouseSource
{
    private readonly object _posLock = new();
    private nint _posDpy = Open(), _eventDpy;
    private nuint _root;
    private Thread? _thread;
    private volatile bool _stop;

    public string? Error { get; private set; }

    public X11MouseSource() => _root = XDefaultRootWindow(_posDpy);

    public void Start(Action<MouseEvent> onEvent, bool rawMoves)
    {
        _eventDpy = Open();
        int major = 2, minor = 1; // 2.1: raw events are delivered even while another client grabs the pointer
        if (XQueryExtension(_eventDpy, "XInputExtension", out int opcode, out _, out _) == 0 || XIQueryVersion(_eventDpy, ref major, ref minor) != 0)
        {
            Error = "The X server has no XInput 2 support. Buttons/wheel not recorded.";
            return;
        }
        byte* bits = stackalloc byte[4] { 0, 0, 0, 0 };
        void Select(int ev) => bits[ev >> 3] |= (byte)(1 << (ev & 7));
        Select(XIRawButtonPress);
        Select(XIRawButtonRelease);
        if (rawMoves) Select(XIRawMotion);
        var mask = new XIEventMask { DeviceId = XIAllMasterDevices, MaskLen = 4, Mask = bits };
        XISelectEvents(_eventDpy, _root, &mask, 1);
        XSync(_eventDpy, 0);
        _thread = new Thread(() => Loop(opcode, onEvent)) { IsBackground = true, Name = "X11 mouse events", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    private void Loop(int opcode, Action<MouseEvent> onEvent)
    {
        XEvent ev;
        while (!_stop)
        {
            if (!WaitForEvents(_eventDpy, 100)) continue;
            XNextEvent(_eventDpy, &ev);
            long now = Stopwatch.GetTimestamp();
            if (ev.Type != GenericEvent || ev.Extension != opcode || XGetEventData(_eventDpy, &ev) == 0) continue;
            int kind = ev.EvType, button = ((XIRawEvent*)ev.Data)->Detail;
            XFreeEventData(_eventDpy, &ev);
            // Raw events carry no position; the pointer's is at most a fraction of a millisecond newer.
            if (XQueryPointer(_eventDpy, _root, out _, out _, out var x, out var y, out _, out _, out _) == 0) continue;
            if (Translate(kind, button, now, x, y) is { } e) onEvent(e);
        }
    }

    /// <summary>X buttons: 1 left, 2 middle, 3 right, 4/5 wheel up/down, 6/7 wheel left/right, 8/9 back/forward.</summary>
    internal static MouseEvent? Translate(int kind, int button, long ticks, int x, int y)
    {
        if (kind == XIRawMotion) return new MouseEvent(ticks, MouseEventKind.Move, x, y);
        bool down = kind == XIRawButtonPress;
        if (button is >= 4 and <= 7)
        {
            if (!down) return null; // one notch is a press + release
            var (wheel, delta) = button switch
            {
                4 => (MouseEventKind.Wheel, 120),
                5 => (MouseEventKind.Wheel, -120),
                6 => (MouseEventKind.HWheel, -120),
                _ => (MouseEventKind.HWheel, 120),
            };
            return new MouseEvent(ticks, wheel, x, y, WheelDelta: delta);
        }
        var b = button switch
        {
            1 => MouseButton.Left, 2 => MouseButton.Middle, 3 => MouseButton.Right, 8 => MouseButton.X1, 9 => MouseButton.X2,
            _ => MouseButton.None,
        };
        return b == MouseButton.None ? null : new MouseEvent(ticks, down ? MouseEventKind.Down : MouseEventKind.Up, x, y, b);
    }

    public bool TryGetPosition(out double x, out double y)
    {
        lock (_posLock)
        {
            (x, y) = (0, 0);
            if (_posDpy == 0 || XQueryPointer(_posDpy, _root, out _, out _, out var rx, out var ry, out _, out _, out _) == 0) return false;
            (x, y) = (rx, ry);
            return true;
        }
    }

    public void Stop()
    {
        _stop = true;
        _thread?.Join(2000);
    }

    public void Dispose()
    {
        Stop();
        lock (_posLock) { Close(_posDpy); _posDpy = 0; }
        Close(_eventDpy);
        _eventDpy = 0;
    }
}

/// <summary>Ctrl+Alt+R as a passive key grab on the root window.</summary>
internal sealed unsafe class X11Hotkey : IDisposable
{
    private const uint Control = 4, Mod1 = 8, Lock = 2, Mod2 = 16;
    // Caps Lock and Num Lock are modifiers too, so grab every combination.
    private static readonly uint[] Modifiers = [Control | Mod1, Control | Mod1 | Lock, Control | Mod1 | Mod2, Control | Mod1 | Lock | Mod2];
    private readonly nint _dpy;
    private readonly Thread _thread;
    private volatile bool _stop;

    private X11Hotkey(nint dpy, Action pressed)
    {
        _dpy = dpy;
        _thread = new Thread(() =>
        {
            XEvent ev;
            while (!_stop)
            {
                if (!WaitForEvents(_dpy, 200)) continue;
                XNextEvent(_dpy, &ev);
                if (ev.Type == KeyPress) pressed();
            }
        }) { IsBackground = true, Name = "X11 hotkey" };
        _thread.Start();
    }

    public static X11Hotkey? Register(Action pressed)
    {
        var dpy = Open();
        int key = XKeysymToKeycode(dpy, XStringToKeysym("r"));
        var root = XDefaultRootWindow(dpy);
        int error = key == 0 ? -1 : Try(dpy, () => { foreach (var m in Modifiers) XGrabKey(dpy, key, m, root, 0, 1, 1); });
        if (error == 0) return new X11Hotkey(dpy, pressed);
        Close(dpy); // also drops any grabs that worked
        return null;
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(2000);
        Close(_dpy);
    }
}
