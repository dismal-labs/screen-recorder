using System.Diagnostics;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Recording;
using Xunit.Abstractions;

namespace ScreenRecorder.Platform.Tests;

/// <summary>The sink against shell scripts standing in for ffmpeg.</summary>
public sealed class FfmpegFrameSinkTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sr-sink").FullName;
    private string Out => Path.Combine(_dir, "out.mov");

    public void Dispose() => Directory.Delete(_dir, true);

    private FfmpegFrameSink Sink(string script, int width, int height)
    {
        var exe = Path.Combine(_dir, "ffmpeg");
        File.WriteAllText(exe, "#!/bin/sh\n" + script + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.UserWrite);
        return new FfmpegFrameSink(exe, new RawVideoEncodeJob(width, height, FrameRate.Fps60,
            EncoderPreset.All.First(p => p.Id == "x264"), default, DateTime.UtcNow, "t", Out), output.WriteLine);
    }

    [Fact]
    public void Every_frame_reaches_ffmpeg_in_order_as_nv12()
    {
        if (OperatingSystem.IsWindows()) return;
        using var sink = Sink($"cat > '{Out}'", 64, 48);
        sink.Start();
        var expected = new List<byte>();
        var nv12 = new byte[Nv12Converter.BufferSize(64, 48)];
        var frame = new byte[64 * 48 * 4];
        for (int i = 0; i < 30; i++)
        {
            Array.Fill(frame, (byte)(i * 8));
            sink.WriteFrame(frame);
            Nv12Converter.Convert(frame, 64, 48, nv12);
            expected.AddRange(nv12);
        }
        Assert.True(sink.Complete(TimeSpan.FromSeconds(10)));
        Assert.Null(sink.Error);
        Assert.Equal(30, sink.FramesEncoded);
        Assert.Equal(expected, File.ReadAllBytes(Out));
    }

    [Fact]
    public void A_failing_ffmpeg_is_reported_with_its_message()
    {
        if (OperatingSystem.IsWindows()) return;
        using var sink = Sink("cat > /dev/null; echo 'no such encoder' >&2; exit 3", 64, 48);
        sink.Start();
        sink.WriteFrame(new byte[64 * 48 * 4]);
        Assert.True(sink.Complete(TimeSpan.FromSeconds(10)));
        Assert.Contains("code 3", sink.Error);
        Assert.Contains("no such encoder", sink.Error);
    }

    [Fact]
    public void Abort_ends_a_blocked_write()
    {
        if (OperatingSystem.IsWindows()) return;
        using var sink = Sink("exec sleep 60", 640, 480);
        sink.Start();
        sink.WriteFrame(new byte[640 * 480 * 4]);
        var watch = Stopwatch.StartNew();
        sink.Abort();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"took {watch.Elapsed}");
    }
}
