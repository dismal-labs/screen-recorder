using ScreenRecorder.App.Native;
using ScreenRecorder.Core.Mouse;

namespace ScreenRecorder.App.UI;

/// <summary>Full virtual-screen overlay: drag a rectangle to pick the capture region (physical pixels).</summary>
public sealed class RegionSelectorForm : Form
{
    private Point? _start;
    private Point _current;
    public RectI? Selection { get; private set; }

    public RegionSelectorForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        var vs = SystemInformation.VirtualScreen;
        Bounds = vs;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Color.Black;
        Opacity = 0.35;
        Cursor = Cursors.Cross;
        DoubleBuffered = true;
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); } };
    }

    protected override void WndProc(ref Message m)
    {
        // Ignore DPI-change resizes: the overlay must keep covering the whole virtual screen in physical pixels.
        if (m.Msg == NativeMethods.WM_DPICHANGED) { m.Result = 0; return; }
        base.WndProc(ref m);
    }

    private static Point CursorPhysical() =>
        NativeMethods.GetPhysicalCursorPos(out var p) ? new Point(p.X, p.Y) : Cursor.Position;

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { _start = CursorPhysical(); _current = _start.Value; }
        else if (e.Button == MouseButtons.Right) { DialogResult = DialogResult.Cancel; Close(); }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_start is null) return;
        _current = CursorPhysical();
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_start is not { } s || e.Button != MouseButtons.Left) return;
        var r = Normalize(s, CursorPhysical());
        if (r.Width >= 16 && r.Height >= 16)
        {
            Selection = new RectI(r.X, r.Y, r.Width, r.Height);
            DialogResult = DialogResult.OK;
            Close();
        }
        _start = null;
        Invalidate();
    }

    private static Rectangle Normalize(Point a, Point b) =>
        Rectangle.FromLTRB(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        using var font = new Font(FontFamily.GenericSansSerif, 14, FontStyle.Bold, GraphicsUnit.Pixel);
        g.DrawString("Drag to select the capture region  ·  Esc / right-click to cancel", font, Brushes.White, 20, 20);
        if (_start is not { } s) return;
        var r = Normalize(s, _current);
        r.Offset(-Left, -Top);
        using var pen = new Pen(Color.Red, 2);
        g.FillRectangle(Brushes.White, r);
        g.DrawRectangle(pen, r);
        g.DrawString($"{r.Width} x {r.Height}", font, Brushes.Yellow, r.X + 4, r.Bottom + 4);
    }
}
