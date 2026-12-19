using System.Diagnostics;
using System.Text;
using ScreenRecorder.App.Native;
using ScreenRecorder.Core.Mouse;
using static ScreenRecorder.App.Native.NativeMethods;

namespace ScreenRecorder.App.Capture;

public sealed record MonitorTarget(nint Handle, string DeviceName, RectI Bounds, bool IsPrimary)
{
    public override string ToString() =>
        $"{(IsPrimary ? "★ " : "")}{DeviceName.Replace(@"\\.\", "")}  {Bounds.Width}x{Bounds.Height} at {Bounds.X},{Bounds.Y}";
}

public sealed record WindowTarget(nint Handle, string Title, string ProcessName, bool IsBrowser)
{
    public override string ToString() => $"{(IsBrowser ? "[Browser] " : "")}{Title}  —  {ProcessName}";
}

public static class CaptureTargets
{
    private static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "arc", "iexplore", "chromium",
        "librewolf", "waterfox", "thorium", "zen", "floorp", "yandex", "msedgewebview2",
    };

    public static List<MonitorTarget> Monitors()
    {
        var list = new List<MonitorTarget>();
        EnumDisplayMonitors(0, 0, (nint h, nint _, ref RECT _, nint _) =>
        {
            var info = new MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(h, ref info))
            {
                var r = info.rcMonitor;
                list.Add(new MonitorTarget(h, info.szDevice, new RectI(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top),
                    (info.dwFlags & MONITORINFOF_PRIMARY) != 0));
            }
            return true;
        }, 0);
        return list.OrderByDescending(m => m.IsPrimary).ThenBy(m => m.Bounds.X).ToList();
    }

    public static List<WindowTarget> Windows(nint excludeOwn)
    {
        var list = new List<WindowTarget>();
        var procNames = new Dictionary<uint, string>();
        EnumWindows((hwnd, _) =>
        {
            if (hwnd == excludeOwn || !IsWindowVisible(hwnd)) return true;
            if (GetAncestor(hwnd, 3 /* GA_ROOTOWNER */) != hwnd) return true;
            if (((long)GetWindowLongPtr(hwnd, GWL_EXSTYLE) & WS_EX_TOOLWINDOW) != 0) return true;
            if (DwmGetWindowAttributeInt(hwnd, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            int len = GetWindowTextLength(hwnd);
            if (len == 0) return true;
            var sb = new StringBuilder(len + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            var title = sb.ToString();
            if (title is "Program Manager" or "Windows Input Experience") return true;

            GetWindowThreadProcessId(hwnd, out var pid);
            if (!procNames.TryGetValue(pid, out var name))
            {
                try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName; }
                catch (Exception) { name = "?"; }
                procNames[pid] = name;
            }
            list.Add(new WindowTarget(hwnd, title, name, Browsers.Contains(name)));
            return true;
        }, 0);
        return list.OrderByDescending(w => w.IsBrowser).ThenBy(w => w.ProcessName).ThenBy(w => w.Title).ToList();
    }

    /// <summary>The window's visible bounds (without the invisible resize border), matching what WGC captures.</summary>
    public static RectI? WindowBounds(nint hwnd)
    {
        if (!IsWindow(hwnd)) return null;
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var r, System.Runtime.InteropServices.Marshal.SizeOf<RECT>()) != 0)
            return null;
        return new RectI(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
    }
}
