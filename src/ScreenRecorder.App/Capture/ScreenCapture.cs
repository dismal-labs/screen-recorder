using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Session;

namespace ScreenRecorder.App.Capture;

/// <summary>What to capture for the screen track, resolved from live handles chosen in the UI.</summary>
public sealed record ScreenTarget(CaptureSourceKind Kind, MonitorTarget? Monitor, WindowTarget? Window, RectI? Region);

/// <summary>A capture source for a <see cref="ScreenTarget"/>, shared by the recorder and the layout preview.</summary>
/// <param name="Area">The captured area in virtual-desktop pixels (follows a window as it moves).</param>
/// <param name="Warning">Set when the request had to be adjusted.</param>
public sealed record ScreenCapture(WgcFrameSource Source, Func<RectI> Area, string? Warning)
{
    /// <summary>Creates the source without starting it. Call from a background (MTA) thread.</summary>
    public static ScreenCapture Create(ScreenTarget target, bool captureCursor, bool hideBorder)
    {
        if (!WgcFrameSource.IsSupported) throw new PlatformNotSupportedException("Windows.Graphics.Capture is not supported (requires Windows 10 1903+).");
        switch (target.Kind)
        {
            case CaptureSourceKind.Monitor:
            {
                var m = target.Monitor ?? throw new InvalidOperationException("No monitor selected.");
                var item = WinRtInterop.CreateItemForMonitor(m.Handle);
                var (w, h) = CaptureGeometry.EvenSize(item.Size.Width, item.Size.Height);
                var area = m.Bounds with { Width = w, Height = h };
                return new(new WgcFrameSource(item, w, h, null, captureCursor, hideBorder), () => area, null);
            }
            case CaptureSourceKind.Window:
            {
                var win = target.Window ?? throw new InvalidOperationException("No window selected.");
                var item = WinRtInterop.CreateItemForWindow(win.Handle);
                var (w, h) = CaptureGeometry.EvenSize(item.Size.Width, item.Size.Height);
                var last = new RectI(0, 0, w, h);
                return new(new WgcFrameSource(item, w, h, null, captureCursor, hideBorder), () =>
                {
                    if (CaptureTargets.WindowBounds(win.Handle) is { } b) last = b with { Width = w, Height = h };
                    return last;
                }, null);
            }
            default:
            {
                var region = target.Region ?? throw new InvalidOperationException("No region selected.");
                var monitors = CaptureTargets.Monitors();
                int idx = CaptureGeometry.BestMonitorIndex(region, monitors.Select(m => m.Bounds).ToList());
                if (idx < 0) throw new InvalidOperationException("The selected region is not on any monitor.");
                var mon = monitors[idx];
                var clamped = CaptureGeometry.ClampRegionToMonitor(region, mon.Bounds)
                              ?? throw new InvalidOperationException("The selected region is not on any monitor.");
                var warning = clamped == region ? null
                    : $"Region {region} was clipped to {clamped} (regions must lie on a single monitor; sizes must be even).";
                var item = WinRtInterop.CreateItemForMonitor(mon.Handle);
                var crop = new RectI(clamped.X - mon.Bounds.X, clamped.Y - mon.Bounds.Y, clamped.Width, clamped.Height);
                return new(new WgcFrameSource(item, clamped.Width, clamped.Height, crop, captureCursor, hideBorder), () => clamped, warning);
            }
        }
    }
}
