using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Recording;
using ScreenRecorder.UI.Backend;
using ScreenRecorder.UI.ViewModels;

namespace ScreenRecorder.UI.Views;

public sealed partial class MainWindow : Window, IShell
{
    private readonly IPlatformBackend _backend;
    private readonly DispatcherTimer _liveTimer;
    private IDisposable? _hotkey;

    public MainViewModel ViewModel { get; }

    public MainWindow(IPlatformBackend backend, string settingsPath, string logFile, IUpdater? updater = null)
    {
        _backend = backend;
        ViewModel = new MainViewModel(backend, this, settingsPath, logFile, a => Dispatcher.UIThread.Post(a), updater);
        DataContext = ViewModel;
        InitializeComponent();
        Title = $"ScreenRecorder {Core.AppVersion.Version}";
        _liveTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Normal, (_, _) => ViewModel.UpdateLive());
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.State)) _liveTimer.IsEnabled = !ViewModel.IsIdle;
            if (e.PropertyName == nameof(MainViewModel.Page)) PageScroll.Offset = default;
        };
        _liveTimer.Stop();
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (_initialized) return; // also raised when shown again after picking a region
        _initialized = true;
        _hotkey = !_backend.Capabilities.GlobalHotkey ? null : _backend.RegisterRecordHotkey(WindowHandle, () => Dispatcher.UIThread.Post(ViewModel.OnHotkey));
        ViewModel.HasHotkey = _hotkey is not null;
        if (_hotkey is null) ViewModel.Activity.Log("The Ctrl+Alt+R hotkey isn't available (another app may be using it).");
        await ViewModel.InitializeAsync();
    }

    private bool _initialized;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!ViewModel.TryClose()) e.Cancel = true;
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _hotkey?.Dispose();
        _liveTimer.Stop();
        base.OnClosed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ViewModel.Dialog is { } d)
        {
            d.CancelCommand.Execute(null);
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    private void OnDialogButtonAttached(object? sender, VisualTreeAttachmentEventArgs e) =>
        Dispatcher.UIThread.Post(() => (sender as Control)?.Focus());

    // ───────────────────────── IShell ─────────────────────────

    public nint WindowHandle => TryGetPlatformHandle()?.Handle ?? 0;

    public async Task<string?> PickFolderAsync(string title, string? start)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            SuggestedStartLocation = string.IsNullOrWhiteSpace(start) ? null : await StorageProvider.TryGetFolderFromPathAsync(start.Trim()),
        });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickFileAsync(string title)
    {
        var options = new FilePickerOpenOptions { Title = title };
        if (OperatingSystem.IsWindows()) options.FileTypeFilter = [new FilePickerFileType("Programs") { Patterns = ["*.exe"] }];
        var files = await StorageProvider.OpenFilePickerAsync(options);
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<RectI?> SelectRegionAsync()
    {
        var screens = Screens.All.ToList();
        Hide();
        try
        {
            await Task.Delay(200); // let the desktop repaint without this window
            return await RegionSelectorWindow.SelectAsync(screens);
        }
        finally
        {
            Show();
            Activate();
        }
    }

    public void ShowPreview(LayoutPreviewViewModel preview) => new LayoutPreviewWindow(preview, _backend).Show();

    public void OpenUri(Uri uri) => _ = Launcher.LaunchUriAsync(uri);

    void IShell.Activate()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }
}
