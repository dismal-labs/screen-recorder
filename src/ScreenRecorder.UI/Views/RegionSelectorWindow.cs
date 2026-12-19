using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using ScreenRecorder.Core.Mouse;

namespace ScreenRecorder.UI.Views;

/// <summary>
/// Dims the desktop and lets the user drag a rectangle. There is one window per monitor, because each can have its
/// own display scaling and a capture region has to lie on a single monitor anyway.
/// </summary>
public sealed class RegionSelectorWindow : Window
{
    private static readonly IBrush Dim = new SolidColorBrush(Color.FromArgb(0x8C, 0, 0, 0));
    // Nearly transparent rather than transparent, so the window still receives the mouse there.
    private static readonly IBrush Hole = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
    private static readonly IPen Edge = new Pen(Brushes.White, 1.5);

    private readonly Screen _screen;
    private readonly TaskCompletionSource<RectI?> _result;
    private Point? _start;
    private Point _current;

    private RegionSelectorWindow(Screen screen, TaskCompletionSource<RectI?> result)
    {
        (_screen, _result) = (screen, result);
        Title = "Select a region";
        WindowDecorations = WindowDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Cursor = new Cursor(StandardCursorType.Cross);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = screen.Bounds.Position;
        Width = screen.Bounds.Width / screen.Scaling;
        Height = screen.Bounds.Height / screen.Scaling;
        Content = new Surface(this);
        Opened += (_, _) => WindowState = WindowState.FullScreen; // exact monitor bounds, whatever its scaling
        Closed += (_, _) => _result.TrySetResult(null);
    }

    public static async Task<RectI?> SelectAsync(IReadOnlyList<Screen> screens)
    {
        var result = new TaskCompletionSource<RectI?>();
        var windows = screens.Select(s => new RegionSelectorWindow(s, result)).ToList();
        try
        {
            foreach (var w in windows) w.Show();
            windows[Math.Max(0, windows.FindIndex(w => w._screen.IsPrimary))].Activate(); // for Esc
            return await result.Task;
        }
        finally
        {
            foreach (var w in windows) w.Close();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) _result.TrySetResult(null);
        base.OnKeyDown(e);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var p = e.GetCurrentPoint(this);
        if (p.Properties.IsRightButtonPressed) _result.TrySetResult(null);
        else if (p.Properties.IsLeftButtonPressed)
        {
            _start = _current = p.Position;
            e.Pointer.Capture(this);
        }
        base.OnPointerPressed(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_start is not null)
        {
            _current = Clamp(e.GetPosition(this));
            (Content as Control)!.InvalidateVisual();
        }
        base.OnPointerMoved(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (_start is { } s && e.InitialPressMouseButton == Avalonia.Input.MouseButton.Left)
        {
            _current = Clamp(e.GetPosition(this));
            var r = ToPhysical(s, _current);
            _start = null;
            if (r is { Width: >= 16, Height: >= 16 }) _result.TrySetResult(r);
            else (Content as Control)!.InvalidateVisual();
        }
        base.OnPointerReleased(e);
    }

    private Point Clamp(Point p) => new(Math.Clamp(p.X, 0, Bounds.Width), Math.Clamp(p.Y, 0, Bounds.Height));

    private RectI ToPhysical(Point a, Point b)
    {
        var (p, q) = (this.PointToScreen(a), this.PointToScreen(b));
        return new RectI(Math.Min(p.X, q.X), Math.Min(p.Y, q.Y), Math.Abs(p.X - q.X), Math.Abs(p.Y - q.Y));
    }

    private sealed class Surface(RegionSelectorWindow owner) : Control
    {
        public override void Render(DrawingContext dc)
        {
            var all = new Rect(Bounds.Size);
            if (owner._start is not { } s)
            {
                dc.FillRectangle(Dim, all);
                var hint = Text("Drag to select a region. Esc or right-click cancels.", 18);
                dc.DrawText(hint, new Point((all.Width - hint.Width) / 2, all.Height / 2 - hint.Height));
                return;
            }
            var r = new Rect(s, owner._current).Normalize();
            dc.DrawGeometry(Dim, null, new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(all), new RectangleGeometry(r)));
            dc.DrawRectangle(Hole, Edge, r);
            var px = owner.ToPhysical(s, owner._current);
            var label = Text($"{px.Width} × {px.Height}", 14);
            var at = new Point(Math.Min(r.X, Math.Max(0, all.Width - label.Width - 16)), r.Bottom + 34 < all.Height ? r.Bottom + 8 : Math.Max(0, r.Bottom - 34));
            dc.FillRectangle(Brushes.Black, new Rect(at, new Size(label.Width + 16, label.Height + 8)), 4);
            dc.DrawText(label, at + new Point(8, 4));
        }

        private static FormattedText Text(string text, double size) =>
            new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, size, Brushes.White);
    }
}
