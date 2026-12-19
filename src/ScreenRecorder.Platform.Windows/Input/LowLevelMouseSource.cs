using System.Diagnostics;
using System.Runtime.InteropServices;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Recording;
using static ScreenRecorder.Platform.Windows.Native.NativeMethods;

namespace ScreenRecorder.Platform.Windows.Input;

/// <summary>Buttons, wheel and raw moves from a low-level mouse hook; positions in physical pixels.</summary>
public sealed class LowLevelMouseSource : IMouseSource
{
    private LowLevelMouseProc? _proc; // keep the delegate alive while hooked
    private Action<MouseEvent> _onEvent = _ => { };
    private bool _rawMoves;
    private Thread? _thread;
    private uint _threadId;
    private volatile bool _stop;

    public string? Error { get; private set; }

    public void Start(Action<MouseEvent> onEvent, bool rawMoves)
    {
        _onEvent = onEvent;
        _rawMoves = rawMoves;
        var ready = new ManualResetEventSlim();
        _thread = new Thread(() => HookLoop(ready)) { IsBackground = true, Name = "Mouse hook" };
        _thread.Start();
        ready.Wait(3000);
    }

    public bool TryGetPosition(out double x, out double y)
    {
        bool ok = GetPhysicalCursorPos(out var p);
        (x, y) = (p.X, p.Y);
        return ok;
    }

    private void HookLoop(ManualResetEventSlim ready)
    {
        _threadId = GetCurrentThreadId();
        _proc = HookProc;
        var hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandle(null), 0);
        if (hook == 0) Error = $"Mouse hook failed (Win32 error {Marshal.GetLastWin32Error()}). Buttons/wheel not recorded.";
        ready.Set();
        if (hook == 0) return;
        try
        {
            while (GetMessage(out _, 0, 0, 0) > 0) { }
        }
        finally { UnhookWindowsHookEx(hook); }
    }

    private nint HookProc(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && !_stop)
        {
            long now = Stopwatch.GetTimestamp();
            var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            int x = data.pt.X, y = data.pt.Y;
            short hi = (short)(data.mouseData >> 16);
            var xb = hi == 2 ? MouseButton.X2 : MouseButton.X1;
            switch ((int)wParam)
            {
                case WM_MOUSEMOVE: if (_rawMoves) _onEvent(new MouseEvent(now, MouseEventKind.Move, x, y)); break;
                case WM_LBUTTONDOWN: _onEvent(new MouseEvent(now, MouseEventKind.Down, x, y, MouseButton.Left)); break;
                case WM_LBUTTONUP: _onEvent(new MouseEvent(now, MouseEventKind.Up, x, y, MouseButton.Left)); break;
                case WM_RBUTTONDOWN: _onEvent(new MouseEvent(now, MouseEventKind.Down, x, y, MouseButton.Right)); break;
                case WM_RBUTTONUP: _onEvent(new MouseEvent(now, MouseEventKind.Up, x, y, MouseButton.Right)); break;
                case WM_MBUTTONDOWN: _onEvent(new MouseEvent(now, MouseEventKind.Down, x, y, MouseButton.Middle)); break;
                case WM_MBUTTONUP: _onEvent(new MouseEvent(now, MouseEventKind.Up, x, y, MouseButton.Middle)); break;
                case WM_XBUTTONDOWN: _onEvent(new MouseEvent(now, MouseEventKind.Down, x, y, xb)); break;
                case WM_XBUTTONUP: _onEvent(new MouseEvent(now, MouseEventKind.Up, x, y, xb)); break;
                case WM_MOUSEWHEEL: _onEvent(new MouseEvent(now, MouseEventKind.Wheel, x, y, WheelDelta: hi)); break;
                case WM_MOUSEHWHEEL: _onEvent(new MouseEvent(now, MouseEventKind.HWheel, x, y, WheelDelta: hi)); break;
            }
        }
        return CallNextHookEx(0, nCode, wParam, lParam);
    }

    public void Stop()
    {
        if (_stop) return;
        _stop = true;
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, 0, 0);
        _thread?.Join(2000);
    }

    public void Dispose() => Stop();
}
