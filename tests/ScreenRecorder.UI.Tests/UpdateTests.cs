using System.Runtime.InteropServices;
using ScreenRecorder.App.Updates;
using ScreenRecorder.Core.Session;
using Avalonia.Controls;
using Avalonia.Headless;
using ScreenRecorder.UI.Backend;

namespace ScreenRecorder.UI.Tests;

public class UpdateTests : UiTest
{
    private readonly FakeUpdater _fake = new();

    public UpdateTests() => Updater = _fake;

    [Fact]
    public Task StartupCheckOffersTheUpdateAndInstallsItAfterSavingTheSettings() => Run(async w =>
    {
        var updates = w.ViewModel.Updates;
        await Until(() => updates.ShowBanner);
        Assert.Equal(1, _fake.Checks);
        Assert.Equal("ScreenRecorder 9.0.0 is available", updates.Headline);
        Assert.Equal("Update and restart", updates.ActionText);
        Screenshot(w, "update-banner");
        w.ViewModel.Page = w.ViewModel.Output;
        await Until(() => true);
        w.FindControl<ScrollViewer>("PageScroll")!.ScrollToEnd();
        await Until(() => true);
        Screenshot(w, "update-settings");

        w.ViewModel.Output.Project = "Changed before updating";
        await updates.UpdateCommand.ExecuteAsync(null);
        Assert.Equal(["9.0.0"], _fake.Applied);
        Assert.Equal(100, updates.Progress);
        Assert.False(w.IsVisible); // closed for the installer
        Assert.Equal("Changed before updating", SavedSettings().Project);
    }, new RecordingSettings { OutputFolder = Path.GetTempPath(), CheckForUpdates = true });

    [Fact]
    public Task NothingIsCheckedAtStartupWhenTurnedOff() => Run(async w =>
    {
        await Until(() => true);
        Assert.False(w.ViewModel.Updates.CheckOnStartup);
        Assert.Equal(0, _fake.Checks);
        await w.ViewModel.Updates.CheckNowCommand.ExecuteAsync(null);
        Assert.Equal(1, _fake.Checks);
        Assert.True(w.ViewModel.Updates.ShowBanner);
    }, new RecordingSettings { OutputFolder = Path.GetTempPath(), CheckForUpdates = false });

    [Fact]
    public async Task TheStartupChoiceIsSaved()
    {
        await Run(w =>
        {
            w.ViewModel.Updates.CheckOnStartup = false;
            return Task.CompletedTask;
        });
        Assert.False(SavedSettings().CheckForUpdates);
    }

    [Fact]
    public Task AnUpdateDownloadedDuringARecordingWaitsForTheNextStart() => Run(async w =>
    {
        var vm = w.ViewModel;
        await Until(() => vm.Updates.ShowBanner);
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsRecording);
        await vm.Updates.UpdateCommand.ExecuteAsync(null);
        Assert.Empty(_fake.Applied);
        Assert.Contains("installed when you restart", vm.Updates.Status);
        Assert.True(w.IsVisible);
        vm.StartStopCommand.Execute(null);
        await Until(() => vm.IsIdle);
    });

    [Fact]
    public Task AFailedCheckAtStartupIsOnlyLogged()
    {
        _fake.Error = new HttpRequestException("offline");
        return Run(async w =>
        {
            await Until(() => w.ViewModel.Updates.Status.Contains("offline"));
            Assert.False(w.ViewModel.Updates.HasProblem);
            Assert.False(w.ViewModel.Updates.ShowBanner);
            Assert.Contains(w.ViewModel.Activity.Lines, l => l.Contains("could not look for a newer version"));
        });
    }

    [Fact]
    public Task ACopyWithoutTheInstallerOnlyPointsToTheReleasePage()
    {
        _fake.Result = new AvailableUpdate("9.0.0", null, CanInstall: false, "https://example.com/releases/tag/v9.0.0");
        return Run(async w =>
        {
            await Until(() => w.ViewModel.Updates.ShowBanner);
            Assert.Equal("Open the release page", w.ViewModel.Updates.ActionText);
            Assert.Contains("wasn't installed with the installer", w.ViewModel.Updates.Detail);
            Assert.False(w.ViewModel.Updates.OffersReleasePage); // the main button already does
            w.ViewModel.Updates.DismissCommand.Execute(null);
            Assert.False(w.ViewModel.Updates.ShowBanner);
        });
    }

    [Theory]
    [InlineData("v0.5.0", "0.4.0", true)]
    [InlineData("v0.4.0", "0.4.0", false)]
    [InlineData("v0.4.0", "0.5.0", false)]
    [InlineData("v0.4.0", "0.4.1-alpha.0.3", false)] // a build after the latest release
    [InlineData("v0.4.1", "0.4.1-alpha.0.3", true)]
    public void TheLatestReleaseIsOfferedOnlyWhenNewer(string tag, string current, bool newer)
    {
        var release = GitHubReleases.Parse(ReleaseJson(tag))!;
        Assert.Equal(newer, GitHubReleases.IsNewer(release, current));
        Assert.Equal($"https://github.com/o/r/releases/tag/{tag}", release.PageUrl);
        Assert.Equal("• New: a thing\n• Fixed: x", release.Notes); // without the list of downloads
    }

    [Fact]
    public void AReleaseWithoutAVersionTagIsIgnored() => Assert.Null(GitHubReleases.Parse(ReleaseJson("nightly")));

    [Theory]
    [InlineData("Deb", Architecture.X64, "screenrecorder_0.5.0_amd64.deb")]
    [InlineData("Deb", Architecture.Arm64, null)] // not built
    [InlineData("Rpm", Architecture.X64, "screenrecorder-0.5.0-1.x86_64.rpm")]
    [InlineData("None", Architecture.X64, null)]
    public void LinuxUpdatesWithThePackageItWasInstalledFrom(string kind, Architecture arch, string? expected)
    {
        var release = GitHubReleases.Parse(ReleaseJson("v0.5.0"))!;
        var asset = LinuxPackageUpdater.PickAsset(release.Assets, Kind(kind), arch);
        Assert.Equal(expected, asset?.Name);
        if (asset is not null) Assert.Equal(new string('a', 64), asset.Sha256);
    }

    [Fact]
    public void APackageWithoutAChecksumIsNotOffered()
    {
        var release = GitHubReleases.Parse(ReleaseJson("v0.5.0").Replace("\"sha256:" + new string('a', 64) + "\"", "null"))!;
        Assert.Null(LinuxPackageUpdater.PickAsset(release.Assets, LinuxPackageUpdater.PackageKind.Deb, Architecture.X64));
    }

    [Theory]
    [InlineData("Deb", "", "apt-get install -y --allow-downgrades /c/p")]
    [InlineData("Rpm", "dnf zypper", "dnf install -y /c/p")]
    [InlineData("Rpm", "zypper", "zypper --non-interactive install --allow-unsigned-rpm /c/p")]
    [InlineData("Rpm", "", "rpm -U /c/p")]
    public void LinuxPackagesAreInstalledByTheSystemsPackageManager(string kind, string tools, string expected) =>
        Assert.Equal(expected, string.Join(' ', LinuxPackageUpdater.InstallCommand(Kind(kind), "/c/p", t => tools.Split(' ').Contains(t) ? "/usr/bin/" + t : null)));

    [Fact]
    public void TheRepositoryIsBuiltIn() =>
        Assert.Equal("https://github.com/dismal-labs/screen-recorder", GitHubReleases.Repository);

    /// <summary>Set SCREENSHOT_DIR to keep the pictures.</summary>
    private static void Screenshot(Views.MainWindow w, string name)
    {
        if (Environment.GetEnvironmentVariable("SCREENSHOT_DIR") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        using var frame = w.CaptureRenderedFrame();
        frame?.Save(Path.Combine(dir, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    private static LinuxPackageUpdater.PackageKind Kind(string name) => Enum.Parse<LinuxPackageUpdater.PackageKind>(name);

    private static string ReleaseJson(string tag) => $$"""
        {"tag_name":"{{tag}}","html_url":"https://github.com/o/r/releases/tag/{{tag}}",
         "body":"- **New:** a `thing`\r\n- Fixed: x\r\n\r\n**Downloads**\r\n- `ScreenRecorder-win-Setup.exe`",
         "assets":[
          {"name":"screenrecorder_0.5.0_amd64.deb","browser_download_url":"https://x/deb","url":"https://api/deb","digest":"sha256:{{new string('a', 64)}}"},
          {"name":"screenrecorder-0.5.0-1.x86_64.rpm","browser_download_url":"https://x/rpm","url":"https://api/rpm","digest":"sha256:{{new string('a', 64)}}"},
          {"name":"ScreenRecorder-win-Setup.exe","browser_download_url":"https://x/exe","url":"https://api/exe","digest":null}]}
        """;

    private sealed class FakeUpdater : IUpdater
    {
        public int Checks { get; private set; }
        public List<string> Applied { get; } = [];
        public Exception? Error { get; set; }
        public AvailableUpdate? Result { get; set; } = new("9.0.0", "• Faster", CanInstall: true, "https://example.com/releases/tag/v9.0.0");

        public string Description => "Fake";
        public bool CanCheck => true;

        public Task<AvailableUpdate?> CheckAsync(CancellationToken ct)
        {
            Checks++;
            return Error is null ? Task.FromResult(Result) : Task.FromException<AvailableUpdate?>(Error);
        }

        public async Task DownloadAsync(AvailableUpdate update, Action<int> progress, CancellationToken ct)
        {
            foreach (var p in new[] { 0, 50, 100 })
            {
                await Task.Yield();
                progress(p);
            }
        }

        public Task<bool> InstallAsync(AvailableUpdate update, Action<string> status)
        {
            Applied.Add(update.Version);
            status("Installed");
            return Task.FromResult(true);
        }
    }
}
