using static ScreenRecorder.Platform.Windows.Native.NativeMethods;

namespace ScreenRecorder.Platform.Windows.Input;

/// <summary>Ctrl+Alt+R on its own message-loop thread, so it doesn't depend on any UI framework's window.</summary>
internal sealed class GlobalHotkey : IDisposable
{
    private const int HotkeyId = 0x5252;
    private readonly Thread _thread;
    private uint _threadId;

    private GlobalHotkey(Action pressed, ManualResetEventSlim ready, StrongBox registered)
    {
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            registered.Value = RegisterHotKey(0, HotkeyId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 'R');
            // GetMessage creates this thread's queue, but WM_QUIT may be posted before that: create it now.
            PeekMessage(out _, 0, 0, 0, 0);
            ready.Set();
            if (!registered.Value) return;
            try
            {
                while (GetMessage(out var m, 0, 0, 0) > 0)
                    if (m.message == WM_HOTKEY && m.wParam == HotkeyId) pressed();
            }
            finally { UnregisterHotKey(0, HotkeyId); }
        }) { IsBackground = true, Name = "Hotkey" };
    }

    private sealed class StrongBox { public volatile bool Value; }

    public static GlobalHotkey? Register(Action pressed)
    {
        using var ready = new ManualResetEventSlim();
        var ok = new StrongBox();
        var hotkey = new GlobalHotkey(pressed, ready, ok);
        hotkey._thread.Start();
        ready.Wait();
        return ok.Value ? hotkey : null;
    }

    public void Dispose()
    {
        PostThreadMessage(_threadId, WM_QUIT, 0, 0);
        _thread.Join(2000);
    }
}
