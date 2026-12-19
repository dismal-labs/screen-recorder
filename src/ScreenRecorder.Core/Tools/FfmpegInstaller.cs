using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.Core.Tools;

/// <summary>
/// Downloads an ffmpeg build on demand (on the user's machine), verifies its SHA-256 against the
/// checksum the build site publishes, and installs ffmpeg + ffprobe into a per-user folder. Windows and Linux
/// only: there's no macOS build with published checksums, so Homebrew is suggested there.
/// ffmpeg isn't redistributed with the app; it comes straight from the official build sites.
/// </summary>
public static partial class FfmpegInstaller
{
    /// <summary>
    /// A download source. Either a direct zip URL plus checksum-file URL, or (when <see cref="GitHubRepo"/> is set) the
    /// latest GitHub release of that repo: the asset whose name matches <see cref="ZipFileName"/> as a regex, verified
    /// against the SHA-256 digest GitHub publishes for it. GitHub serves from a fast CDN; gyan.dev is often throttled.
    /// </summary>
    public sealed record Source(string Name, string ZipUrl, string ChecksumUrl, string ZipFileName, string? GitHubRepo = null);

    /// <summary>Whether <see cref="InstallAsync"/> has a build for this OS and CPU.</summary>
    public static bool IsSupported => SourcesFor(CurrentPlatform, RuntimeInformation.OSArchitecture).Count > 0;

    /// <summary>How to install ffmpeg by hand on this OS.</summary>
    public static string ManualInstallHint =>
        OperatingSystem.IsWindows() ? "open a terminal and run  winget install Gyan.FFmpeg"
        : OperatingSystem.IsMacOS() ? "install Homebrew (https://brew.sh) and run  brew install ffmpeg"
        : "use your package manager, e.g.  sudo apt install ffmpeg";

    private static DesktopPlatform CurrentPlatform => EncoderPreset.CurrentPlatform;

    public static IReadOnlyList<Source> SourcesFor(DesktopPlatform platform, Architecture arch) => (platform, arch) switch
    {
        (DesktopPlatform.Windows, _) => Sources,
        (DesktopPlatform.Linux, Architecture.X64) => [Btbn("ffmpeg-master-latest-linux64-gpl.tar.xz")],
        (DesktopPlatform.Linux, Architecture.Arm64) => [Btbn("ffmpeg-master-latest-linuxarm64-gpl.tar.xz")],
        _ => [],
    };

    private static Source Btbn(string file) => new("BtbN on GitHub (GPL build)",
        "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/" + file,
        "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/checksums.sha256", file);

    /// <summary>The Windows sources.</summary>
    public static readonly IReadOnlyList<Source> Sources =
    [
        new("GitHub (gyan.dev builds)", "", "", @"^ffmpeg-[\d.]+-essentials_build\.zip$", GitHubRepo: "GyanD/codexffmpeg"),
        new("gyan.dev (release essentials)",
            "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip",
            "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip.sha256",
            "ffmpeg-release-essentials.zip"),
        Btbn("ffmpeg-master-latest-win64-gpl.zip"),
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
        if (zipPath.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase)) return ExtractTar(zipPath, destDir);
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

    /// <summary>Linux builds: .NET can't read xz, so the system's tar unpacks into a scratch folder first.</summary>
    private static string ExtractTar(string archive, string destDir)
    {
        var scratch = Directory.CreateDirectory(Path.Combine(destDir, $".extract-{Guid.NewGuid():N}")).FullName;
        try
        {
            var psi = new ProcessStartInfo("tar") { UseShellExecute = false, RedirectStandardError = true };
            foreach (var a in new[] { "-xJf", archive, "-C", scratch, "--no-same-owner" }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start tar.");
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new InvalidDataException($"tar could not unpack the download (is xz installed?): {err.Trim()}");
            string? ffmpeg = null;
            foreach (var tool in new[] { "ffprobe", "ffmpeg" })
            {
                var found = Directory.EnumerateFiles(scratch, tool, SearchOption.AllDirectories)
                    .FirstOrDefault(f => Path.GetFileName(Path.GetDirectoryName(f)) == "bin" && new FileInfo(f).LinkTarget is null);
                if (found is null) continue;
                var target = Path.Combine(destDir, tool);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(found, (UnixFileMode)0b111_101_101); // 755
                File.Move(found, target, overwrite: true);
                if (tool == "ffmpeg") ffmpeg = target;
            }
            return ffmpeg ?? throw new InvalidDataException("The download did not contain bin/ffmpeg.");
        }
        finally { try { Directory.Delete(scratch, recursive: true); } catch (IOException) { } }
    }

    /// <summary>No bytes for this long during the download counts as a stall and moves on to the next source.</summary>
    public static TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Tries each source in turn. <paramref name="progress"/> reports (bytes downloaded, total bytes or null, source
    /// name); <paramref name="status"/> reports each step in words. Returns the installed ffmpeg path.
    /// </summary>
    public static async Task<string> InstallAsync(HttpClient http, string? installDir = null,
        IProgress<(long Done, long? Total, string Source)>? progress = null, CancellationToken ct = default,
        IReadOnlyList<Source>? sources = null, IProgress<string>? status = null)
    {
        installDir ??= DefaultInstallDir;
        var errors = new List<string>();
        foreach (var src in sources ?? SourcesFor(CurrentPlatform, RuntimeInformation.OSArchitecture))
        {
            var tmpZip = Path.Combine(Path.GetTempPath(), $"screenrecorder-ffmpeg-{Guid.NewGuid():N}" +
                (src.ZipFileName.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase) ? ".tar.xz" : ".zip"));
            try
            {
                string zipUrl, expected;
                if (src.GitHubRepo is { } repo)
                {
                    var api = $"https://api.github.com/repos/{repo}/releases/latest";
                    status?.Report($"Looking up the latest release of {repo}");
                    var json = await GetTextAsync(http, api, ct).ConfigureAwait(false);
                    (zipUrl, expected) = PickGitHubAsset(json, src.ZipFileName)
                        ?? throw new InvalidDataException("no matching asset with a SHA-256 digest in the latest release");
                }
                else
                {
                    status?.Report($"Getting checksum from {src.Name}: {src.ChecksumUrl}");
                    var checksumText = await GetTextAsync(http, src.ChecksumUrl, ct).ConfigureAwait(false);
                    zipUrl = src.ZipUrl;
                    expected = ParseSha256(checksumText, src.ZipFileName)
                               ?? throw new InvalidDataException("no checksum for " + src.ZipFileName + " in the checksum file");
                }
                status?.Report($"Expected SHA-256 {expected[..16]}…");

                status?.Report($"Downloading {zipUrl}");
                using (var stall = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    stall.CancelAfter(TimeSpan.FromSeconds(60));   // until response headers arrive
                    using var resp = await http.GetAsync(zipUrl, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                        throw new HttpRequestException($"download returned HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
                    long? total = resp.Content.Headers.ContentLength;
                    status?.Report(total is > 0 ? $"Size {total.Value / 1048576.0:F1} MB" : "Size unknown");
                    await using var body = await resp.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                    await using var file = File.Create(tmpZip);
                    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[1 << 16];
                    long done = 0, lastReport = 0;
                    progress?.Report((0, total, src.Name));
                    while (true)
                    {
                        stall.CancelAfter(StallTimeout);
                        int n;
                        try { n = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            throw new TimeoutException($"download stalled (no data for {StallTimeout.TotalSeconds:F0} s at {done / 1048576} MB)");
                        }
                        if (n == 0) break;
                        await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                        sha.AppendData(buffer, 0, n);
                        done += n;
                        if (done - lastReport > 256 * 1024) { progress?.Report((done, total, src.Name)); lastReport = done; }
                    }
                    progress?.Report((done, total, src.Name));
                    if (total is > 0 && done != total)
                        throw new IOException($"download ended early ({done} of {total} bytes)");
                    status?.Report("Verifying checksum…");
                    var actual = Convert.ToHexStringLower(sha.GetHashAndReset());
                    if (actual != expected)
                        throw new InvalidDataException($"checksum mismatch (expected {expected[..12]}…, got {actual[..12]}…)");
                    status?.Report("Checksum OK");
                }
                status?.Report($"Extracting ffmpeg and ffprobe to {installDir}");
                var exe = await Task.Run(() => ExtractTools(tmpZip, installDir), ct).ConfigureAwait(false);
                status?.Report("Installed " + exe);
                return exe;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                var msg = ex is TaskCanceledException ? "timed out" : ex.Message;
                if (ex.InnerException is { } inner && ex is not TimeoutException) msg += " (" + inner.Message + ")";
                errors.Add($"{src.Name}: {msg}");
                status?.Report($"FAILED from {src.Name}: {msg}");
            }
            finally
            {
                try { File.Delete(tmpZip); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        throw new InvalidOperationException(errors.Count == 0
            ? "There is no ffmpeg download for this system; " + ManualInstallHint + "."
            : "Could not download ffmpeg:\n" + string.Join("\n", errors));
    }

    private static async Task<string> GetTextAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (url.StartsWith("https://api.github.com/", StringComparison.Ordinal))
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var resp = await http.SendAsync(req, cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"{url} returned HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
        return await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
    }

    /// <summary>From a GitHub "latest release" JSON, the download URL and SHA-256 of the first asset matching the regex.</summary>
    public static (string Url, string Sha256)? PickGitHubAsset(string releaseJson, string assetNamePattern)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(releaseJson);
        if (!doc.RootElement.TryGetProperty("assets", out var assets)) return null;
        var rx = new Regex(assetNamePattern, RegexOptions.IgnoreCase);
        foreach (var a in assets.EnumerateArray())
        {
            var name = a.GetProperty("name").GetString() ?? "";
            if (!rx.IsMatch(name)) continue;
            var digest = a.TryGetProperty("digest", out var d) ? d.GetString() : null;
            var url = a.GetProperty("browser_download_url").GetString();
            if (url is null || digest is null || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) continue;
            var hash = digest[7..].ToLowerInvariant();
            if (HashRegex().IsMatch(hash) && hash.Length == 64) return (url, hash);
        }
        return null;
    }

    [GeneratedRegex("^[0-9a-fA-F]{64}")]
    private static partial Regex HashRegex();
}
