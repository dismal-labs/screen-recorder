using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using ScreenRecorder.Core.Mov;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Platform.MacOS.Native;
using static ScreenRecorder.Platform.MacOS.Native.Mac;

namespace ScreenRecorder.Platform.MacOS.Video;

/// <summary>
/// H.264 / HEVC through VideoToolbox (hardware where the Mac has it) and the managed MOV muxer, so the file gets
/// the same timecode track as on the other platforms. Frame N is encoded with time N/fps and without reordering.
/// </summary>
internal sealed unsafe class VtEncoderSink : ThreadedFrameSink
{
    private readonly MovOutputJob _job;
    private readonly EncoderPreset _preset;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private GCHandle _self;
    private nint _session;
    private MovWriter? _writer;
    private long _index;
    private string? _encodeError;
    private byte[] _copy = [];
    private bool Hevc => _preset.Codec == BuiltInCodec.Hevc;

    public VtEncoderSink(MovOutputJob job, EncoderPreset preset, Action<string> log)
        : base(job.Width, job.Height, poolSize: 4, $"VideoToolbox {Path.GetFileName(job.OutputPath)}")
    {
        if (preset.Backend != EncoderBackend.Native) throw new ArgumentException("Not a native-encoder preset.", nameof(preset));
        (_job, _preset, _log) = (job, preset, log);
        _description = $"VideoToolbox {(Hevc ? "HEVC" : "H.264")}";
    }

    private string _description;
    public override string Description => _description;

    /// <summary>Opens and closes an encoder for this size, to report problems before recording starts.</summary>
    public static string Probe(MovOutputJob job, EncoderPreset preset, Action<string> log)
    {
        using var probe = new VtEncoderSink(job, preset, log);
        try { probe.Open(); return probe._description; }
        finally { probe.OnCleanup(); }
    }

    private void Open()
    {
        using var pool = new ObjC.Pool();
        _self = GCHandle.Alloc(this);
        var source = ObjC.Dict(
            (CvKey("kCVPixelBufferPixelFormatTypeKey"), ObjC.Num((long)Bgra)),
            (CvKey("kCVPixelBufferWidthKey"), ObjC.Num((long)Width)),
            (CvKey("kCVPixelBufferHeightKey"), ObjC.Num((long)Height)),
            (CvKey("kCVPixelBufferIOSurfacePropertiesKey"), ObjC.Dict()));
        uint codec = Hevc ? 0x68766331u : 0x61766331u; // hvc1, avc1
        int rc = VTCompressionSessionCreate(0, Width, Height, codec, 0, source, 0, &OnEncoded, GCHandle.ToIntPtr(_self), out _session);
        if (rc != 0) throw new InvalidOperationException($"macOS has no {(Hevc ? "HEVC" : "H.264")} encoder for {Width}x{Height} (error {rc}).");

        long bitrate = _preset.BitrateFor(Width, Height, _job.Rate.Value);
        var bt709 = CvKey("kCVImageBufferColorPrimaries_ITU_R_709_2");
        Set("kVTCompressionPropertyKey_ProfileLevel", VtKey(Hevc ? "kVTProfileLevel_HEVC_Main_AutoLevel" : "kVTProfileLevel_H264_High_AutoLevel"));
        Set("kVTCompressionPropertyKey_AllowFrameReordering", ObjC.Bool(false), required: true); // the muxer writes one sample per frame, in order
        Set("kVTCompressionPropertyKey_RealTime", ObjC.Bool(true));
        Set("kVTCompressionPropertyKey_AverageBitRate", ObjC.Num(bitrate));
        Set("kVTCompressionPropertyKey_ExpectedFrameRate", ObjC.Num(_job.Rate.Value));
        Set("kVTCompressionPropertyKey_MaxKeyFrameInterval", ObjC.Num((long)_job.Rate.TimecodeBase)); // 1 s, easy to scrub
        Set("kVTCompressionPropertyKey_ColorPrimaries", bt709);
        Set("kVTCompressionPropertyKey_TransferFunction", CvKey("kCVImageBufferTransferFunction_ITU_R_709_2"));
        Set("kVTCompressionPropertyKey_YCbCrMatrix", CvKey("kCVImageBufferYCbCrMatrix_ITU_R_709_2"));
        rc = VTCompressionSessionPrepareToEncodeFrames(_session);
        if (rc != 0) throw new InvalidOperationException($"The macOS video encoder could not start (error {rc}).");

        bool hardware = false;
        if (VTSessionCopyProperty(_session, VtKey("kVTCompressionPropertyKey_UsingHardwareAcceleratedVideoEncoder"), 0, out var value) == 0 && value != 0)
        {
            hardware = (byte)ObjC.Send(value, "boolValue") != 0;
            CFRelease(value);
        }
        _description = $"VideoToolbox {(Hevc ? "HEVC" : "H.264")} ({(hardware ? "hardware" : "software")}, {bitrate / 1e6:0.#} Mbit/s)";
    }

    private void Set(string key, nint value, bool required = false)
    {
        int rc = VTSessionSetProperty(_session, VtKey(key), value);
        if (rc == 0) return;
        if (required) throw new InvalidOperationException($"The macOS video encoder rejected a required setting (error {rc}).");
        _log($"VideoToolbox: {key[(key.IndexOf("Key_", StringComparison.Ordinal) + 4)..]} is not supported here (error {rc}).");
    }

    protected override void OnStart()
    {
        Open();
        _writer = MovWriter.Create(_job.OutputPath, new MovVideoFormat(Hevc ? MovVideoCodec.Hevc : MovVideoCodec.H264, Width, Height, _job.Rate),
            _job.StartTimecode, _job.Title, _job.CreationUtc);
    }

    protected override void OnFrame(byte[] bgra)
    {
        using var pool = new ObjC.Pool();
        ThrowIfFailed();
        int rc = CVPixelBufferPoolCreatePixelBuffer(0, VTCompressionSessionGetPixelBufferPool(_session), out var image);
        if (rc != 0) throw new InvalidOperationException($"could not allocate a frame (error {rc})");
        try
        {
            CVPixelBufferLockBaseAddress(image, 0);
            var dst = (byte*)CVPixelBufferGetBaseAddress(image);
            nint stride = CVPixelBufferGetBytesPerRow(image);
            fixed (byte* src = bgra)
                for (int y = 0; y < Height; y++) Buffer.MemoryCopy(src + (long)y * Width * 4, dst + y * stride, Width * 4, Width * 4);
            CVPixelBufferUnlockBaseAddress(image, 0);
            Release(bgra);
            // The source is declared BT.709 like the output, so only the RGB→YCbCr matrix is applied, as with the other encoders.
            const uint propagate = 1;
            CVBufferSetAttachment(image, CvKey("kCVImageBufferColorPrimariesKey"), CvKey("kCVImageBufferColorPrimaries_ITU_R_709_2"), propagate);
            CVBufferSetAttachment(image, CvKey("kCVImageBufferTransferFunctionKey"), CvKey("kCVImageBufferTransferFunction_ITU_R_709_2"), propagate);
            rc = VTCompressionSessionEncodeFrame(_session, image, new CMTime(_index++ * _job.Rate.Denominator, _job.Rate.Numerator),
                new CMTime(_job.Rate.Denominator, _job.Rate.Numerator), 0, 0, 0);
            if (rc != 0) throw new InvalidOperationException($"encoding failed (error {rc})");
        }
        finally { CFRelease(image); }
    }

    private void ThrowIfFailed()
    {
        lock (_lock) if (_encodeError is not null) throw new InvalidOperationException(_encodeError);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnEncoded(nint refcon, nint frameRef, int status, uint info, nint sample)
    {
        if (GCHandle.FromIntPtr(refcon).Target is not VtEncoderSink s) return;
        lock (s._lock)
        {
            try
            {
                if (status != 0) s._encodeError ??= $"encoding failed (error {status})";
                else if (sample == 0) s._encodeError ??= "the encoder dropped a frame";
                else s.WriteSample(sample);
            }
            catch (Exception ex) { s._encodeError ??= ex.Message; }
        }
    }

    private void WriteSample(nint sample)
    {
        using var pool = new ObjC.Pool();
        if (_writer is null) return;
        _writer.CodecConfigurationBox ??= ConfigurationBox(CMSampleBufferGetFormatDescription(sample));
        var block = CMSampleBufferGetDataBuffer(sample);
        int length = (int)CMBlockBufferGetDataLength(block);
        if (_copy.Length < length) _copy = new byte[length * 2];
        fixed (byte* p = _copy)
            if (CMBlockBufferCopyDataBytes(block, 0, (nuint)length, p) is not 0 and var rc) throw new InvalidOperationException($"could not read an encoded frame (error {rc})");
        var attachments = ObjC.Items(CMSampleBufferGetSampleAttachmentsArray(sample, 0)).FirstOrDefault();
        var notSync = attachments == 0 ? 0 : ObjC.Send(attachments, "objectForKey:", CmKey("kCMSampleAttachmentKey_NotSync"));
        bool key = notSync == 0 || (byte)ObjC.Send(notSync, "boolValue") == 0;
        _writer.AddSample(_copy.AsSpan(0, length), key); // already 4-byte length-prefixed NAL units
        FramesEncoded++;
    }

    private byte[] ConfigurationBox(nint format)
    {
        var name = Hevc ? "hvcC" : "avcC";
        var atoms = CMFormatDescriptionGetExtension(format, CmKey("kCMFormatDescriptionExtension_SampleDescriptionExtensionAtoms"));
        var data = ObjC.Get(atoms, name);
        if (data == 0) throw new InvalidOperationException($"the encoder supplied no {name}");
        int n = (int)ObjC.Send(data, "length");
        var box = new byte[n + 8];
        BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
        Encoding.ASCII.GetBytes(name, box.AsSpan(4));
        Marshal.Copy(ObjC.Send(data, "bytes"), box, 8, n);
        return box;
    }

    protected override void OnComplete()
    {
        VTCompressionSessionCompleteFrames(_session, default); // an invalid time means all frames
        ThrowIfFailed();
        if (FramesEncoded != _index) _log($"[{Path.GetFileName(_job.OutputPath)}] encoder returned {FramesEncoded} of {_index} frames.");
        _writer!.Finish();
    }

    protected override void OnCleanup()
    {
        if (_session != 0)
        {
            VTCompressionSessionInvalidate(_session);
            CFRelease(_session);
            _session = 0;
        }
        _writer?.Dispose();
        _writer = null;
        if (_self.IsAllocated) _self.Free();
    }
}
