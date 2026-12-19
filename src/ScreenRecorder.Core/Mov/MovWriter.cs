using System.Buffers.Binary;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Mov;

public enum MovVideoCodec
{
    /// <summary>H.264 / AVC, sample entry 'avc1' + 'avcC'; samples are 4-byte length-prefixed NAL units.</summary>
    H264,
    /// <summary>H.265 / HEVC, sample entry 'hvc1' + 'hvcC'; samples are 4-byte length-prefixed NAL units.</summary>
    Hevc,
    /// <summary>One PNG image per sample, sample entry 'png '. Depth 32 carries alpha.</summary>
    Png,
}

/// <summary>Video track description for <see cref="MovWriter"/>.</summary>
public sealed record MovVideoFormat(MovVideoCodec Codec, int Width, int Height, FrameRate Rate, int Depth = 24)
{
    public string FourCC => Codec switch
    {
        MovVideoCodec.H264 => "avc1",
        MovVideoCodec.Hevc => "hvc1",
        _ => "png ",
    };

    public string CompressorName => Codec switch
    {
        MovVideoCodec.H264 => "H.264",
        MovVideoCodec.Hevc => "HEVC",
        _ => "PNG",
    };

    /// <summary>YUV codecs are tagged BT.709 (limited range is implied by QuickTime 'nclc').</summary>
    public bool TagBt709 => Codec != MovVideoCodec.Png;
}

/// <summary>QuickTime timecode sample description flags ('tmcd').</summary>
[Flags]
public enum TimecodeFlags : uint
{
    None = 0,
    DropFrame = 0x1,
    Max24Hour = 0x2,
    NegativeTimesOk = 0x4,
    Counter = 0x8,
}

/// <summary>
/// Streaming QuickTime (.mov) writer for one constant-frame-rate video track plus an optional
/// timecode ('tmcd') track, matching what ffmpeg writes with <c>-timecode</c>:
/// <list type="bullet">
/// <item>ftyp 'qt  ', then a 64-bit mdat that grows as samples are written (no size limit),</item>
/// <item>the tmcd sample (start frame number, 4 bytes) is the first thing in mdat,</item>
/// <item>moov is written by <see cref="Finish"/>; chunk offsets switch to co64 when the file passes 4 GB.</item>
/// </list>
/// Sample N is presented at N/fps (stts has a single entry), exactly like the CFR pacer that feeds it.
/// </summary>
public sealed class MovWriter : IDisposable
{
    public const int VideoTrackId = 1;
    public const int TimecodeTrackId = 2;
    private static readonly DateTime Epoch1904 = new(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly Stream _out;
    private readonly bool _leaveOpen;
    private readonly MovVideoFormat _video;
    private readonly Timecode? _startTimecode;
    private readonly string? _title;
    private readonly ulong _creationTime;
    private readonly long _mdatStart;
    private readonly long _tcSampleOffset = -1;
    private readonly int _samplesPerChunk;
    private readonly List<int> _sizes = [];
    private readonly List<int> _syncSamples = []; // 1-based sample numbers
    private readonly List<long> _chunkOffsets = [];
    private readonly List<int> _chunkSampleCounts = [];
    private long _pos;
    private bool _finished;

    /// <summary>Media/movie time units per second.</summary>
    public int Timescale { get; }
    /// <summary>Duration of one frame in <see cref="Timescale"/> units.</summary>
    public int SampleDelta { get; }
    public MovVideoFormat Video => _video;
    public long SampleCount => _sizes.Count;
    public long BytesWritten => _pos;

    /// <summary>
    /// Complete codec configuration box(es) appended to the sample entry ('avcC' / 'hvcC').
    /// May be set any time before <see cref="Finish"/> (encoders often deliver it with the first frame).
    /// </summary>
    public byte[]? CodecConfigurationBox { get; set; }

    public MovWriter(Stream output, MovVideoFormat video, Timecode? startTimecode, string? title = null,
        DateTime? creationUtc = null, bool leaveOpen = false)
        : this(output, video, startTimecode, title, creationUtc, leaveOpen, null)
    {
    }

    internal MovWriter(Stream output, MovVideoFormat video, Timecode? startTimecode, string? title,
        DateTime? creationUtc, bool leaveOpen, (int Timescale, int Delta)? timing)
    {
        if (!output.CanSeek || !output.CanWrite) throw new ArgumentException("The output stream must be writable and seekable.", nameof(output));
        if (video.Width <= 0 || video.Height <= 0 || video.Width > 65535 || video.Height > 65535)
            throw new ArgumentOutOfRangeException(nameof(video), "Invalid frame size.");
        _out = output;
        _leaveOpen = leaveOpen;
        _video = video;
        _startTimecode = startTimecode;
        _title = title;
        var created = (creationUtc ?? DateTime.UtcNow).ToUniversalTime();
        _creationTime = created > Epoch1904 ? (ulong)(created - Epoch1904).TotalSeconds : 0;
        (Timescale, SampleDelta) = timing ?? ChooseTimescale(video.Rate);
        _samplesPerChunk = Math.Max(1, (int)Math.Round(video.Rate.Value));

        _pos = output.Position;
        var head = new BoxWriter();
        head.U32(20).FourCC("ftyp").FourCC("qt  ").U32(0x200).FourCC("qt  ");
        _mdatStart = _pos + head.Length;
        head.U32(1).FourCC("mdat").U64(0); // 64-bit size, patched in Finish
        head.CopyTo(_out);
        _pos += head.Length;

        if (startTimecode is { } tc)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, (uint)tc.ToFrameCount(video.Rate.TimecodeBase));
            _tcSampleOffset = _pos;
            _out.Write(b);
            _pos += 4;
        }
    }

    /// <summary>Creates the file (overwriting) with a large write buffer.</summary>
    public static MovWriter Create(string path, MovVideoFormat video, Timecode? startTimecode, string? title = null, DateTime? creationUtc = null)
    {
        var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 20);
        try { return new MovWriter(fs, video, startTimecode, title, creationUtc); }
        catch { fs.Dispose(); throw; }
    }

    /// <summary>ffmpeg's choice: the frame rate numerator doubled until it is at least 10000 (60 fps → 15360).</summary>
    public static (int Timescale, int Delta) ChooseTimescale(FrameRate rate)
    {
        long ts = rate.Numerator, delta = rate.Denominator;
        while (ts < 10000) { ts *= 2; delta *= 2; }
        if (ts > int.MaxValue || delta > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(rate));
        return ((int)ts, (int)delta);
    }

    /// <summary>Timecode flags as written by ffmpeg: drop-frame when the label is DF, and 24-hour wrap.</summary>
    public static TimecodeFlags FlagsFor(Timecode tc) => TimecodeFlags.Max24Hour | (tc.DropFrame ? TimecodeFlags.DropFrame : 0);

    /// <summary>Appends one frame (already in the track's sample format).</summary>
    public void AddSample(ReadOnlySpan<byte> data, bool keyframe)
    {
        if (data.Length == 0) throw new ArgumentException("Empty sample.", nameof(data));
        BeginSample(keyframe);
        _out.Write(data);
        EndSample(data.Length);
    }

    /// <summary>Test hook: records a sample of <paramref name="size"/> bytes without writing them (sparse file).</summary>
    internal void AddSyntheticSample(int size, bool keyframe)
    {
        BeginSample(keyframe);
        _out.Seek(size, SeekOrigin.Current);
        EndSample(size);
    }

    private void BeginSample(bool keyframe)
    {
        if (_finished) throw new InvalidOperationException("The file has been finished.");
        if (_chunkSampleCounts.Count == 0 || _chunkSampleCounts[^1] >= _samplesPerChunk)
        {
            _chunkOffsets.Add(_pos);
            _chunkSampleCounts.Add(0);
        }
        if (keyframe) _syncSamples.Add(_sizes.Count + 1);
    }

    private void EndSample(int size)
    {
        _chunkSampleCounts[^1]++;
        _sizes.Add(size);
        _pos += size;
    }

    /// <summary>Patches the mdat size and appends moov. The file is playable after this returns.</summary>
    public void Finish()
    {
        if (_finished) return;
        if (_video.Codec != MovVideoCodec.Png && CodecConfigurationBox is null && _sizes.Count > 0)
            throw new InvalidOperationException("No codec configuration (SPS/PPS) was provided for the video track.");
        _finished = true;

        _out.Flush();
        _out.Seek(_mdatStart + 8, SeekOrigin.Begin);
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(b, (ulong)(_pos - _mdatStart));
        _out.Write(b);
        _out.Seek(_pos, SeekOrigin.Begin);

        BuildMoov().CopyTo(_out);
        _out.Flush();
    }

    public void Dispose()
    {
        try
        {
            if (!_finished) Finish();
        }
        catch (InvalidOperationException) { }
        catch (IOException) { }
        finally
        {
            if (!_leaveOpen) _out.Dispose();
        }
    }

    // ───────────────────────── moov ─────────────────────────

    private ulong Duration => (ulong)_sizes.Count * (ulong)SampleDelta;

    private BoxWriter BuildMoov()
    {
        var w = new BoxWriter();
        bool hasTc = _startTimecode is not null;
        bool co64 = _pos > uint.MaxValue;
        w.Begin("moov");
        WriteMvhd(w, hasTc ? 3 : 2);
        WriteVideoTrak(w, hasTc, co64);
        if (hasTc) WriteTimecodeTrak(w, co64);
        if (!string.IsNullOrEmpty(_title))
        {
            var text = System.Text.Encoding.UTF8.GetBytes(_title);
            w.Begin("udta").Begin("©nam").U16(text.Length).U16(0).Bytes(text).End().End();
        }
        w.End();
        return w;
    }

    private void WriteMvhd(BoxWriter w, int nextTrackId)
    {
        bool v1 = Duration > uint.MaxValue || _creationTime > uint.MaxValue;
        w.Begin("mvhd").FullBoxHeader(v1 ? 1 : 0, 0);
        WriteTimes(w, v1);
        w.U32((uint)Timescale);
        WriteDuration(w, v1, Duration);
        w.U32(0x00010000).U16(0x0100).Zeros(10);
        WriteMatrix(w);
        w.Zeros(24); // preview time/duration, poster time, selection time/duration, current time
        w.U32((uint)nextTrackId);
        w.End();
    }

    private void WriteTimes(BoxWriter w, bool v1)
    {
        if (v1) w.U64(_creationTime).U64(_creationTime);
        else w.U32((uint)_creationTime).U32((uint)_creationTime);
    }

    private static void WriteDuration(BoxWriter w, bool v1, ulong d)
    {
        if (v1) w.U64(d);
        else w.U32((uint)d);
    }

    private static void WriteMatrix(BoxWriter w) =>
        w.U32(0x00010000).U32(0).U32(0).U32(0).U32(0x00010000).U32(0).U32(0).U32(0).U32(0x40000000);

    private void WriteTkhd(BoxWriter w, int trackId, int width, int height)
    {
        bool v1 = Duration > uint.MaxValue || _creationTime > uint.MaxValue;
        w.Begin("tkhd").FullBoxHeader(v1 ? 1 : 0, 0x3); // enabled | in movie
        WriteTimes(w, v1);
        w.U32((uint)trackId).U32(0);
        WriteDuration(w, v1, Duration);
        w.Zeros(8).U16(0).U16(0).U16(0).U16(0); // reserved, layer, alternate group, volume, reserved
        WriteMatrix(w);
        w.U32((uint)width << 16).U32((uint)height << 16);
        w.End();
    }

    private void WriteEdts(BoxWriter w)
    {
        bool v1 = Duration > uint.MaxValue;
        w.Begin("edts").Begin("elst").FullBoxHeader(v1 ? 1 : 0, 0).U32(1);
        if (v1) w.U64(Duration).U64(0);
        else w.U32((uint)Duration).U32(0);
        w.U32(0x00010000).End().End();
    }

    private void WriteMdhd(BoxWriter w)
    {
        bool v1 = Duration > uint.MaxValue || _creationTime > uint.MaxValue;
        w.Begin("mdhd").FullBoxHeader(v1 ? 1 : 0, 0);
        WriteTimes(w, v1);
        w.U32((uint)Timescale);
        WriteDuration(w, v1, Duration);
        w.U16(0x55C4).U16(0); // language 'und' (ISO-639-2/T packed), quality
        w.End();
    }

    private static void WriteHdlr(BoxWriter w, string componentType, string subType, string name) =>
        w.Begin("hdlr").FullBoxHeader(0, 0).FourCC(componentType).FourCC(subType).U32(0).U32(0).U32(0).Pascal(name).End();

    private static void WriteDinf(BoxWriter w) =>
        w.Begin("dinf").Begin("dref").FullBoxHeader(0, 0).U32(1).Begin("alis").FullBoxHeader(0, 1).End().End().End();

    private void WriteVideoTrak(BoxWriter w, bool hasTc, bool co64)
    {
        w.Begin("trak");
        WriteTkhd(w, VideoTrackId, _video.Width, _video.Height);
        WriteEdts(w);
        if (hasTc) w.Begin("tref").Begin("tmcd").U32(TimecodeTrackId).End().End();
        w.Begin("mdia");
        WriteMdhd(w);
        WriteHdlr(w, "mhlr", "vide", "VideoHandler");
        w.Begin("minf");
        w.Begin("vmhd").FullBoxHeader(0, 1).U16(0).U16(0).U16(0).U16(0).End();
        WriteHdlr(w, "dhlr", "alis", "DataHandler");
        WriteDinf(w);
        w.Begin("stbl");

        // stsd: QuickTime ImageDescription
        w.Begin("stsd").FullBoxHeader(0, 0).U32(1);
        w.Begin(_video.FourCC).Zeros(6).U16(1);
        w.U16(0).U16(0).U32(0);          // version, revision, vendor
        w.U32(0).U32(0x200);             // temporal quality, spatial quality (codecNormalQuality)
        w.U16(_video.Width).U16(_video.Height);
        w.U32(0x00480000).U32(0x00480000); // 72 dpi
        w.U32(0).U16(1);                 // data size, frame count
        w.PascalFixed(_video.CompressorName, 32);
        w.U16(_video.Depth).U16(0xFFFF); // depth, color table id -1
        if (CodecConfigurationBox is { } cfg) w.Bytes(cfg);
        if (_video.TagBt709) w.Begin("colr").FourCC("nclc").U16(1).U16(1).U16(1).End();
        w.Begin("pasp").U32(1).U32(1).End();
        w.End().End();

        // stts: constant frame duration
        w.Begin("stts").FullBoxHeader(0, 0);
        if (_sizes.Count == 0) w.U32(0);
        else w.U32(1).U32((uint)_sizes.Count).U32((uint)SampleDelta);
        w.End();

        // stss: omitted when every sample is a sync sample (PNG, all-intra)
        if (_syncSamples.Count != _sizes.Count)
        {
            w.Begin("stss").FullBoxHeader(0, 0).U32((uint)_syncSamples.Count);
            foreach (var s in _syncSamples) w.U32((uint)s);
            w.End();
        }

        // stsc: run-length of samples-per-chunk
        var runs = new List<(int FirstChunk, int Count)>();
        for (int i = 0; i < _chunkSampleCounts.Count; i++)
            if (runs.Count == 0 || runs[^1].Count != _chunkSampleCounts[i]) runs.Add((i + 1, _chunkSampleCounts[i]));
        w.Begin("stsc").FullBoxHeader(0, 0).U32((uint)runs.Count);
        foreach (var (first, count) in runs) w.U32((uint)first).U32((uint)count).U32(1);
        w.End();

        // stsz
        w.Begin("stsz").FullBoxHeader(0, 0);
        bool constant = _sizes.Count > 0 && _sizes.TrueForAll(s => s == _sizes[0]);
        if (constant) w.U32((uint)_sizes[0]).U32((uint)_sizes.Count);
        else
        {
            w.U32(0).U32((uint)_sizes.Count);
            foreach (var s in _sizes) w.U32((uint)s);
        }
        w.End();

        WriteChunkOffsets(w, _chunkOffsets, co64);
        w.End().End().End().End(); // stbl, minf, mdia, trak
    }

    private static void WriteChunkOffsets(BoxWriter w, IReadOnlyList<long> offsets, bool co64)
    {
        w.Begin(co64 ? "co64" : "stco").FullBoxHeader(0, 0).U32((uint)offsets.Count);
        foreach (var o in offsets)
        {
            if (co64) w.U64((ulong)o);
            else w.U32((uint)o);
        }
        w.End();
    }

    private void WriteTimecodeTrak(BoxWriter w, bool co64)
    {
        var tc = _startTimecode!.Value;
        w.Begin("trak");
        WriteTkhd(w, TimecodeTrackId, 0, 0);
        WriteEdts(w);
        w.Begin("mdia");
        WriteMdhd(w);
        WriteHdlr(w, "mhlr", "tmcd", "TimeCodeHandler");
        w.Begin("minf");
        w.Begin("gmhd");
        w.Begin("gmin").FullBoxHeader(0, 0).U16(0x40).U16(0x8000).U16(0x8000).U16(0x8000).U16(0).U16(0).End();
        w.Begin("tmcd").Begin("tcmi").FullBoxHeader(0, 0)
            .U16(0).U16(0).U16(12).U16(0)                 // font, face, size, reserved
            .U16(0).U16(0).U16(0)                         // text colour
            .U16(0xFFFF).U16(0xFFFF).U16(0xFFFF)          // background colour
            .Pascal("Lucida Grande").End().End();
        w.End();
        WriteHdlr(w, "dhlr", "alis", "DataHandler");
        WriteDinf(w);
        w.Begin("stbl");
        w.Begin("stsd").FullBoxHeader(0, 0).U32(1);
        w.Begin("tmcd").Zeros(6).U16(1)
            .U32(0)                                       // reserved
            .U32((uint)FlagsFor(tc))
            .U32((uint)Timescale)
            .U32((uint)SampleDelta)                       // frame duration
            .U8(_video.Rate.TimecodeBase)                 // number of frames per second (24/25/30/60)
            .U8(0)
            .End();
        w.End();
        // One sample spanning the whole movie.
        ulong d = Math.Max(Duration, (ulong)SampleDelta);
        w.Begin("stts").FullBoxHeader(0, 0).U32(1).U32(1).U32((uint)Math.Min(d, uint.MaxValue)).End();
        w.Begin("stsc").FullBoxHeader(0, 0).U32(1).U32(1).U32(1).U32(1).End();
        w.Begin("stsz").FullBoxHeader(0, 0).U32(4).U32(1).End();
        WriteChunkOffsets(w, [_tcSampleOffset], co64);
        w.End().End().End().End();
    }
}
