using System.Runtime.InteropServices;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.Core.Tests;

public sealed unsafe class RawVideoTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sr-raw").FullName;
    private string Data => Path.Combine(_dir, "camera-1.raw");
    private string TakeFile => Data + ".json";
    private static readonly RawVideoFormat Yuy2 = new(RawPixelFormat.Yuy2, 64, 48, Bt709: true, FullRange: false);
    private static long Plenty() => long.MaxValue / 2;

    public void Dispose() => Directory.Delete(_dir, true);

    private RawFrameWriter Writer(RawVideoFormat f, int chunkFrames = 100, Func<long>? free = null, int buffers = 24) =>
        new(Data, f, buffers, writers: 4, chunkBytes: (long)chunkFrames * f.StoredBytes, freeBytes: free ?? Plenty);

    private static bool Write(RawFrameWriter w, byte[] frame, int pitch, long ticks)
    {
        fixed (byte* p = frame) return w.TryWrite((nint)p, pitch, ticks);
    }

    /// <summary>For tests that need every frame: tries again while the disk catches up.</summary>
    private static void WriteAll(RawFrameWriter w, IEnumerable<(byte[] Frame, long Ticks)> frames)
    {
        foreach (var (frame, ticks) in frames)
            while (!Write(w, frame, 128, ticks))
            {
                Assert.Null(w.Error);
                Thread.Sleep(1);
            }
    }

    private static byte[] Solid(RawVideoFormat f, byte y, byte u = 128, byte v = 128)
    {
        var b = new byte[f.FrameBytes];
        if (f.Pixels == RawPixelFormat.Yuy2)
            for (int i = 0; i < b.Length; i += 4) (b[i], b[i + 1], b[i + 2], b[i + 3]) = (y, u, y, v);
        else
            for (int i = 0; i < b.Length; i++) b[i] = i < f.Width * f.Height ? y : i % 2 == 0 ? u : v;
        return b;
    }

    /// <summary>Notes the first byte of every frame, like an encoder would see them.</summary>
    private sealed class Sink(RawVideoEncodeJob job, bool fail = false) : ThreadedFrameSink(job.Width, job.Height, 2, "test")
    {
        public readonly List<byte> Seen = [];
        public override string Description => "test";
        protected override void OnStart() => File.WriteAllText(job.OutputPath, "video");
        protected override void OnFrame(byte[] bgra)
        {
            Seen.Add(bgra[0]);
            Release(bgra);
            if (fail) throw new InvalidOperationException("encoder broke");
            FramesEncoded++;
        }
        protected override void OnComplete() { }
    }

    private void SaveTake(RawVideoFormat f, long? duration, long t0 = 1000) => new RawTake
    {
        Format = f, Width = f.Width, Height = f.Height, FrameRate = "60000/1001", EncoderPreset = "x264", StartTimecode = "01:00:00:00",
        CreationUtc = DateTime.UtcNow, Title = "Cam", OutputFile = "camera-1.mov", T0 = t0, Frequency = 60_000, DurationTicks = duration,
    }.Save(TakeFile);

    [Fact]
    public void Frames_come_back_unchanged_with_their_times_and_without_row_padding()
    {
        var frames = Enumerable.Range(0, 250).Select(i => { var b = new byte[Yuy2.FrameBytes]; new Random(i).NextBytes(b); return b; }).ToList();
        const int pitch = 200; // rows are 128 bytes
        using (var w = Writer(Yuy2))
        {
            for (int i = 0; i < frames.Count; i++)
            {
                var padded = new byte[pitch * 48];
                for (int y = 0; y < 48; y++) frames[i].AsSpan(y * 128, 128).CopyTo(padded.AsSpan(y * pitch));
                while (!Write(w, padded, pitch, i * 10)) Thread.Sleep(1);
            }
            w.Finish();
            Assert.Null(w.Error);
        }
        Assert.Equal(250L * Yuy2.StoredBytes, new FileInfo(Data).Length); // the space reserved ahead is given back
        using var r = new RawFrameReader(Data, Yuy2);
        Assert.Equal(250, r.Count);
        var back = new byte[Yuy2.FrameBytes];
        for (int i = 0; i < 250; i++)
        {
            r.Read(i, back);
            Assert.Equal(frames[i], back);
            Assert.Equal(i * 10, r.Ticks(i));
        }
    }

    [Fact]
    public void Frames_a_crash_left_unwritten_are_skipped()
    {
        using (var w = Writer(Yuy2)) WriteAll(w, Enumerable.Range(0, 5).Select(i => (Solid(Yuy2, (byte)i), (long)i)));
        using (var f = File.OpenWrite(Data))
        {
            f.Position = 2L * Yuy2.StoredBytes; // frame 2 never reached the disk
            f.Write(new byte[Yuy2.StoredBytes]);
            f.SetLength(20L * Yuy2.StoredBytes); // nor was the reserved space trimmed
        }
        using var r = new RawFrameReader(Data, Yuy2);
        Assert.Equal([0L, 1, 3, 4], Enumerable.Range(0, r.Count).Select(r.Ticks));
    }

    [Fact]
    public void Stops_before_the_disk_is_full_and_keeps_what_it_has()
    {
        long free = RawFrameWriter.Reserve + 250L * Yuy2.StoredBytes, start = free;
        using var w = Writer(Yuy2, free: () => start - (File.Exists(Data) ? new FileInfo(Data).Length : 0));
        int accepted = 0;
        for (int i = 0; i < 1000 && w.Error is null; i++)
        {
            if (Write(w, Solid(Yuy2, 1), 128, i)) accepted++;
            else Thread.Sleep(1);
        }
        w.Finish();
        Assert.Contains("nearly full", w.Error);
        using var r = new RawFrameReader(Data, Yuy2);
        Assert.Equal(accepted, r.Count);
        Assert.InRange(accepted, 100, 250);
    }

    [Theory]
    [InlineData(RawPixelFormat.Yuy2)]
    [InlineData(RawPixelFormat.Nv12)]
    public void Colours_match_the_encoders_conversion(RawPixelFormat pixels)
    {
        var f = Yuy2 with { Pixels = pixels };
        var bgra = new byte[64 * 48 * 4];
        foreach (var (r, g, b) in new (byte, byte, byte)[] { (0, 0, 0), (255, 255, 255), (200, 30, 60), (20, 180, 90), (40, 60, 220), (128, 128, 128) })
        {
            var (y, cb, cr) = Nv12Converter.Reference(r, g, b);
            RawConverter.ToBgra(f, Solid(f, y, cb, cr), bgra);
            var small = new byte[16 * 12 * 4];
            fixed (byte* p = Solid(f, y, cb, cr)) RawConverter.Shrink(f, (nint)p, f.RowBytes, 4, small);
            Assert.Equal(bgra[..small.Length], small);
            foreach (int at in new[] { 0, 4, bgra.Length - 4 })
            {
                Assert.InRange(bgra[at], b - 3, b + 3);
                Assert.InRange(bgra[at + 1], g - 3, g + 3);
                Assert.InRange(bgra[at + 2], r - 3, r + 3);
                Assert.Equal(255, bgra[at + 3]);
            }
        }
    }

    [Fact]
    public void Encodes_the_newest_picture_at_each_frames_time_then_deletes_the_raw_files()
    {
        // A frame lasts 1001 ticks. One picture before the origin, then one for every second frame, and none at the end.
        var grey = Enumerable.Range(0, 4).Select(i => { var b = new byte[64 * 48 * 4]; RawConverter.ToBgra(Yuy2, Solid(Yuy2, (byte)(50 + 20 * i)), b); return b[0]; }).ToList();
        using (var w = Writer(Yuy2))
            WriteAll(w, new[] { 900L, 2900, 4900, 6900 }.Select((ticks, i) => (Solid(Yuy2, (byte)(50 + 20 * i)), ticks)));
        SaveTake(Yuy2, duration: 10 * 1001);
        Sink? sink = null;
        var r = RawEncoder.Encode(TakeFile, job =>
        {
            Assert.False(job.Live);
            Assert.Equal("60000/1001", job.Rate.ToFfmpeg());
            return sink = new Sink(job);
        });
        Assert.Equal([0, 0, 1, 1, 2, 2, 3, 3, 3, 3], sink!.Seen.Select(s => grey.IndexOf(s)));
        Assert.Equal((10, 6), (r.Frames, r.Repeated));
        Assert.True(File.Exists(Path.Combine(_dir, "camera-1.mov")));
        Assert.False(File.Exists(Data));
        Assert.False(File.Exists(TakeFile));
    }

    [Fact]
    public void An_interrupted_take_is_encoded_up_to_its_last_picture()
    {
        using (var w = Writer(Yuy2)) WriteAll(w, Enumerable.Range(0, 30).Select(i => (Solid(Yuy2, 60), 1000L + i * 1001)));
        SaveTake(Yuy2, duration: null);
        Assert.Equal(30, RawEncoder.Encode(TakeFile, job => new Sink(job)).Frames);
    }

    [Fact]
    public void A_failed_encode_keeps_the_raw_files()
    {
        using (var w = Writer(Yuy2)) WriteAll(w, [(Solid(Yuy2, 60), 1000L)]);
        SaveTake(Yuy2, duration: 60_000);
        Assert.Contains("encoder broke", Assert.Throws<InvalidOperationException>(() => RawEncoder.Encode(TakeFile, job => new Sink(job, fail: true))).Message);
        Assert.True(File.Exists(Data) && File.Exists(TakeFile));
        Assert.Equal(60, RawEncoder.Encode(TakeFile, job => new Sink(job)).Frames); // and a second try works
    }

    [Fact]
    public void Camera_frames_from_4K_fit_disk_sectors()
    {
        var f = new RawVideoFormat(RawPixelFormat.Yuy2, 3840, 2160, true, false);
        Assert.Equal(0, f.StoredBytes % 4096);
        Assert.InRange(f.StoredBytes - f.FrameBytes, 24, 4096);
        Assert.True(RawVideoFormat.NeededFor(3840, 2160, 50));
        Assert.False(RawVideoFormat.NeededFor(3840, 2160, 30));
        Assert.False(RawVideoFormat.NeededFor(1920, 1080, 60));
    }
}
