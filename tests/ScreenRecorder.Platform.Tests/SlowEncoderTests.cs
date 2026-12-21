using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Recording;

namespace ScreenRecorder.Platform.Tests;

public class SlowEncoderTests
{
    private const int W = 1920, H = 1080; // 8 MB a frame, so the buffers run out during the test

    /// <summary>Takes <paramref name="ms"/> for every frame, repeats included, and notes which picture each one was.</summary>
    private sealed class SlowSink(int ms) : ThreadedFrameSink(W, H, 4, "slow")
    {
        public readonly List<int> Pictures = [];
        public override string Description => "slow";
        protected override void OnStart() { }
        protected override void OnFrame(byte[] bgra)
        {
            Pictures.Add(BitConverter.ToInt32(bgra));
            Release(bgra);
            Thread.Sleep(ms);
            FramesEncoded++;
        }
        protected override void OnComplete() { }
    }

    /// <summary>A new, numbered picture every time.</summary>
    private sealed class Camera(int stopAfter) : ICameraSource
    {
        private int _n;
        public int Width => W;
        public int Height => H;
        public bool HasFrame => true;
        public string? Error => null;
        public string? ModeDescription => null;
        public void Start() { }
        public bool TryCopyLatest(Span<byte> destination, out bool isNew) => isNew = _n < stopAfter && BitConverter.TryWriteBytes(destination, ++_n);
        public void Dispose() { }
    }

    private static (VideoTrackRecorder Track, SlowSink Sink) Record(int encodeMs, double seconds, int stopAfter = int.MaxValue)
    {
        var sink = new SlowSink(encodeMs);
        var backend = PreviewInputsTests.Backend.Create((_, _) => sink);
        var clock = new SessionClock(StopwatchClock.Instance);
        var preset = EncoderPreset.All.First(p => p.Backend == EncoderBackend.Native);
        var track = new VideoTrackRecorder("camera-1", new Camera(stopAfter), clock,
            new RawVideoEncodeJob(W, H, FrameRate.Fps60, preset, default, default, "t", "t.mov"), backend, null, _ => { });
        track.StartEncoder();
        clock.SetOrigin(clock.Clock.Now, DateTime.UtcNow);
        track.StartPacer();
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        clock.SetStop(clock.Clock.Now);
        track.Finish(TimeSpan.FromSeconds(60));
        return (track, sink);
    }

    [Fact]
    public void A_slow_encoder_lowers_the_picture_rate_instead_of_freezing()
    {
        var (track, sink) = Record(encodeMs: 40, seconds: 5); // under half the speed that's needed
        using (track)
        {
            Assert.Null(track.Error);
            Assert.InRange(track.FramesWritten, 290, 330);
            Assert.Equal(track.FramesWritten, sink.FramesEncoded); // the timeline is complete
            Assert.True(track.EncoderRepeats > 0);
            Assert.Equal(TimeSpan.Zero, track.LongestStall);
            Assert.Equal(sink.Pictures.Order(), sink.Pictures);
            var longest = sink.Pictures.GroupBy(p => p).Max(g => g.Count());
            Assert.True(longest <= 15, $"one picture was held for {longest} frames");
        }
    }

    [Fact]
    public void A_camera_that_stops_is_reported_and_not_blamed_on_the_encoder()
    {
        var (track, _) = Record(encodeMs: 0, seconds: 2.5, stopAfter: 30);
        using (track)
        {
            Assert.NotNull(track.Stall);
            Assert.InRange(track.LongestStall.TotalSeconds, 1.5, 2.6);
            Assert.Equal(0, track.EncoderRepeats);
        }
    }

    [Fact]
    public void A_short_stall_loses_nothing()
    {
        var sink = new SlowSink(100);
        sink.Start();
        for (int i = 1; i <= 20; i++) Assert.True(sink.TryWriteFrame(Frame(i)));
        sink.RepeatFrame();
        Assert.True(sink.Complete(TimeSpan.FromSeconds(20)));
        Assert.Equal([.. Enumerable.Range(1, 20), 20], sink.Pictures);
        sink.Dispose();

        static byte[] Frame(int n) { var f = new byte[W * H * 4]; BitConverter.TryWriteBytes(f, n); return f; }
    }
}
