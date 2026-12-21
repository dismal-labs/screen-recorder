using System.Diagnostics;
using System.Runtime.InteropServices;
using ScreenRecorder.Core;
using ScreenRecorder.UI.Backend;

namespace ScreenRecorder.App.Updates;

/// <summary>
/// Linux, the way software is installed there: through the system's package manager. The .deb and .rpm packages
/// install to /opt/screenrecorder, with a menu entry and the screenrecorder command. A new release's package is
/// downloaded, checked against the SHA-256 GitHub publishes for it, and handed to apt, dnf or zypper, which asks for an
/// administrator's password through the desktop's own dialog (pkexec). Without pkexec it opens in the software centre.
/// Any other copy (the .tar.gz or a self-built one) only points to the release page.
/// </summary>
internal sealed class LinuxPackageUpdater : IUpdater
{
    public enum PackageKind { None, Deb, Rpm }

    public const string InstallDir = "/opt/screenrecorder";
    private const string Command = "/usr/bin/screenrecorder";

    private readonly PackageKind _kind = Detect();
    private string? _downloaded;

    public bool CanCheck => GitHubReleases.Repository.Length > 0;

    public string Description => _kind switch
    {
        PackageKind.Deb => "Installed from the .deb package: new versions come from the GitHub releases, are checked against their published checksum and installed by apt.",
        PackageKind.Rpm => "Installed from the .rpm package: new versions come from the GitHub releases, are checked against their published checksum and installed by your package manager.",
        _ => "This copy wasn't installed from the .deb or .rpm package, so it can only tell you about a new version. Install a package from the release page to get updates.",
    };

    public async Task<AvailableUpdate?> CheckAsync(CancellationToken ct)
    {
        var latest = await GitHubReleases.LatestAsync(ct);
        if (!GitHubReleases.IsNewer(latest, AppVersion.Version)) return null;
        var asset = PickAsset(latest.Assets, _kind, RuntimeInformation.OSArchitecture);
        return new AvailableUpdate(latest.Version.ToString(), latest.Notes, asset is not null, latest.PageUrl, asset);
    }

    /// <summary>This system's package in a release, e.g. screenrecorder_0.5.0_amd64.deb or screenrecorder-0.5.0-1.x86_64.rpm.</summary>
    public static GitHubReleases.Asset? PickAsset(IEnumerable<GitHubReleases.Asset> assets, PackageKind kind, Architecture arch)
    {
        var (suffix, separator) = (kind, arch) switch
        {
            (PackageKind.Deb, Architecture.X64) => ("_amd64.deb", '_'),
            (PackageKind.Deb, Architecture.Arm64) => ("_arm64.deb", '_'),
            (PackageKind.Rpm, Architecture.X64) => (".x86_64.rpm", '-'),
            (PackageKind.Rpm, Architecture.Arm64) => (".aarch64.rpm", '-'),
            _ => ("", ' '),
        };
        if (suffix.Length == 0) return null;
        return assets.FirstOrDefault(a => a.Sha256 is not null && a.Name.StartsWith("screenrecorder" + separator, StringComparison.Ordinal)
                                          && a.Name.EndsWith(suffix, StringComparison.Ordinal));
    }

    public async Task DownloadAsync(AvailableUpdate update, Action<int> progress, CancellationToken ct)
    {
        var asset = Asset(update);
        var dir = Path.Combine(Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } c ? c
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache"), "ScreenRecorder", "updates");
        Directory.CreateDirectory(dir);
        foreach (var old in Directory.EnumerateFiles(dir)) File.Delete(old);
        var path = Path.Combine(dir, asset.Name);
        try { await GitHubReleases.DownloadAsync(asset, path, progress, ct); }
        catch
        {
            File.Delete(path);
            throw;
        }
        _downloaded = path;
    }

    public async Task<bool> InstallAsync(AvailableUpdate update, Action<string> status)
    {
        var package = _downloaded ?? throw new InvalidOperationException("The update hasn't been downloaded.");
        var install = InstallCommand(_kind, package, OnPath);
        if (OnPath("pkexec") is not { } pkexec)
        {
            // No polkit: let the software centre install it, as when the user opens a downloaded package.
            Start("xdg-open", package);
            status($"Finish installing ScreenRecorder {update.Version} in the window that opened, then start ScreenRecorder again. Or run: sudo {string.Join(' ', install)}");
            return false;
        }
        status($"Installing ScreenRecorder {update.Version}: enter your password when your system asks…");
        var (code, output) = await RunAsync(pkexec, install);
        // pkexec: 126 = the password dialog was dismissed, 127 = not authorized
        if (code is 126 or 127) throw new OperationCanceledException("installing needs an administrator's password, and none was given.");
        if (code != 0) throw new InvalidOperationException($"{install[0]} ended with code {code}: {Tail(output)}");
        File.Delete(package);
        status($"ScreenRecorder {update.Version} is installed. Starting it…");
        // The new version starts once this one has closed, so both don't hold the hotkey and devices at once.
        Start("/bin/sh", "-c", $"sleep 2; exec {Command}");
        return true;
    }

    /// <summary>The package manager command that installs a downloaded package file.</summary>
    public static string[] InstallCommand(PackageKind kind, string package, Func<string, string?> onPath) => kind switch
    {
        PackageKind.Deb => ["apt-get", "install", "-y", "--allow-downgrades", package],
        PackageKind.Rpm when onPath("dnf") is not null => ["dnf", "install", "-y", package],
        PackageKind.Rpm when onPath("zypper") is not null => ["zypper", "--non-interactive", "install", "--allow-unsigned-rpm", package],
        PackageKind.Rpm => ["rpm", "-U", package],
        _ => throw new InvalidOperationException("This copy wasn't installed from a package."),
    };

    private static GitHubReleases.Asset Asset(AvailableUpdate update) =>
        update.Package as GitHubReleases.Asset ?? throw new InvalidOperationException("This update can't be installed from here.");

    /// <summary>A packaged copy runs from /opt/screenrecorder and is known to dpkg or rpm.</summary>
    private static PackageKind Detect()
    {
        if (!OperatingSystem.IsLinux() || !AppContext.BaseDirectory.StartsWith(InstallDir + "/", StringComparison.Ordinal)) return PackageKind.None;
        try
        {
            if (OnPath("dpkg-query") is { } dpkg && Run(dpkg, "-W", "-f=${Status}", "screenrecorder") is (0, var s) && s.Contains("install ok installed"))
                return PackageKind.Deb;
            if (OnPath("rpm") is { } rpm && Run(rpm, "-q", "screenrecorder").Code == 0) return PackageKind.Rpm;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { }
        return PackageKind.None;
    }

    private static string? OnPath(string tool) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin").Split(':', StringSplitOptions.RemoveEmptyEntries)
        .Append("/usr/sbin").Append("/sbin").Select(d => Path.Combine(d, tool)).FirstOrDefault(File.Exists);

    private static (int Code, string Output) Run(string file, params string[] args)
    {
        using var p = Process.Start(Info(file, args)) ?? throw new IOException("Could not start " + file);
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output);
    }

    private static async Task<(int Code, string Output)> RunAsync(string file, string[] args)
    {
        using var p = Process.Start(Info(file, args)) ?? throw new IOException("Could not start " + file);
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await stdout + await stderr);
    }

    private static ProcessStartInfo Info(string file, string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    private static void Start(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process.Start(psi)?.Dispose();
    }

    private static string Tail(string text)
    {
        var lines = text.Trim().Split('\n');
        return string.Join(" ", lines.Skip(Math.Max(0, lines.Length - 3))).Trim();
    }
}
