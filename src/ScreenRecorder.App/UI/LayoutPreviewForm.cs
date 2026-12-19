using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using ScreenRecorder.App.Native;
using ScreenRecorder.App.Preview;
using ScreenRecorder.Core.Layout;

namespace ScreenRecorder.App.UI;

/// <summary>
/// Live viewer for the preconfigured layouts: the selected one large, all of them as live tiles below.
/// Click a tile, use the arrow keys or press 1-9 to switch; F11 toggles full screen, Esc closes.
/// </summary>
public sealed class LayoutPreviewForm : Form
{
    private static readonly Color Back = Color.FromArgb(24, 26, 32), Accent = Color.FromArgb(52, 211, 153), Dim = Color.FromArgb(170, 176, 190);

    private readonly LayoutPreviewEngine _engine;
    private readonly Canvas _view = new() { Dock = DockStyle.Fill, BackColor = Color.Black };
    private readonly Canvas _strip = new() { Dock = DockStyle.Fill, BackColor = Back, Cursor = Cursors.Hand };
    private readonly Label _status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, ForeColor = Dim, TextAlign = ContentAlignment.MiddleLeft };
    private readonly TableLayoutPanel _root;
    private int _selected;
    private int _updatePending;

    public string LayoutId => LayoutPreset.All[_selected].Id;
    /// <summary>Finishes when every capture device has been released.</summary>
    public Task Released => _engine.Completion;

    public LayoutPreviewForm(WindowsPreviewInputs inputs, string? layoutId, Action<string> log)
    {
        Text = "Layout preview";
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Back;
        ClientSize = new Size(1120, 800);
        MinimumSize = new Size(640, 460);
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        KeyPreview = true;

        _engine = new LayoutPreviewEngine(inputs, log);

        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(_status, 0, 0);
        if (inputs.Cameras.Count > 1)
        {
            var cameras = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
            foreach (var c in inputs.Cameras) cameras.Items.Add(c.DeviceName);
            cameras.SelectedIndex = 0;
            cameras.SelectedIndexChanged += (_, _) => _engine.CameraIndex = cameras.SelectedIndex;
            bottom.Controls.Add(cameras, 1, 0);
        }

        _root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(8) };
        _root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, 120));
        _root.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        _root.Controls.Add(_view, 0, 0);
        _root.Controls.Add(_strip, 0, 1);
        _root.Controls.Add(bottom, 0, 2);
        Controls.Add(_root);

        _view.Paint += (_, e) => _engine.WithFrame(img => Draw(e.Graphics, img, _view.ClientRectangle));
        _strip.Paint += (_, e) => PaintStrip(e.Graphics);
        _view.Resize += (_, _) => UpdateSizes();
        _strip.Resize += (_, _) => UpdateSizes();
        _strip.MouseDown += (_, e) =>
        {
            for (int i = 0; i < LayoutPreset.All.Count; i++)
                if (TileBounds(i).Contains(e.Location)) Select(i);
        };
        Select(LayoutPreset.All.ToList().IndexOf(LayoutPreset.ById(layoutId)));
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Always hidden from capture: otherwise the preview would film itself.
        NativeMethods.SetWindowDisplayAffinity(Handle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        UpdateSizes();
        _engine.FrameReady += OnFrameReady;
        _engine.Start();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _engine.FrameReady -= OnFrameReady;
        _engine.Stop();
        base.OnFormClosed(e);
    }

    private void OnFrameReady(bool tilesChanged)
    {
        if (tilesChanged) _strip.Invalidate(); // thread-safe in Win32; repaints are merged
        if (Interlocked.Exchange(ref _updatePending, 1) == 1) return;
        try
        {
            BeginInvoke(() =>
            {
                Volatile.Write(ref _updatePending, 0);
                _view.Invalidate();
                if (_status.Text != _engine.Status) _status.Text = _engine.Status;
            });
        }
        catch (InvalidOperationException) { } // the window is closing
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        int n = LayoutPreset.All.Count;
        switch (keyData)
        {
            case Keys.Left: Select((_selected + n - 1) % n); return true;
            case Keys.Right: Select((_selected + 1) % n); return true;
            case Keys.F11: ToggleFullScreen(); return true;
            case Keys.Escape:
                if (FormBorderStyle == FormBorderStyle.None) ToggleFullScreen();
                else Close();
                return true;
            case >= Keys.D1 and <= Keys.D9 when keyData - Keys.D1 < n: Select(keyData - Keys.D1); return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void Select(int index)
    {
        _selected = index;
        _engine.Layout = LayoutPreset.All[index];
        Text = $"Layout preview – {LayoutPreset.All[index].DisplayName}";
        _strip.Invalidate();
    }

    private void ToggleFullScreen()
    {
        bool full = FormBorderStyle != FormBorderStyle.None;
        WindowState = FormWindowState.Normal; // a maximised window must be restored before the border changes
        FormBorderStyle = full ? FormBorderStyle.None : FormBorderStyle.Sizable;
        _root.Padding = new Padding(full ? 0 : LogicalToDeviceUnits(8));
        WindowState = full ? FormWindowState.Maximized : FormWindowState.Normal;
    }

    // ───────────────────────── drawing ─────────────────────────

    private int CaptionHeight => _strip.Font.Height + LogicalToDeviceUnits(6);

    private Rectangle TileBounds(int index)
    {
        int n = LayoutPreset.All.Count, x0 = _strip.ClientSize.Width * index / n, x1 = _strip.ClientSize.Width * (index + 1) / n;
        return new Rectangle(x0, 0, x1 - x0, _strip.ClientSize.Height);
    }

    private Rectangle TilePicture(int index)
    {
        var b = TileBounds(index);
        int gap = LogicalToDeviceUnits(5);
        return new Rectangle(b.X + gap, b.Y + gap, Math.Max(0, b.Width - 2 * gap), Math.Max(0, b.Height - CaptionHeight - 2 * gap));
    }

    private void UpdateSizes()
    {
        bool minimised = WindowState == FormWindowState.Minimized;
        _engine.ViewSize = minimised ? Size.Empty : _view.ClientSize;
        _engine.TileSize = TilePicture(0).Size;
        _strip.Invalidate();
    }

    private void PaintStrip(Graphics g)
    {
        using var pen = new Pen(Accent, LogicalToDeviceUnits(3));
        for (int i = 0; i < LayoutPreset.All.Count; i++)
        {
            var area = TilePicture(i);
            var drawn = area;
            _engine.WithTile(i, img => drawn = Draw(g, img, area));
            if (i == _selected) g.DrawRectangle(pen, drawn);
            var tile = TileBounds(i);
            TextRenderer.DrawText(g, $"{i + 1}  {LayoutPreset.All[i].DisplayName}", _strip.Font,
                new Rectangle(tile.X, tile.Bottom - CaptionHeight, tile.Width, CaptionHeight), i == _selected ? Color.White : Dim,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    /// <summary>Draws the picture centred in <paramref name="area"/>; it's normally already the right size.</summary>
    private static unsafe Rectangle Draw(Graphics g, BgraImage img, Rectangle area)
    {
        double scale = Math.Min((double)area.Width / img.Width, (double)area.Height / img.Height);
        int w = (int)Math.Round(img.Width * scale), h = (int)Math.Round(img.Height * scale);
        var dest = new Rectangle(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h);
        if (w <= 0 || h <= 0) return area;
        fixed (byte* p = img.Pixels)
        {
            using var bmp = new Bitmap(img.Width, img.Height, img.Width * 4, PixelFormat.Format32bppRgb, (nint)p);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.InterpolationMode = w == img.Width && h == img.Height ? InterpolationMode.NearestNeighbor : InterpolationMode.Bilinear;
            g.DrawImage(bmp, dest, 0, 0, img.Width, img.Height, GraphicsUnit.Pixel);
            g.CompositingMode = CompositingMode.SourceOver;
        }
        return dest;
    }

    /// <summary>A flicker-free drawing surface.</summary>
    private sealed class Canvas : Control
    {
        public Canvas() => SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                                    ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }
}
