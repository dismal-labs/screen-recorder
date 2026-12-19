using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace ScreenRecorder.Core.Tools;

/// <summary>
/// Downloads a Windows ffmpeg build on demand (on the user's machine), verifies its SHA-256 against the
/// checksum the build site publishes, and installs ffmpeg.exe + ffprobe.exe into a per-user folder.
/// ffmpeg isn't redistributed with the app; it comes straight from the official build sites.
/// </summary>
public static partial class FfmpegInstaller
{
    public sealed record Source(string Name, string ZipUrl, string ChecksumUrl, string ZipFileName);

    public static readonly IReadOnlyList<Source> Sources =
    [
        new("gyan.dev (release essentials)",
            "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip",
            "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip.sha256",
            "ffmpeg-release-essentials.zip"),
        new("BtbN on GitHub (GPL build)",
            "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip",
            "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/checksums.sha256",
            "ffmpeg-master-latest-win64-gpl.zip"),
    ];

    public static string DefaultInstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenRecorder", "ffmpeg");

    public static string InstalledFfmpeg(string? installDir = null) =>
        Path.Combine(installDir ?? DefaultInstallDir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");

    /// <summary>Finds the SHA-256 for <paramref name="fileName"/> in a checksum file ("hash" or "hash  name" lines).</summary>
    public static string? ParseSha256(string text, string fileName)
    {
        string? single = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var m = HashRegex().Match(line);
            if (!m.Success) continue;
            var rest = line[m.Length..].Trim().TrimStart('*');
            if (rest.Length == 0) single ??= m.Value.ToLowerInvariant();
            else if (string.Equals(Path.GetFileName(rest), fileName, StringComparison.OrdinalIgnoreCase)) return m.Value.ToLowerInvariant();
        }
        return single;
    }

    /// <summary>Extracts bin/ffmpeg(.exe) and bin/ffprobe(.exe) from a build zip into <paramref name="destDir"/>.</summary>
    public static string ExtractTools(string zipPath, string destDir)
    {
        Directory.CreateDirectory(destDir);
        string? ffmpeg = null;
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            var name = entry.Name.ToLowerInvariant();
            if (name is not ("ffmpeg.exe" or "ffprobe.exe")) continue;
            if (!entry.FullName.Replace('\\', '/').Contains("/bin/", StringComparison.OrdinalIgnoreCase)) continue;
            var target = Path.Combine(destDir, entry.Name);
            var tmp = target + ".part";
            entry.ExtractToFile(tmp, overwrite: true);
            File.Move(tmp, target, overwrite: true);
            if (name == "ffmpeg.exe") ffmpeg = target;
        }
        return ffmpeg ?? throw new InvalidDataException("The download did not contain bin/ffmpeg.exe.");
    }

    /// <summary>
    /// Tries each source in turn. Progress reports (bytes downloaded, total bytes or null, source name).
    /// Returns the installed ffmpeg.exe path.
    /// </summary>
    public static async Task<string> InstallAsync(HttpClient http, string? installDir = null,
        IProgress<(long Done, long? Total, string Source)>? progress = null, CancellationToken ct = default,
        IReadOnlyList<Source>? sources = null)
    {
        installDir ??= DefaultInstallDir;
        var errors = new List<string>();
        foreach (var src in sources ?? Sources)
        {
            var tmpZip = Path.Combine(Path.GetTempPath(), $"screenrecorder-ffmpeg-{Guid.NewGuid():N}.zip");
            try
            {
                var checksumText = await http.GetStringAsync(src.ChecksumUrl, ct);
                var expected = ParseSha256(checksumText, src.ZipFileName)
                               ?? throw new InvalidDataException("no checksum found for " + src.ZipFileName);

                using (var resp = await http.GetAsync(src.ZipUrl, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    resp.EnsureSuccessStatusCode();
                    long? total = resp.Content.Headers.ContentLength;
                    await using var body = await resp.Content.ReadAsStreamAsync(ct);
                    await using var file = File.Create(tmpZip);
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[1 << 16];
                    long done = 0, lastReport = 0;
                    int n;
                    while ((n = await body.ReadAsync(buffer, ct)) > 0)
                    {
                        await file.WriteAsync(buffer.AsMemory(0, n), ct);
                        sha.AppendData(buffer, 0, n);
                        done += n;
                        if (done - lastReport > 512 * 1024) { progress?.Report((done, total, src.Name)); lastReport = done; }
                    }
                    progress?.Report((done, total, src.Name));
                    var actual = Convert.ToHexStringLower(sha.GetHashAndReset());
                    if (actual != expected)
                        throw new InvalidDataException($"checksum mismatch (expected {expected[..12]}…, got {actual[..12]}…)");
                }
                return ExtractTools(tmpZip, installDir);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                errors.Add($"{src.Name}: {ex.Message}");
            }
            finally
            {
                try { File.Delete(tmpZip); } catch (IOException) { }
            }
        }
        throw new InvalidOperationException("Could not download ffmpeg:\n" + string.Join("\n", errors));
    }

    [GeneratedRegex("^[0-9a-fA-F]{64}")]
    private static partial Regex HashRegex();
}
