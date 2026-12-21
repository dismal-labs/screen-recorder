using System.Diagnostics;
using System.Text.Json.Nodes;
using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;
using Xunit.Abstractions;

namespace ScreenRecorder.Core.Tests;

/// <summary>
/// Opt-in end-to-end checks against a real ffmpeg/ffprobe. Set SCREENRECORDER_FFMPEG to the ffmpeg
/// executable (ffprobe must sit next to it), e.g. on Windows:
///   $env:SCREENRECORDER_FFMPEG = (Get-Command ffmpeg).Source; dotnet test
/// Without the variable these tests return immediately.
/// </summary>
public class FfmpegIntegrationTests(ITestOutputHelper output)
{
    private static readonly string? Ffmpeg = Environment.GetEnvironmentVariable("SCREENRECORDER_FFMPEG");

    private static string Ffprobe => Path.Combine(Path.GetDirectoryName(Ffmpeg)!,
        OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");

    [Theory]
    [InlineData("x264", "30", "01:00:00:00")]
    [InlineData("x264", "29.97", "01:00:00;00")]
    [InlineData("prores-hq", "25", "10:11:12:13")]
    [InlineData("ffv1", "60", "00:00:00:00")]
    [InlineData("prores-4444", "60", "01:00:00:00")]
    public async Task EncodesRawFramesWithTimecode(string preset, string fps, string tc)
    {
        if (Ffmpeg is null) { output.WriteLine("SCREENRECORDER_FFMPEG not set; skipped."); return; }
        var rate = FrameRate.Parse(fps);
        Assert.True(Timecode.TryParse(tc, out var start));
        var p = EncoderPreset.ById(preset);
        var file = Path.Combine(Path.GetTempPath(), $"sr-{Guid.NewGuid():N}.{p.Container}");
        try
        {
            var job = new RawVideoEncodeJob(64, 48, rate, p, start, DateTime.UtcNow, "test", file);
            var args = FfmpegArgs.ForRawEncode(job);
            var psi = new ProcessStartInfo(Ffmpeg) { RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using (var proc = Process.Start(psi)!)
            {
                var err = proc.StandardError.ReadToEndAsync();
                var frame = new byte[FfmpegArgs.PipesNv12(job) ? Nv12Converter.BufferSize(64, 48) : 64 * 48 * 4];
                for (int i = 0; i < 30; i++)
                {
                    Array.Fill(frame, (byte)(i * 8));
                    proc.StandardInput.BaseStream.Write(frame);
                }
                proc.StandardInput.Close();
                proc.WaitForExit();
                output.WriteLine(await err);
                Assert.Equal(0, proc.ExitCode);
            }

            var probe = Probe(file, "-count_frames", "-show_entries", "stream=nb_read_frames,r_frame_rate:stream_tags=timecode:format_tags=timecode");
            var stream = probe["streams"]!.AsArray().First(s => s!["nb_read_frames"] is not null)!;
            Assert.Equal("30", (string?)stream["nb_read_frames"]);
            Assert.Equal(rate.ToFfmpeg(), (string?)stream["r_frame_rate"]);
            var tcFound = probe["streams"]!.AsArray().Select(s => (string?)s!["tags"]?["timecode"])
                .Append((string?)probe["format"]?["tags"]?["timecode"]).FirstOrDefault(t => t is not null);
            Assert.Equal(tc, tcFound);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void BroadcastWaveTimeReferenceIsReadable()
    {
        if (Ffmpeg is null) { output.WriteLine("SCREENRECORDER_FFMPEG not set; skipped."); return; }
        var file = Path.Combine(Path.GetTempPath(), $"sr-{Guid.NewGuid():N}.wav");
        try
        {
            long timeRef = 48000L * 3600;
            using (var w = new BwfWavWriter(file, 48000, 2, OutputSampleFormat.Pcm24, new BwfMetadata { TimeReferenceSamples = timeRef, Description = "t" }))
                w.Write(new float[48000 * 2]);
            var probe = Probe(file, "-show_entries", "stream=sample_rate,channels,bits_per_raw_sample,duration_ts:format_tags=time_reference");
            Assert.Equal(timeRef.ToString(), (string?)probe["format"]!["tags"]!["time_reference"]);
            Assert.Equal(48000L, (long)probe["streams"]![0]!["duration_ts"]!);
        }
        finally { File.Delete(file); }
    }

    private static JsonNode Probe(string file, params string[] extra)
    {
        var psi = new ProcessStartInfo(Ffprobe) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in new[] { "-v", "error", "-of", "json" }.Concat(extra).Append(file)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var json = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return JsonNode.Parse(json)!;
    }
}
