using ScreenRecorder.Core;
using ScreenRecorder.UI.Backend;
using Velopack;
using Velopack.Sources;

namespace ScreenRecorder.App.Updates;

/// <summary>
/// Windows and macOS, the way apps there update themselves: installed per user from ScreenRecorder-win-Setup.exe (in
/// Apps and features, with a Start menu shortcut), or on macOS as ScreenRecorder.app from the .pkg. Velopack downloads the
/// new package from the GitHub release, checks its SHA-256 against the release's feed, and swaps it in while the app
/// restarts. A copy that wasn't installed that way only reads the latest release and points to its page.
/// </summary>
internal sealed class VelopackUpdater : IUpdater
{
    private readonly UpdateManager? _manager;

    public VelopackUpdater()
    {
        if (!CanCheck) return;
        try
        {
            var manager = new UpdateManager(new GithubSource(GitHubReleases.Repository, GitHubReleases.Token, prerelease: false));
            if (manager.IsInstalled) _manager = manager;
        }
        catch (Exception) { } // not installed, or no install folder to read: only point to the release page
    }

    public bool CanCheck => GitHubReleases.Repository.Length > 0;

    public string Description => _manager is not null
        ? "New versions come from the GitHub releases. Each download's checksum is checked before it's installed."
        : "This copy wasn't installed with the installer, so it can only tell you about a new version. Use the installer from the release page to get updates.";

    public async Task<AvailableUpdate?> CheckAsync(CancellationToken ct)
    {
        if (_manager is null)
        {
            var latest = await GitHubReleases.LatestAsync(ct);
            return GitHubReleases.IsNewer(latest, AppVersion.Version)
                ? new AvailableUpdate(latest.Version.ToString(), latest.Notes, false, latest.PageUrl) : null;
        }
        var info = await _manager.CheckForUpdatesAsync().WaitAsync(ct);
        if (info is null) return null;
        var target = info.TargetFullRelease;
        var version = target.Version.ToString();
        return new AvailableUpdate(version, GitHubReleases.PlainNotes(target.NotesMarkdown), true,
            $"{GitHubReleases.Repository}/releases/tag/v{version}", info);
    }

    public Task DownloadAsync(AvailableUpdate update, Action<int> progress, CancellationToken ct) =>
        Manager.DownloadUpdatesAsync(Info(update), progress, ct);

    public Task<bool> InstallAsync(AvailableUpdate update, Action<string> status)
    {
        // Velopack's updater waits for this process to end, replaces the app and starts it again.
        Manager.WaitExitThenApplyUpdates(Info(update).TargetFullRelease, silent: false, restart: true);
        status($"ScreenRecorder {update.Version} is installed when ScreenRecorder closes, then it starts again.");
        return Task.FromResult(true);
    }

    private UpdateManager Manager => _manager ?? throw new InvalidOperationException("This copy wasn't installed with the installer.");

    private static UpdateInfo Info(AvailableUpdate update) =>
        update.Package as UpdateInfo ?? throw new InvalidOperationException("This update can't be installed from here.");
}
