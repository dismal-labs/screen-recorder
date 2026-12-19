using ScreenRecorder.Core.Video;
using ScreenRecorder.Platform.MacOS.Capture;
using ScreenRecorder.Platform.MacOS.Native;
using ScreenRecorder.Recording;
using static ScreenRecorder.Platform.MacOS.Native.ObjC;

namespace ScreenRecorder.Platform.MacOS.Video;

/// <summary>A camera through AVFoundation.</summary>
internal sealed unsafe class MacCamera : ICameraSource
{
    private readonly PixelBufferHolder _frames = new();
    private readonly ObjC.Receiver _receiver;
    private readonly nint _device, _session, _queue;
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public string? ModeDescription { get; }
    public string? Error { get; private set; }
    public bool HasFrame => _frames.HasFrame;

    private static nint VideoType => Mac.AvKey("AVMediaTypeVideo");

    public static List<CameraDevice> List()
    {
        using var pool = new Pool();
        // Deprecated in favour of a discovery session that needs the caller to know every device type; this lists them all.
        return CameraDevice.Distinguish(Items(Send(Class("AVCaptureDevice"), "devicesWithMediaType:", VideoType))
            .Select(d => new CameraDevice(ToStr(Send(d, "localizedName")) ?? "Camera", ToStr(Send(d, "uniqueID")) ?? "")));
    }

    private static nint Find(string id) => Send(Class("AVCaptureDevice"), "deviceWithUniqueID:", Str(id));

    /// <summary>Every format × frame-rate range. The frame duration is kept exactly, as AVFoundation rejects any other.</summary>
    private static IEnumerable<(CameraMode Mode, nint Format, CMTime Duration)> Modes(nint device)
    {
        foreach (var format in Items(Send(device, "formats")))
        {
            var desc = Send(format, "formatDescription");
            long size = Mac.CMVideoFormatDescriptionGetDimensions(desc);
            var subtype = SubtypeName(Mac.CMFormatDescriptionGetMediaSubType(desc));
            foreach (var range in Items(Send(format, "videoSupportedFrameRateRanges")))
            {
                var duration = Struct<CMTime>(range, "minFrameDuration");
                if (!duration.IsValid || duration.Value <= 0 || duration.Value > int.MaxValue) continue;
                yield return (new CameraMode(subtype, (int)size, (int)(size >> 32), duration.Timescale, (int)duration.Value), format, duration);
            }
        }
    }

    private static string SubtypeName(uint v) => v switch
    {
        0x34323076 or 0x34323066 => "NV12", // 420v, 420f
        0x79757673 or 0x79757632 => "YUYV", // yuvs, yuv2
        0x32767579 => "UYVY",               // 2vuy
        0x646D6231 or 0x6A706567 => "MJPG", // dmb1, jpeg
        _ => new string([(char)(v >> 24), (char)(v >> 16 & 255), (char)(v >> 8 & 255), (char)(v & 255)]),
    };

    public static List<CameraMode> ListModes(string id)
    {
        using var pool = new Pool();
        var device = Find(id);
        return device == 0 ? [] : CameraModes.Sort(Modes(device).Select(m => m.Mode));
    }

    public MacCamera(CameraRequest request)
    {
        using var pool = new Pool();
        (Width, Height) = (request.Width, request.Height);
        _device = Find(request.Id);
        if (_device == 0) throw new InvalidOperationException($"Camera '{request.Name}' is not connected.");
        Retain(_device);
        _session = New("AVCaptureSession");
        _queue = Mac.dispatch_queue_create("screenrecorder.camera", 0);
        _receiver = new ObjC.Receiver((sample, _) =>
        {
            if (Mac.CMSampleBufferGetImageBuffer(sample) is not 0 and var image) _frames.Set(image);
        }, m => Error ??= $"Camera '{request.Name}' failed: {m}");

        nint output = 0;
        try
        {
            nint error = 0;
            var input = Send(Class("AVCaptureDeviceInput"), "deviceInputWithDevice:error:", _device, (nint)(&error));
            if (input == 0) throw new InvalidOperationException($"Could not open camera '{request.Name}': {ErrorText(error)}. Check System Settings → Privacy & Security → Camera.");
            if (!SendBool(_session, "canAddInput:", input)) throw new InvalidOperationException($"Camera '{request.Name}' can't be recorded.");
            Send(_session, "addInput:", input);

            output = New("AVCaptureVideoDataOutput");
            Send(output, "setVideoSettings:", Dict((Mac.CvKey("kCVPixelBufferPixelFormatTypeKey"), Num((long)Mac.Bgra))));
            Send(output, "setAlwaysDiscardsLateVideoFrames:", 1);
            Send(output, "setSampleBufferDelegate:queue:", _receiver.Handle, _queue);
            if (!SendBool(_session, "canAddOutput:", output)) throw new InvalidOperationException($"Camera '{request.Name}' can't deliver frames.");
            Send(_session, "addOutput:", output);

            var all = Modes(_device).ToList();
            var modes = CameraModes.Sort(all.Select(m => m.Mode));
            if ((CameraModes.ByKey(modes, request.ModeKey) ?? CameraModes.Best(modes, request.Width, request.Height, request.Rate)) is { } mode)
            {
                var chosen = all.First(m => m.Mode == mode);
                if (!SendBool(_device, "lockForConfiguration:", (nint)(&error)))
                    throw new InvalidOperationException($"Could not configure camera '{request.Name}': {ErrorText(error)}");
                Send(_device, "setActiveFormat:", chosen.Format);
                Send(_device, "setActiveVideoMinFrameDuration:", chosen.Duration);
                Send(_device, "setActiveVideoMaxFrameDuration:", chosen.Duration);
                ModeDescription = mode.ToString();
            }
        }
        catch { Dispose(); throw; }
        finally { Release(output); }
    }

    public void Start()
    {
        using var pool = new Pool();
        Send(_session, "startRunning");
        // Unlocking earlier would let the session replace the chosen format with its own.
        if (ModeDescription is not null) Send(_device, "unlockForConfiguration");
    }

    public bool TryCopyLatest(Span<byte> destination, out bool isNew) => _frames.TryCopy(destination, Width, Height, out isNew);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Send(_session, "stopRunning");
        Mac.Drain(_queue);
        Release(_session);
        Release(_device);
        _receiver.Dispose();
        _frames.Dispose();
        Mac.dispatch_release(_queue);
    }
}
