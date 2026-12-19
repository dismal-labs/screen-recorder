using System.Runtime.InteropServices;
using SharpGen.Runtime;
using ScreenRecorder.Core.Mov;
using ScreenRecorder.Core.Video;
using Vortice.MediaFoundation;

namespace ScreenRecorder.Platform.Windows.MediaFoundation;

/// <summary>
/// H.264 / HEVC encoding with a Media Foundation encoder MFT (hardware first, then the Microsoft software
/// encoder) and the managed MOV muxer, so the file gets the same QuickTime timecode track as the ffmpeg path.
///
/// Frame N gets sample time N/fps (from the CFR pacer, never the wall clock). Input frames are converted
/// BGRA → NV12 (BT.709 limited range) straight into a Media Foundation 2D buffer. Synchronous MFTs are
/// driven with ProcessInput/ProcessOutput; asynchronous (hardware) MFTs with their NeedInput/HaveOutput
/// events. All COM objects live on the sink's MTA worker thread and every sample/buffer is released
/// immediately, so memory stays flat for long recordings.
/// </summary>
public sealed unsafe class MfEncoderSink : ThreadedFrameSink
{
    private readonly MovOutputJob _job;
    private readonly EncoderPreset _preset;
    private readonly Action<string> _log;
    private readonly long _bitrate;
    private string _description;

    private IMFActivate? _activate;
    private IMFTransform? _mft;
    private IMFMediaEventGenerator? _events;
    private bool _async;
    private bool _mftProvidesSamples;
    private int _outputBufferSize;
    private int _pendingNeedInput;
    private bool _drainComplete;
    private long _inputIndex;
    private MovWriter? _writer;
    private AnnexBMovMuxer? _mux;
    private byte[] _copy = new byte[1 << 20];

    public MfEncoderSink(MovOutputJob job, EncoderPreset preset, Action<string> log)
        : base(job.Width, job.Height, poolSize: 4, $"MF encoder {Path.GetFileName(job.OutputPath)}")
    {
        if (preset.Backend != EncoderBackend.Native) throw new ArgumentException("Not a native-encoder preset.", nameof(preset));
        _job = job;
        _preset = preset;
        _log = log;
        _bitrate = preset.BitrateFor(job.Width, job.Height, job.Rate.Value);
        _description = $"Media Foundation {CodecName}";
    }

    private string CodecName => _preset.Codec == BuiltInCodec.Hevc ? "HEVC" : "H.264";
    private Guid OutputSubtype => _preset.Codec == BuiltInCodec.Hevc ? VideoFormatGuids.Hevc : VideoFormatGuids.H264;

    public override string Description => _description;

    /// <summary>Encoder MFTs for the codec: hardware ones first (if allowed), then software, each by merit.</summary>
    private List<(IMFActivate Activate, string Name, bool Hardware)> Candidates()
    {
        var list = new List<(IMFActivate, string, bool)>();
        var output = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = OutputSubtype };
        var input = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.NV12 };
        var passes = new List<(uint Flags, bool Hw)>();
        if (_preset.AllowHardware) passes.Add(((uint)(EnumFlag.EnumFlagHardware | EnumFlag.EnumFlagSortandfilter), true));
        passes.Add(((uint)(EnumFlag.EnumFlagSyncmft | EnumFlag.EnumFlagLocalmft | EnumFlag.EnumFlagSortandfilter), false));
        foreach (var (flags, hw) in passes)
        {
            IMFActivateCollection? collection = null;
            try { collection = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder, flags, input, output); }
            catch (SharpGenException ex) { _log($"MFTEnumEx ({(hw ? "hardware" : "software")}) failed: {ex.Message}"); }
            if (collection is null) continue;
            using (collection)
            {
                foreach (var a in collection)
                {
                    a.AddRef(); // keep it beyond the collection's lifetime
                    var keep = new IMFActivate(a.NativePointer);
                    string name;
                    try { name = keep.GetAllocatedString(TransformAttributeKeys.MftFriendlyNameAttribute) ?? (hw ? "hardware encoder" : "software encoder"); }
                    catch (SharpGenException) { name = hw ? "hardware encoder" : "software encoder"; }
                    list.Add((keep, name, hw));
                }
            }
        }
        return list;
    }

    /// <summary>
    /// Opens and configures an encoder for <paramref name="job"/> on the calling (MTA) thread and releases it
    /// again. Used while arming, before the session origin: it surfaces "no encoder for this size" errors early
    /// and loads the encoder DLLs, so the real encoder starts quickly at T0. Returns the encoder description.
    /// </summary>
    public static string Probe(MovOutputJob job, EncoderPreset preset, Action<string> log)
    {
        var probe = new MfEncoderSink(job, preset, log);
        try
        {
            probe.SelectEncoder();
            return probe._description;
        }
        finally
        {
            probe.OnCleanup();
            probe.Dispose();
        }
    }

    protected override void OnStart()
    {
        SelectEncoder();
        _writer = MovWriter.Create(_job.OutputPath,
            new MovVideoFormat(_preset.Codec == BuiltInCodec.Hevc ? MovVideoCodec.Hevc : MovVideoCodec.H264, _job.Width, _job.Height, _job.Rate),
            _job.StartTimecode, _job.Title, _job.CreationUtc);
        _mux = new AnnexBMovMuxer(_writer);
        TakeSequenceHeader();

        _mft!.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, 0);
        _mft.ProcessMessage(TMessageType.MessageNotifyStartOfStream, 0);
    }

    /// <summary>Tries the candidate encoders in order and keeps the first one that accepts the format.</summary>
    private void SelectEncoder()
    {
        MfRuntime.EnsureStarted();
        var candidates = Candidates();
        if (candidates.Count == 0)
            throw new InvalidOperationException($"No {CodecName} encoder is available in Media Foundation on this PC." +
                (_preset.Codec == BuiltInCodec.Hevc ? " HEVC needs a GPU encoder or the HEVC Video Extensions; use H.264 instead." : ""));

        var errors = new List<string>();
        foreach (var (activate, name, hw) in candidates)
        {
            if (_mft is not null) { activate.Dispose(); continue; }
            try
            {
                Configure(activate);
                _activate = activate;
                _description = $"Media Foundation {CodecName}: {name} ({(hw ? "hardware" : "software")}, {(_async ? "async" : "sync")})";
                _log($"[{Path.GetFileName(_job.OutputPath)}] encoder: {_description}, target {_bitrate / 1_000_000.0:0.#} Mbit/s");
            }
            catch (Exception ex) when (ex is SharpGenException or InvalidOperationException or COMException)
            {
                errors.Add($"{name}: {ex.Message}");
                _log($"[{Path.GetFileName(_job.OutputPath)}] {name} could not be used: {ex.Message}");
                ReleaseEncoder();
                try { activate.ShutdownObject(); } catch (SharpGenException) { }
                activate.Dispose();
            }
        }
        if (_mft is null)
            throw new InvalidOperationException($"No {CodecName} encoder accepted {_job.Width}x{_job.Height} @ {_job.Rate} fps. " + string.Join(" | ", errors));
    }

    private void Configure(IMFActivate activate)
    {
        _mft = activate.ActivateObject<IMFTransform>();
        _async = false;
        using (var attrs = _mft.Attributes)
        {
            if (attrs.GetUInt32(TransformAttributeKeys.TransformAsync, out var isAsync).Success && isAsync != 0)
            {
                attrs.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u).CheckError();
                _async = true;
            }
        }

        // Rate control has to be chosen before the output type on several encoders (incl. Microsoft's).
        nint codecApi = _mft.QueryInterfaceOrNull(MfConst.IID_ICodecAPI);
        bool qualityMode = false;
        try
        {
            if (codecApi != 0)
            {
                qualityMode = Set(codecApi, MfConst.AVEncCommonRateControlMode, NativeVariant.U4(MfConst.RateControl_Quality))
                              && Set(codecApi, MfConst.AVEncCommonQuality, NativeVariant.U4((uint)Math.Clamp(_preset.Quality, 1, 100)));
                if (!qualityMode)
                {
                    if (!Set(codecApi, MfConst.AVEncCommonRateControlMode, NativeVariant.U4(MfConst.RateControl_UnconstrainedVBR)))
                        Set(codecApi, MfConst.AVEncCommonRateControlMode, NativeVariant.U4(MfConst.RateControl_PeakConstrainedVBR));
                    Set(codecApi, MfConst.AVEncCommonMeanBitRate, NativeVariant.U4((uint)_bitrate));
                }
                ApplyGop(codecApi);
            }

            using (var outType = MediaFactory.MFCreateMediaType())
            {
                outType.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
                outType.Set(MediaTypeAttributeKeys.Subtype, OutputSubtype).CheckError();
                outType.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)_bitrate).CheckError();
                SetVideoFormat(outType);
                outType.Set(MediaTypeAttributeKeys.Mpeg2Profile,
                    _preset.Codec == BuiltInCodec.Hevc ? MfConst.eAVEncH265VProfile_Main_420_8 : MfConst.eAVEncH264VProfile_High).CheckError();
                _mft.SetOutputType(0, outType, 0);
            }

            _mft.SetInputType(0, CreateInputType(), 0);

            if (codecApi != 0)
            {
                ApplyGop(codecApi); // some encoders only accept these once the types are set
                if (_preset.Codec == BuiltInCodec.H264) Set(codecApi, MfConst.AVEncH264CABACEnable, NativeVariant.B(true));
            }
        }
        finally
        {
            if (codecApi != 0) Marshal.Release(codecApi);
        }

        var info = _mft.GetOutputStreamInfo(0);
        _mftProvidesSamples = (info.Flags & (MfConst.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MfConst.MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
        _outputBufferSize = Math.Max(info.Size, _job.Width * _job.Height * 3 / 2 + 65536);
        if (_async) _events = _mft.QueryInterface<IMFMediaEventGenerator>();
        _log($"[{Path.GetFileName(_job.OutputPath)}] rate control: {(qualityMode ? $"quality {_preset.Quality}" : $"VBR {_bitrate / 1_000_000.0:0.#} Mbit/s")}");
    }

    private void ApplyGop(nint codecApi)
    {
        uint gop = (uint)Math.Max(1, Math.Round(_job.Rate.Value));
        Set(codecApi, MfConst.AVEncMPVGOPSize, NativeVariant.U4(gop));
        Set(codecApi, MfConst.AVEncMPVDefaultBPictureCount, NativeVariant.U4(0));
    }

    private static bool Set(nint codecApi, Guid key, NativeVariant value) => MfRaw.CodecSetValue(codecApi, key, value) >= 0;

    private void SetVideoFormat(IMFMediaType t)
    {
        MediaFactory.MFSetAttributeSize(t, MediaTypeAttributeKeys.FrameSize, (uint)_job.Width, (uint)_job.Height).CheckError();
        MediaFactory.MFSetAttributeRatio(t, MediaTypeAttributeKeys.FrameRate, (uint)_job.Rate.Numerator, (uint)_job.Rate.Denominator).CheckError();
        MediaFactory.MFSetAttributeRatio(t, MediaTypeAttributeKeys.PixelAspectRatio, 1, 1).CheckError();
        t.Set(MediaTypeAttributeKeys.InterlaceMode, MfConst.MFVideoInterlace_Progressive).CheckError();
        t.Set(MediaTypeAttributeKeys.VideoNominalRange, MfConst.MFNominalRange_16_235).CheckError();
        t.Set(MediaTypeAttributeKeys.YuvMatrix, MfConst.MFVideoTransferMatrix_BT709).CheckError();
        t.Set(MediaTypeAttributeKeys.VideoPrimaries, MfConst.MFVideoPrimaries_BT709).CheckError();
        t.Set(MediaTypeAttributeKeys.TransferFunction, MfConst.MFVideoTransFunc_709).CheckError();
    }

    private IMFMediaType CreateInputType()
    {
        // Prefer the encoder's own NV12 type (it may carry extra attributes it expects), completed with our format.
        for (int i = 0; ; i++)
        {
            IMFMediaType t;
            try { t = _mft!.GetInputAvailableType(0, i); }
            catch (SharpGenException) { break; }
            if (t.GetGUID(MediaTypeAttributeKeys.Subtype, out var sub).Success && sub == VideoFormatGuids.NV12)
            {
                SetVideoFormat(t);
                return t;
            }
            t.Dispose();
        }
        var own = MediaFactory.MFCreateMediaType();
        own.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
        own.Set(MediaTypeAttributeKeys.Subtype, VideoFormatGuids.NV12).CheckError();
        SetVideoFormat(own);
        return own;
    }

    /// <summary>SPS/PPS(/VPS) from MF_MT_MPEG_SEQUENCE_HEADER, when the encoder provides it.</summary>
    private void TakeSequenceHeader()
    {
        try
        {
            using var t = _mft!.GetOutputCurrentType(0);
            if (t.GetBlobSize(MediaTypeAttributeKeys.MpegSequenceHeader, out var size).Success && size > 0)
                _mux!.AddSequenceHeader(t.GetBlob(MediaTypeAttributeKeys.MpegSequenceHeader));
        }
        catch (SharpGenException) { }
    }

    // ───────────────────────── frames ─────────────────────────

    protected override void OnFrame(byte[] bgra)
    {
        IMFSample sample;
        try { sample = CreateInputSample(bgra); }
        finally { Release(bgra); }
        try
        {
            if (_async) FeedAsync(sample);
            else FeedSync(sample);
        }
        finally { sample.Dispose(); }
    }

    private IMFSample CreateInputSample(byte[] bgra)
    {
        int w = Width, h = Height;
        IMFMediaBuffer buffer;
        try
        {
            buffer = MediaFactory.MFCreate2DMediaBuffer(w, h, MfConst.FourCC_NV12, false);
        }
        catch (SharpGenException)
        {
            buffer = MediaFactory.MFCreateMemoryBuffer(Nv12Converter.BufferSize(w, h));
        }
        try
        {
            var twoD = buffer.QueryInterfaceOrNull<IMF2DBuffer>();
            fixed (byte* src = bgra)
            {
                if (twoD is not null)
                {
                    using (twoD)
                    {
                        twoD.Lock2D(out var scan0, out var pitch);
                        try
                        {
                            byte* y = (byte*)scan0;
                            Nv12Converter.Convert(src, w * 4, w, h, y, pitch, y + (long)pitch * h, pitch);
                        }
                        finally { twoD.Unlock2D(); }
                        buffer.CurrentLength = twoD.ContiguousLength;
                    }
                }
                else
                {
                    buffer.Lock(out var p, out _, out _);
                    try
                    {
                        byte* y = (byte*)p;
                        Nv12Converter.Convert(src, w * 4, w, h, y, w, y + (long)w * h, w);
                    }
                    finally { buffer.Unlock(); }
                    buffer.CurrentLength = Nv12Converter.BufferSize(w, h);
                }
            }

            var sample = MediaFactory.MFCreateSample();
            sample.AddBuffer(buffer);
            long t0 = TimeOf(_inputIndex), t1 = TimeOf(_inputIndex + 1);
            sample.SampleTime = t0;
            sample.SampleDuration = t1 - t0;
            _inputIndex++;
            return sample;
        }
        finally { buffer.Dispose(); }
    }

    /// <summary>Presentation time of frame <paramref name="n"/> in 100 ns units: exactly n/fps.</summary>
    private long TimeOf(long n) => (long)((Int128)n * 10_000_000 * _job.Rate.Denominator / _job.Rate.Numerator);

    private void FeedSync(IMFSample sample)
    {
        int hr = MfRaw.ProcessInput(_mft!, sample);
        if (hr == MfConst.MF_E_NOTACCEPTING)
        {
            DrainOutputsSync();
            hr = MfRaw.ProcessInput(_mft!, sample);
        }
        Marshal.ThrowExceptionForHR(hr);
        DrainOutputsSync();
    }

    /// <summary>Pulls output until the encoder needs more input.</summary>
    private void DrainOutputsSync()
    {
        while (ProcessOneOutput()) { }
    }

    private void FeedAsync(IMFSample sample)
    {
        while (_pendingNeedInput == 0)
        {
            AbortToken.ThrowIfCancellationRequested();
            HandleEvent(wait: true);
        }
        Marshal.ThrowExceptionForHR(MfRaw.ProcessInput(_mft!, sample));
        _pendingNeedInput--;
        while (HandleEvent(wait: false)) { } // collect any output that is ready without blocking
    }

    /// <summary>Handles one async MFT event. Returns false if none was available (non-blocking mode).</summary>
    private bool HandleEvent(bool wait)
    {
        int hr = MfRaw.GetEvent(_events!.NativePointer, wait ? 0 : MfConst.MF_EVENT_FLAG_NO_WAIT, out var ev);
        if (hr == MfConst.MF_E_NO_EVENTS_AVAILABLE) return false;
        Marshal.ThrowExceptionForHR(hr);
        using (ev)
        {
            if (ev is null) return false;
            ev.Status.CheckError();
            switch (ev.EventType)
            {
                case MediaEventTypes.TransformNeedInput:
                    _pendingNeedInput++;
                    break;
                case MediaEventTypes.TransformHaveOutput:
                    ProcessOneOutput();
                    break;
                case MediaEventTypes.TransformDrainComplete:
                    _drainComplete = true;
                    break;
            }
        }
        return true;
    }

    /// <summary>One ProcessOutput call. Returns false when the encoder needs more input.</summary>
    private bool ProcessOneOutput()
    {
        IMFSample? ours = null;
        if (!_mftProvidesSamples)
        {
            ours = MediaFactory.MFCreateSample();
            using var buf = MediaFactory.MFCreateMemoryBuffer(_outputBufferSize);
            ours.AddBuffer(buf);
        }
        var odb = new MftOutputDataBuffer { StreamId = 0, Sample = ours?.NativePointer ?? 0 };
        int hr = MfRaw.ProcessOutput(_mft!, ref odb, out _);
        if (odb.Events != 0) Marshal.Release(odb.Events);
        try
        {
            if (hr == MfConst.MF_E_TRANSFORM_NEED_MORE_INPUT) return false;
            if (hr == MfConst.MF_E_TRANSFORM_STREAM_CHANGE)
            {
                // The encoder changed its output format (some hardware encoders do this once at start).
                using (var t = _mft!.GetOutputAvailableType(0, 0)) _mft.SetOutputType(0, t, 0);
                var info = _mft.GetOutputStreamInfo(0);
                _mftProvidesSamples = (info.Flags & (MfConst.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MfConst.MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
                _outputBufferSize = Math.Max(info.Size, _outputBufferSize);
                TakeSequenceHeader();
                return true;
            }
            Marshal.ThrowExceptionForHR(hr);
            if (odb.Sample == 0) return true;
            if (ours is not null) WriteEncoded(ours);
            else
            {
                using var provided = new IMFSample(odb.Sample); // we own the reference the MFT handed out
                WriteEncoded(provided);
            }
            return true;
        }
        finally { ours?.Dispose(); }
    }

    private void WriteEncoded(IMFSample sample)
    {
        using var buffer = sample.ConvertToContiguousBuffer();
        buffer.Lock(out var p, out _, out var length);
        try
        {
            if (_copy.Length < length) _copy = new byte[Math.Max(length, _copy.Length * 2)];
            Marshal.Copy(p, _copy, 0, length);
        }
        finally { buffer.Unlock(); }
        if (length == 0) return;
        if (!_mux!.HasParameterSets) TakeSequenceHeader();
        if (_mux.WriteAccessUnit(_copy.AsSpan(0, length))) FramesEncoded++;
    }

    protected override void OnComplete()
    {
        if (_mft is null) return;
        _mft.ProcessMessage(TMessageType.MessageNotifyEndOfStream, 0);
        _mft.ProcessMessage(TMessageType.MessageCommandDrain, 0);
        if (_async)
        {
            while (!_drainComplete)
            {
                AbortToken.ThrowIfCancellationRequested();
                HandleEvent(wait: true);
            }
        }
        else DrainOutputsSync();
        try { _mft.ProcessMessage(TMessageType.MessageNotifyEndStreaming, 0); } catch (SharpGenException) { }

        if (FramesEncoded != _inputIndex)
            _log($"[{Path.GetFileName(_job.OutputPath)}] encoder returned {FramesEncoded} of {_inputIndex} frames.");
        if (_mux!.InBandParameterSets > 0)
            _log($"[{Path.GetFileName(_job.OutputPath)}] {_mux.InBandParameterSets} changed parameter sets were kept in-band.");
        _mux.Finish();
    }

    private void ReleaseEncoder()
    {
        _events?.Dispose();
        _events = null;
        _mft?.Dispose();
        _mft = null;
    }

    protected override void OnCleanup()
    {
        ReleaseEncoder();
        if (_activate is not null)
        {
            try { _activate.ShutdownObject(); } catch (SharpGenException) { }
            _activate.Dispose();
            _activate = null;
        }
        _writer?.Dispose(); // finalises the file if OnComplete didn't run (e.g. on abort)
        _writer = null;
    }
}
