using System.Globalization;
using System.Runtime.InteropServices;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Recording;
using static ScreenRecorder.Platform.Linux.X11.Xlib;

namespace ScreenRecorder.Platform.Linux.X11;

/// <summary>Monitors (RandR) and top-level windows (EWMH) of the X server.</summary>
internal static unsafe class X11Targets
{
    private static T WithDisplay<T>(Func<nint, T> f)
    {
        var dpy = Open();
        try { return f(dpy); }
        finally { Close(dpy); }
    }

    /// <summary>Desktop scaling from the Xft.dpi resource (X11 has one scale for all monitors).</summary>
    public static double Scale(nint dpy)
    {
        var s = Marshal.PtrToStringUTF8(XGetDefault(dpy, "Xft", "dpi"));
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var dpi) && dpi >= 48 ? dpi / 96 : 1;
    }

    public static List<MonitorTarget> Monitors() => WithDisplay(Monitors);

    public static List<MonitorTarget> Monitors(nint dpy)
    {
        var list = new List<MonitorTarget>();
        var root = XDefaultRootWindow(dpy);
        double scale = Scale(dpy);
        var mons = XRRGetMonitors(dpy, root, 1, out int count);
        if (mons is not null)
        {
            for (int i = 0; i < count; i++)
            {
                ref var m = ref mons[i];
                if (m.Width <= 0 || m.Height <= 0) continue;
                var namePtr = XGetAtomName(dpy, m.Name);
                var name = Marshal.PtrToStringUTF8(namePtr) ?? $"Monitor {i + 1}";
                if (namePtr != 0) XFree(namePtr);
                list.Add(new MonitorTarget(i, name, new RectI(m.X, m.Y, m.Width, m.Height), m.Primary != 0, scale));
            }
            XRRFreeMonitors(mons);
        }
        if (list.Count == 0 && XGetWindowAttributes(dpy, root, out var a) != 0)
            list.Add(new MonitorTarget(0, "Screen", new RectI(0, 0, a.Width, a.Height), true, scale));
        return list.OrderByDescending(m => m.IsPrimary).ThenBy(m => m.Bounds.X).ToList();
    }

    public static List<WindowTarget> Windows(nint exclude) => WithDisplay(dpy =>
    {
        var root = XDefaultRootWindow(dpy);
        var skipTypes = new[] { "_NET_WM_WINDOW_TYPE_DESKTOP", "_NET_WM_WINDOW_TYPE_DOCK", "_NET_WM_WINDOW_TYPE_SPLASH", "_NET_WM_WINDOW_TYPE_NOTIFICATION" }
            .Select(n => XInternAtom(dpy, n, 0)).ToHashSet();
        IEnumerable<nuint> ids = GetLongs(dpy, root, "_NET_CLIENT_LIST");
        if (!ids.Any()) ids = TopLevelChildren(dpy, root); // no EWMH window manager
        var list = new List<WindowTarget>();
        foreach (var w in ids)
        {
            if ((nint)w == exclude) continue;
            if (XGetWindowAttributes(dpy, w, out var a) == 0 || a.MapState != 2 /* IsViewable */ || a.Width < 16 || a.Height < 16) continue;
            if (GetLongs(dpy, w, "_NET_WM_WINDOW_TYPE").Any(skipTypes.Contains)) continue;
            var title = Title(dpy, w);
            if (string.IsNullOrWhiteSpace(title)) continue;
            var process = ProcessName(dpy, w);
            list.Add(new WindowTarget((nint)w, title, process, WindowTarget.IsBrowserProcess(process)));
        }
        return WindowTarget.Sort(list);
    });

    private static List<nuint> TopLevelChildren(nint dpy, nuint root)
    {
        var list = new List<nuint>();
        if (XQueryTree(dpy, root, out _, out _, out var children, out var count) == 0 || children is null) return list;
        for (uint i = 0; i < count; i++) list.Add(children[i]);
        XFree((nint)children);
        return list;
    }

    private static string? Title(nint dpy, nuint w)
    {
        if (GetText(dpy, w, "_NET_WM_NAME") is { Length: > 0 } t) return t;
        if (XFetchName(dpy, w, out var p) == 0 || p == 0) return null;
        var s = Marshal.PtrToStringUTF8(p);
        XFree(p);
        return s;
    }

    private static string ProcessName(nint dpy, nuint w)
    {
        // WM_CLASS is "instance\0Class\0". Sandboxed apps report PIDs from their own namespace, so prefer it.
        if (GetText(dpy, w, "WM_CLASS")?.Split('\0') is { Length: >= 1 } parts && parts[0].Length > 0) return parts[0];
        if (GetLongs(dpy, w, "_NET_WM_PID") is [var pid, ..])
            try { return File.ReadAllText($"/proc/{pid}/comm").Trim(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return "?";
    }

    public static bool Exists(nint window) => WithDisplay(dpy => XGetWindowAttributes(dpy, (nuint)window, out _) != 0);

    /// <summary>Position and size of a window's contents in root coordinates.</summary>
    public static RectI? Bounds(nint dpy, nuint window)
    {
        if (XGetWindowAttributes(dpy, window, out var a) == 0) return null;
        if (XTranslateCoordinates(dpy, window, XDefaultRootWindow(dpy), 0, 0, out var x, out var y, out _) == 0) return null;
        return new RectI(x, y, a.Width, a.Height);
    }
}
