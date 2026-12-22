using System.Diagnostics;
using System.IO.Compression;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.Core.Overlay;

public enum OverlayCodec
{
    /// <summary>ProRes 4444 with 16-bit alpha in MOV. Native in Resolve, Premiere, FCP, After Effects.</summary>
    ProRes4444,
    /// <summary>QuickTime Animation (qtrle) ARGB: lossless, larger, very widely supported.</summary>
    QtAnimation,
    /// <summary>PNG frames in MOV via ffmpeg: lossless and compact for mostly-transparent content.</summary>
    PngMov,
    /// <summary>PNG frames in MOV written by the built-in muxer (no ffmpeg needed). Same format as <see cref="PngMov"/>.</summary>
    PngBuiltin,
    /// <summary>Not a video: a Fusion composition with a keyframed cursor shape, for DaVinci Resolve.</summary>
    FusionComp,
}

public sealed record OverlaySource(int Width, int Height, FrameRate Rate, long Frames, Timecode StartTimecode, string MouseCsv, double? DisplayScale = null)
{
    /// <summary>Options with an automatic scale (Scale &lt;= 0) resolved to the recorded display scaling.</summary>
    public CursorOverlayOptions Resolve(CursorOverlayOptions o)
    {
        if (o.Scale > 0) return o;
        return new CursorOverlayOptions
        {
            Scale = DisplayScale is > 0 and var s ? s : 1.0,
            ShowClicks = o.ShowClicks, ShowHeld = o.ShowHeld, ClickDurationSeconds = o.ClickDurationSeconds,
            LeftClickColor = o.LeftClickColor, RightClickColor = o.RightClickColor, OtherClickColor = o.OtherClickColor,
            Interpolate = o.Interpolate, KeyframeSeconds = o.KeyframeSeconds,
        };
    }
}

/// <summary>
/// Renders mouse.csv into a transparent video that matches screen.mov exactly (size, frame rate,
/// frame count and start timecode), so it drops onto the track above the screen recording.
/// </summary>
public static class CursorOverlayExporter
{
    public const string TrackId = "cursor-overlay";
    public const string FileName = "cursor-overlay.mov";

    /// <summary>The codec actually used: the built-in PNG writer when asked for, or when ffmpeg isn't available.</summary>
    public static OverlayCodec EffectiveCodec(OverlayCodec requested, bool ffmpegAvailable) =>
        requested is OverlayCodec.PngBuiltin or OverlayCodec.FusionComp || ffmpegAvailable ? requested : OverlayCodec.PngBuiltin;

    public static List<string> FfmpegArgs(int width, int height, FrameRate rate, Timecode start, OverlayCodec codec, string output)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostats", "-loglevel", "warning", "-y",
            "-f", "rawvideo", "-pix_fmt", "bgra", "-video_size", $"{width}x{height}", "-framerate", rate.ToFfmpeg(),
            "-i", "pipe:0",
        };
        switch (codec)
        {
            case OverlayCodec.ProRes4444:
                args.AddRange(["-vf", "scale=out_color_matrix=bt709:out_range=tv",
                    "-c:v", "prores_ks", "-profile:v", "4444", "-pix_fmt", "yuva444p10le", "-alpha_bits", "16", "-vendor", "apl0",
                    "-color_range", "tv", "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709"]);
                break;
            case OverlayCodec.QtAnimation:
                args.AddRange(["-c:v", "qtrle", "-pix_fmt", "argb"]);
                break;
            case OverlayCodec.PngMov:
            case OverlayCodec.PngBuiltin:
                args.AddRange(["-c:v", "png", "-pix_fmt", "rgba"]);
                break;
        }
        args.AddRange(["-r", rate.ToFfmpeg(), "-timecode", start.ToString(), "-metadata", "title=Cursor overlay", output]);
        return args;
    }

    /// <summary>Reads the screen + mouse tracks of a recorded session.</summary>
    public static (SessionManifest Manifest, OverlaySource Source) LoadSession(string sessionFolder)
    {
        var manifestPath = Path.Combine(sessionFolder, "session.json");
        if (!File.Exists(manifestPath)) throw new FileNotFoundException("No session.json in this folder.", manifestPath);
        var m = SessionManifest.FromJson(File.ReadAllText(manifestPath));
        var screen = m.Tracks.FirstOrDefault(t => t.Role == "screen")
                     ?? throw new InvalidOperationException("This session has no screen track.");
        var mouse = m.Tracks.FirstOrDefault(t => t.Kind == "mouse")
                    ?? throw new InvalidOperationException("This session has no mouse track.");
        if (screen.Width is not { } w || screen.Height is not { } h || screen.Frames is not { } frames || !FrameRate.TryParse(screen.FrameRate, out var rate))
            throw new InvalidOperationException("Screen track is missing size/frame information.");
        Timecode.TryParse(screen.StartTimecode, out var tc);
        return (m, new OverlaySource(w, h, rate, frames, tc, Path.Combine(sessionFolder, mouse.File), screen.CaptureArea?.DisplayScale));
    }

    /// <summary>Writes a PNG of the overlay at <paramref name="time"/>, optionally over a checkerboard.</summary>
    public static void RenderPreview(OverlaySource src, CursorOverlayOptions options, double time, string pngPath, bool checkerboard)
    {
        var renderer = new CursorOverlayRenderer(src.Width, src.Height, new CursorPath(MouseTrackReader.Read(src.MouseCsv)), src.Resolve(options));
        var buf = new byte[src.Width * src.Height * 4];
        renderer.RenderFrame(time, buf);
        if (checkerboard)
        {
            for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
            {
                int o = (y * src.Width + x) * 4;
                byte bg = ((x / 16 + y / 16) & 1) == 0 ? (byte)90 : (byte)140;
                double a = buf[o + 3] / 255.0;
                for (int c = 0; c < 3; c++) buf[o + c] = (byte)Math.Round(buf[o + c] * a + bg * (1 - a));
                buf[o + 3] = 255;
            }
        }
        PngWriter.WriteBgra(pngPath, src.Width, src.Height, buf);
    }

    /// <summary>
    /// Renders cursor-overlay.mov for a session, then registers it in session.json and timeline.otio.
    /// Without ffmpeg (<paramref name="ffmpeg"/> null) the built-in PNG-in-MOV writer is used.
    /// <see cref="OverlayCodec.FusionComp"/> only writes cursor.comp: a timeline file can't refer to a composition.
    /// </summary>
    public static async Task<string> ExportSessionAsync(string sessionFolder, string? ffmpeg, CursorOverlayOptions options,
        OverlayCodec codec, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var (manifest, src) = LoadSession(sessionFolder);
        if (codec == OverlayCodec.FusionComp)
        {
            var comp = Path.Combine(sessionFolder, manifest.FilePrefix + FusionCursorWriter.FileName);
            await File.WriteAllTextAsync(comp, FusionCursorWriter.Build(src, new CursorPath(MouseTrackReader.Read(src.MouseCsv)), options), ct);
            progress?.Report(1);
            return comp;
        }
        var file = manifest.FilePrefix + FileName;
        var output = Path.Combine(sessionFolder, file);
        codec = EffectiveCodec(codec, ffmpeg is not null);
        await RenderAsync(src, ffmpeg, options, codec, output, progress, ct);

        var screen = manifest.Tracks.First(t => t.Role == "screen");
        manifest.Tracks.RemoveAll(t => t.Id == TrackId);
        manifest.Tracks.Add(new SessionManifest.TrackInfo
        {
            Id = TrackId,
            Kind = "video",
            Role = TrackId,
            File = file,
            Name = "Cursor overlay",
            Source = Path.GetFileName(src.MouseCsv),
            StartTimecode = src.StartTimecode.ToString(),
            DurationSeconds = screen.DurationSeconds,
            FrameRate = src.Rate.ToFfmpeg(),
            FrameRateValue = Math.Round(src.Rate.Value, 6),
            Width = src.Width,
            Height = src.Height,
            Frames = src.Frames,
            Encoder = codec.ToString(),
            EncoderName = codec == OverlayCodec.PngBuiltin ? "PNG-in-MOV (built-in, RGBA)" : $"ffmpeg {codec}",
        });
        await File.WriteAllTextAsync(Path.Combine(sessionFolder, "session.json"), manifest.ToJson(), ct);

        var otio = Path.Combine(sessionFolder, OtioWriter.FileName(manifest));
        if (File.Exists(otio) && FrameRate.TryParse(manifest.Timecode.MasterRate, out var master))
            await OtioWriter.WriteAsync(otio, manifest, sessionFolder, master, ct);
        return output;
    }

    public static async Task RenderAsync(OverlaySource src, string? ffmpeg, CursorOverlayOptions options, OverlayCodec codec,
        string output, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var path = new CursorPath(MouseTrackReader.Read(src.MouseCsv));
        var renderer = new CursorOverlayRenderer(src.Width, src.Height, path, src.Resolve(options));
        if (EffectiveCodec(codec, ffmpeg is not null) == OverlayCodec.PngBuiltin)
        {
            await Task.Run(() => RenderBuiltin(src, renderer, output, progress, ct), ct);
            return;
        }

        var psi = new ProcessStartInfo(ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardError = true };
        foreach (var a in FfmpegArgs(src.Width, src.Height, src.Rate, src.StartTimecode, codec, output)) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Could not start ffmpeg.");
        var stderr = proc.StandardError.ReadToEndAsync(ct);
        var stdin = proc.StandardInput.BaseStream;
        var frame = new byte[src.Width * src.Height * 4];
        try
        {
            for (long i = 0; i < src.Frames; i++)
            {
                ct.ThrowIfCancellationRequested();
                renderer.RenderFrame(CursorOverlayRenderer.FrameTime(i, src.Rate), frame);
                await stdin.WriteAsync(frame, ct);
                if (progress is not null && (i % 30 == 0 || i == src.Frames - 1)) progress.Report((double)(i + 1) / src.Frames);
            }
            stdin.Close();
            await proc.WaitForExitAsync(ct);
        }
        catch
        {
            try { proc.Kill(true); } catch (Exception) { }
            throw;
        }
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"ffmpeg failed ({proc.ExitCode}): {await stderr}");
    }

    /// <summary>Writes RGBA PNG frames into a MOV with a tmcd track using the managed muxer.</summary>
    private static void RenderBuiltin(OverlaySource src, CursorOverlayRenderer renderer, string output, IProgress<double>? progress, CancellationToken ct)
    {
        using var sink = new PngMovFrameSink(
            new MovOutputJob(src.Width, src.Height, src.Rate, src.StartTimecode, DateTime.UtcNow, "Cursor overlay", output),
            alpha: true, CompressionLevel.Optimal, PngFilter.None); // mostly transparent: ~8 KB per 1080p frame
        sink.Start();
        var frame = new byte[src.Width * src.Height * 4];
        try
        {
            for (long i = 0; i < src.Frames; i++)
            {
                ct.ThrowIfCancellationRequested();
                renderer.RenderFrame(CursorOverlayRenderer.FrameTime(i, src.Rate), frame);
                sink.WriteFrame(frame);
                if (progress is not null && (i % 30 == 0 || i == src.Frames - 1)) progress.Report((double)(i + 1) / src.Frames);
            }
        }
        catch
        {
            sink.Abort();
            throw;
        }
        sink.Complete(Timeout.InfiniteTimeSpan);
        if (sink.Error is not null) throw new InvalidOperationException(sink.Error);
    }
}
