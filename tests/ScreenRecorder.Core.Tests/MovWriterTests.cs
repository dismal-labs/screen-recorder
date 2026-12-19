using System.Buffers.Binary;
using ScreenRecorder.Core.Mov;
using ScreenRecorder.Core.Overlay;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.Core.Tests;

public sealed class MovWriterTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sr-mov-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string NewPath() => Path.Combine(_dir, $"{Guid.NewGuid():N}.mov");

    private static byte[] Frame(int w, int h, int seed, bool alpha)
    {
        var f = new byte[w * h * 4];
        var rng = new Random(seed);
        rng.NextBytes(f);
        if (!alpha) for (int i = 3; i < f.Length; i += 4) f[i] = 255;
        return f;
    }

    [Fact]
    public void PngTrackWithAlphaRoundTripsAndHasExpectedBoxTree()
    {
        const int w = 24, h = 10;
        var path = NewPath();
        var frames = Enumerable.Range(0, 5).Select(i => Frame(w, h, i, alpha: true)).ToList();
        var start = Timecode.FromFrameCount(90000, 25, false); // 01:00:00:00
        using (var mov = MovWriter.Create(path, new MovVideoFormat(MovVideoCodec.Png, w, h, FrameRate.Fps25, 32), start, "Cursor overlay",
                   new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc)))
        {
            foreach (var f in frames) mov.AddSample(PngWriter.EncodeBgra(w, h, f, alpha: true), keyframe: true);
            mov.Finish();
        }

        var file = MovFile.Read(path);
        Assert.Equal(["ftyp", "mdat", "moov"], file.Top.Select(b => b.Type));
        var ftyp = file.Get("ftyp");
        Assert.Equal("qt  ", ftyp.FourCC(0));
        var mdat = file.Get("mdat");
        Assert.Equal(16, mdat.HeaderSize);                         // 64-bit size
        Assert.Equal(file.Get("moov").Offset, mdat.Offset + mdat.Size);

        var moov = file.Get("moov");
        Assert.Equal(["mvhd", "trak", "trak", "udta"], moov.Children.Select(c => c.Type));
        var mvhd = moov.Get("mvhd");
        Assert.Equal(0, mvhd.Payload[0]);
        Assert.Equal(12800u, mvhd.U32(12));                       // timescale (25 * 512)
        Assert.Equal(5u * 512, mvhd.U32(16));                     // duration
        Assert.Equal(3u, mvhd.U32(96));                           // next track id

        var video = file.TrakWithHandler("vide");
        Assert.Equal(1u, video.Get("tkhd").U32(12));               // track id
        Assert.Equal((uint)w << 16, video.Get("tkhd").U32(76));
        Assert.Equal((uint)h << 16, video.Get("tkhd").U32(80));
        Assert.Equal(2u, video.Get("tref/tmcd").U32(0));           // references the timecode track
        var elst = video.Get("edts/elst");
        Assert.Equal((1u, 5u * 512, 0u, 0x10000u), (elst.U32(4), elst.U32(8), elst.U32(12), elst.U32(16)));
        Assert.Equal(["vmhd", "hdlr", "dinf", "stbl"], video.Get("mdia/minf").Children.Select(c => c.Type));

        var stbl = video.Get("mdia/minf/stbl");
        var stsd = stbl.Get("stsd");
        Assert.Equal(1u, stsd.U32(4));
        Assert.Equal("png ", stsd.FourCC(12));
        // Sample entry starts at payload offset 8: size(4) type(4) reserved(6) dref(2) ver(2) rev(2) vendor(4) tq(4) sq(4) w(2) h(2)
        Assert.Equal(w, stsd.U16(8 + 32));
        Assert.Equal(h, stsd.U16(8 + 34));
        Assert.Equal("PNG", System.Text.Encoding.ASCII.GetString(stsd.Payload, 8 + 51, stsd.Payload[8 + 50]));
        Assert.Equal(32, stsd.U16(8 + 82));                         // depth 32 = alpha
        Assert.Equal(0xFFFF, stsd.U16(8 + 84));
        Assert.Null(stbl.Child("stss"));                            // every PNG frame is a sync sample
        var stts = stbl.Get("stts");
        Assert.Equal((1u, 5u, 512u), (stts.U32(4), stts.U32(8), stts.U32(12)));

        var samples = MovFile.Samples(video);
        Assert.Equal(5, samples.Count);
        for (int i = 0; i < 5; i++)
        {
            var png = file.ReadAt(samples[i].Offset, samples[i].Size);
            var (dw, dh, ct, bgra) = PngTestDecoder.Decode(png);
            Assert.Equal((w, h, 6), (dw, dh, ct));
            Assert.Equal(frames[i], bgra);
        }

        var udta = moov.Get("udta").Children.Single();
        Assert.Equal("©nam", udta.Type);
        Assert.Equal("Cursor overlay", System.Text.Encoding.UTF8.GetString(udta.Payload, 4, udta.U16(0)));
    }

    public static TheoryData<string, string, uint, uint, int, uint, uint> TimecodeCases => new()
    {
        // rate, label, expected frame number, flags, frames/s, timescale, frame duration
        { "25", "10:00:00:00", 900000u, 0x2u, 25, 12800u, 512u },
        { "29.97", "01:00:00;00", 107892u, 0x3u, 30, 30000u, 1001u },
        { "30", "01:00:00:00", 108000u, 0x2u, 30, 15360u, 512u },
        { "59.94", "00:10:00;00", 35964u, 0x3u, 60, 60000u, 1001u },
        { "60", "23:59:59:59", 5183999u, 0x2u, 60, 15360u, 256u },
        { "29.97", "00:01:00;02", 1800u, 0x3u, 30, 30000u, 1001u },
        { "23.976", "01:00:00:00", 86400u, 0x2u, 24, 24000u, 1001u },
    };

    [Theory]
    [MemberData(nameof(TimecodeCases))]
    public void TimecodeTrackCarriesStartFrameAndFlags(string rateText, string label, uint frameNumber, uint flags, int fps, uint timescale, uint frameDuration)
    {
        var rate = FrameRate.Parse(rateText);
        Assert.True(Timecode.TryParse(label, out var tc));
        var path = NewPath();
        using (var mov = MovWriter.Create(path, new MovVideoFormat(MovVideoCodec.Png, 8, 8, rate), tc))
        {
            var png = PngWriter.EncodeBgra(8, 8, new byte[8 * 8 * 4], alpha: false);
            for (int i = 0; i < 3; i++) mov.AddSample(png, true);
            mov.Finish();
        }

        var file = MovFile.Read(path);
        var tmcd = file.TrakWithHandler("tmcd");
        Assert.Equal(2u, tmcd.Get("tkhd").U32(12));
        Assert.Equal(timescale, tmcd.Get("mdia/mdhd").U32(12));
        Assert.Equal(["gmhd", "hdlr", "dinf", "stbl"], tmcd.Get("mdia/minf").Children.Select(c => c.Type));
        Assert.Equal(["gmin", "tmcd"], tmcd.Get("mdia/minf/gmhd").Children.Select(c => c.Type));
        Assert.Equal("tcmi", tmcd.Get("mdia/minf/gmhd/tmcd").Children.Single().Type);

        var stbl = tmcd.Get("mdia/minf/stbl");
        var stsd = stbl.Get("stsd");
        Assert.Equal("tmcd", stsd.FourCC(12));
        // entry: size type reserved(6) dref(2) reserved(4) flags(4) timescale(4) duration(4) nframes(1)
        Assert.Equal(1, stsd.U16(8 + 14));
        Assert.Equal(flags, stsd.U32(8 + 20));
        Assert.Equal(timescale, stsd.U32(8 + 24));
        Assert.Equal(frameDuration, stsd.U32(8 + 28));
        Assert.Equal(fps, stsd.Payload[8 + 32]);
        Assert.Equal(34u, stsd.U32(8));

        var stts = stbl.Get("stts");
        Assert.Equal((1u, 1u, 3u * frameDuration), (stts.U32(4), stts.U32(8), stts.U32(12)));
        var sample = MovFile.Samples(tmcd).Single();
        Assert.Equal(4, sample.Size);
        Assert.Equal(frameNumber, BinaryPrimitives.ReadUInt32BigEndian(file.ReadAt(sample.Offset, 4)));
        Assert.Equal(file.Get("mdat").Offset + 16, sample.Offset);  // first bytes of mdat

        // The label survives a round trip through the frame number.
        Assert.Equal(tc, Timecode.FromFrameCount(frameNumber, rate.TimecodeBase, tc.DropFrame));

        var video = file.TrakWithHandler("vide");
        Assert.Equal(frameDuration, video.Get("mdia/minf/stbl/stts").U32(12));
        Assert.Equal(timescale, video.Get("mdia/mdhd").U32(12));
    }

    [Fact]
    public void NoTimecodeMeansSingleTrackWithoutTref()
    {
        var path = NewPath();
        using (var mov = MovWriter.Create(path, new MovVideoFormat(MovVideoCodec.Png, 8, 8, FrameRate.Fps30), null))
        {
            mov.AddSample(PngWriter.EncodeBgra(8, 8, new byte[256], false), true);
        } // Dispose finishes the file
        var file = MovFile.Read(path);
        Assert.Single(file.Traks);
        Assert.Null(file.Traks[0].Child("tref"));
        Assert.Equal(2u, file.Get("moov/mvhd").U32(96));
    }

    [Fact]
    public void ChunksGroupOneSecondOfSamples()
    {
        var path = NewPath();
        using (var mov = MovWriter.Create(path, new MovVideoFormat(MovVideoCodec.Png, 8, 8, new FrameRate(2)), null))
        {
            for (int i = 0; i < 5; i++) mov.AddSample(new byte[10 + i], true);
            mov.Finish();
        }
        var file = MovFile.Read(path);
        var stbl = file.Traks[0].Get("mdia/minf/stbl");
        var stsc = stbl.Get("stsc");
        Assert.Equal(2u, stsc.U32(4));
        Assert.Equal((1u, 2u, 1u), (stsc.U32(8), stsc.U32(12), stsc.U32(16)));
        Assert.Equal((3u, 1u, 1u), (stsc.U32(20), stsc.U32(24), stsc.U32(28)));
        Assert.Equal(3u, stbl.Get("stco").U32(4));
        var sizes = MovFile.Samples(file.Traks[0]).Select(s => s.Size);
        Assert.Equal([10, 11, 12, 13, 14], sizes);
        // Samples are contiguous right after the mdat header.
        var s0 = MovFile.Samples(file.Traks[0])[0];
        Assert.Equal(file.Get("mdat").Offset + 16, s0.Offset);
    }

    [Fact]
    public void SwitchesToCo64AndLargeMdatPast4GB()
    {
        var path = NewPath();
        const int big = 1_500_000_000;
        var tc = Timecode.FromFrameCount(30, 30, false);
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite))
        using (var mov = new MovWriter(fs, new MovVideoFormat(MovVideoCodec.Png, 8, 8, new FrameRate(1)), tc, leaveOpen: true))
        {
            mov.AddSample([1, 2, 3], true);
            for (int i = 0; i < 3; i++) mov.AddSyntheticSample(big, true); // sparse
            mov.AddSample([4, 5, 6, 7], true);
            mov.Finish();
        }
        var file = MovFile.Read(path);
        var mdat = file.Get("mdat");
        Assert.True(mdat.Size > uint.MaxValue);
        Assert.Equal(file.Get("moov").Offset, mdat.Offset + mdat.Size);
        var video = file.TrakWithHandler("vide");
        var stbl = video.Get("mdia/minf/stbl");
        Assert.NotNull(stbl.Child("co64"));
        Assert.Null(stbl.Child("stco"));
        var samples = MovFile.Samples(video);
        Assert.Equal(5, samples.Count);
        Assert.True(samples[^1].Offset > uint.MaxValue);
        Assert.Equal([4, 5, 6, 7], file.ReadAt(samples[^1].Offset, 4));
        Assert.Equal([1, 2, 3], file.ReadAt(samples[0].Offset, 3));
        // timecode track uses co64 too and still points at the first 4 bytes of mdat
        var tcSample = MovFile.Samples(file.TrakWithHandler("tmcd")).Single();
        Assert.Equal(mdat.Offset + 16, tcSample.Offset);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32BigEndian(file.ReadAt(tcSample.Offset, 4)));
    }

    [Fact]
    public void LongDurationsUseVersion1Headers()
    {
        var path = NewPath();
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite))
        using (var mov = new MovWriter(fs, new MovVideoFormat(MovVideoCodec.Png, 8, 8, new FrameRate(1)), null, null, null, true, (int.MaxValue, int.MaxValue)))
        {
            for (int i = 0; i < 3; i++) mov.AddSample([9], true);
            mov.Finish();
        }
        var file = MovFile.Read(path);
        var mvhd = file.Get("moov/mvhd");
        Assert.Equal(1, mvhd.Payload[0]);
        Assert.Equal(3UL * int.MaxValue, mvhd.U64(24));             // v1: ctime(8) mtime(8) timescale(4) duration(8)
        var trak = file.Traks[0];
        Assert.Equal(1, trak.Get("tkhd").Payload[0]);
        Assert.Equal(1, trak.Get("mdia/mdhd").Payload[0]);
        Assert.Equal(1, trak.Get("edts/elst").Payload[0]);
        Assert.Equal(3UL * int.MaxValue, trak.Get("edts/elst").U64(8));
    }

    [Theory]
    [InlineData(60, 1, 15360, 256)]
    [InlineData(25, 1, 12800, 512)]
    [InlineData(30000, 1001, 30000, 1001)]
    [InlineData(60000, 1001, 60000, 1001)]
    [InlineData(24000, 1001, 24000, 1001)]
    [InlineData(25, 2, 12800, 1024)]
    public void TimescaleMatchesFfmpeg(int num, int den, int timescale, int delta) =>
        Assert.Equal((timescale, delta), MovWriter.ChooseTimescale(new FrameRate(num, den)));

    [Fact]
    public void H264FileHasAvcCStssAndBt709Tag()
    {
        var sps = CodecConfigTests.BuildAvcSps(100, 40);
        byte[] pps = [0x68, 0xEB, 0xE3, 0xCB, 0x22, 0xC0];
        byte[] idr = [0x65, 0x88, 0x84, 0x00, 0x33];
        byte[] p = [0x41, 0x9A, 0x02];
        var path = NewPath();
        var tc = Timecode.FromFrameCount(108000, 30, false);
        using (var mov = MovWriter.Create(path, new MovVideoFormat(MovVideoCodec.H264, 1920, 1080, FrameRate.Fps30), tc))
        {
            var mux = new AnnexBMovMuxer(mov);
            Assert.True(mux.WriteAccessUnit(AnnexB([0x09, 0xF0], sps, pps, idr)));
            Assert.True(mux.WriteAccessUnit(AnnexB([0x09, 0x30], p)));
            Assert.True(mux.WriteAccessUnit(AnnexB(p)));
            Assert.True(mux.WriteAccessUnit(AnnexB(sps, pps, idr)));
            Assert.False(mux.WriteAccessUnit(AnnexB([0x09, 0xF0])));
            Assert.Equal(2, mux.Keyframes);
            Assert.Equal(0, mux.InBandParameterSets);
            mux.Finish();
        }
        var file = MovFile.Read(path);
        var video = file.TrakWithHandler("vide");
        var stbl = video.Get("mdia/minf/stbl");
        var stss = stbl.Get("stss");
        Assert.Equal(2u, stss.U32(4));
        Assert.Equal((1u, 4u), (stss.U32(8), stss.U32(12)));

        var stsd = stbl.Get("stsd");
        Assert.Equal("avc1", stsd.FourCC(12));
        Assert.Equal(24, stsd.U16(8 + 82));
        // Children of the sample entry start after the 86-byte ImageDescription.
        int child = 8 + 86;
        Assert.Equal("avcC", stsd.FourCC(child + 4));
        int avcLen = (int)stsd.U32(child);
        Assert.Equal(AvcDecoderConfig.BuildBox([sps], [pps]), stsd.Payload[child..(child + avcLen)]);
        child += avcLen;
        Assert.Equal("colr", stsd.FourCC(child + 4));
        Assert.Equal("nclc", stsd.FourCC(child + 8));
        Assert.Equal((1, 1, 1), (stsd.U16(child + 12), stsd.U16(child + 14), stsd.U16(child + 16)));

        var samples = MovFile.Samples(video);
        Assert.Equal([0, 0, 0, 5, 0x65, 0x88, 0x84, 0x00, 0x33], file.ReadAt(samples[0].Offset, samples[0].Size)); // AUD/SPS/PPS stripped
        Assert.Equal([0, 0, 0, 3, 0x41, 0x9A, 0x02], file.ReadAt(samples[1].Offset, samples[1].Size));
        Assert.Equal(4, samples.Count);
    }

    [Fact]
    public void H264WithoutParameterSetsFailsToFinish()
    {
        var path = NewPath();
        using var mov = MovWriter.Create(path, new MovVideoFormat(MovVideoCodec.H264, 64, 64, FrameRate.Fps30), null);
        var mux = new AnnexBMovMuxer(mov);
        mux.WriteAccessUnit(AnnexB([0x65, 0x88, 0x80]));
        Assert.Throws<InvalidOperationException>(mux.Finish);
    }

    [Fact]
    public void SequenceHeaderSuppliesParameterSetsAndChangedOnesStayInBand()
    {
        var sps = CodecConfigTests.BuildAvcSps(100, 40);
        var sps2 = CodecConfigTests.BuildAvcSps(100, 41);
        byte[] pps = [0x68, 0xEB, 0xE3, 0xCB, 0x22, 0xC0];
        var path = NewPath();
        using (var mov = MovWriter.Create(path, new MovVideoFormat(MovVideoCodec.H264, 320, 240, FrameRate.Fps30), null))
        {
            var mux = new AnnexBMovMuxer(mov);
            mux.AddSequenceHeader(AnnexB(sps, pps));
            Assert.True(mux.HasParameterSets);
            mux.WriteAccessUnit(AnnexB([0x65, 0x11]));
            mux.WriteAccessUnit(AnnexB(sps2, pps, [0x65, 0x22]));
            Assert.Equal(1, mux.InBandParameterSets);
            mux.Finish();
        }
        var file = MovFile.Read(path);
        var samples = MovFile.Samples(file.Traks[0]);
        var second = file.ReadAt(samples[1].Offset, samples[1].Size);
        Assert.Equal(4 + sps2.Length + 4 + 2, second.Length);        // differing SPS kept, identical PPS stripped
        Assert.Equal(sps2, second[4..(4 + sps2.Length)]);
    }

    [Fact]
    public void HevcFileUsesHvc1AndIrapSyncSamples()
    {
        var (vps, sps, pps) = CodecConfigTests.BuildHevcParameterSets(0);
        byte[] idr = [0x26, 0x01, 0xAF, 0x10];   // IDR_W_RADL (19)
        byte[] trail = [0x02, 0x01, 0xD0, 0x20]; // TRAIL_R (1)
        byte[] aud = [0x46, 0x01, 0x50];          // AUD (35)
        var path = NewPath();
        using (var mov = MovWriter.Create(path, new MovVideoFormat(MovVideoCodec.Hevc, 1920, 1080, FrameRate.Fps60), Timecode.FromFrameCount(0, 60, false)))
        {
            var mux = new AnnexBMovMuxer(mov);
            mux.WriteAccessUnit(AnnexB(aud, vps, sps, pps, idr));
            mux.WriteAccessUnit(AnnexB(aud, trail));
            mux.Finish();
        }
        var file = MovFile.Read(path);
        var stbl = file.TrakWithHandler("vide").Get("mdia/minf/stbl");
        var stsd = stbl.Get("stsd");
        Assert.Equal("hvc1", stsd.FourCC(12));
        Assert.Equal("hvcC", stsd.FourCC(8 + 86 + 4));
        Assert.Equal(1u, stbl.Get("stss").U32(4));
        Assert.Equal(1u, stbl.Get("stss").U32(8));
        var samples = MovFile.Samples(file.TrakWithHandler("vide"));
        Assert.Equal(4 + idr.Length, samples[0].Size);
    }

    internal static byte[] AnnexB(params byte[][] nals)
    {
        var ms = new MemoryStream();
        bool first = true;
        foreach (var n in nals)
        {
            ms.Write(first ? [0, 0, 0, 1] : [0, 0, 1]);
            ms.Write(n);
            first = false;
        }
        return ms.ToArray();
    }

    [Fact]
    public void PngSinkWritesEveryFrameInOrder()
    {
        const int w = 40, h = 20;
        var path = NewPath();
        var frames = Enumerable.Range(0, 23).Select(i => Frame(w, h, 100 + i, alpha: false)).ToList();
        using (var sink = new PngMovFrameSink(new MovOutputJob(w, h, FrameRate.Fps30, Timecode.FromFrameCount(5, 30, false), DateTime.UtcNow, "t", path), alpha: false, threads: 3))
        {
            sink.Start();
            foreach (var f in frames) sink.WriteFrame(f);
            Assert.True(sink.Complete(TimeSpan.FromSeconds(30)));
            Assert.Null(sink.Error);
            Assert.Equal(23, sink.FramesEncoded);
        }
        var file = MovFile.Read(path);
        var video = file.TrakWithHandler("vide");
        Assert.Equal(24, video.Get("mdia/minf/stbl/stsd").U16(8 + 82));
        var samples = MovFile.Samples(video);
        Assert.Equal(23, samples.Count);
        for (int i = 0; i < samples.Count; i++)
        {
            var (_, _, ct, bgra) = PngTestDecoder.Decode(file.ReadAt(samples[i].Offset, samples[i].Size));
            Assert.Equal(2, ct);
            Assert.Equal(frames[i], bgra);
        }
    }

    [Fact]
    public void SinkStartFailureIsReported()
    {
        var bad = Path.Combine(_dir, "missing-dir", "x", "out.mov");
        using var sink = new PngMovFrameSink(new MovOutputJob(8, 8, FrameRate.Fps30, default, DateTime.UtcNow, "t", bad), alpha: false);
        Assert.Throws<InvalidOperationException>(sink.Start);
        Assert.NotNull(sink.Error);
    }
}
