using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ScreenRecorder.Platform.Linux.Wayland;

/// <summary>
/// Consumes a screen-cast node through libpipewire: keeps the newest frame as BGRA, and the cursor's position and
/// image when the compositor sends them as metadata. Callbacks run on PipeWire's own loop thread.
/// </summary>
internal sealed unsafe partial class PipeWireStream : IDisposable
{
    private const string Pw = "libpipewire-0.3.so.0";

    [LibraryImport(Pw)] private static partial void pw_init(nint argc, nint argv);
    [LibraryImport(Pw, StringMarshalling = StringMarshalling.Utf8)] private static partial nint pw_thread_loop_new(string name, nint props);
    [LibraryImport(Pw)] private static partial nint pw_thread_loop_get_loop(nint loop);
    [LibraryImport(Pw)] private static partial int pw_thread_loop_start(nint loop);
    [LibraryImport(Pw)] private static partial void pw_thread_loop_stop(nint loop);
    [LibraryImport(Pw)] private static partial void pw_thread_loop_lock(nint loop);
    [LibraryImport(Pw)] private static partial void pw_thread_loop_unlock(nint loop);
    [LibraryImport(Pw)] private static partial void pw_thread_loop_destroy(nint loop);
    [LibraryImport(Pw)] private static partial nint pw_context_new(nint loop, nint props, nuint userData);
    [LibraryImport(Pw)] private static partial void pw_context_destroy(nint ctx);
    [LibraryImport(Pw, SetLastError = true)] private static partial nint pw_context_connect_fd(nint ctx, int fd, nint props, nuint userData);
    [LibraryImport(Pw)] private static partial int pw_core_disconnect(nint core);
    [LibraryImport(Pw, StringMarshalling = StringMarshalling.Utf8)] private static partial nint pw_properties_new_string(string s);
    [LibraryImport(Pw, StringMarshalling = StringMarshalling.Utf8)] private static partial nint pw_stream_new(nint core, string name, nint props);
    [LibraryImport(Pw)] private static partial void pw_stream_add_listener(nint stream, void* hook, StreamEvents* events, nint data);
    [LibraryImport(Pw)] private static partial int pw_stream_connect(nint stream, int direction, uint target, uint flags, byte** pods, uint count);
    [LibraryImport(Pw)] private static partial int pw_stream_update_params(nint stream, byte** pods, uint count);
    [LibraryImport(Pw)] private static partial PwBuffer* pw_stream_dequeue_buffer(nint stream);
    [LibraryImport(Pw)] private static partial int pw_stream_queue_buffer(nint stream, PwBuffer* buffer);
    [LibraryImport(Pw)] private static partial void pw_stream_destroy(nint stream);

    [StructLayout(LayoutKind.Sequential)]
    private struct StreamEvents
    {
        public uint Version;
        public nint Destroy;
        public delegate* unmanaged[Cdecl]<nint, int, int, nint, void> StateChanged;
        public nint ControlInfo, IoChanged;
        public delegate* unmanaged[Cdecl]<nint, uint, byte*, void> ParamChanged;
        public nint AddBuffer, RemoveBuffer;
        public delegate* unmanaged[Cdecl]<nint, void> Process;
        public nint Drained, Command, TriggerDone;
    }

    [StructLayout(LayoutKind.Sequential)] private struct PwBuffer { public SpaBuffer* Buffer; public nint UserData; public ulong Size; }
    [StructLayout(LayoutKind.Sequential)] private struct SpaBuffer { public uint NMetas, NDatas; public SpaMeta* Metas; public SpaData* Datas; }
    [StructLayout(LayoutKind.Sequential)] private struct SpaMeta { public uint Type, Size; public byte* Data; }
    [StructLayout(LayoutKind.Sequential)] private struct SpaData { public uint Type, Flags; public long Fd; public uint MapOffset, MaxSize; public byte* Data; public SpaChunk* Chunk; }
    [StructLayout(LayoutKind.Sequential)] private struct SpaChunk { public uint Offset, Size; public int Stride; public int Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct MetaCursor { public uint Id, Flags; public int X, Y, HotX, HotY; public uint BitmapOffset; }
    [StructLayout(LayoutKind.Sequential)] private struct MetaBitmap { public uint Format, Width, Height; public int Stride; public uint Offset; }
    [StructLayout(LayoutKind.Sequential)] private struct MetaRegion { public int X, Y; public uint Width, Height; }

    private const int StateError = -1, StateUnconnected = 0;
    private const int CursorMetaBytes = 28 + 20; // spa_meta_cursor + spa_meta_bitmap

    private readonly object _lock = new();
    private readonly ManualResetEventSlim _formatKnown = new();
    private GCHandle _self;
    private nint _loop, _context, _core, _stream;
    private void* _hook;
    private StreamEvents* _events;
    private volatile bool _disposed;

    private uint _format;
    private int _formatW, _formatH;
    private byte[] _frame = [];
    private int _frameW, _frameH;
    private long _frames, _cursorMoves;
    private bool _cursorVisible, _hasCursor;
    private int _cursorX, _cursorY, _hotX, _hotY;
    private uint[] _cursorPixels = [];
    private int _cursorW, _cursorH;

    public string? Error { get; private set; }
    public event Action? Ended;
    public (int Width, int Height) Size { get { lock (_lock) return _frameW > 0 ? (_frameW, _frameH) : (_formatW, _formatH); } }
    public bool HasFrame => Interlocked.Read(ref _frames) > 0;

    public static PipeWireStream Connect(SafeFileHandle remote, uint node, bool cursorMeta)
    {
        var s = new PipeWireStream();
        try { s.Open(remote, node, cursorMeta); return s; }
        catch { s.Dispose(); throw; }
    }

    private void Open(SafeFileHandle remote, uint node, bool cursorMeta)
    {
        _wantCursor = cursorMeta;
        pw_init(0, 0);
        _self = GCHandle.Alloc(this);
        _loop = pw_thread_loop_new("screenrecorder", 0);
        if (_loop == 0) throw new InvalidOperationException("Could not create a PipeWire loop.");
        _context = pw_context_new(pw_thread_loop_get_loop(_loop), 0, 0);
        if (_context == 0) throw new InvalidOperationException("Could not create a PipeWire context.");
        if (pw_thread_loop_start(_loop) < 0) throw new InvalidOperationException("Could not start the PipeWire loop.");

        _hook = NativeMemory.AllocZeroed(128); // struct spa_hook
        _events = (StreamEvents*)NativeMemory.AllocZeroed((nuint)sizeof(StreamEvents));
        _events->Version = 2;
        _events->StateChanged = &OnStateChanged;
        _events->ParamChanged = &OnParamChanged;
        _events->Process = &OnProcess;

        pw_thread_loop_lock(_loop);
        try
        {
            int fd = (int)remote.DangerousGetHandle();
            remote.SetHandleAsInvalid(); // PipeWire owns and closes it, even on failure
            _core = pw_context_connect_fd(_context, fd, 0, 0);
            if (_core == 0) throw new InvalidOperationException("Could not connect to PipeWire: " + Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError()));
            _stream = pw_stream_new(_core, "ScreenRecorder", pw_properties_new_string("media.type=Video media.category=Capture media.role=Screen"));
            if (_stream == 0) throw new InvalidOperationException("Could not create a PipeWire stream.");
            pw_stream_add_listener(_stream, _hook, _events, GCHandle.ToIntPtr(_self));

            // No DRM modifier is offered, so the compositor must use shared memory, which the CPU can read.
            var format = new SpaPod.ObjectBuilder(SpaPod.ObjectFormat, SpaPod.ParamEnumFormat)
                .Id(SpaPod.KeyMediaType, 2 /* video */).Id(SpaPod.KeyMediaSubtype, 1 /* raw */)
                .EnumId(SpaPod.KeyVideoFormat, SpaPod.BGRx, SpaPod.BGRx, SpaPod.BGRA, SpaPod.RGBx, SpaPod.RGBA)
                .RangeRectangle(SpaPod.KeyVideoSize, (1920, 1080), (1, 1), (16384, 16384))
                .RangeFraction(SpaPod.KeyVideoFramerate, (60, 1), (0, 1), (1000, 1))
                .Build();
            const uint autoConnect = 1, mapBuffers = 4;
            fixed (byte* p = format)
            {
                byte* pod = p;
                int rc = pw_stream_connect(_stream, 0 /* input */, node, autoConnect | mapBuffers, &pod, 1);
                if (rc < 0) throw new InvalidOperationException($"Could not connect to the screen stream (error {-rc}).");
            }
        }
        finally { pw_thread_loop_unlock(_loop); }

        if (!_formatKnown.Wait(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("The desktop didn't start the screen stream.");
        if (Error is not null) throw new InvalidOperationException(Error);
        // The first frame may be cropped to the window (VideoCrop), which is the size to record.
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (!HasFrame && Error is null && wait.ElapsedMilliseconds < 3000) Thread.Sleep(10);
    }
    private bool _wantCursor;

    private static PipeWireStream? From(nint data) => GCHandle.FromIntPtr(data).Target as PipeWireStream;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnStateChanged(nint data, int old, int state, nint error)
    {
        if (From(data) is not { _disposed: false } s) return;
        if (state == StateError) s.Error ??= "The screen stream failed: " + (Marshal.PtrToStringUTF8(error) ?? "unknown error");
        else if (state == StateUnconnected && old > StateUnconnected) s.Error ??= "The desktop ended the screen stream.";
        else return;
        s._formatKnown.Set();
        s.Ended?.Invoke();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnParamChanged(nint data, uint id, byte* pod)
    {
        if (pod is null || id != SpaPod.ParamFormat || From(data) is not { _disposed: false } s) return;
        try { s.SetFormat(new ReadOnlySpan<byte>(pod, (int)*(uint*)pod + 8)); }
        catch (Exception ex) { s.Error ??= ex.Message; s._formatKnown.Set(); }
    }

    private void SetFormat(ReadOnlySpan<byte> pod)
    {
        var props = SpaPod.ReadObject(pod);
        if (!props.TryGetValue(SpaPod.KeyVideoFormat, out var format) || !props.TryGetValue(SpaPod.KeyVideoSize, out var size) || size.Length < 2) return;
        lock (_lock) (_format, _formatW, _formatH) = (format[0], (int)size[0], (int)size[1]);

        var pods = new List<byte[]>
        {
            new SpaPod.ObjectBuilder(SpaPod.ObjectBuffers, SpaPod.ParamBuffers)
                .RangeInt(1 /* buffers */, 4, 2, 16).FlagsInt(6 /* dataType */, (1 << 1) | (1 << 2) /* MemPtr, MemFd */).Build(),
            new SpaPod.ObjectBuilder(SpaPod.ObjectMeta, SpaPod.ParamMeta).Id(1 /* type */, SpaPod.MetaCrop).Int(2 /* size */, sizeof(MetaRegion)).Build(),
        };
        if (_wantCursor)
            pods.Add(new SpaPod.ObjectBuilder(SpaPod.ObjectMeta, SpaPod.ParamMeta).Id(1, SpaPod.MetaCursor)
                .RangeInt(2, CursorMetaBytes + 64 * 64 * 4, CursorMetaBytes + 4, CursorMetaBytes + 512 * 512 * 4).Build());
        var handles = pods.Select(p => GCHandle.Alloc(p, GCHandleType.Pinned)).ToArray();
        byte** ptrs = stackalloc byte*[pods.Count];
        for (int i = 0; i < handles.Length; i++) ptrs[i] = (byte*)handles[i].AddrOfPinnedObject();
        pw_stream_update_params(_stream, ptrs, (uint)pods.Count);
        foreach (var h in handles) h.Free();
        _formatKnown.Set();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnProcess(nint data)
    {
        if (From(data) is not { _disposed: false } s) return;
        try
        {
            PwBuffer* b;
            while ((b = pw_stream_dequeue_buffer(s._stream)) is not null)
            {
                s.Take(b->Buffer);
                pw_stream_queue_buffer(s._stream, b);
            }
        }
        catch (Exception ex) { s.Error ??= "Screen capture error: " + ex.Message; }
    }

    private void Take(SpaBuffer* b)
    {
        MetaRegion? crop = null;
        for (uint i = 0; i < b->NMetas; i++)
        {
            ref var m = ref b->Metas[i];
            if (m.Data is null) continue;
            if (m.Type == SpaPod.MetaCursor && m.Size >= sizeof(MetaCursor)) TakeCursor(m.Data, m.Size);
            else if (m.Type == SpaPod.MetaCrop && m.Size >= sizeof(MetaRegion) && ((MetaRegion*)m.Data)->Width > 0) crop = *(MetaRegion*)m.Data;
        }
        if (b->NDatas == 0) return;
        ref var d = ref b->Datas[0];
        // Cursor-only updates come with an empty or "corrupted" chunk.
        if (d.Data is null || d.Chunk is null || d.Chunk->Size == 0 || (d.Chunk->Flags & 1) != 0) return;

        lock (_lock)
        {
            int stride = d.Chunk->Stride != 0 ? d.Chunk->Stride : _formatW * 4;
            int x0 = 0, y0 = 0, w = _formatW, h = _formatH;
            if (crop is { } c)
            {
                x0 = Math.Clamp(c.X, 0, _formatW);
                y0 = Math.Clamp(c.Y, 0, _formatH);
                w = (int)Math.Min(c.Width, _formatW - x0);
                h = (int)Math.Min(c.Height, _formatH - y0);
            }
            uint offset = d.Chunk->Offset;
            if (w <= 0 || h <= 0 || stride < _formatW * 4 || offset + (long)stride * (y0 + h - 1) + (x0 + w) * 4L > d.MaxSize) return;
            if (_frame.Length != w * h * 4) _frame = new byte[w * h * 4];
            (_frameW, _frameH) = (w, h);
            (_cropX, _cropY) = (x0, y0);
            bool swap = _format is SpaPod.RGBx or SpaPod.RGBA;
            for (int y = 0; y < h; y++)
            {
                var src = new ReadOnlySpan<byte>(d.Data + offset + (long)(y0 + y) * stride + x0 * 4, w * 4);
                var dst = _frame.AsSpan(y * w * 4, w * 4);
                if (swap) SwapRedBlue(src, dst);
                else src.CopyTo(dst);
            }
        }
        Interlocked.Increment(ref _frames);
    }
    private int _cropX, _cropY;

    private static void SwapRedBlue(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        var s = MemoryMarshal.Cast<byte, uint>(src);
        var d = MemoryMarshal.Cast<byte, uint>(dst);
        for (int i = 0; i < s.Length; i++) d[i] = (s[i] & 0xFF00FF00) | ((s[i] >> 16) & 0xFF) | ((s[i] & 0xFF) << 16);
    }

    private void TakeCursor(byte* meta, uint size)
    {
        var c = (MetaCursor*)meta;
        lock (_lock)
        {
            if (c->Id == 0) { _cursorVisible = false; return; } // not over this stream
            _cursorVisible = _hasCursor = true;
            if (c->X != _cursorX || c->Y != _cursorY) Interlocked.Increment(ref _cursorMoves);
            (_cursorX, _cursorY) = (c->X, c->Y);
            if (c->BitmapOffset < sizeof(MetaCursor) || c->BitmapOffset + sizeof(MetaBitmap) > size) return; // image unchanged
            (_hotX, _hotY) = (c->HotX, c->HotY);
            var b = (MetaBitmap*)(meta + c->BitmapOffset);
            if (b->Width == 0 || b->Height == 0 || b->Width > 1024 || b->Height > 1024) { (_cursorW, _cursorH) = (0, 0); return; }
            if (b->Stride < b->Width * 4 || c->BitmapOffset + b->Offset + (ulong)b->Stride * b->Height > size) return;
            int w = (int)b->Width, h = (int)b->Height;
            var pixels = new uint[w * h];
            byte* p = (byte*)b + b->Offset;
            bool swap = b->Format is SpaPod.RGBA or SpaPod.RGBx;
            for (int y = 0; y < h; y++)
            {
                var src = new ReadOnlySpan<byte>(p + (long)y * b->Stride, w * 4);
                var dst = MemoryMarshal.AsBytes(pixels.AsSpan(y * w, w));
                if (swap) SwapRedBlue(src, dst); else src.CopyTo(dst);
            }
            (_cursorPixels, _cursorW, _cursorH) = (pixels, w, h);
        }
    }

    /// <summary>Pointer position in frame pixels (the last known one while it's elsewhere). False before the first report.</summary>
    public bool TryGetCursor(out int x, out int y)
    {
        lock (_lock)
        {
            (x, y) = (_cursorX - _cropX, _cursorY - _cropY);
            return _hasCursor;
        }
    }

    /// <summary>Copies the newest frame into a w×h buffer (clipped or padded with black). Version changes with every new picture.</summary>
    public bool TryCopy(Span<byte> destination, int w, int h, bool drawCursor, out long version)
    {
        lock (_lock)
        {
            version = Interlocked.Read(ref _frames) + (drawCursor ? Interlocked.Read(ref _cursorMoves) : 0);
            if (_frameW == 0) return false;
            int cw = Math.Min(w, _frameW) * 4, ch = Math.Min(h, _frameH);
            for (int y = 0; y < h; y++)
            {
                var row = destination.Slice(y * w * 4, w * 4);
                if (y >= ch) { row.Clear(); continue; }
                _frame.AsSpan(y * _frameW * 4, cw).CopyTo(row);
                row[cw..].Clear();
            }
            if (drawCursor && _cursorVisible && _cursorW > 0)
                fixed (byte* d = destination)
                    CursorBlend.Premultiplied(d, w * 4, w, h, _cursorX - _cropX - _hotX, _cursorY - _cropY - _hotY, _cursorW, _cursorH,
                        (x, y) => _cursorPixels[y * _cursorW + x]);
            return true;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_loop != 0) pw_thread_loop_stop(_loop); // joins the loop thread, so no callback runs after this
        if (_stream != 0) pw_stream_destroy(_stream);
        if (_core != 0) pw_core_disconnect(_core);
        if (_context != 0) pw_context_destroy(_context);
        if (_loop != 0) pw_thread_loop_destroy(_loop);
        _stream = _core = _context = _loop = 0;
        NativeMemory.Free(_events);
        NativeMemory.Free(_hook);
        if (_self.IsAllocated) _self.Free();
    }
}
