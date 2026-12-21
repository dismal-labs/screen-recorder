using System.Diagnostics;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Recording;

namespace ScreenRecorder.Platform.Tests;

public sealed class RawCameraRecorderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sr-rawcam").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class Camera(int stopAfter = int.MaxValue) : IRawCamera
    {
        private Thread? _thread;
        private volatile bool _stop;
        public RawVideoFormat? Format { get; } = new(RawPixelFormat.Yuy2, 640, 480, true, false);
        public double FramesPerSecond => 50;
        public string? ModeDescription => "test mode";
        public string? Error => null;
        public unsafe void Start(RawFrameHandler onFrame)
        {
            _thread = new Thread(() =>
            {
                var picture = new byte[640 * 480 * 2];
                for (int i = 0; !_stop; i++, Thread.Sleep(20))
                    if (i < stopAfter) fixed (byte* p = picture) onFrame((nint)p, 1280, Stopwatch.GetTimestamp());
            });
            _thread.Start();
        }
        public void Dispose() { _stop = true; _thread?.Join(); }
    }

    private sealed class Sink(RawVideoEncodeJob job) : ThreadedFrameSink(job.Width, job.Height, 2, "test")
    {
        public override string Description => "test";
        protected override void OnStart() => File.WriteAllText(job.OutputPath, "video");
        protected override void OnFrame(byte[] bgra) { Release(bgra); FramesEncoded++; }
        protected override void OnComplete() { }
    }

    private (RawCameraRecorder Track, SessionClock Clock) Start(Camera camera, Func<RawVideoEncodeJob, IVideoFrameSink>? sink = null)
    {
        var clock = new SessionClock(StopwatchClock.Instance);
        var job = new RawVideoEncodeJob(640, 480, FrameRate.Fps60, EncoderPreset.ById("x264"), default, DateTime.UtcNow, "Cam", Path.Combine(_dir, "camera-1.mov"));
        var track = new RawCameraRecorder("camera-1", camera, clock, job, sink ?? (j => new Sink(j)), _ => { });
        Assert.True(track.TryOpen());
        while (!track.HasFrame) Thread.Sleep(5);
        clock.SetOrigin(clock.Clock.Now + clock.Frequency / 5, DateTime.UtcNow);
        track.WithJob(job).Start();
        track.Run();
        return (track, clock);
    }

    [Fact]
    public void Records_encodes_and_cleans_up()
    {
        var (track, clock) = Start(new Camera());
        var picture = new byte[track.Tap.Width * track.Tap.Height * 4];
        track.Tap.Open(); // a preview is watching
        track.Tap.TryCopyLatest(picture);
        Thread.Sleep(1700);
        Assert.True(track.Tap.TryCopyLatest(picture));
        Assert.Null(track.FinishStatus);
        Assert.Null(track.Stall);
        clock.SetStop(clock.Clock.Now + clock.Frequency / 10);
        track.Finish(TimeSpan.FromSeconds(10));
        Assert.Null(track.Error);
        Assert.Null(track.Warning);
        Assert.Equal(FinishStatus.Done, track.FinishStatus);
        Assert.Equal(FrameRate.Fps60.FrameCountForDuration(clock.DurationTicks!.Value, clock.Frequency), track.FramesWritten);
        Assert.Equal(TimeSpan.Zero, track.LongestStall);
        Assert.Equal(["camera-1.mov"], Directory.GetFiles(_dir).Select(Path.GetFileName));
        track.Dispose();
    }

    [Fact]
    public void Reports_a_camera_that_stops()
    {
        var (track, clock) = Start(new Camera(stopAfter: 30));
        Thread.Sleep(2500);
        Assert.NotNull(track.Stall);
        clock.SetStop(clock.Clock.Now);
        track.Finish(TimeSpan.FromSeconds(10));
        Assert.InRange(track.LongestStall.TotalSeconds, 1.2, 2.5);
        track.Dispose();
    }

    [Fact]
    public void Keeps_the_raw_recording_when_the_encoder_fails()
    {
        var (track, clock) = Start(new Camera(), _ => throw new InvalidOperationException("no encoder."));
        Thread.Sleep(500);
        clock.SetStop(clock.Clock.Now);
        track.Finish(TimeSpan.FromSeconds(10));
        Assert.Contains("no encoder", track.Error);
        track.Dispose();
        var r = RawEncoder.Encode(Directory.GetFiles(_dir, "*" + RawTake.Extension).Single(), j => new Sink(j));
        Assert.True(r.Frames > 10);
    }

    [Fact]
    public void A_start_that_is_cancelled_leaves_nothing_but_an_interrupted_recording_is_kept()
    {
        var (track, clock) = Start(new Camera());
        clock.SetStop(clock.Clock.Now); // before the origin
        track.Abort();
        track.Dispose();
        Assert.Empty(Directory.GetFiles(_dir));

        (track, clock) = Start(new Camera());
        Thread.Sleep(500);
        clock.SetStop(clock.Clock.Now);
        track.Abort();
        track.Dispose();
        Assert.Equal(2, Directory.GetFiles(_dir).Length);
    }
}
