using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Platform.Windows.Native;
using ScreenRecorder.Recording;

namespace ScreenRecorder.Platform.Windows.Capture;

/// <summary>Turns a monitor, window or region target into a Windows.Graphics.Capture source.</summary>
internal static class ScreenSources
{
    public static WgcFrameSource Open(ScreenCaptureRequest request)
    {
        if (!WgcFrameSource.IsSupported) throw new PlatformNotSupportedException("Windows.Graphics.Capture is not supported (requires Windows 10 1903+).");
        var target = request.Target;
        switch (target.Kind)
        {
            case CaptureSourceKind.Monitor:
            {
                var m = target.Monitor ?? throw new InvalidOperationException("No monitor selected.");
                var item = WinRtInterop.CreateItemForMonitor(m.Handle);
                var (w, h) = CaptureGeometry.EvenSize(item.Size.Width, item.Size.Height);
                var area = m.Bounds with { Width = w, Height = h };
                return new WgcFrameSource(item, w, h, null, request.CaptureCursor, request.HideBorder)
                {
                    AreaProvider = () => area,
                    DisplayScale = ScaleOf(area),
                    Description = m.DeviceName,
                };
            }
            case CaptureSourceKind.Window:
            {
                var win = target.Window ?? throw new InvalidOperationException("No window selected.");
                var item = WinRtInterop.CreateItemForWindow(win.Handle);
                var (w, h) = CaptureGeometry.EvenSize(item.Size.Width, item.Size.Height);
                var last = (CaptureTargets.WindowBounds(win.Handle) ?? new RectI(0, 0, w, h)) with { Width = w, Height = h };
                return new WgcFrameSource(item, w, h, null, request.CaptureCursor, request.HideBorder)
                {
                    DisplayScale = ScaleOf(last),
                    AreaProvider = () =>
                    {
                        if (CaptureTargets.WindowBounds(win.Handle) is { } b) last = b with { Width = w, Height = h };
                        return last;
                    },
                    Description = $"{win.Title} ({win.ProcessName})",
                };
            }
            default:
            {
                var region = target.Region ?? throw new InvalidOperationException("No region selected.");
                var monitors = CaptureTargets.Monitors();
                int idx = CaptureGeometry.BestMonitorIndex(region, monitors.Select(m => m.Bounds).ToList());
                if (idx < 0) throw new InvalidOperationException("The selected region is not on any monitor.");
                var mon = monitors[idx];
                var clamped = CaptureGeometry.ClampRegionToMonitor(region, mon.Bounds)
                              ?? throw new InvalidOperationException("The selected region is too small.");
                var item = WinRtInterop.CreateItemForMonitor(mon.Handle);
                var crop = new RectI(clamped.X - mon.Bounds.X, clamped.Y - mon.Bounds.Y, clamped.Width, clamped.Height);
                return new WgcFrameSource(item, clamped.Width, clamped.Height, crop, request.CaptureCursor, request.HideBorder)
                {
                    AreaProvider = () => clamped,
                    DisplayScale = mon.Scale,
                    Description = $"Region {clamped}",
                    Warnings = clamped == region ? [] : [CaptureGeometry.ClippedWarning(region, clamped)],
                };
            }
        }
    }

    private static double ScaleOf(RectI area) => NativeMethods.DisplayScaleAt(area.X + area.Width / 2, area.Y + area.Height / 2);
}
