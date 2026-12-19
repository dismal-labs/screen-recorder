using System.Runtime.InteropServices;

namespace ScreenRecorder.Platform.Linux.X11;

/// <summary>The parts of Xlib and its extensions used for capture. Structs follow the LP64 ABI (x86-64, arm64).</summary>
internal static unsafe partial class Xlib
{
    private const string X11 = "libX11.so.6", Ext = "libXext.so.6", Fixes = "libXfixes.so.3",
        Randr = "libXrandr.so.2", Composite = "libXcomposite.so.1", Xi = "libXi.so.6", C = "libc";

    public const int ZPixmap = 2;
    public static readonly nuint AllPlanes = nuint.MaxValue;

    [StructLayout(LayoutKind.Sequential)]
    public struct XImage
    {
        public int Width, Height, XOffset, Format;
        public byte* Data;
        public int ByteOrder, BitmapUnit, BitmapBitOrder, BitmapPad, Depth, BytesPerLine, BitsPerPixel;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XShmSegmentInfo
    {
        public nuint ShmSeg;
        public int ShmId;
        public nint ShmAddr;
        public int ReadOnly;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XRRMonitorInfo
    {
        public nuint Name;
        public int Primary, Automatic, NOutput, X, Y, Width, Height, MWidth, MHeight;
        public nuint* Outputs;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XFixesCursorImage
    {
        public short X, Y;
        public ushort Width, Height, XHot, YHot;
        public nuint Serial;
        public nuint* Pixels; // one premultiplied ARGB value per long
        public nuint Atom;
        public nint Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XWindowAttributes
    {
        public int X, Y, Width, Height, BorderWidth, Depth;
        public nint Visual;
        public nuint Root;
        public int Class, BitGravity, WinGravity, BackingStore;
        public nuint BackingPlanes, BackingPixel;
        public int SaveUnder;
        public nuint Colormap;
        public int MapInstalled, MapState;
        public nint AllEventMasks, YourEventMask, DoNotPropagateMask;
        public int OverrideRedirect;
        public nint Screen;
    }

    /// <summary>XGenericEventCookie, which shares the first fields with every XEvent.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 192)]
    public struct XEvent
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(32)] public int Extension;
        [FieldOffset(36)] public int EvType;
        [FieldOffset(48)] public nint Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct XIRawEvent
    {
        [FieldOffset(56)] public int Detail;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XIEventMask
    {
        public int DeviceId, MaskLen;
        public byte* Mask;
    }

    public const int GenericEvent = 35, KeyPress = 2;
    public const int XIAllMasterDevices = 1, XIRawButtonPress = 15, XIRawButtonRelease = 16, XIRawMotion = 17;

    [LibraryImport(X11)] public static partial int XInitThreads();
    [LibraryImport(X11)] public static partial nint XOpenDisplay(nint name);
    [LibraryImport(X11)] public static partial int XCloseDisplay(nint dpy);
    [LibraryImport(X11)] public static partial nuint XDefaultRootWindow(nint dpy);
    [LibraryImport(X11)] public static partial int XDefaultScreen(nint dpy);
    [LibraryImport(X11)] public static partial nint XDefaultVisual(nint dpy, int screen);
    [LibraryImport(X11)] public static partial int XDefaultDepth(nint dpy, int screen);
    [LibraryImport(X11)] public static partial int XSync(nint dpy, int discard);
    [LibraryImport(X11)] public static partial int XFree(nint data);
    [LibraryImport(X11)] public static partial int XPending(nint dpy);
    [LibraryImport(X11)] public static partial int XNextEvent(nint dpy, XEvent* ev);
    [LibraryImport(X11)] public static partial int XConnectionNumber(nint dpy);
    [LibraryImport(X11)] public static partial nint XSetErrorHandler(nint handler);
    [LibraryImport(X11, StringMarshalling = StringMarshalling.Utf8)] public static partial nuint XInternAtom(nint dpy, string name, int onlyIfExists);
    [LibraryImport(X11)] public static partial nint XGetAtomName(nint dpy, nuint atom);
    [LibraryImport(X11, StringMarshalling = StringMarshalling.Utf8)] public static partial nint XGetDefault(nint dpy, string program, string option);
    [LibraryImport(X11, StringMarshalling = StringMarshalling.Utf8)] public static partial int XQueryExtension(nint dpy, string name, out int opcode, out int firstEvent, out int firstError);
    [LibraryImport(X11)] public static partial int XGetWindowProperty(nint dpy, nuint w, nuint property, nint offset, nint length, int delete, nuint reqType,
        out nuint actualType, out int actualFormat, out nuint items, out nuint bytesAfter, out nint data);
    [LibraryImport(X11)] public static partial int XGetWindowAttributes(nint dpy, nuint w, out XWindowAttributes attrs);
    [LibraryImport(X11)] public static partial int XTranslateCoordinates(nint dpy, nuint src, nuint dst, int x, int y, out int dx, out int dy, out nuint child);
    [LibraryImport(X11)] public static partial int XQueryTree(nint dpy, nuint w, out nuint root, out nuint parent, out nuint* children, out uint count);
    [LibraryImport(X11)] public static partial int XFetchName(nint dpy, nuint w, out nint name);
    [LibraryImport(X11)] public static partial int XQueryPointer(nint dpy, nuint w, out nuint root, out nuint child, out int rx, out int ry, out int wx, out int wy, out uint mask);
    [LibraryImport(X11)] public static partial int XFreePixmap(nint dpy, nuint pixmap);
    [LibraryImport(X11)] public static partial XImage* XGetImage(nint dpy, nuint drawable, int x, int y, uint w, uint h, nuint planes, int format);
    [LibraryImport(X11)] public static partial int XDestroyImage(XImage* image);
    [LibraryImport(X11, StringMarshalling = StringMarshalling.Utf8)] public static partial nuint XStringToKeysym(string s);
    [LibraryImport(X11)] public static partial byte XKeysymToKeycode(nint dpy, nuint keysym);
    [LibraryImport(X11)] public static partial int XGrabKey(nint dpy, int keycode, uint modifiers, nuint window, int ownerEvents, int pointerMode, int keyboardMode);
    [LibraryImport(X11)] public static partial int XUngrabKey(nint dpy, int keycode, uint modifiers, nuint window);
    [LibraryImport(X11)] public static partial int XGetEventData(nint dpy, XEvent* cookie);
    [LibraryImport(X11)] public static partial void XFreeEventData(nint dpy, XEvent* cookie);

    [LibraryImport(Ext)] public static partial int XShmQueryExtension(nint dpy);
    [LibraryImport(Ext)] public static partial XImage* XShmCreateImage(nint dpy, nint visual, uint depth, int format, nint data, XShmSegmentInfo* info, uint w, uint h);
    [LibraryImport(Ext)] public static partial int XShmAttach(nint dpy, XShmSegmentInfo* info);
    [LibraryImport(Ext)] public static partial int XShmDetach(nint dpy, XShmSegmentInfo* info);
    [LibraryImport(Ext)] public static partial int XShmGetImage(nint dpy, nuint drawable, XImage* image, int x, int y, nuint planes);

    [LibraryImport(Fixes)] public static partial int XFixesQueryExtension(nint dpy, out int ev, out int err);
    [LibraryImport(Fixes)] public static partial XFixesCursorImage* XFixesGetCursorImage(nint dpy);

    [LibraryImport(Randr)] public static partial XRRMonitorInfo* XRRGetMonitors(nint dpy, nuint window, int getActive, out int count);
    [LibraryImport(Randr)] public static partial void XRRFreeMonitors(XRRMonitorInfo* monitors);

    [LibraryImport(Composite)] public static partial int XCompositeQueryExtension(nint dpy, out int ev, out int err);
    [LibraryImport(Composite)] public static partial void XCompositeRedirectWindow(nint dpy, nuint w, int update);
    [LibraryImport(Composite)] public static partial void XCompositeUnredirectWindow(nint dpy, nuint w, int update);
    [LibraryImport(Composite)] public static partial nuint XCompositeNameWindowPixmap(nint dpy, nuint w);

    [LibraryImport(Xi)] public static partial int XIQueryVersion(nint dpy, ref int major, ref int minor);
    [LibraryImport(Xi)] public static partial int XISelectEvents(nint dpy, nuint w, XIEventMask* masks, int count);

    [LibraryImport(C)] public static partial int shmget(int key, nuint size, int flags);
    [LibraryImport(C)] public static partial nint shmat(int id, nint addr, int flags);
    [LibraryImport(C)] public static partial int shmdt(nint addr);
    [LibraryImport(C)] public static partial int shmctl(int id, int cmd, nint buf);

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd { public int Fd; public short Events, REvents; }
    [LibraryImport(C)] public static partial int poll(PollFd* fds, nuint count, int timeoutMs);

    // ── error handling: Xlib's default handler exits the process ──

    private static nint _previousHandler;
    private static readonly HashSet<nint> OurDisplays = [];
    [ThreadStatic] private static int _lastError;

    /// <summary>Opens a connection whose protocol errors are ignored (calls report failure through their results).</summary>
    public static nint Open()
    {
        XInitThreads();
        var dpy = XOpenDisplay(0);
        if (dpy == 0) throw new InvalidOperationException("Could not connect to the X server (is DISPLAY set?).");
        lock (OurDisplays) OurDisplays.Add(dpy);
        InstallErrorHandler();
        return dpy;
    }

    public static void Close(nint dpy)
    {
        if (dpy == 0) return;
        XCloseDisplay(dpy);
        lock (OurDisplays) OurDisplays.Remove(dpy);
    }

    /// <summary>Runs X requests and returns the first protocol error code they caused on this thread, or 0.</summary>
    public static int Try(nint dpy, Action requests)
    {
        InstallErrorHandler(); // the UI toolkit may have replaced it since
        XSync(dpy, 0);
        _lastError = 0;
        requests();
        XSync(dpy, 0);
        return _lastError;
    }

    private static void InstallErrorHandler()
    {
        nint mine = (nint)(delegate* unmanaged[Cdecl]<nint, nint, int>)&OnError;
        lock (OurDisplays)
        {
            var previous = XSetErrorHandler(mine);
            if (previous != mine) _previousHandler = previous;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int OnError(nint dpy, nint errorEvent)
    {
        bool ours;
        lock (OurDisplays) ours = OurDisplays.Contains(dpy);
        if (!ours && _previousHandler != 0)
            return ((delegate* unmanaged[Cdecl]<nint, nint, int>)_previousHandler)(dpy, errorEvent);
        // XErrorEvent: int type; Display*; XID resourceid; ulong serial; uchar error_code
        if (_lastError == 0) _lastError = *((byte*)errorEvent + 32);
        return 0;
    }

    // ── property helpers ──

    public static nuint[] GetLongs(nint dpy, nuint w, string property)
    {
        if (XGetWindowProperty(dpy, w, XInternAtom(dpy, property, 0), 0, 65536, 0, 0, out _, out var format, out var items, out _, out var data) != 0 || data == 0)
            return [];
        try { return format == 32 ? new ReadOnlySpan<nuint>((void*)data, (int)items).ToArray() : []; }
        finally { XFree(data); }
    }

    public static string? GetText(nint dpy, nuint w, string property)
    {
        if (XGetWindowProperty(dpy, w, XInternAtom(dpy, property, 0), 0, 65536, 0, 0, out _, out var format, out var items, out _, out var data) != 0 || data == 0)
            return null;
        try { return format == 8 ? System.Text.Encoding.UTF8.GetString((byte*)data, (int)items) : null; }
        finally { XFree(data); }
    }

    /// <summary>Waits until the connection has events, or the timeout. Returns true if events are pending.</summary>
    public static bool WaitForEvents(nint dpy, int timeoutMs)
    {
        if (XPending(dpy) > 0) return true;
        var fd = new PollFd { Fd = XConnectionNumber(dpy), Events = 1 /* POLLIN */ };
        poll(&fd, 1, timeoutMs);
        return XPending(dpy) > 0;
    }
}
