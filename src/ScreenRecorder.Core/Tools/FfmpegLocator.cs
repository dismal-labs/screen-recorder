namespace ScreenRecorder.Core.Tools;

/// <summary>Finds an (optional) ffmpeg executable. Nothing in the app requires it any more.</summary>
public static class FfmpegLocator
{
    public static string ExeName => OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

    /// <summary>Explicit setting, next to the app, the app's own download, then PATH. Null if none exists.</summary>
    public static string? Locate(string? configured, string appDirectory, string? pathVariable = null, string? installDir = null)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        foreach (var candidate in new[]
                 {
                     Path.Combine(appDirectory, ExeName),
                     Path.Combine(appDirectory, "ffmpeg", "bin", ExeName),
                     FfmpegInstaller.InstalledFfmpeg(installDir),
                 })
        {
            if (File.Exists(candidate)) return candidate;
        }
        if (FindOnPath(pathVariable) is { } onPath) return onPath;
        // Apps started from Finder don't get the shell's PATH, so look where Homebrew and MacPorts install.
        return OperatingSystem.IsMacOS() && pathVariable is null
            ? new[] { "/opt/homebrew/bin/ffmpeg", "/usr/local/bin/ffmpeg", "/opt/local/bin/ffmpeg" }.FirstOrDefault(File.Exists)
            : null;
    }

    public static string? FindOnPath(string? pathVariable = null)
    {
        foreach (var dir in (pathVariable ?? Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim('"'), ExeName);
                if (File.Exists(p)) return p;
            }
            catch (ArgumentException) { }
        }
        return null;
    }
}
