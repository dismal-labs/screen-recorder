using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Recording;

namespace ScreenRecorder.Platform.Tests;

public class FinishStatusTests
{
    [Fact]
    public void Progress_counts_from_the_stop()
    {
        Assert.Equal(new FinishStatus(FinishStage.Encoding, 0, 100), FinishStatus.Encoding(9900, 9900, 10000));
        Assert.Equal(new FinishStatus(FinishStage.Encoding, 0.5, 50), FinishStatus.Encoding(9900, 9950, 10000));
        Assert.Equal(FinishStatus.Saving, FinishStatus.Encoding(9900, 10000, 10000));
        Assert.Equal(FinishStatus.Saving, FinishStatus.Encoding(10000, 10000, 10000));
        Assert.Equal(new FinishStatus(FinishStage.Transcribing, 0.75, SecondsLeft: 15), FinishStatus.Transcribing(60, 15));
        Assert.Equal(FinishStatus.Saving, FinishStatus.Transcribing(60, 0));
    }

    [Fact]
    public async Task A_session_reports_each_track_while_it_stops()
    {
        if (OperatingSystem.IsWindows()) return; // the stand-in for ffmpeg is a shell script
        var dir = Directory.CreateTempSubdirectory("sr-finish-").FullName;
        try
        {
            // Takes a frame at a time, at about half the speed they are recorded at.
            var ffmpeg = FakeFfmpeg(dir, "n=0\nwhile [ $(head -c 384 | wc -c) -gt 0 ]; do sleep 0.06; n=$((n+1)); echo \"frame=$n\"; done\n");
            var backend = PreviewInputsTests.Backend.Create((method, args) => method.Name switch
            {
                "get_Capabilities" => new PlatformCapabilities(),
                nameof(IPlatformBackend.OpenScreen) => new StillScreen(),
                nameof(IPlatformBackend.CreateMouseSource) => new StillMouse(),
                nameof(IPlatformBackend.OpenAudio) => new SilentAudio(),
                nameof(IPlatformBackend.RaiseTimerResolution) => null,
                _ => throw new NotSupportedException(method.Name),
            });
            var settings = new RecordingSettings { OutputFolder = dir };
            settings.Screen.FrameRate = "30";
            settings.Screen.EncoderPreset = "x264";
            settings.Audio.Devices = [new() { DeviceId = "in", Name = "Mic" }];
            using var session = new RecordingSession(backend, settings, new ScreenTarget(CaptureSourceKind.Monitor, null, null, null), ffmpeg, _ => { });
            await session.StartAsync(CancellationToken.None);
            await Task.Delay(1000);
            Assert.All(session.Status().Tracks, t => Assert.Null(t.Finish));

            var stopping = session.StopAsync();
            var seen = new List<IReadOnlyList<TrackStatus>>();
            while (!stopping.IsCompleted)
            {
                seen.Add(session.Status().Tracks);
                await Task.Delay(20);
            }
            await stopping;

            Assert.All(seen.SelectMany(s => s), t => Assert.NotNull(t.Finish));
            var screen = seen.Select(s => s.Single(t => t.Id == "screen").Finish!).ToList();
            Assert.True(screen.Where(f => f.Stage == FinishStage.Encoding).Select(f => f.Fraction).Distinct().Count() > 4);
            Assert.InRange(screen[0].Fraction, 0, 0.2);
            Assert.Equal(screen.Select(f => f.Fraction).Where(f => f > 0).Order(), screen.Select(f => f.Fraction).Where(f => f > 0));
            Assert.Contains(seen, s => s.Single(t => t.Id == "mouse").Finish == FinishStatus.Done && s.Single(t => t.Id == "screen").Finish!.Stage == FinishStage.Encoding);
            Assert.All(session.Status().Tracks, t => Assert.Equal(FinishStatus.Done, t.Finish));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static string FakeFfmpeg(string dir, string script)
    {
        var path = Path.Combine(dir, "ffmpeg");
        File.WriteAllText(path, "#!/bin/sh\n" + script);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private sealed class StillScreen : IScreenSource
    {
        public int Width => 16;
        public int Height => 16;
        public bool HasFrame => true;
        public string? Error => null;
        public double DisplayScale => 1;
        public string Description => "";
        public IReadOnlyList<string> Warnings => [];
        public event Action? Closed { add { } remove { } }
        public void Start() { }
        public bool TryCopyLatest(Span<byte> destination, out bool isNew) => isNew = true;
        public RectI CurrentArea() => new(0, 0, 16, 16);
        public void Dispose() { }
    }

    private sealed class StillMouse : IMouseSource
    {
        public string? Error => null;
        public void Start(Action<MouseEvent> onEvent, bool rawMoves) { }
        public bool TryGetPosition(out double x, out double y) { x = y = 1; return true; }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class SilentAudio : IAudioCapture
    {
        public int SampleRate => 48000;
        public int Channels => 1;
        public string? Error => null;
        public long DiscontinuityPackets => 0;
        public long TimestampErrors => 0;
        public void Start(AudioPacketHandler onPacket, TimeSpan timeout) { }
        public void Stop() { }
        public void Dispose() { }
    }

    [Fact]
    public void The_ffmpeg_encoder_counts_what_ffmpeg_reports()
    {
        if (OperatingSystem.IsWindows()) return; // the stand-in for ffmpeg is a shell script
        var dir = Directory.CreateTempSubdirectory("sr-ffmpeg-").FullName;
        try
        {
            // Takes all input, reports a first count, and the rest only after its input is closed.
            var ffmpeg = FakeFfmpeg(dir, "echo \"$@\" > \"$0.args\"\nprintf 'frame=2\\nprogress=continue\\n'\ncat > /dev/null\nprintf 'frame=    5\\nprogress=end\\n'\n");
            var job = new RawVideoEncodeJob(16, 16, FrameRate.Fps30, EncoderPreset.ById("x264"), default, default, "Test", Path.Combine(dir, "out.mov"));
            using var sink = new FfmpegFrameSink(ffmpeg, job, _ => { });
            sink.Start();
            for (int i = 0; i < 5; i++) sink.WriteFrame(new byte[16 * 16 * 4]);
            Assert.True(SpinWait.SpinUntil(() => sink.FramesEncoded == 2, 5000));
            Assert.True(sink.Complete(TimeSpan.FromSeconds(10)));
            Assert.Null(sink.Error);
            Assert.Equal(5, sink.FramesEncoded);
            Assert.StartsWith("-progress pipe:1 ", File.ReadAllText(ffmpeg + ".args"));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
