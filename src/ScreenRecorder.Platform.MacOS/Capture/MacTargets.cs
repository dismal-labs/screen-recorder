using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Platform.MacOS.Native;
using ScreenRecorder.Recording;

namespace ScreenRecorder.Platform.MacOS.Capture;

/// <summary>Displays and windows. Coordinates are points with the origin at the top left of the main display.</summary>
internal static class MacTargets
{
    private const uint OnScreenOnly = 1, IncludingWindow = 8, ExcludeDesktop = 16;

    public static RectI Round(CGRect r) => new((int)Math.Round(r.X), (int)Math.Round(r.Y), (int)Math.Round(r.W), (int)Math.Round(r.H));

    public static List<MonitorTarget> Monitors()
    {
        using var pool = new ObjC.Pool();
        var names = new Dictionary<uint, string>();
        foreach (var screen in ObjC.Items(ObjC.Send(ObjC.Class("NSScreen"), "screens")))
        {
            var id = ObjC.Get(ObjC.Send(screen, "deviceDescription"), "NSScreenNumber");
            if (id != 0 && ObjC.ToStr(ObjC.Send(screen, "localizedName")) is { Length: > 0 } name)
                names[(uint)ObjC.Send(id, "unsignedIntValue")] = name;
        }
        uint main = Mac.CGMainDisplayID();
        return Mac.Displays().Select((id, i) => new MonitorTarget((nint)id, names.GetValueOrDefault(id, $"Display {i + 1}"),
            Round(Mac.CGDisplayBounds(id)), id == main, Mac.DisplayScale(id))).OrderByDescending(m => m.IsPrimary).ToList();
    }

    public static List<WindowTarget> Windows()
    {
        using var pool = new ObjC.Pool();
        var list = new List<WindowTarget>();
        var infos = Mac.CGWindowListCopyWindowInfo(OnScreenOnly | ExcludeDesktop, 0);
        if (infos == 0) return list;
        try
        {
            foreach (var w in ObjC.Items(infos))
            {
                if (Int(w, "kCGWindowLayer") != 0 || Int(w, "kCGWindowOwnerPID") == Environment.ProcessId) continue;
                if (!TryBounds(w, out var r) || r.Width < 50 || r.Height < 50) continue;
                var app = ObjC.ToStr(ObjC.Get(w, "kCGWindowOwnerName")) ?? "";
                // Titles are hidden from apps without the Screen Recording permission.
                var title = ObjC.ToStr(ObjC.Get(w, "kCGWindowName"));
                list.Add(new WindowTarget((nint)Int(w, "kCGWindowNumber"), string.IsNullOrEmpty(title) ? app : title, app, WindowTarget.IsBrowserProcess(app)));
            }
        }
        finally { Mac.CFRelease(infos); }
        return WindowTarget.Sort(list);
    }

    public static bool TryGetWindowArea(uint id, out RectI area)
    {
        using var pool = new ObjC.Pool();
        area = default;
        var infos = Mac.CGWindowListCopyWindowInfo(IncludingWindow, id);
        if (infos == 0) return false;
        try { return ObjC.Items(infos).FirstOrDefault() is not 0 and var w && TryBounds(w, out area); }
        finally { Mac.CFRelease(infos); }
    }

    private static long Int(nint dict, string key) => ObjC.Get(dict, key) is not 0 and var n ? ObjC.Send(n, "longLongValue") : 0;

    private static bool TryBounds(nint window, out RectI bounds)
    {
        bounds = default;
        if (ObjC.Get(window, "kCGWindowBounds") is not (not 0 and var dict) || Mac.CGRectMakeWithDictionaryRepresentation(dict, out var r) == 0) return false;
        bounds = Round(r);
        return true;
    }
}
