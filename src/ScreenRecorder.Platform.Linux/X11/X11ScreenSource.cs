using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Recording;
using static ScreenRecorder.Platform.Linux.X11.Xlib;

namespace ScreenRecorder.Platform.Linux.X11;

/// <summary>
/// X11 capture: shared-memory grabs of the root window (monitor/region) or of a window's own off-screen
/// pixmap through XComposite, so a window is recorded even when it's covered. The grab happens when the pacer
/// asks for a frame, so every frame shows the screen at its own time. X11 never draws the pointer into
/// grabs; it's blended in from XFixes when the cursor is wanted in the video.
/// </summary>
internal sealed unsafe class X11ScreenSource : IScreenSource
{
    private readonly object _lock = new();
    private readonly bool _cursor;
    private readonly Action<string> _log;
    private readonly nuint _root, _window; // _window is 0 for monitor/region capture
    private nint _dpy, _areaDpy;
    private RectI _area;
    private volatile bool _disposed;

    // Current drawable and its shared-memory image
    private nuint _pixmap;
    private int _srcW, _srcH;
    private XShmSegmentInfo* _shm;
    private XImage* _image;
    private bool _useShm;
    private bool _hasFrame, _closed;

    public int Width { get; }
    public int Height { get; }
    public double DisplayScale { get; }
    public string Description { get; }
    public IReadOnlyList<string> Warnings { get; } = [];
    public bool HasFrame => _hasFrame;
    public string? Error { get; private set; }
    public event Action? Closed;

    public X11ScreenSource(ScreenCaptureRequest request)
    {
        _cursor = request.CaptureCursor;
        _log = request.Log;
        _dpy = Open();
        _areaDpy = Open(); // CurrentArea is called from other threads; a second connection avoids waiting for grabs
        try
        {
            _root = XDefaultRootWindow(_dpy);
            DisplayScale = X11Targets.Scale(_dpy);
            var target = request.Target;
            switch (target.Kind)
            {
                case CaptureSourceKind.Monitor:
                {
                    var m = target.Monitor ?? throw new InvalidOperationException("No monitor selected.");
                    // The layout may have changed since the list was filled.
                    m = X11Targets.Monitors(_dpy).FirstOrDefault(x => x.DeviceName == m.DeviceName)
                        ?? throw new InvalidOperationException($"Monitor '{m.DeviceName}' is no longer connected.");
                    _area = m.Bounds;
                    Description = m.DeviceName;
                    break;
                }
                case CaptureSourceKind.Window:
                {
                    var w = target.Window ?? throw new InvalidOperationException("No window selected.");
                    _window = (nuint)w.Handle;
                    _area = X11Targets.Bounds(_dpy, _window) ?? throw new InvalidOperationException("That window no longer exists.");
                    Description = $"{w.Title} ({w.ProcessName})";
                    if (XCompositeQueryExtension(_dpy, out _, out _) == 0)
                        throw new PlatformNotSupportedException("The X server has no Composite extension, which window capture needs. Record the screen or a region instead.");
                    XCompositeRedirectWindow(_dpy, _window, 0 /* automatic */);
                    break;
                }
                default:
                {
                    var region = target.Region ?? throw new InvalidOperationException("No region selected.");
                    var monitors = X11Targets.Monitors(_dpy).Select(m => m.Bounds).ToList();
                    int idx = CaptureGeometry.BestMonitorIndex(region, monitors);
                    if (idx < 0) throw new InvalidOperationException("The selected region is not on any monitor.");
                    _area = CaptureGeometry.ClampRegionToMonitor(region, monitors[idx])
                            ?? throw new InvalidOperationException("The selected region is too small.");
                    if (_area != region) Warnings = [CaptureGeometry.ClippedWarning(region, _area)];
                    Description = $"Region {_area}";
                    break;
                }
            }
            (Width, Height) = CaptureGeometry.EvenSize(_area.Width, _area.Height);
            _area = _area with { Width = Width, Height = Height };
            if (_window != 0) _last = new byte[Width * Height * 4];
            if (_cursor && XFixesQueryExtension(_dpy, out _, out _) == 0)
                Warnings = [.. Warnings, "The X server has no XFixes extension, so the cursor can't be drawn into the video."];
            _useShm = XShmQueryExtension(_dpy) != 0;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Start()
    {
        var buffer = new byte[Width * Height * 4];
        if (!TryCopyLatest(buffer, out _))
            throw new InvalidOperationException(Error ?? "The X server didn't return an image for this source.");
    }

    public RectI CurrentArea()
    {
        if (_window == 0) return _area;
        lock (_areaLock)
        {
            if (!_disposed && X11Targets.Bounds(_areaDpy, _window) is { } b) _area = b with { Width = Width, Height = Height };
            return _area;
        }
    }
    private readonly object _areaLock = new();

    public bool TryCopyLatest(Span<byte> destination, out bool isNew)
    {
        isNew = false;
        lock (_lock)
        {
            if (_disposed) return false;
            if (_closed || (_window != 0 && !UpdateWindowPixmap())) return CopyLast(destination);

            int x = _window == 0 ? _area.X : 0, y = _window == 0 ? _area.Y : 0;
            int w = _window == 0 ? Width : Math.Min(Width, _srcW), h = _window == 0 ? Height : Math.Min(Height, _srcH);
            nuint drawable = _window == 0 ? _root : _pixmap;
            var image = Grab(drawable, x, y, w, h);
            if (image is null) return CopyLast(destination);
            if (image->BitsPerPixel != 32)
            {
                Error ??= $"This display uses {image->BitsPerPixel} bits per pixel; only 24/32-bit colour can be recorded.";
                return false;
            }
            if (_cursor) DrawCursor(image, w, h);
            isNew = CopyRows(image, w, h, destination) || !_hasFrame;
            _hasFrame = true;
            if (_last is not null && isNew) destination[.._last.Length].CopyTo(_last);
            if (!_useShm) XDestroyImage(image);
            return true;
        }
    }

    /// <summary>The last good frame of a window, held while it's minimised or after it's closed.</summary>
    private byte[]? _last;

    private bool CopyLast(Span<byte> destination)
    {
        if (!_hasFrame || _last is null) return false;
        _last.CopyTo(destination);
        return true;
    }

    /// <summary>Keeps the pixmap in step with the window, which gets a new one whenever it's resized or re-mapped.</summary>
    private bool UpdateWindowPixmap()
    {
        if (XGetWindowAttributes(_dpy, _window, out var a) == 0)
        {
            _closed = true;
            Error ??= "The captured window was closed.";
            Closed?.Invoke();
            return false;
        }
        if (a.MapState != 2) // minimised: it has no contents, so hold the last frame
        {
            ReleasePixmap();
            return false;
        }
        if (_pixmap != 0 && a.Width == _srcW && a.Height == _srcH) return true;
        ReleasePixmap();
        nuint pixmap = 0;
        if (Try(_dpy, () => pixmap = XCompositeNameWindowPixmap(_dpy, _window)) != 0) return false;
        _pixmap = pixmap;
        (_srcW, _srcH) = (a.Width, a.Height);
        _windowVisual = a.Visual;
        _windowDepth = a.Depth;
        return true;
    }
    private nint _windowVisual;
    private int _windowDepth;

    private void ReleasePixmap()
    {
        if (_pixmap != 0) XFreePixmap(_dpy, _pixmap);
        _pixmap = 0;
        (_srcW, _srcH) = (0, 0);
    }

    private XImage* Grab(nuint drawable, int x, int y, int w, int h)
    {
        if (_useShm)
        {
            if (_image is null || _image->Width != w || _image->Height != h) CreateShmImage(w, h);
            if (_useShm) return XShmGetImage(_dpy, drawable, _image, x, y, AllPlanes) != 0 ? _image : null;
        }
        return XGetImage(_dpy, drawable, x, y, (uint)w, (uint)h, AllPlanes, ZPixmap);
    }

    private void CreateShmImage(int w, int h)
    {
        FreeShmImage();
        int screen = XDefaultScreen(_dpy);
        var visual = _window != 0 ? _windowVisual : XDefaultVisual(_dpy, screen);
        int depth = _window != 0 ? _windowDepth : XDefaultDepth(_dpy, screen);
        _shm = (XShmSegmentInfo*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(XShmSegmentInfo));
        _image = XShmCreateImage(_dpy, visual, (uint)depth, ZPixmap, 0, _shm, (uint)w, (uint)h);
        bool ok = false;
        if (_image is not null)
        {
            _shm->ShmId = shmget(0 /* IPC_PRIVATE */, (nuint)((long)_image->BytesPerLine * h), 0x200 /* IPC_CREAT */ | 0x180 /* 0600 */);
            if (_shm->ShmId >= 0)
            {
                _shm->ShmAddr = shmat(_shm->ShmId, 0, 0);
                if (_shm->ShmAddr != -1)
                {
                    _image->Data = (byte*)_shm->ShmAddr;
                    var shm = _shm;
                    ok = Try(_dpy, () => XShmAttach(_dpy, shm)) == 0;
                }
                else _shm->ShmAddr = 0;
                shmctl(_shm->ShmId, 0 /* IPC_RMID */, 0); // freed once both sides have detached
            }
        }
        if (ok) { _shmAttached = true; return; }
        _log("X shared memory isn't available (remote display?), so frames are copied over the connection, which is slower.");
        FreeShmImage();
        _useShm = false;
    }
    private bool _shmAttached;

    private void FreeShmImage()
    {
        if (_image is not null)
        {
            if (_shmAttached) { XShmDetach(_dpy, _shm); XSync(_dpy, 0); }
            _image->Data = null; // not malloc'ed
            XDestroyImage(_image);
            _image = null;
        }
        if (_shm is not null)
        {
            if (_shm->ShmAddr != 0) shmdt(_shm->ShmAddr);
            System.Runtime.InteropServices.NativeMemory.Free(_shm);
            _shm = null;
        }
        _shmAttached = false;
    }

    private void DrawCursor(XImage* image, int w, int h)
    {
        var c = XFixesGetCursorImage(_dpy);
        if (c is null) return;
        try
        {
            int ox, oy;
            if (_window == 0) (ox, oy) = (_area.X, _area.Y);
            else if (XTranslateCoordinates(_dpy, _window, _root, 0, 0, out ox, out oy, out _) == 0) return;
            int left = c->X - c->XHot - ox, top = c->Y - c->YHot - oy;
            CursorBlend.Premultiplied(image->Data, image->BytesPerLine, w, h, left, top, c->Width, c->Height,
                (px, py) => (uint)c->Pixels[py * c->Width + px]);
        }
        finally { XFree((nint)c); }
    }

    /// <summary>Copies the image (padding to the output size). Returns whether anything differs from what was there.</summary>
    private bool CopyRows(XImage* image, int w, int h, Span<byte> destination)
    {
        int rowBytes = Width * 4, valid = w * 4;
        bool changed = false;
        for (int y = 0; y < Height; y++)
        {
            var dst = destination.Slice(y * rowBytes, rowBytes);
            if (y >= h) { dst.Clear(); continue; }
            var src = new ReadOnlySpan<byte>(image->Data + (long)y * image->BytesPerLine, valid);
            // The pacer passes the same buffer every time, so this also detects unchanged frames cheaply.
            if (!changed && src.SequenceEqual(dst[..valid])) continue;
            changed = true;
            src.CopyTo(dst);
            if (valid < rowBytes) dst[valid..].Clear();
        }
        return changed;
    }

    public void Dispose()
    {
        lock (_lock)
        lock (_areaLock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_dpy != 0)
            {
                ReleasePixmap();
                FreeShmImage();
                if (_window != 0) XCompositeUnredirectWindow(_dpy, _window, 0);
            }
            Close(_dpy);
            Close(_areaDpy);
            _dpy = _areaDpy = 0;
        }
    }
}
