using ScreenRecorder.Core.Video;

namespace ScreenRecorder.Core.Tests;

public class CodecConfigTests
{
    /// <summary>H.264 SPS NAL (with header and emulation prevention) for the given profile/level.</summary>
    internal static byte[] BuildAvcSps(int profile, int level, int chroma = 1, int bitDepthMinus8 = 0)
    {
        var w = new TestBitWriter()
            .Bits((ulong)profile, 8).Bits(0, 8).Bits((ulong)level, 8)
            .Ue(0);                                   // seq_parameter_set_id
        if (AvcSpsInfo.IsHighProfileFamily(profile))
        {
            w.Ue((uint)chroma);
            if (chroma == 3) w.Bits(0, 1);
            w.Ue((uint)bitDepthMinus8).Ue((uint)bitDepthMinus8).Bits(0, 1).Bits(0, 1); // qpprime, seq_scaling_matrix_present
        }
        w.Ue(4)        // log2_max_frame_num_minus4
         .Ue(2)        // pic_order_cnt_type
         .Ue(1).Bits(0, 1)  // max_num_ref_frames, gaps
         .Ue(119).Ue(67)    // 1920x1088 in MBs - 1
         .Bits(1, 1).Bits(1, 1).Bits(1, 1) // frame_mbs_only, direct_8x8, frame_cropping
         .Ue(0).Ue(0).Ue(0).Ue(4)
         .Bits(0, 1);       // vui
        return [0x67, .. NalUnits.FromRbsp(w.Finish())];
    }

    internal static (byte[] Vps, byte[] Sps, byte[] Pps) BuildHevcParameterSets(int maxSubLayersMinus1)
    {
        var s = new TestBitWriter()
            .Bits(0, 4).Bits((ulong)maxSubLayersMinus1, 3).Bits(1, 1)          // vps id, max_sub_layers_minus1, temporal_id_nesting
            .Bits(0, 2).Bits(1, 1).Bits(1, 5)                                  // profile space 0, tier High, Main
            .Bits(0x60000000, 32)                                              // compatibility: Main + Main10
            .Bits(0x900000000000, 48)                                          // progressive + frame-only
            .Bits(153, 8);                                                     // level 5.1
        for (int i = 0; i < maxSubLayersMinus1; i++) s.Bits(i == 0 ? 1UL : 0, 1).Bits(1, 1); // sub_layer_profile/level_present
        if (maxSubLayersMinus1 > 0) for (int i = maxSubLayersMinus1; i < 8; i++) s.Bits(0, 2);
        for (int i = 0; i < maxSubLayersMinus1; i++)
        {
            if (i == 0) s.Bits(0xABCDEF, 24).Bits(0, 64);                      // 88 bits of sub-layer profile
            s.Bits(120, 8);                                                    // sub-layer level
        }
        s.Ue(0)          // sps id
         .Ue(1)          // chroma 4:2:0
         .Ue(1920).Ue(1080)
         .Bits(1, 1).Ue(0).Ue(0).Ue(0).Ue(4) // conformance window
         .Ue(2).Ue(2);   // 10-bit luma/chroma
        byte[] sps = [0x42, 0x01, .. NalUnits.FromRbsp(s.Finish())];
        byte[] vps = [0x40, 0x01, 0x0C, 0x01, 0xFF, 0xFF, 0x01, 0x60, 0x00, 0x00, 0x03, 0x00, 0x90, 0x00, 0x00, 0x03, 0x00, 0x00, 0x03, 0x00, 0x99, 0x95, 0x98, 0x09];
        byte[] pps = [0x44, 0x01, 0xC1, 0x72, 0xB4, 0x62, 0x40];
        return (vps, sps, pps);
    }

    [Fact]
    public void SplitsAnnexBWithThreeAndFourByteStartCodes()
    {
        byte[] data = [0xFF, 0, 0, 0, 1, 0x67, 0x42, 0, 0, 1, 0x68, 0xCE, 0, 0, 0, 0, 1, 0x65, 0x88, 0x00, 0x00, 0x03, 0x01, 0, 0];
        var nals = NalUnits.SplitAnnexB(data);
        Assert.Equal(3, nals.Count);
        Assert.Equal([0x67, 0x42], data[nals[0]]);
        Assert.Equal([0x68, 0xCE], data[nals[1]]);                   // trailing zeros of a 4-byte start code removed
        Assert.Equal([0x65, 0x88, 0x00, 0x00, 0x03, 0x01], data[nals[2]]);
        Assert.True(NalUnits.IsAnnexB(data.AsSpan(1)));
        Assert.False(NalUnits.IsAnnexB([0, 0, 2, 1]));
        Assert.Empty(NalUnits.SplitAnnexB([1, 2, 3, 4]));
    }

    [Fact]
    public void ConvertsToLengthPrefixed()
    {
        byte[] data = [0, 0, 1, 0x65, 1, 2, 3, 0, 0, 0, 1, 0x41, 9];
        var lp = NalUnits.ToLengthPrefixed(data, NalUnits.SplitAnnexB(data));
        Assert.Equal([0, 0, 0, 4, 0x65, 1, 2, 3, 0, 0, 0, 2, 0x41, 9], lp);
    }

    [Fact]
    public void EmulationPreventionRoundTrips()
    {
        byte[] rbsp = [0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x02, 0x00, 0x00, 0x03, 0x00, 0x00, 0x04, 0xFF];
        var ebsp = NalUnits.FromRbsp(rbsp);
        Assert.Equal([0x00, 0x00, 0x03, 0x00, 0x00, 0x03, 0x01, 0x00, 0x00, 0x03, 0x02, 0x00, 0x00, 0x03, 0x03, 0x00, 0x00, 0x04, 0xFF], ebsp);
        Assert.Equal(rbsp, NalUnits.ToRbsp(ebsp));
        Assert.Empty(NalUnits.SplitAnnexB(ebsp)); // no false start codes
    }

    [Fact]
    public void BitReaderDecodesExpGolomb()
    {
        var bytes = new TestBitWriter().Ue(0).Ue(1).Ue(2).Ue(255).Ue(1920).Bits(0b101, 3).Finish();
        var r = new BitReader(bytes);
        Assert.Equal((0u, 1u, 2u, 255u, 1920u), (r.ReadUe(), r.ReadUe(), r.ReadUe(), r.ReadUe(), r.ReadUe()));
        Assert.Equal(5UL, r.ReadBits(3));
        var se = new BitReader(new TestBitWriter().Ue(1).Ue(2).Ue(3).Finish());
        Assert.Equal((1, -1, 2), (se.ReadSe(), se.ReadSe(), se.ReadSe()));
    }

    [Fact]
    public void AvcCForHighProfileHasChromaAndBitDepthExtension()
    {
        var sps = BuildAvcSps(100, 42);
        byte[] pps = [0x68, 0xEE, 0x3C, 0x80];
        var info = AvcSpsInfo.Parse(sps);
        Assert.Equal(new AvcSpsInfo(100, 0, 42, 0, 1, 0, 0), info);

        var box = AvcDecoderConfig.BuildBox([sps], [pps]);
        var expected = new List<byte> { 0, 0, 0, 0, (byte)'a', (byte)'v', (byte)'c', (byte)'C', 1, 100, 0, 42, 0xFF, 0xE1, 0, (byte)sps.Length };
        expected.AddRange(sps);
        expected.AddRange([1, 0, (byte)pps.Length]);
        expected.AddRange(pps);
        expected.AddRange([0xFD, 0xF8, 0xF8, 0x00]);
        expected[3] = (byte)expected.Count;
        Assert.Equal(expected, box);
    }

    [Fact]
    public void AvcCForBaselineHasNoExtensionAndHigh444IsParsed()
    {
        var baseline = BuildAvcSps(66, 31);
        var box = AvcDecoderConfig.BuildBox([baseline], [[0x68, 0xCE]]);
        Assert.Equal(8 + 6 + 2 + baseline.Length + 1 + 2 + 2, box.Length);
        Assert.Equal(66, box[9]);

        var hi444 = AvcSpsInfo.Parse(BuildAvcSps(244, 51, chroma: 3, bitDepthMinus8: 2));
        Assert.Equal((3, 2, 2), (hi444.ChromaFormatIdc, hi444.BitDepthLumaMinus8, hi444.BitDepthChromaMinus8));
        Assert.Throws<InvalidDataException>(() => AvcSpsInfo.Parse([0x68, 1, 2, 3]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void HvcCFieldsComeFromTheSps(int maxSub)
    {
        var (vps, sps, pps) = BuildHevcParameterSets(maxSub);
        var info = HevcSpsInfo.Parse(sps);
        Assert.Equal((0, 1, 1), (info.ProfileSpace, info.TierFlag, info.ProfileIdc));
        Assert.Equal(0x60000000u, info.ProfileCompatibilityFlags);
        Assert.Equal(0x900000000000UL, info.ConstraintIndicatorFlags);
        Assert.Equal(153, info.LevelIdc);
        Assert.Equal((1, 1920, 1080, 2, 2), (info.ChromaFormatIdc, info.Width, info.Height, info.BitDepthLumaMinus8, info.BitDepthChromaMinus8));
        Assert.Equal(maxSub, info.MaxSubLayersMinus1);

        var b = HevcDecoderConfig.BuildBox([vps], [sps], [pps]);
        Assert.Equal("hvcC", System.Text.Encoding.ASCII.GetString(b, 4, 4));
        Assert.Equal(b.Length, (b[0] << 24) | (b[1] << 16) | (b[2] << 8) | b[3]);
        var c = b[8..];
        Assert.Equal(1, c[0]);
        Assert.Equal(0b0010_0001, c[1]);                              // space 0, tier 1, profile 1
        Assert.Equal([0x60, 0, 0, 0], c[2..6]);
        Assert.Equal([0x90, 0, 0, 0, 0, 0], c[6..12]);
        Assert.Equal(153, c[12]);
        Assert.Equal([0xF0, 0x00, 0xFC, 0xFD, 0xFA, 0xFA, 0, 0], c[13..21]);
        Assert.Equal(((maxSub + 1) << 3) | 0b100 | 3, c[21]);
        Assert.Equal(3, c[22]);                                       // arrays
        Assert.Equal(0x80 | 32, c[23]);
        Assert.Equal([0, 1, 0, (byte)vps.Length], c[24..28]);
        Assert.Equal(vps, c[28..(28 + vps.Length)]);
        int p = 28 + vps.Length;
        Assert.Equal(0x80 | 33, c[p]);
        Assert.Equal(sps, c[(p + 5)..(p + 5 + sps.Length)]);
        p += 5 + sps.Length;
        Assert.Equal(0x80 | 34, c[p]);
        Assert.Equal(pps, c[(p + 5)..]);
    }
}
