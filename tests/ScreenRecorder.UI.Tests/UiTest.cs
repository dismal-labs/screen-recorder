using Avalonia;
using Avalonia.Headless;
using Avalonia.Logging;
using Avalonia.Threading;
using ScreenRecorder.Core.Session;
using ScreenRecorder.UI.Backend;
using ScreenRecorder.UI.Views;

[assembly: CollectionBehavior(DisableTestParallelization = true)] // there is one Avalonia UI thread

namespace ScreenRecorder.UI.Tests;

/// <summary>Runs the real window on a headless platform with a fake backend.</summary>
public abstract class UiTest : IDisposable
{
    private static readonly HeadlessUnitTestSession Session = HeadlessUnitTestSession.StartNew(typeof(TestApp));
    private protected readonly FakeBackend Backend = new();
    /// <summary>Passed to the window; null means it has none, like a self-built copy.</summary>
    private protected IUpdater? Updater;
    private readonly string _dir = Directory.CreateTempSubdirectory("sr-ui-").FullName;
    protected string SettingsPath => Path.Combine(_dir, "settings.json");

    private static class TestApp
    {
        public static AppBuilder BuildAvaloniaApp() => RecorderApp.Configure(new FakeBackend())
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .AfterSetup(_ => Logger.Sink = BindingErrors);
    }

    internal static readonly ErrorSink BindingErrors = new();

    internal sealed class ErrorSink : ILogSink
    {
        public List<string> Messages { get; } = [];
        public bool IsEnabled(LogEventLevel level, string area) => level >= LogEventLevel.Warning && area == LogArea.Binding;
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate) => Log(level, area, source, messageTemplate, []);
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] values) =>
            Messages.Add($"{source?.GetType().Name}: {messageTemplate} [{string.Join(" | ", values)}]");
    }

    protected Task Run(Func<MainWindow, Task> test, RecordingSettings? settings = null, bool waitForDevices = true) => Session.Dispatch(async () =>
    {
        (settings ?? new RecordingSettings { OutputFolder = Path.Combine(_dir, "out") }).Save(SettingsPath);
        var window = new MainWindow(Backend, SettingsPath, Path.Combine(_dir, "log.txt"), Updater);
        window.Show();
        if (waitForDevices) await Until(() => window.ViewModel.Cameras.Status is "" && window.ViewModel.Audio.Inputs.Count > 0 && window.ViewModel.Screen.Windows.Count > 0);
        await test(window);
        window.Close();
        return true;
    }, CancellationToken.None);

    /// <summary>The open layout viewer, if any.</summary>
    protected static LayoutPreviewWindow? Viewer { get; private set; }

    static UiTest() => Avalonia.Controls.Window.WindowOpenedEvent.AddClassHandler<LayoutPreviewWindow>((w, _) =>
    {
        Viewer = w;
        w.Closed += (_, _) => Viewer = null;
    });

    protected static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 300; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(10);
        }
        Assert.Fail("Timed out waiting for the UI.");
    }

    protected RecordingSettings SavedSettings() => RecordingSettings.LoadOrDefault(SettingsPath);

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
