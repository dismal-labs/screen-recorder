using System.Diagnostics;
using SharpGen.Runtime;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Recording;
using Vortice.MediaFoundation;

namespace ScreenRecorder.Platform.Windows.MediaFoundation;

/// <summary>Reads a camera's native YUY2 or NV12 pictures through the Source Reader, without any conversion.</summary>
internal sealed class MfRawCamera(CameraRequest request) : IRawCamera
{
    private readonly ManualResetEventSlim _opened = new();
    private Thread? _thread;
    private RawFrameHandler _onFrame = null!;
    private volatile bool _stopping;

    public RawVideoFormat? Format { get; private set; }
    public double FramesPerSecond { get; private set; }
    public string? ModeDescription { get; private set; }
    public string? Error { get; private set; }

    public void Start(RawFrameHandler onFrame)
    {
        _onFrame = onFrame;
        _thread = new Thread(Run) { IsBackground = true, Name = $"Raw camera reader: {request.Name}", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        if (!_opened.Wait(TimeSpan.FromSeconds(10))) Error ??= "the camera did not open in time";
    }

    private void Run()
    {
        IMFMediaSource? source = null;
        IMFSourceReader? reader = null;
        try
        {
            source = MfCameras.OpenSource(request.Id);
            reader = MediaFactory.MFCreateSourceReaderFromMediaSource(source, null);
            var mode = MfCameras.SelectNativeMode(reader, request.Width, request.Height, request.Rate, request.ModeKey);
            RawPixelFormat? pixels = mode?.Subtype.ToUpperInvariant() switch { "YUY2" => RawPixelFormat.Yuy2, "NV12" => RawPixelFormat.Nv12, _ => null };
            if (mode is null || pixels is null || mode.Width % 2 != 0 || mode.Height % 2 != 0)
            {
                Error = $"the camera mode is {mode?.ToString() ?? "unknown"}, not YUY2 or NV12";
                return;
            }
            RawVideoFormat format;
            int stride;
            using (var t = reader.GetCurrentMediaType(SourceReaderIndex.FirstVideoStream))
            {
                bool bt709 = t.GetUInt32(MediaTypeAttributeKeys.YuvMatrix, out var matrix).Success && matrix is 1 or 2 ? matrix == 1 : mode.Height >= 720;
                bool full = t.GetUInt32(MediaTypeAttributeKeys.VideoNominalRange, out var range).Success && range == 1; // MFNominalRange_0_255
                format = new RawVideoFormat(pixels.Value, mode.Width, mode.Height, bt709, full);
                stride = t.GetUInt32(MediaTypeAttributeKeys.DefaultStride, out var s).Success ? unchecked((int)s) : format.RowBytes;
            }
            ModeDescription = mode.ToString();
            FramesPerSecond = mode.Fps;
            Format = format;
            request.Log($"Camera '{request.Name}': {mode}, stored as it is ({(format.Bt709 ? "BT.709" : "BT.601")}, {(format.FullRange ? "full" : "limited")} range)");
            _opened.Set();
            ReadLoop(reader, format, stride);
        }
        catch (Exception ex) when (ex is SharpGenException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Error = $"Camera '{request.Name}': {ex.Message}";
            request.Log(Error);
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

    private void ReadLoop(IMFSourceReader reader, RawVideoFormat format, int stride)
    {
        while (!_stopping)
        {
            var sample = reader.ReadSample(SourceReaderIndex.FirstVideoStream, SourceReaderControlFlag.None, out _, out var flags, out _);
            long ticks = Stopwatch.GetTimestamp();
            if ((flags & (SourceReaderFlag.EndOfStream | SourceReaderFlag.Error)) != 0)
            {
                sample?.Dispose();
                throw new InvalidOperationException("it stopped delivering pictures (device removed or in use).");
            }
            if (sample is null) continue;
            using (sample)
            using (var buffer = sample.ConvertToContiguousBuffer())
            {
                var twoD = buffer.QueryInterfaceOrNull<IMF2DBuffer>();
                if (twoD is not null)
                {
                    using (twoD)
                    {
                        twoD.Lock2D(out var scan0, out var pitch);
                        try { _onFrame(scan0, pitch, ticks); }
                        finally { twoD.Unlock2D(); }
                    }
                    continue;
                }
                buffer.Lock(out var p, out _, out var length);
                try { if (stride > 0 && length >= stride * format.Rows) _onFrame(p, stride, ticks); }
                finally { buffer.Unlock(); }
            }
        }
    }

    public void Dispose()
    {
        _stopping = true; // ReadSample returns with the next picture
        _thread?.Join(3000);
    }
}
