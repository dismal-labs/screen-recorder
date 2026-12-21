using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using ScreenRecorder.Recording;
using ScreenRecorder.UI.ViewModels;

namespace ScreenRecorder.UI.Views;

/// <summary>
/// Live viewer for the ready-made layouts: the selected one large, all of them as live tiles below.
/// Click a tile, use the arrow keys or press 1-7 to switch; M mirrors, F11 toggles full screen, Esc closes.
/// Full screen shows nothing but the picture, so it can go on a prompter.
/// </summary>
public sealed partial class LayoutPreviewWindow : Window
{
    private readonly LayoutPreviewViewModel _vm;
    private readonly IPlatformBackend _backend;

    public LayoutPreviewWindow(LayoutPreviewViewModel vm, IPlatformBackend backend)
    {
        (_vm, _backend) = (vm, backend);
        DataContext = vm;
        InitializeComponent();
        vm.FrameReady += OnFrame;
        vm.Closed += Close;
        vm.PropertyChanged += OnViewModelChanged;
        UpdateMirror();
        View.SizeChanged += (_, _) => UpdateSizes();
        Strip.SizeChanged += (_, _) => UpdateSizes();
        ScalingChanged += (_, _) => UpdateSizes();
        // Before the focused control gets them: the keys work wherever the focus is.
        AddHandler(KeyDownEvent, OnShortcut, RoutingStrategies.Tunnel);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // Always hidden, whatever the setting for the main window: otherwise the preview would film itself.
        if (_backend.Capabilities.ExcludeOwnWindow && TryGetPlatformHandle()?.Handle is { } handle and not 0)
            _backend.SetExcludedFromCapture(handle, true);
        UpdateSizes();
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm.FrameReady -= OnFrame;
        _vm.Closed -= Close;
        _vm.PropertyChanged -= OnViewModelChanged;
        _vm.Close();
        base.OnClosed(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != WindowStateProperty || View is null) return;
        // Here rather than in ToggleFullScreen: the window manager can change the state too.
        var full = WindowState == WindowState.FullScreen;
        Strip.IsVisible = Footer.IsVisible = !full;
        Cursor = full ? new Cursor(StandardCursorType.None) : null;
        UpdateSizes();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LayoutPreviewViewModel.Mirrored)) UpdateMirror();
    }

    private void UpdateMirror() => View.RenderTransform = _vm.Mirrored ? new ScaleTransform(-1, 1) : null;

    private IEnumerable<PictureView> TilePictures => Strip.GetVisualDescendants().OfType<PictureView>();

    private void UpdateSizes()
    {
        _vm.ViewSize = WindowState == WindowState.Minimized ? default : View.PixelSize;
        if (!Strip.IsVisible) _vm.TileSize = default; // don't draw what nobody sees
        else if (TilePictures.FirstOrDefault() is { } tile) _vm.TileSize = tile.PixelSize;
    }

    private void OnFrame(bool tilesChanged)
    {
        View.Refresh();
        if (!tilesChanged) return;
        foreach (var tile in TilePictures) tile.Refresh();
    }

    private void OnShortcut(object? sender, KeyEventArgs e)
    {
        if (CameraBox.IsDropDownOpen || e.KeyModifiers != KeyModifiers.None) return;
        var digit = e.Key is >= Key.D1 and <= Key.D9 ? e.Key - Key.D1 : e.Key is >= Key.NumPad1 and <= Key.NumPad9 ? e.Key - Key.NumPad1 : -1;
        switch (e.Key)
        {
            case Key.Left: _vm.Step(-1); break;
            case Key.Right: _vm.Step(1); break;
            case Key.M: _vm.Mirrored = !_vm.Mirrored; break;
            case Key.F11: ToggleFullScreen(); break;
            case Key.Escape when WindowState == WindowState.FullScreen: ToggleFullScreen(); break;
            case Key.Escape: Close(); break;
            case var _ when digit >= 0 && digit < _vm.Tiles.Count: _vm.Selected = _vm.Tiles[digit]; break;
            default: return;
        }
        e.Handled = true;
    }

    private void OnFullScreenClick(object? sender, RoutedEventArgs e) => ToggleFullScreen();
    private void OnPictureDoubleTapped(object? sender, TappedEventArgs e) => ToggleFullScreen();

    private WindowState _before;

    private void ToggleFullScreen()
    {
        if (WindowState == WindowState.FullScreen) WindowState = _before;
        else (_before, WindowState) = (WindowState, WindowState.FullScreen);
    }
}
