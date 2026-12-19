using ScreenRecorder.Core.Video;

namespace ScreenRecorder.Core.Mov;

/// <summary>
/// Feeds Annex-B access units from a hardware/software encoder into a <see cref="MovWriter"/>:
/// parameter sets go into 'avcC'/'hvcC' (collected from the encoder's sequence header and/or in-band),
/// AUD/filler NALs are dropped, the rest is converted to 4-byte length-prefixed samples, and
/// keyframes are detected from the NAL types (IDR for H.264, IRAP for HEVC).
/// </summary>
public sealed class AnnexBMovMuxer : IDisposable
{
    private readonly MovWriter _writer;
    private readonly bool _hevc;
    private readonly List<byte[]> _vps = [], _sps = [], _pps = [];

    public long Samples => _writer.SampleCount;
    public long Keyframes { get; private set; }
    /// <summary>Parameter sets that differed from the first ones and were kept in-band.</summary>
    public int InBandParameterSets { get; private set; }
    public MovWriter Writer => _writer;

    public AnnexBMovMuxer(MovWriter writer)
    {
        if (writer.Video.Codec == MovVideoCodec.Png) throw new ArgumentException("PNG tracks don't use Annex-B.", nameof(writer));
        _writer = writer;
        _hevc = writer.Video.Codec == MovVideoCodec.Hevc;
    }

    /// <summary>Takes parameter sets from an encoder's sequence header (e.g. MF_MT_MPEG_SEQUENCE_HEADER).</summary>
    public void AddSequenceHeader(ReadOnlySpan<byte> annexB)
    {
        foreach (var r in NalUnits.SplitAnnexB(annexB))
            TryStoreParameterSet(annexB[r]);
    }

    /// <summary>Writes one encoded frame. Returns false if it contained no picture data.</summary>
    public bool WriteAccessUnit(ReadOnlySpan<byte> annexB)
    {
        var nals = NalUnits.SplitAnnexB(annexB);
        if (nals.Count == 0 && annexB.Length > 0)
            throw new InvalidDataException("Encoder output is not an Annex-B byte stream.");
        var keep = new List<Range>(nals.Count);
        bool key = false;
        foreach (var r in nals)
        {
            var nal = annexB[r];
            int type = _hevc ? NalUnits.HevcType(nal[0]) : NalUnits.H264Type(nal[0]);
            if (IsDropped(type)) continue;
            if (IsParameterSet(type))
            {
                if (TryStoreParameterSet(nal) || IsKnown(type, nal)) continue;
                InBandParameterSets++;
            }
            if (_hevc ? NalUnits.IsHevcIrap(type) : type == NalUnits.H264Idr) key = true;
            keep.Add(r);
        }
        if (keep.Count == 0) return false;
        _writer.AddSample(NalUnits.ToLengthPrefixed(annexB, keep), key);
        if (key) Keyframes++;
        return true;
    }

    public bool HasParameterSets => _sps.Count > 0 && _pps.Count > 0 && (!_hevc || _vps.Count > 0);

    /// <summary>Builds the decoder configuration box and writes moov.</summary>
    public void Finish()
    {
        if (HasParameterSets)
            _writer.CodecConfigurationBox = _hevc ? HevcDecoderConfig.BuildBox(_vps, _sps, _pps) : AvcDecoderConfig.BuildBox(_sps, _pps);
        _writer.Finish();
    }

    public void Dispose() => _writer.Dispose();

    private bool IsDropped(int type) => _hevc
        ? type is NalUnits.HevcAud or NalUnits.HevcFiller
        : type is NalUnits.H264Aud or NalUnits.H264Filler;

    private bool IsParameterSet(int type) => _hevc
        ? type is NalUnits.HevcVps or NalUnits.HevcSps or NalUnits.HevcPps
        : type is NalUnits.H264Sps or NalUnits.H264Pps;

    private List<byte[]>? ListFor(int type) => _hevc
        ? type switch { NalUnits.HevcVps => _vps, NalUnits.HevcSps => _sps, NalUnits.HevcPps => _pps, _ => null }
        : type switch { NalUnits.H264Sps => _sps, NalUnits.H264Pps => _pps, _ => null };

    private bool IsKnown(int type, ReadOnlySpan<byte> nal)
    {
        var list = ListFor(type);
        if (list is null) return false;
        foreach (var p in list) if (nal.SequenceEqual(p)) return true;
        return false;
    }

    /// <summary>Stores the first parameter set of each kind. Returns true if this NAL was stored now.</summary>
    private bool TryStoreParameterSet(ReadOnlySpan<byte> nal)
    {
        if (nal.Length == 0) return false;
        int type = _hevc ? NalUnits.HevcType(nal[0]) : NalUnits.H264Type(nal[0]);
        var list = ListFor(type);
        if (list is null || list.Count > 0) return false;
        list.Add(nal.ToArray());
        return true;
    }
}
