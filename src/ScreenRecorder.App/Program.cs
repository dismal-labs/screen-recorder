using Avalonia;
using ScreenRecorder.App.Updates;
using ScreenRecorder.UI;
using ScreenRecorder.UI.Backend;
using Velopack;

namespace ScreenRecorder.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            // First: on Windows and macOS the installer starts the app to run its install, update and uninstall steps, and
            // this ends those runs. It also finishes an update that was downloaded but not yet installed.
            VelopackApp.Build().Run();
            // Each system updates the way it installs software: see Updates/.
            IUpdater updater = OperatingSystem.IsLinux() ? new LinuxPackageUpdater() : new VelopackUpdater();
            using var backend = PlatformBackend.Create();
            return RecorderApp.Configure(backend, updater).UsePlatformDetect().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(RecorderApp.LogFile)!);
                File.AppendAllText(RecorderApp.LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  STARTUP FAILED {ex}{Environment.NewLine}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return 1;
        }
    }
}
