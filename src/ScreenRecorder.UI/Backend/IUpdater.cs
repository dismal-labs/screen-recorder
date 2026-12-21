namespace ScreenRecorder.UI.Backend;

/// <summary>
/// A newer release than the one running. <see cref="CanInstall"/> is false for a copy that wasn't installed with the
/// installer (an unzipped or self-built one): it can only point to <see cref="PageUrl"/>.
/// </summary>
/// <param name="Package">The updater's own description of the release, handed back to it.</param>
public sealed record AvailableUpdate(string Version, string? Notes, bool CanInstall, string? PageUrl, object? Package = null);

/// <summary>Finds, downloads and installs new releases; implemented by the launcher (and faked in tests).</summary>
public interface IUpdater
{
    /// <summary>How this copy is updated, in words, e.g. that it was installed with the installer.</summary>
    string Description { get; }

    /// <summary>False when this build has nowhere to look, such as in the tests.</summary>
    bool CanCheck { get; }

    /// <summary>The newer release, or null if this is the newest. Throws if the releases can't be read.</summary>
    Task<AvailableUpdate?> CheckAsync(CancellationToken ct);

    /// <summary>Downloads the update and checks its SHA-256. Reports 0–100.</summary>
    Task DownloadAsync(AvailableUpdate update, Action<int> progress, CancellationToken ct);

    /// <summary>
    /// Installs the downloaded update the way this system installs software. True when the app should now close:
    /// the new version starts by itself. False when the user still has to finish it (<paramref name="status"/> says how).
    /// Throws if the installation failed or was cancelled.
    /// </summary>
    Task<bool> InstallAsync(AvailableUpdate update, Action<string> status);
}

/// <summary>For builds without an updater, such as the tests.</summary>
public sealed class NoUpdater : IUpdater
{
    public string Description => "This build doesn't look for updates.";
    public bool CanCheck => false;
    public Task<AvailableUpdate?> CheckAsync(CancellationToken ct) => Task.FromResult<AvailableUpdate?>(null);
    public Task DownloadAsync(AvailableUpdate update, Action<int> progress, CancellationToken ct) => throw new NotSupportedException();
    public Task<bool> InstallAsync(AvailableUpdate update, Action<string> status) => throw new NotSupportedException();
}
