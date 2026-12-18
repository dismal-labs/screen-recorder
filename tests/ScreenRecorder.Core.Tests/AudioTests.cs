using System.Buffers.Binary;
using System.Text;
using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Tests;

public class AudioAlignerTests
{
    private const int Rate = 48000;
    private const long F = 10_000_000;

    private static (SessionClock clock, MemorySink sink, AudioAligner aligner) Make(int channels = 2, AudioAlignerOptions? o = null)
    {
        var clock = new SessionClock(new FakeClock());
        clock.SetOrigin(10 * F, DateTime.UtcNow);
        var sink = new MemorySink(channels);
        return (clock, sink, new AudioAligner(clock, Rate, channels, sink, o));
    }

    private static float[] Packet(int frames, int channels, float value) => Enumerable.Repeat(value, frames * channels).ToArray();

    private static long At(double seconds) => 10 * F + (long)Math.Round(seconds * F);

    [Fact]
    public void PadsLeadingSilenceWhenFirstPacketIsLate()
    {
        var (_, sink, a) = Make();
        a.Push(Packet(480, 2, 1f), At(0.1)); // first sample 100 ms after T0
        Assert.Equal(4800 + 480, sink.FramesWritten);
        Assert.Equal(0f, sink.Samples[0]);
        Assert.Equal(1f, sink.Samples[4800 * 2]);
        Assert.Equal(4800, a.Stats.LeadingSilenceFrames);
    }

    [Fact]
    public void TrimsAudioBeforeT0AndDiscardsPreRoll()
    {
        var (_, sink, a) = Make();
        a.Push(Packet(480, 2, 1f), At(-1)); // entirely before T0
        Assert.Equal(0, sink.FramesWritten);
        a.Push(Packet(480, 2, 1f), At(-0.005)); // straddles T0 by 240 frames
        Assert.Equal(240, sink.FramesWritten);
        Assert.Equal(240, a.Stats.LeadingTrimmedFrames);
    }

    [Fact]
    public void IgnoresPacketsBeforeOriginIsSet()
    {
        var clock = new SessionClock(new FakeClock());
        var sink = new MemorySink(1);
        var a = new AudioAligner(clock, Rate, 1, sink);
        a.Push(Packet(100, 1, 1), 5);
        Assert.Equal(0, sink.FramesWritten);
    }

    [Fact]
    public void FillsGapsWhenPacketsStop()
    {
        var (_, sink, a) = Make(1);
        a.Push(Packet(480, 1, 1f), At(0));
        a.Push(Packet(480, 1, 1f), At(0.010));
        a.Push(Packet(480, 1, 1f), At(1.0)); // ~980 ms of nothing (loopback idle)
        Assert.Equal(48000 + 480, sink.FramesWritten);
        Assert.Equal(1, a.Stats.GapsFilled);
    }

    [Fact]
    public void TrimsOverrunsWhenAudioRunsAhead()
    {
        var (_, sink, a) = Make(1);
        a.Push(Packet(4800, 1, 1f), At(0));
        a.Push(Packet(4800, 1, 1f), At(0.0)); // duplicate timestamp: 100 ms ahead
        Assert.Equal(4800, sink.FramesWritten);
        Assert.Equal(1, a.Stats.OverrunsTrimmed);
    }

    [Theory]
    [InlineData(1.001)]   // device clock 0.1% fast
    [InlineData(0.999)]   // device clock 0.1% slow
    public void AbsorbsClockDriftOverTenMinutes(double deviceSpeed)
    {
        var (_, sink, a) = Make(1);
        const int packet = 480; // 10 ms nominal
        var rng = new Random(42);
        double deviceTime = 0;
        long maxError = 0;
        for (int i = 0; i < 60_000; i++) // 10 minutes
        {
            // Timestamps come from the system clock; the device produces `packet` frames every packet/(Rate*speed) s.
            var jitter = (rng.NextDouble() - 0.5) * 0.002;
            a.Push(Packet(packet, 1, 0.5f), At(deviceTime + jitter));
            deviceTime += packet / (Rate * deviceSpeed);
            long expectedEnd = (long)Math.Round(deviceTime * Rate);
            if (i > 1000) maxError = Math.Max(maxError, Math.Abs(sink.FramesWritten - expectedEnd));
        }
        Assert.True(maxError < Rate * 0.010, $"timeline error {maxError} frames");
        var s = a.Stats;
        Assert.True(s.DriftFramesInserted + s.DriftFramesDropped > 0);
        Assert.Equal(0, s.GapsFilled);
    }

    [Fact]
    public void FinishPadsOrTruncatesToExactSessionLength()
    {
        var (clock, sink, a) = Make(2);
        a.Push(Packet(48000, 2, 1f), At(0));
        clock.SetStop(At(2.5));
        a.Finish();
        Assert.Equal(120000, sink.FramesWritten);

        var (clock2, sink2, a2) = Make(2);
        a2.Push(Packet(48000, 2, 1f), At(0));
        clock2.SetStop(At(0.25));
        a2.Finish();
        Assert.Equal(12000, sink2.FramesWritten);
    }

    [Fact]
    public void NeverWritesPastStop()
    {
        var (clock, sink, a) = Make(1);
        clock.SetStop(At(0.5));
        a.Push(Packet(48000, 1, 1f), At(0));
        Assert.Equal(24000, sink.FramesWritten);
        a.Push(Packet(480, 1, 1f), At(0.6));
        Assert.Equal(24000, sink.FramesWritten);
    }
}

public class SampleFormatTests
{
    [Theory]
    [InlineData(OutputSampleFormat.Float32, 1e-7)]
    [InlineData(OutputSampleFormat.Pcm24, 2.0 / 8388608)]
    [InlineData(OutputSampleFormat.Pcm16, 2.0 / 32768)]
    public void RoundTrips(OutputSampleFormat fmt, double tol)
    {
        float[] src = [0f, 0.5f, -0.5f, 0.999f, -1f, 0.123456f];
        var bytes = new byte[src.Length * SampleFormats.BytesPerSample(fmt)];
        SampleFormats.FromFloat(src, fmt, bytes);
        var back = new float[src.Length];
        SampleFormats.ToFloat(bytes, SampleFormats.BytesPerSample(fmt) * 8, fmt == OutputSampleFormat.Float32, back);
        for (int i = 0; i < src.Length; i++) Assert.Equal(src[i], back[i], tol);
    }

    [Fact]
    public void ClampsOutOfRange()
    {
        var bytes = new byte[4];
        SampleFormats.FromFloat([2f, -2f], OutputSampleFormat.Pcm16, bytes);
        Assert.Equal(32767, BinaryPrimitives.ReadInt16LittleEndian(bytes));
        Assert.Equal(-32767, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(2)));
    }
}

public class BwfWavWriterTests
{
    private static Dictionary<string, (long Offset, int Size)> Chunks(byte[] file)
    {
        var d = new Dictionary<string, (long, int)>();
        int p = 12;
        while (p + 8 <= file.Length)
        {
            var id = Encoding.ASCII.GetString(file, p, 4);
            var size = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(p + 4));
            d[id] = (p + 8, size);
            p += 8 + size + (size & 1);
        }
        return d;
    }

    [Theory]
    [InlineData(OutputSampleFormat.Pcm24, 2)]
    [InlineData(OutputSampleFormat.Float32, 2)]
    [InlineData(OutputSampleFormat.Pcm16, 1)]
    [InlineData(OutputSampleFormat.Pcm24, 6)]
    public void WritesValidBroadcastWave(OutputSampleFormat fmt, int channels)
    {
        var path = Path.Combine(Path.GetTempPath(), $"bwf-{Guid.NewGuid():N}.wav");
        try
        {
            long timeRef = 48000L * (14 * 3600 + 5);
            using (var w = new BwfWavWriter(path, 48000, channels, fmt, new BwfMetadata
            {
                Description = "System audio", TimeReferenceSamples = timeRef, TrackName = "Speakers",
                TimecodeRate = "60/1", OriginationLocal = new DateTime(2026, 12, 18, 14, 0, 5),
            }))
            {
                w.WriteSilence(1000);
                w.Write(Enumerable.Repeat(0.25f, 500 * channels).ToArray());
                w.TruncateTo(1200);
                Assert.Equal(1200, w.FramesWritten);
            }

            var bytes = File.ReadAllBytes(path);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(bytes, 0, 4));
            Assert.Equal(bytes.Length - 8, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)));
            Assert.Equal("WAVE", Encoding.ASCII.GetString(bytes, 8, 4));
            var chunks = Chunks(bytes);
            Assert.Contains("JUNK", chunks.Keys);
            Assert.Contains("iXML", chunks.Keys);

            var bext = chunks["bext"];
            var tr = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan((int)bext.Offset + 338)) |
                     ((long)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan((int)bext.Offset + 342)) << 32);
            Assert.Equal(timeRef, tr);
            Assert.Equal("2026-12-18", Encoding.ASCII.GetString(bytes, (int)bext.Offset + 320, 10));

            var fmtChunk = chunks["fmt "];
            int bps = SampleFormats.BytesPerSample(fmt);
            Assert.Equal(channels, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan((int)fmtChunk.Offset + 2)));
            Assert.Equal(48000, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan((int)fmtChunk.Offset + 4)));
            Assert.Equal(bps * 8, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan((int)fmtChunk.Offset + 14)));

            Assert.Equal(1200 * channels * bps, chunks["data"].Size);
            if (fmt == OutputSampleFormat.Float32)
                Assert.Equal(1200, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan((int)chunks["fact"].Offset)));

            var ixml = Encoding.UTF8.GetString(bytes, (int)chunks["iXML"].Offset, chunks["iXML"].Size);
            Assert.Contains("<TIMECODE_RATE>60/1</TIMECODE_RATE>", ixml);
            Assert.Contains($"<TIMESTAMP_SAMPLES_SINCE_MIDNIGHT_LO>{timeRef}</TIMESTAMP_SAMPLES_SINCE_MIDNIGHT_LO>", ixml);
        }
        finally { File.Delete(path); }
    }
}
