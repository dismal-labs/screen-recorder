using System.Diagnostics;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Platform.MacOS.Native;
using ScreenRecorder.Recording;

namespace ScreenRecorder.Platform.MacOS.Capture;

/// <summary>A display, part of one, or a window through ScreenCaptureKit. Frames are in pixels, areas in points.</summary>
internal sealed class MacScreenSource : IScreenSource
{
    private readonly PixelBufferHolder _frames = new();
    private readonly ScreenStream _stream;
    private readonly uint _window; // 0 for displays and regions
    private readonly object _areaLock = new();
    private RectI _area;
    private long _areaTime;
    private int _closed;
    private volatile string? _error;

    public int Width { get; }
    public int Height { get; }
    public double DisplayScale { get; }
    public string Description { get; }
    public IReadOnlyList<string> Warnings { get; } = [];
    public bool HasFrame => _frames.HasFrame;
    public string? Error => _error;
    public event Action? Closed;

    public MacScreenSource(ScreenCaptureRequest request)
    {
        using var pool = new ObjC.Pool();
        var monitors = MacTargets.Monitors();
        var content = ScreenStream.GetShareableContent();
        nint filter = 0, config = 0;
        try
        {
            CGRect? crop = null;
            var target = request.Target;
            switch (target.Kind)
            {
                case CaptureSourceKind.Window:
                    _window = (uint)target.Window!.Handle;
                    if (!MacTargets.TryGetWindowArea(_window, out _area)) throw new InvalidOperationException("The chosen window is no longer open.");
                    filter = ScreenStream.WindowFilter(content, _window);
                    int on = CaptureGeometry.BestMonitorIndex(_area, monitors.Select(m => m.Bounds).ToList());
                    DisplayScale = on >= 0 ? monitors[on].Scale : 1;
                    Description = target.Window.ToString();
                    break;
                case CaptureSourceKind.Region:
                    var region = target.Region!.Value;
                    int best = CaptureGeometry.BestMonitorIndex(region, monitors.Select(m => m.Bounds).ToList());
                    if (best < 0) throw new InvalidOperationException($"The region {region} is not on any display.");
                    var m = monitors[best];
                    _area = CaptureGeometry.ClampRegionToMonitor(region, m.Bounds) ?? throw new InvalidOperationException($"The region {region} is not on any display.");
                    if (_area != region) Warnings = [CaptureGeometry.ClippedWarning(region, _area)];
                    crop = new CGRect { X = _area.X - m.Bounds.X, Y = _area.Y - m.Bounds.Y, W = _area.Width, H = _area.Height };
                    filter = ScreenStream.DisplayFilter(content, (uint)m.Handle, request.ExcludeOwnWindows);
                    DisplayScale = m.Scale;
                    Description = $"Region {_area} on {m}";
                    break;
                default:
                    var monitor = monitors.FirstOrDefault(x => x.Handle == target.Monitor!.Handle) ?? throw new InvalidOperationException("The chosen display is no longer connected.");
                    _area = monitor.Bounds;
                    filter = ScreenStream.DisplayFilter(content, (uint)monitor.Handle, request.ExcludeOwnWindows);
                    DisplayScale = monitor.Scale;
                    Description = monitor.ToString();
                    break;
            }
            (Width, Height) = CaptureGeometry.EvenSize((int)Math.Round(_area.Width * DisplayScale), (int)Math.Round(_area.Height * DisplayScale));

            config = ObjC.New("SCStreamConfiguration");
            ObjC.Send(config, "setWidth:", Width);
            ObjC.Send(config, "setHeight:", Height);
            ObjC.Send(config, "setPixelFormat:", (nint)Mac.Bgra);
            ObjC.Send(config, "setShowsCursor:", request.CaptureCursor ? 1 : 0);
            ObjC.Send(config, "setQueueDepth:", 6);
            ObjC.Send(config, "setMinimumFrameInterval:", new CMTime(request.Rate.Denominator, request.Rate.Numerator));
            if (crop is { } c) ObjC.Send(config, "setSourceRect:", c);
            _stream = new ScreenStream(filter, config, ScreenStream.Screen, OnSample, OnStopped);
        }
        finally
        {
            ObjC.Release(filter);
            ObjC.Release(config);
            ObjC.Release(content);
        }
    }

    private void OnSample(nint sample)
    {
        // Buffers without an image only say that nothing changed.
        if (Mac.CMSampleBufferGetImageBuffer(sample) is not 0 and var image) _frames.Set(image);
    }

    private void OnStopped(string reason)
    {
        if (_window == 0 || MacTargets.TryGetWindowArea(_window, out _)) _error ??= "Screen capture stopped: " + reason;
        RaiseClosed();
    }

    private void RaiseClosed()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) Closed?.Invoke();
    }

    public void Start() => _stream.Start();

    public RectI CurrentArea()
    {
        if (_window == 0) return _area;
        lock (_areaLock)
        {
            // Asking the window server costs a round trip, so at most 125 times a second.
            if (_areaTime != 0 && Stopwatch.GetElapsedTime(_areaTime).TotalMilliseconds < 8) return _area;
            _areaTime = Stopwatch.GetTimestamp();
            if (MacTargets.TryGetWindowArea(_window, out var now)) _area = now;
            else RaiseClosed();
            return _area;
        }
    }

    public bool TryCopyLatest(Span<byte> destination, out bool isNew) => _frames.TryCopy(destination, Width, Height, out isNew);

    public void Dispose()
    {
        _stream.Dispose();
        _frames.Dispose();
    }
}
