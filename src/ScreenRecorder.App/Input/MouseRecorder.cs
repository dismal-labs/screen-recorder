using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ScreenRecorder.App.Recording;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Timing;
using static ScreenRecorder.App.Native.NativeMethods;

namespace ScreenRecorder.App.Input;

/// <summary>
/// Records the mouse as a separate data track: a regular position sample stream (fixed Hz, on the master
/// clock) plus button / wheel events (and optionally every raw move) from a low-level mouse hook.
/// </summary>
public sealed class MouseRecorder : IDisposable
{
    private readonly SessionClock _clock;
    private readonly int _sampleHz;
    private readonly bool _rawMoves;
    private readonly BlockingCollection<MouseEvent> _queue = new(new ConcurrentQueue<MouseEvent>(), 200_000);
    private LowLevelMouseProc? _proc; // keep the delegate alive while hooked
    private Thread? _hookThread, _samplerThread, _writerThread;
    private uint _hookThreadId;
    private volatile bool _stop;
    private MouseTrackWriter? _writer;

    public long Rows => _writer?.Rows ?? 0;
    public long Dropped { get; private set; }
    public string? Error { get; private set; }

    public MouseRecorder(SessionClock clock, int sampleHz, bool rawMoves)
    {
        _clock = clock;
        _sampleHz = sampleHz;
        _rawMoves = rawMoves;
    }

    public void Start(MouseTrackWriter writer)
    {
        _writer = writer;
        _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "Mouse writer" };
        _writerThread.Start();

        var hookReady = new ManualResetEventSlim();
        _hookThread = new Thread(() => HookLoop(hookReady)) { IsBackground = true, Name = "Mouse hook" };
        _hookThread.Start();
        hookReady.Wait(3000);

        if (_sampleHz > 0)
        {
            _samplerThread = new Thread(SamplerLoop) { IsBackground = true, Name = "Mouse sampler" };
            _samplerThread.Start();
        }
    }

    private void Enqueue(in MouseEvent e)
    {
        if (!_queue.TryAdd(e)) Dropped++;
    }

    private void HookLoop(ManualResetEventSlim ready)
    {
        _hookThreadId = GetCurrentThreadId();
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
                case WM_MOUSEMOVE: if (_rawMoves) Enqueue(new MouseEvent(now, MouseEventKind.Move, x, y)); break;
                case WM_LBUTTONDOWN: Enqueue(new MouseEvent(now, MouseEventKind.Down, x, y, MouseButton.Left)); break;
                case WM_LBUTTONUP: Enqueue(new MouseEvent(now, MouseEventKind.Up, x, y, MouseButton.Left)); break;
                case WM_RBUTTONDOWN: Enqueue(new MouseEvent(now, MouseEventKind.Down, x, y, MouseButton.Right)); break;
                case WM_RBUTTONUP: Enqueue(new MouseEvent(now, MouseEventKind.Up, x, y, MouseButton.Right)); break;
                case WM_MBUTTONDOWN: Enqueue(new MouseEvent(now, MouseEventKind.Down, x, y, MouseButton.Middle)); break;
                case WM_MBUTTONUP: Enqueue(new MouseEvent(now, MouseEventKind.Up, x, y, MouseButton.Middle)); break;
                case WM_XBUTTONDOWN: Enqueue(new MouseEvent(now, MouseEventKind.Down, x, y, xb)); break;
                case WM_XBUTTONUP: Enqueue(new MouseEvent(now, MouseEventKind.Up, x, y, xb)); break;
                case WM_MOUSEWHEEL: Enqueue(new MouseEvent(now, MouseEventKind.Wheel, x, y, WheelDelta: hi)); break;
                case WM_MOUSEHWHEEL: Enqueue(new MouseEvent(now, MouseEventKind.HWheel, x, y, WheelDelta: hi)); break;
            }
        }
        return CallNextHookEx(0, nCode, wParam, lParam);
    }

    private void SamplerLoop()
    {
        SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_HIGHEST);
        var rate = new FrameRate(_sampleHz);
        var freq = _clock.Frequency;
        // Samples sit on the session grid: sample k is at T0 + k/Hz.
        long k = Math.Max(0, rate.FrameIndexAt(_clock.Clock.Now - _clock.T0, freq) + 1);
        while (!_stop)
        {
            long target = _clock.T0 + rate.TicksForFrame(k, freq);
            if (_clock.StopTicks is { } stop && target >= stop) break;
            if (!Timing.WaitUntil(_clock.Clock, target, () => _stop)) break;
            if (GetPhysicalCursorPos(out var p))
                Enqueue(new MouseEvent(target, MouseEventKind.Sample, p.X, p.Y));
            k = Math.Max(k + 1, rate.FrameIndexAt(_clock.Clock.Now - _clock.T0, freq) + 1);
        }
    }

    private void WriterLoop()
    {
        foreach (var e in _queue.GetConsumingEnumerable())
            _writer!.Write(e);
        _writer!.Flush();
    }

    public void Stop()
    {
        _stop = true;
        if (_hookThreadId != 0) PostThreadMessage(_hookThreadId, WM_QUIT, 0, 0);
        _hookThread?.Join(2000);
        _samplerThread?.Join(2000);
        _queue.CompleteAdding();
        _writerThread?.Join(10000);
        _writer?.Dispose();
    }

    public void Dispose()
    {
        if (!_stop) Stop();
        _queue.Dispose();
    }
}
