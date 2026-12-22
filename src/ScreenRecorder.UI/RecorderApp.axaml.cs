using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using ScreenRecorder.Recording;
using ScreenRecorder.UI.Backend;
using ScreenRecorder.UI.Views;

namespace ScreenRecorder.UI;

/// <summary>The Avalonia application. A launcher passes in the backend for the OS it runs on, and how to update.</summary>
public sealed class RecorderApp(IPlatformBackend backend, IUpdater? updater = null) : Application
{
    public static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScreenRecorder", "settings.json");
    public static readonly string LogFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenRecorder", "logs", "ScreenRecorder.log");

    /// <summary>The app builder for a launcher, which only adds the platform: <c>Configure(backend).UsePlatformDetect()</c>.</summary>
    public static AppBuilder Configure(IPlatformBackend backend, IUpdater? updater = null) =>
        AppBuilder.Configure(() => new RecorderApp(backend, updater)).WithInterFont()
            .With(new FontManagerOptions { DefaultFamilyName = "fonts:Inter#Inter" }); // the same look everywhere, and Linux may have no default

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(backend, SettingsPath, LogFile, updater);
            // The region selector opens and closes windows while the main one is hidden.
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            desktop.MainWindow = window;
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                window.ViewModel.ReportUnexpected(e.Exception);
                e.Handled = true;
            };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
