using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScreenRecorder.Core;
using ScreenRecorder.UI.Backend;

namespace ScreenRecorder.UI.ViewModels;

/// <summary>
/// Looks for a newer release on GitHub when the app starts (unless turned off) or when asked, and installs it.
/// Installing restarts the app, so it waits until nothing is being recorded.
/// </summary>
public sealed partial class UpdateViewModel(IUpdater updater, IShell shell, Action<string> log, Func<bool> isIdle) : ObservableObject
{
    private CancellationTokenSource? _download;
    private bool _readyToRestart;

    /// <summary>Saved in the settings.</summary>
    [ObservableProperty] public partial bool CheckOnStartup { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBanner), nameof(Headline), nameof(Detail), nameof(ActionText), nameof(HasNotes), nameof(Notes), nameof(OffersReleasePage))]
    public partial AvailableUpdate? Available { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowBanner))] public partial bool IsDismissed { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckNowCommand), nameof(UpdateCommand))]
    public partial bool IsChecking { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionText))]
    [NotifyCanExecuteChangedFor(nameof(CheckNowCommand), nameof(UpdateCommand))]
    public partial bool IsDownloading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionText))]
    [NotifyCanExecuteChangedFor(nameof(CheckNowCommand), nameof(UpdateCommand))]
    public partial bool IsInstalling { get; set; }

    [ObservableProperty] public partial int Progress { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = updater.Description;
    [ObservableProperty] public partial bool HasProblem { get; set; }

    public bool CanCheck => updater.CanCheck;
    public bool ShowBanner => Available is not null && !IsDismissed;
    public string Headline => Available is { } u ? $"ScreenRecorder {u.Version} is available" : "";
    public string Detail => Available is not { } u ? ""
        : u.CanInstall ? $"You have {AppVersion.Version}. Updating restarts ScreenRecorder; your settings are kept."
            + (OperatingSystem.IsLinux() ? " Your system asks for an administrator's password to install it." : "")
        : $"You have {AppVersion.Version}. This copy wasn't installed with the installer, so it can't update itself: get the new version or the installer from the release page.";
    public string Notes => Available?.Notes ?? "";
    public bool HasNotes => Notes.Trim().Length > 0;
    /// <summary>The main button opens the page itself when the update can't be installed from here.</summary>
    public bool OffersReleasePage => Available is { CanInstall: true, PageUrl: not null };
    public string ActionText => Available is { CanInstall: false } ? "Open the release page"
        : IsDownloading ? $"Downloading… {Progress}%" : IsInstalling ? "Installing…" : _readyToRestart ? "Restart to update" : "Update and restart";

    partial void OnProgressChanged(int value) => OnPropertyChanged(nameof(ActionText));

    /// <summary>Called once the window is up. Never throws: a failed check is only logged.</summary>
    public Task CheckOnStartupAsync()
    {
        log("Updates: " + updater.Description);
        return CheckOnStartup && updater.CanCheck ? CheckAsync(quiet: true) : Task.CompletedTask;
    }

    [RelayCommand(CanExecute = nameof(CanCheckNow))]
    private Task CheckNowAsync() => CheckAsync(quiet: false);

    private bool CanCheckNow() => updater.CanCheck && !IsChecking && !IsDownloading && !IsInstalling;

    private async Task CheckAsync(bool quiet)
    {
        IsChecking = true;
        HasProblem = false;
        Status = "Looking for a newer version…";
        try
        {
            var found = await updater.CheckAsync(CancellationToken.None);
            Available = found;
            if (found is null)
            {
                Status = $"ScreenRecorder {AppVersion.Version} is the newest version.";
                log("Updates: " + Status);
            }
            else
            {
                Status = $"ScreenRecorder {found.Version} is available" + (found.CanInstall ? "." : " from the release page.");
                log($"Updates: {found.Version} is available (this is {AppVersion.Version}).");
                if (!quiet) IsDismissed = false;
            }
        }
        catch (Exception ex)
        {
            HasProblem = !quiet;
            Status = "Could not look for updates: " + ex.Message;
            log("Updates: could not look for a newer version: " + ex.Message);
        }
        finally { IsChecking = false; }
    }

    [RelayCommand(CanExecute = nameof(CanUpdate))]
    private async Task UpdateAsync()
    {
        if (Available is not { } update) return;
        if (!update.CanInstall)
        {
            if (update.PageUrl is { } page) shell.OpenUri(new Uri(page));
            return;
        }
        if (!_readyToRestart && !await DownloadAsync(update)) return;
        if (!isIdle())
        {
            Status = $"ScreenRecorder {update.Version} is downloaded. It's installed when you restart ScreenRecorder.";
            return;
        }
        log($"Updates: installing {update.Version}.");
        IsInstalling = true;
        Status = $"Installing ScreenRecorder {update.Version}…";
        bool close;
        try { close = await updater.InstallAsync(update, s => Dispatch(() => Status = s)); }
        catch (Exception ex)
        {
            HasProblem = true;
            Status = "The update was not installed: " + ex.Message;
            log("Updates: installing failed: " + ex.Message);
            return;
        }
        finally { IsInstalling = false; }
        log("Updates: " + Status);
        if (close) shell.Close(); // saves the settings; the new version starts once this one has ended
    }

    private bool CanUpdate() => !IsChecking && !IsDownloading && !IsInstalling;

    private async Task<bool> DownloadAsync(AvailableUpdate update)
    {
        using var cts = _download = new CancellationTokenSource();
        IsDownloading = true;
        HasProblem = false;
        Progress = 0;
        Status = $"Downloading ScreenRecorder {update.Version}…";
        log($"Updates: downloading {update.Version}.");
        try
        {
            await updater.DownloadAsync(update, p => Dispatch(() => Progress = Math.Clamp(p, 0, 100)), cts.Token);
            _readyToRestart = true;
            Status = $"ScreenRecorder {update.Version} is downloaded and its checksum is correct.";
            log("Updates: " + Status);
            return true;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Status = "Download cancelled.";
            return false;
        }
        catch (Exception ex)
        {
            HasProblem = true;
            Status = "The update could not be downloaded: " + ex.Message;
            log("Updates: download failed: " + ex);
            return false;
        }
        finally
        {
            _download = null;
            IsDownloading = false;
        }
    }

    /// <summary>Progress may be reported from another thread.</summary>
    private static void Dispatch(Action a)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) a();
        else Avalonia.Threading.Dispatcher.UIThread.Post(a);
    }

    [RelayCommand]
    private void ShowReleasePage()
    {
        if (Available?.PageUrl is { } page) shell.OpenUri(new Uri(page));
    }

    [RelayCommand]
    private void Dismiss() => IsDismissed = true;

    public void CancelDownload() => _download?.Cancel();
}
