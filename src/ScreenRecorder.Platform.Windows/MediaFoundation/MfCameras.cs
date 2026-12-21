using SharpGen.Runtime;
using ScreenRecorder.Recording;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;
using Vortice.MediaFoundation;

namespace ScreenRecorder.Platform.Windows.MediaFoundation;

/// <summary>Camera enumeration and mode listing through Media Foundation (no ffmpeg / DirectShow).</summary>
public static class MfCameras
{
    /// <summary>Lists video capture devices. Call from a background (MTA) thread.</summary>
    public static List<CameraDevice> List()
    {
        MfRuntime.EnsureStarted();
        var result = new List<CameraDevice>();
        using var attrs = MediaFactory.MFCreateAttributes(1);
        attrs.Set(CaptureDeviceAttributeKeys.SourceType, CaptureDeviceAttributeKeys.SourceTypeVidcap).CheckError();
        using var devices = MediaFactory.MFEnumDeviceSources(attrs);
        foreach (var d in devices)
        {
            string name, link;
            try
            {
                name = d.GetAllocatedString(CaptureDeviceAttributeKeys.FriendlyName) ?? "Camera";
                link = d.GetAllocatedString(CaptureDeviceAttributeKeys.SourceTypeVidcapSymbolicLink) ?? "";
            }
            catch (SharpGenException) { continue; }
            if (link.Length > 0) result.Add(new CameraDevice(name, link));
        }
        return CameraDevice.Distinguish(result);
    }

    internal static IMFMediaSource OpenSource(string symbolicLink)
    {
        MfRuntime.EnsureStarted();
        using var attrs = MediaFactory.MFCreateAttributes(2);
        attrs.Set(CaptureDeviceAttributeKeys.SourceType, CaptureDeviceAttributeKeys.SourceTypeVidcap).CheckError();
        attrs.Set(CaptureDeviceAttributeKeys.SourceTypeVidcapSymbolicLink, symbolicLink).CheckError();
        return MediaFactory.MFCreateDeviceSource(attrs);
    }

    internal static CameraMode? ToMode(IMFMediaType t)
    {
        if (!t.GetGUID(MediaTypeAttributeKeys.Subtype, out var subtype).Success) return null;
        if (MediaFactory.MFGetAttributeSize(t, MediaTypeAttributeKeys.FrameSize, out var w, out var h).Failure || w == 0 || h == 0) return null;
        uint num = 0, den = 1;
        if (MediaFactory.MFGetAttributeRatio(t, MediaTypeAttributeKeys.FrameRate, out var n, out var d).Success && n > 0 && d > 0)
            (num, den) = (n, d);
        var data1 = BitConverter.ToUInt32(subtype.ToByteArray(), 0);
        return new CameraMode(CameraModes.SubtypeName(data1), (int)w, (int)h, (int)num, (int)Math.Max(1, den));
    }

    /// <summary>Switches the reader to the chosen mode, or the best one for the size and rate. Null if the driver lists none.</summary>
    internal static CameraMode? SelectNativeMode(IMFSourceReader reader, int width, int height, FrameRate rate, string? modeKey)
    {
        var natives = new List<(CameraMode Mode, int Index)>();
        for (int i = 0; ; i++)
        {
            IMFMediaType t;
            try { t = reader.GetNativeMediaType(SourceReaderIndex.FirstVideoStream, i); }
            catch (SharpGenException) { break; }
            using (t)
                if (ToMode(t) is { } m) natives.Add((m, i));
        }
        var modes = natives.Select(n => n.Mode).ToList();
        var chosen = CameraModes.ByKey(modes, modeKey) ?? CameraModes.Best(modes, width, height, rate);
        if (chosen is null) return null;
        int index = natives.First(n => n.Mode == chosen).Index;
        using var native = reader.GetNativeMediaType(SourceReaderIndex.FirstVideoStream, index);
        reader.SetCurrentMediaType(SourceReaderIndex.FirstVideoStream, native);
        return chosen;
    }

    /// <summary>Native capture modes (size, frame rate, pixel format) reported by the driver.</summary>
    public static List<CameraMode> ListModes(string symbolicLink)
    {
        var modes = new List<CameraMode>();
        using var source = OpenSource(symbolicLink);
        try
        {
            using var reader = MediaFactory.MFCreateSourceReaderFromMediaSource(source, null);
            for (int i = 0; ; i++)
            {
                IMFMediaType t;
                try { t = reader.GetNativeMediaType(SourceReaderIndex.FirstVideoStream, i); }
                catch (SharpGenException) { break; }
                using (t)
                    if (ToMode(t) is { } m) modes.Add(m);
            }
        }
        finally
        {
            try { source.Shutdown(); } catch (SharpGenException) { }
        }
        return CameraModes.Sort(modes);
    }
}

/// <summary>
/// Webcam / capture-card source via the Media Foundation Source Reader. The chosen native mode (or the
/// best one for the requested size/rate) is selected, the reader decodes/converts it to RGB32 (BGRA in
/// memory), and a reader thread keeps the most recent frame. If the delivered size differs from the
/// track size the frame is scaled to fit (letterboxed). Timing comes from the session pacer, not the camera.
/// </summary>
public sealed unsafe class MfCameraFrameSource : ICameraSource
{
    private readonly string _name;
    private readonly string _link;
    private readonly FrameRate _rate;
    private readonly string? _modeKey;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private readonly ManualResetEventSlim _opened = new();
    private byte[] _front, _back;
    private long _counter, _lastRead = -1;
    private Thread? _thread;
    private volatile bool _stopping;

    public int Width { get; }
    public int Height { get; }
    public bool HasFrame => Interlocked.Read(ref _counter) > 0;
    public string? Error { get; private set; }
    /// <summary>The mode actually used, for logs and session.json.</summary>
    public string? ModeDescription { get; private set; }

    public MfCameraFrameSource(string name, string symbolicLink, int width, int height, FrameRate rate, string? modeKey, Action<string> log)
    {
        _name = name;
        _link = symbolicLink;
        Width = width;
        Height = height;
        _rate = rate;
        _modeKey = modeKey;
        _log = log;
        _front = new byte[width * height * 4];
        _back = new byte[width * height * 4];
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = $"Camera reader: {_name}" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        _opened.Wait(TimeSpan.FromSeconds(10));
    }

    private void Run()
    {
        IMFMediaSource? source = null;
        IMFSourceReader? reader = null;
        try
        {
            source = MfCameras.OpenSource(_link);
            using (var attrs = MediaFactory.MFCreateAttributes(2))
            {
                // Lets the reader insert the MJPEG/H.264 decoder and the colour converter to RGB32.
                attrs.Set(SourceReaderAttributeKeys.EnableAdvancedVideoProcessing, 1u).CheckError();
                reader = MediaFactory.MFCreateSourceReaderFromMediaSource(source, attrs);
            }
            var mode = MfCameras.SelectNativeMode(reader, Width, Height, _rate, _modeKey);
            ModeDescription = mode?.ToString();

            using (var rgb = MediaFactory.MFCreateMediaType())
            {
                rgb.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
                rgb.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.Rgb32).CheckError();
                // Without a size and rate the reader is free to go back to another native mode (4K was chosen, 1080p came).
                if (mode is not null)
                {
                    MediaFactory.MFSetAttributeSize(rgb, MediaTypeAttributeKeys.FrameSize, (uint)mode.Width, (uint)mode.Height).CheckError();
                    if (mode.FpsNumerator > 0)
                        MediaFactory.MFSetAttributeRatio(rgb, MediaTypeAttributeKeys.FrameRate, (uint)mode.FpsNumerator, (uint)mode.FpsDenominator).CheckError();
                }
                try { reader.SetCurrentMediaType(SourceReaderIndex.FirstVideoStream, rgb); }
                catch (SharpGenException ex) when (mode is not null)
                {
                    _log($"Camera '{_name}': {mode} was refused ({ex.Message}); letting Windows choose the mode.");
                    ModeDescription = null;
                    using var any = MediaFactory.MFCreateMediaType();
                    any.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
                    any.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.Rgb32).CheckError();
                    reader.SetCurrentMediaType(SourceReaderIndex.FirstVideoStream, any);
                }
            }
            int srcW, srcH, stride;
            using (var cur = reader.GetCurrentMediaType(SourceReaderIndex.FirstVideoStream))
            {
                MediaFactory.MFGetAttributeSize(cur, MediaTypeAttributeKeys.FrameSize, out var w, out var h).CheckError();
                (srcW, srcH) = ((int)w, (int)h);
                stride = cur.GetUInt32(MediaTypeAttributeKeys.DefaultStride, out var s).Success ? unchecked((int)s) : srcW * 4;
            }
            _log($"Camera '{_name}': {ModeDescription ?? "driver default"} → RGB32 {srcW}x{srcH}" +
                 (srcW != Width || srcH != Height ? $", scaled to {Width}x{Height}" : ""));
            _opened.Set();
            ReadLoop(reader, srcW, srcH, stride);
        }
        catch (Exception ex) when (ex is SharpGenException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Error = $"Camera '{_name}' could not be opened: {ex.Message}";
            _log(Error);
        }
        finally
        {
            _opened.Set();
            reader?.Dispose();
            if (source is not null)
            {
                try { source.Shutdown(); } catch (SharpGenException) { }
                source.Dispose();
            }
        }
    }

    private void ReadLoop(IMFSourceReader reader, int srcW, int srcH, int defaultStride)
    {
        int errors = 0;
        while (!_stopping)
        {
            IMFSample? sample;
            SourceReaderFlag flags;
            try { sample = reader.ReadSample(SourceReaderIndex.FirstVideoStream, SourceReaderControlFlag.None, out _, out flags, out _); }
            catch (SharpGenException ex)
            {
                if (++errors > 20) { Error = $"Camera '{_name}' stopped delivering frames: {ex.Message}"; _log(Error); return; }
                continue;
            }
            if ((flags & (SourceReaderFlag.EndOfStream | SourceReaderFlag.Error)) != 0)
            {
                sample?.Dispose();
                Error = $"Camera '{_name}' stopped delivering frames (device removed or in use).";
                _log(Error);
                return;
            }
            if (sample is null) continue;
            using (sample)
            using (var buffer = sample.ConvertToContiguousBuffer())
            {
                CopyFrame(buffer, srcW, srcH, defaultStride);
            }
            lock (_lock) (_front, _back) = (_back, _front);
            Interlocked.Increment(ref _counter);
            errors = 0;
        }
    }

    private void CopyFrame(IMFMediaBuffer buffer, int srcW, int srcH, int defaultStride)
    {
        var twoD = buffer.QueryInterfaceOrNull<IMF2DBuffer>();
        if (twoD is not null)
        {
            using (twoD)
            {
                twoD.Lock2D(out var scan0, out var pitch);
                try { Store((byte*)scan0, pitch, srcW, srcH); }
                finally { twoD.Unlock2D(); }
            }
            return;
        }
        buffer.Lock(out var p, out _, out var length);
        try
        {
            int abs = Math.Abs(defaultStride);
            if (length < abs * srcH) return;
            byte* scan0 = defaultStride < 0 ? (byte*)p + (long)abs * (srcH - 1) : (byte*)p; // bottom-up DIB
            Store(scan0, defaultStride, srcW, srcH);
        }
        finally { buffer.Unlock(); }
    }

    private void Store(byte* scan0, int pitch, int srcW, int srcH)
    {
        fixed (byte* dst = _back)
        {
            if (srcW == Width && srcH == Height)
            {
                for (int y = 0; y < srcH; y++)
                {
                    uint* s = (uint*)(scan0 + (long)y * pitch);
                    uint* d = (uint*)(dst + (long)y * Width * 4);
                    for (int x = 0; x < srcW; x++) d[x] = s[x] | 0xFF000000; // RGB32 has no alpha
                }
            }
            else BgraScaler.Letterbox(scan0, srcW, srcH, pitch, dst, Width, Height);
        }
    }

    public bool TryCopyLatest(Span<byte> destination, out bool isNew)
    {
        isNew = false;
        long c = Interlocked.Read(ref _counter);
        if (c == 0) return false;
        lock (_lock) _front.AsSpan(0, Width * Height * 4).CopyTo(destination);
        isNew = c != _lastRead;
        _lastRead = c;
        return true;
    }

    public void Dispose()
    {
        _stopping = true; // ReadSample returns with the next frame (or an error), then the thread releases the device
        _thread?.Join(3000);
    }
}
