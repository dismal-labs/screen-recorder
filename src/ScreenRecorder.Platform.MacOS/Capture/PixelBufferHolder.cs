using ScreenRecorder.Platform.MacOS.Native;

namespace ScreenRecorder.Platform.MacOS.Capture;

/// <summary>Holds on to the newest BGRA pixel buffer of a capture and copies it out on demand.</summary>
internal sealed unsafe class PixelBufferHolder : IDisposable
{
    private readonly object _lock = new();
    private nint _latest;
    private long _version, _read;
    private bool _disposed;

    public bool HasFrame => Interlocked.Read(ref _version) > 0;

    public void Set(nint pixelBuffer)
    {
        lock (_lock)
        {
            if (_disposed) return;
            Mac.CFRetain(pixelBuffer);
            if (_latest != 0) Mac.CFRelease(_latest);
            _latest = pixelBuffer;
            Interlocked.Increment(ref _version);
        }
    }

    /// <summary>Copies into w×h BGRA. Frames of another size are fitted and padded with black.</summary>
    public bool TryCopy(Span<byte> destination, int w, int h, out bool isNew)
    {
        lock (_lock)
        {
            isNew = _version != _read;
            if (_latest == 0) return false;
            const ulong readOnly = 1;
            if (Mac.CVPixelBufferLockBaseAddress(_latest, readOnly) != 0) return false;
            try
            {
                int sw = (int)Mac.CVPixelBufferGetWidth(_latest), sh = (int)Mac.CVPixelBufferGetHeight(_latest), stride = (int)Mac.CVPixelBufferGetBytesPerRow(_latest);
                var src = (byte*)Mac.CVPixelBufferGetBaseAddress(_latest);
                if (src is null) return false;
                fixed (byte* d = destination)
                {
                    if (sw != w || sh != h) Core.Video.BgraScaler.Letterbox(src, sw, sh, stride, d, w, h);
                    else for (int y = 0; y < h; y++) Buffer.MemoryCopy(src + (long)y * stride, d + (long)y * w * 4, w * 4, w * 4);
                }
                _read = _version;
                return true;
            }
            finally { Mac.CVPixelBufferUnlockBaseAddress(_latest, readOnly); }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            if (_latest != 0) Mac.CFRelease(_latest);
            _latest = 0;
        }
    }
}
