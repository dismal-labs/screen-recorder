using ScreenRecorder.Core.Tools;

namespace ScreenRecorder.Recording.Ffmpeg;

/// <summary>Optional ffmpeg (only for the ffmpeg encoder presets and ffmpeg overlay codecs).</summary>
public static class FfmpegTools
{
    /// <summary>Finds ffmpeg: explicit setting, next to the app, the app's own download, then PATH. Null if absent.</summary>
    public static string? Locate(string? configured) => FfmpegLocator.Locate(configured, AppContext.BaseDirectory);

    public static async Task<string> VersionAsync(string ffmpeg)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(ffmpeg, "-hide_banner -version")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var first = await p.StandardOutput.ReadLineAsync() ?? "";
        await p.WaitForExitAsync();
        return first.Replace("ffmpeg version ", "").Split(' ')[0];
    }
}
