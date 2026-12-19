using System.Diagnostics;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Platform.Linux.Input;
using ScreenRecorder.Recording;

namespace ScreenRecorder.Platform.Linux.Wayland;

/// <summary>A monitor or window chosen in the desktop's own dialog, streamed through PipeWire.</summary>
internal sealed class WaylandScreenSource : IScreenSource
{
    private readonly ScreenCastPortal _portal;
    private readonly PipeWireStream _stream;
    private readonly bool _drawCursor;
    private readonly RectI _area;
    private long _lastVersion = -1;
    private int _closed;
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    /// <summary>Output scaling: the stream is in pixels, the portal's size in the desktop's scaled units.</summary>
    public double DisplayScale { get; }
    public string Description { get; }
    public IReadOnlyList<string> Warnings { get; }
    public bool HasFrame => _stream.HasFrame;
    public string? Error => _stream.Error ?? _error;
    private string? _error;
    public event Action? Closed;

    /// <summary>The compositor reports the pointer, so a mouse track can be recorded.</summary>
    public bool ReportsCursor { get; }

    private WaylandScreenSource(ScreenCastPortal portal, PipeWireStream stream, PortalStream info, bool captureCursor)
    {
        (_portal, _stream) = (portal, stream);
        ReportsCursor = info.Cursor == PortalCursor.Metadata;
        _drawCursor = captureCursor && ReportsCursor;
        var (w, h) = stream.Size;
        (Width, Height) = CaptureGeometry.EvenSize(w, h);
        // Pixels of the stream, offset by the monitor's position if it's known.
        var (x, y) = info.Position ?? (0, 0);
        _area = new RectI(x, y, Width, Height);
        DisplayScale = info.Size is { Width: > 0 } s ? Math.Clamp(Math.Round((double)w / s.Width, 2), 1, 8) : 1;
        Description = info.SourceType == 2 ? "Window chosen in the desktop's dialog" : "Monitor chosen in the desktop's dialog";
        Warnings = captureCursor && info.Cursor == PortalCursor.Hidden
            ? ["This desktop's portal can't capture the cursor, so it isn't in the video."] : [];
        stream.Ended += OnClosed;
        portal.SessionClosed += () => { _error ??= "Screen sharing was stopped from the desktop."; OnClosed(); };
    }

    private void OnClosed()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0) Closed?.Invoke();
    }

    public static WaylandScreenSource Open(ScreenCaptureRequest request, CancellationToken ct)
    {
        if (request.Target.Kind == CaptureSourceKind.Region)
            throw new PlatformNotSupportedException("Regions can't be recorded on Wayland. Record a monitor or a window instead.");
        request.Log("Choose what to record in the desktop's screen-sharing dialog…");
        var (portal, info) = ScreenCastPortal.OpenAsync(request.Target.Kind == CaptureSourceKind.Window, request.CaptureCursor, ct).GetAwaiter().GetResult();
        PipeWireStream? stream = null;
        try
        {
            var remote = portal.OpenPipeWireRemoteAsync().GetAwaiter().GetResult();
            stream = PipeWireStream.Connect(remote, info.NodeId, info.Cursor == PortalCursor.Metadata);
            return new WaylandScreenSource(portal, stream, info, request.CaptureCursor);
        }
        catch
        {
            stream?.Dispose();
            portal.Dispose();
            throw;
        }
    }

    public void Start() { } // the stream has been running since the user chose it

    public RectI CurrentArea() => _area;

    public bool TryCopyLatest(Span<byte> destination, out bool isNew)
    {
        isNew = false;
        if (_disposed || !_stream.TryCopy(destination, Width, Height, _drawCursor, out var version)) return false;
        isNew = version != _lastVersion;
        _lastVersion = version;
        return true;
    }

    public bool TryGetCursor(out double x, out double y)
    {
        (x, y) = (0, 0);
        if (_disposed || !_stream.TryGetCursor(out var cx, out var cy)) return false;
        (x, y) = (_area.X + cx, _area.Y + cy);
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stream.Dispose();
        _portal.Dispose();
    }
}

/// <summary>Positions from the capture stream's cursor metadata; buttons from evdev if the user may read it.</summary>
internal sealed class WaylandMouseSource(WaylandScreenSource screen) : IMouseSource
{
    private readonly EvdevButtons _buttons = new();
    private Thread? _mover;
    private volatile bool _stop;

    public string? Error { get; private set; }
    public string? Warning { get; private set; }

    public void Start(Action<MouseEvent> onEvent, bool rawMoves)
    {
        if (!screen.ReportsCursor)
            Error = "This desktop's portal doesn't report the pointer position, so the mouse track is empty.";
        else if (!EvdevButtons.IsAvailable())
            Warning = "Clicks and wheel aren't recorded: Wayland hides them from apps, and /dev/input isn't readable (add your user to the 'input' group to record them).";
        if (!screen.ReportsCursor) return;
        _buttons.Start(onEvent, () => screen.TryGetCursor(out var x, out var y) ? (x, y) : null);
        if (!rawMoves) return;
        _mover = new Thread(() =>
        {
            (double, double) last = (double.NaN, 0);
            while (!_stop)
            {
                if (screen.TryGetCursor(out var x, out var y) && (x, y) != last)
                {
                    last = (x, y);
                    onEvent(new MouseEvent(Stopwatch.GetTimestamp(), MouseEventKind.Move, x, y));
                }
                Thread.Sleep(1);
            }
        }) { IsBackground = true, Name = "Wayland pointer" };
        _mover.Start();
    }

    public bool TryGetPosition(out double x, out double y) => screen.TryGetCursor(out x, out y);

    public void Stop()
    {
        _stop = true;
        _mover?.Join(1000);
        _buttons.Dispose();
    }

    public void Dispose() => Stop();
}
