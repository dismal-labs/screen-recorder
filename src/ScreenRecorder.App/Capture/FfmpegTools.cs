using ScreenRecorder.Core.Video;

namespace ScreenRecorder.App.Capture;

public static class FfmpegTools
{
    /// <summary>Finds ffmpeg.exe: explicit setting, next to the app, the app's own download, then PATH.</summary>
    public static string? Locate(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        var local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(local)) return local;
        var local2 = Path.Combine(AppContext.BaseDirectory, "ffmpeg", "bin", "ffmpeg.exe");
        if (File.Exists(local2)) return local2;
        var downloaded = ScreenRecorder.Core.Tools.FfmpegInstaller.InstalledFfmpeg();   // %LOCALAPPDATA%\ScreenRecorder\ffmpeg
        if (File.Exists(downloaded)) return downloaded;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                var p = Path.Combine(dir.Trim('"'), "ffmpeg.exe");
                if (File.Exists(p)) return p;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    public static async Task<string> VersionAsync(string ffmpeg)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(ffmpeg, "-hide_banner -version")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var first = await p.StandardOutput.ReadLineAsync() ?? "";
        await p.WaitForExitAsync();
        return first.Replace("ffmpeg version ", "").Split(' ')[0];
    }

    public static async Task<List<DshowDevice>> ListVideoDevicesAsync(string ffmpeg)
    {
        var stderr = await FfmpegProcess.RunForStderrAsync(ffmpeg,
            ["-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy"], TimeSpan.FromSeconds(15));
        return DshowParser.ParseDevices(stderr).Where(d => d.Kind == "video").ToList();
    }

    public static async Task<List<DshowVideoMode>> ListVideoModesAsync(string ffmpeg, string device)
    {
        var stderr = await FfmpegProcess.RunForStderrAsync(ffmpeg,
            ["-hide_banner", "-list_options", "true", "-f", "dshow", "-i", $"video={device}"], TimeSpan.FromSeconds(15));
        return DshowParser.ParseVideoModes(stderr);
    }
}
