using ScreenRecorder.Core.Mov;

namespace ScreenRecorder.Core.Video;

/// <summary>Fields of an H.264 sequence parameter set needed for 'avcC'.</summary>
public sealed record AvcSpsInfo(int ProfileIdc, int ConstraintFlags, int LevelIdc, int SpsId, int ChromaFormatIdc, int BitDepthLumaMinus8, int BitDepthChromaMinus8)
{
    /// <summary>Profiles whose SPS carries chroma_format_idc and bit depths (and whose avcC has the extension fields).</summary>
    public static bool IsHighProfileFamily(int profileIdc) =>
        profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135;

    /// <summary>Parses an SPS NAL unit (including its 1-byte header, emulation prevention allowed).</summary>
    public static AvcSpsInfo Parse(ReadOnlySpan<byte> spsNal)
    {
        if (spsNal.Length < 4 || NalUnits.H264Type(spsNal[0]) != NalUnits.H264Sps) throw new InvalidDataException("Not an H.264 SPS.");
        var rbsp = NalUnits.ToRbsp(spsNal);
        var r = new BitReader(rbsp, 1);
        int profile = (int)r.ReadBits(8), constraints = (int)r.ReadBits(8), level = (int)r.ReadBits(8);
        int id = (int)r.ReadUe();
        int chroma = 1, bdl = 0, bdc = 0;
        if (IsHighProfileFamily(profile))
        {
            chroma = (int)r.ReadUe();
            if (chroma == 3) r.ReadBit(); // separate_colour_plane_flag
            bdl = (int)r.ReadUe();
            bdc = (int)r.ReadUe();
        }
        return new AvcSpsInfo(profile, constraints, level, id, chroma, bdl, bdc);
    }
}

/// <summary>Builds the 'avcC' box (ISO/IEC 14496-15 AVCDecoderConfigurationRecord).</summary>
public static class AvcDecoderConfig
{
    public static byte[] BuildBox(IReadOnlyList<byte[]> spsList, IReadOnlyList<byte[]> ppsList)
    {
        if (spsList.Count == 0 || ppsList.Count == 0) throw new InvalidOperationException("avcC needs at least one SPS and one PPS.");
        if (spsList.Count > 31) throw new InvalidOperationException("Too many SPS.");
        var info = AvcSpsInfo.Parse(spsList[0]);
        var w = new BoxWriter();
        w.Begin("avcC")
            .U8(1).U8(info.ProfileIdc).U8(info.ConstraintFlags).U8(info.LevelIdc)
            .U8(0xFC | 3)                       // lengthSizeMinusOne = 3
            .U8(0xE0 | spsList.Count);
        foreach (var sps in spsList) w.U16(sps.Length).Bytes(sps);
        w.U8(ppsList.Count);
        foreach (var pps in ppsList) w.U16(pps.Length).Bytes(pps);
        if (AvcSpsInfo.IsHighProfileFamily(info.ProfileIdc))
        {
            w.U8(0xFC | info.ChromaFormatIdc)
                .U8(0xF8 | info.BitDepthLumaMinus8)
                .U8(0xF8 | info.BitDepthChromaMinus8)
                .U8(0);                          // numOfSequenceParameterSetExt
        }
        return w.End().ToArray();
    }
}

/// <summary>Fields of an HEVC sequence parameter set needed for 'hvcC'.</summary>
public sealed record HevcSpsInfo(
    int ProfileSpace, int TierFlag, int ProfileIdc, uint ProfileCompatibilityFlags, ulong ConstraintIndicatorFlags, int LevelIdc,
    int MaxSubLayersMinus1, bool TemporalIdNesting, int ChromaFormatIdc, int Width, int Height, int BitDepthLumaMinus8, int BitDepthChromaMinus8)
{
    /// <summary>Parses an SPS NAL unit (including its 2-byte header).</summary>
    public static HevcSpsInfo Parse(ReadOnlySpan<byte> spsNal)
    {
        if (spsNal.Length < 4 || NalUnits.HevcType(spsNal[0]) != NalUnits.HevcSps) throw new InvalidDataException("Not an HEVC SPS.");
        var r = new BitReader(NalUnits.ToRbsp(spsNal), 2);
        r.ReadBits(4);                           // sps_video_parameter_set_id
        int maxSub = (int)r.ReadBits(3);
        bool nesting = r.ReadBit() == 1;

        // profile_tier_level(1, maxSub)
        int space = (int)r.ReadBits(2), tier = (int)r.ReadBit(), profile = (int)r.ReadBits(5);
        uint compat = (uint)r.ReadBits(32);
        ulong constraints = r.ReadBits(48);
        int level = (int)r.ReadBits(8);
        var profilePresent = new bool[maxSub];
        var levelPresent = new bool[maxSub];
        for (int i = 0; i < maxSub; i++)
        {
            profilePresent[i] = r.ReadBit() == 1;
            levelPresent[i] = r.ReadBit() == 1;
        }
        if (maxSub > 0)
            for (int i = maxSub; i < 8; i++) r.ReadBits(2);
        for (int i = 0; i < maxSub; i++)
        {
            if (profilePresent[i]) r.Skip(88);
            if (levelPresent[i]) r.Skip(8);
        }

        r.ReadUe();                              // sps_seq_parameter_set_id
        int chroma = (int)r.ReadUe();
        if (chroma == 3) r.ReadBit();
        int width = (int)r.ReadUe(), height = (int)r.ReadUe();
        if (r.ReadBit() == 1) { r.ReadUe(); r.ReadUe(); r.ReadUe(); r.ReadUe(); } // conformance window
        int bdl = (int)r.ReadUe(), bdc = (int)r.ReadUe();
        return new HevcSpsInfo(space, tier, profile, compat, constraints, level, maxSub, nesting, chroma, width, height, bdl, bdc);
    }
}

/// <summary>Builds the 'hvcC' box (ISO/IEC 14496-15 HEVCDecoderConfigurationRecord).</summary>
public static class HevcDecoderConfig
{
    public static byte[] BuildBox(IReadOnlyList<byte[]> vpsList, IReadOnlyList<byte[]> spsList, IReadOnlyList<byte[]> ppsList)
    {
        if (vpsList.Count == 0 || spsList.Count == 0 || ppsList.Count == 0)
            throw new InvalidOperationException("hvcC needs a VPS, an SPS and a PPS.");
        var s = HevcSpsInfo.Parse(spsList[0]);
        var w = new BoxWriter();
        w.Begin("hvcC")
            .U8(1)
            .U8((s.ProfileSpace << 6) | (s.TierFlag << 5) | s.ProfileIdc)
            .U32(s.ProfileCompatibilityFlags)
            .U16((int)(s.ConstraintIndicatorFlags >> 32)).U32((uint)s.ConstraintIndicatorFlags)
            .U8(s.LevelIdc)
            .U16(0xF000)                         // min_spatial_segmentation_idc = 0
            .U8(0xFC)                            // parallelismType = 0 (unknown)
            .U8(0xFC | s.ChromaFormatIdc)
            .U8(0xF8 | s.BitDepthLumaMinus8)
            .U8(0xF8 | s.BitDepthChromaMinus8)
            .U16(0)                              // avgFrameRate unspecified
            .U8(((s.MaxSubLayersMinus1 + 1) << 3) | ((s.TemporalIdNesting ? 1 : 0) << 2) | 3) // constantFrameRate 0, lengthSizeMinusOne 3
            .U8(3);
        WriteArray(w, NalUnits.HevcVps, vpsList);
        WriteArray(w, NalUnits.HevcSps, spsList);
        WriteArray(w, NalUnits.HevcPps, ppsList);
        return w.End().ToArray();

        static void WriteArray(BoxWriter w, int type, IReadOnlyList<byte[]> nals)
        {
            w.U8(0x80 | type).U16(nals.Count); // array_completeness = 1
            foreach (var n in nals) w.U16(n.Length).Bytes(n);
        }
    }
}
