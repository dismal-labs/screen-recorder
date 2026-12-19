using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Recording;
using static ScreenRecorder.Platform.MacOS.Native.Mac;

namespace ScreenRecorder.Platform.MacOS.Input;

/// <summary>
/// Mouse events from a listen-only event tap, which needs the Input Monitoring permission. Without it, buttons are
/// found by polling, which needs none but can't see the wheel.
/// </summary>
internal sealed unsafe class MacMouseSource : IMouseSource
{
    private Action<MouseEvent>? _onEvent;
    private bool _rawMoves;
    private Thread? _thread;
    private nint _tap, _loop;
    private GCHandle _self;
    private volatile bool _stop;

    public string? Error { get; private set; }
    public string? Warning { get; private set; }

    public bool TryGetPosition(out double x, out double y) => TryGetMouse(out x, out y);

    public void Start(Action<MouseEvent> onEvent, bool rawMoves)
    {
        (_onEvent, _rawMoves) = (onEvent, rawMoves);
        _self = GCHandle.Alloc(this);
        using var ready = new ManualResetEventSlim();
        _thread = new Thread(() => Run(ready)) { IsBackground = true, Name = "Mouse events", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        ready.Wait();
    }

    private const int LeftDown = 1, LeftUp = 2, RightDown = 3, RightUp = 4, Moved = 5, LeftDragged = 6, RightDragged = 7, Scroll = 22, OtherDown = 25, OtherUp = 26, OtherDragged = 27;

    private void Run(ManualResetEventSlim ready)
    {
        ulong mask = 1ul << LeftDown | 1ul << LeftUp | 1ul << RightDown | 1ul << RightUp | 1ul << Scroll | 1ul << OtherDown | 1ul << OtherUp;
        if (_rawMoves) mask |= 1ul << Moved | 1ul << LeftDragged | 1ul << RightDragged | 1ul << OtherDragged;
        const uint session = 1, head = 0, listenOnly = 1;
        if (CGPreflightListenEventAccess() != 0)
            _tap = CGEventTapCreate(session, head, listenOnly, mask, &OnTap, GCHandle.ToIntPtr(_self));
        if (_tap == 0)
        {
            Warning = "The mouse wheel isn't recorded: allow ScreenRecorder in System Settings → Privacy & Security → Input Monitoring, then restart it.";
            ready.Set();
            Poll();
            return;
        }
        var source = CFMachPortCreateRunLoopSource(0, _tap, 0);
        _loop = CFRunLoopGetCurrent();
        CFRunLoopAddSource(_loop, source, RunLoopCommonModes);
        CGEventTapEnable(_tap, 1);
        ready.Set();
        while (!_stop) CFRunLoopRun();
        CFMachPortInvalidate(_tap);
        CFRelease(source);
        CFRelease(_tap);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint OnTap(nint proxy, uint type, nint e, nint user)
    {
        long now = Stopwatch.GetTimestamp();
        if (GCHandle.FromIntPtr(user).Target is not MacMouseSource s) return e;
        if (type >= 0xFFFFFFFE) CGEventTapEnable(s._tap, 1); // the system turns slow taps off
        else if (!s._stop) s.Handle(type, e, now);
        return e;
    }

    private void Handle(uint type, nint e, long now)
    {
        var p = CGEventGetLocation(e);
        void Send(MouseEventKind kind, MouseButton button = MouseButton.None, int wheel = 0) => _onEvent!(new MouseEvent(now, kind, p.X, p.Y, button, wheel));
        MouseButton Other() => CGEventGetIntegerValueField(e, 3) switch { 2 => MouseButton.Middle, 3 => MouseButton.X1, 4 => MouseButton.X2, _ => MouseButton.None };
        switch ((int)type)
        {
            case LeftDown: Send(MouseEventKind.Down, MouseButton.Left); break;
            case LeftUp: Send(MouseEventKind.Up, MouseButton.Left); break;
            case RightDown: Send(MouseEventKind.Down, MouseButton.Right); break;
            case RightUp: Send(MouseEventKind.Up, MouseButton.Right); break;
            case OtherDown: if (Other() is not MouseButton.None and var d) Send(MouseEventKind.Down, d); break;
            case OtherUp: if (Other() is not MouseButton.None and var u) Send(MouseEventKind.Up, u); break;
            case Scroll:
                // Lines with a fraction; 120 per line, as on Windows.
                int vertical = (int)Math.Round(CGEventGetDoubleValueField(e, 93) * 120), horizontal = (int)Math.Round(CGEventGetDoubleValueField(e, 94) * 120);
                if (vertical != 0) Send(MouseEventKind.Wheel, wheel: vertical);
                if (horizontal != 0) Send(MouseEventKind.HWheel, wheel: -horizontal);
                break;
            default: Send(MouseEventKind.Move); break;
        }
    }

    private void Poll()
    {
        MouseButton[] buttons = [MouseButton.Left, MouseButton.Right, MouseButton.Middle, MouseButton.X1, MouseButton.X2];
        var down = new bool[buttons.Length];
        (double, double) last = (double.NaN, 0);
        for (uint i = 0; i < buttons.Length; i++) down[i] = CGEventSourceButtonState(0, i) != 0;
        while (!_stop)
        {
            long now = Stopwatch.GetTimestamp();
            if (TryGetMouse(out var x, out var y))
            {
                if (_rawMoves && (x, y) != last) _onEvent!(new MouseEvent(now, MouseEventKind.Move, x, y));
                last = (x, y);
                for (uint i = 0; i < buttons.Length; i++)
                {
                    bool d = CGEventSourceButtonState(0, i) != 0;
                    if (d == down[i]) continue;
                    down[i] = d;
                    _onEvent!(new MouseEvent(now, d ? MouseEventKind.Down : MouseEventKind.Up, x, y, buttons[i]));
                }
            }
            Thread.Sleep(2);
        }
    }

    public void Stop()
    {
        if (_thread is null) return;
        _stop = true;
        do { if (_loop != 0) CFRunLoopStop(_loop); } while (!_thread.Join(50));
        _thread = null;
        _self.Free();
    }

    public void Dispose() => Stop();
}

/// <summary>Control+Option+R system-wide through Carbon, which needs no permission. Create it on the UI thread.</summary>
internal sealed unsafe class MacHotkey : IDisposable
{
    private readonly Action _pressed;
    private GCHandle _self;
    private nint _hotkey, _handler;

    private MacHotkey(Action pressed) => _pressed = pressed;

    public static MacHotkey? Register(Action pressed)
    {
        var h = new MacHotkey(pressed);
        h._self = GCHandle.Alloc(h);
        var type = new EventType { Class = 0x6B657962 /* 'keyb' */, Kind = 5 /* hot key pressed */ };
        var target = GetApplicationEventTarget();
        const uint keyR = 15, control = 0x1000, option = 0x0800;
        if (InstallEventHandler(target, &OnEvent, 1, &type, GCHandle.ToIntPtr(h._self), out h._handler) == 0
            && RegisterEventHotKey(keyR, control | option, new HotKeyId { Signature = 0x53524543, Id = 1 }, target, 0, out h._hotkey) == 0) return h;
        h.Dispose();
        return null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnEvent(nint call, nint e, nint user)
    {
        try { (GCHandle.FromIntPtr(user).Target as MacHotkey)?._pressed(); } catch (Exception) { /* can't unwind into Carbon */ }
        return 0;
    }

    public void Dispose()
    {
        if (_hotkey != 0) UnregisterEventHotKey(_hotkey);
        if (_handler != 0) RemoveEventHandler(_handler);
        (_hotkey, _handler) = (0, 0);
        if (_self.IsAllocated) _self.Free();
    }
}
