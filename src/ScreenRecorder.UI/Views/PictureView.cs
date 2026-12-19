using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using System.Runtime.InteropServices;
using ScreenRecorder.Core.Layout;

namespace ScreenRecorder.UI.Views;

/// <summary>Shows a live <see cref="BgraImage"/>, centred. Call <see cref="Refresh"/> when there's a new one.</summary>
public sealed class PictureView : Control
{
    public static readonly StyledProperty<Action<Action<BgraImage>>?> ReadProperty =
        AvaloniaProperty.Register<PictureView, Action<Action<BgraImage>>?>(nameof(Read));

    private WriteableBitmap? _bitmap;

    /// <summary>Calls back with the newest picture, if there is one. The picture is only valid during the call.</summary>
    public Action<Action<BgraImage>>? Read { get => GetValue(ReadProperty); set => SetValue(ReadProperty, value); }

    private double Scaling => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;

    /// <summary>The room for the picture in screen pixels.</summary>
    public System.Drawing.Size PixelSize => new((int)Math.Round(Bounds.Width * Scaling), (int)Math.Round(Bounds.Height * Scaling));

    public void Refresh()
    {
        Read?.Invoke(Copy);
        InvalidateVisual();
    }

    private void Copy(BgraImage img)
    {
        if (_bitmap?.PixelSize != new PixelSize(img.Width, img.Height))
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(new PixelSize(img.Width, img.Height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        }
        using var target = _bitmap.Lock();
        for (var y = 0; y < img.Height; y++)
            Marshal.Copy(img.Pixels, y * img.Width * 4, target.Address + y * target.RowBytes, img.Width * 4);
    }

    public override void Render(DrawingContext context)
    {
        if (_bitmap is not { } bmp) return;
        // Whole screen pixels: the picture normally has exactly the right size and must not be blurred.
        var (room, px) = (PixelSize, bmp.PixelSize);
        var fit = Math.Min((double)room.Width / px.Width, (double)room.Height / px.Height);
        int w = (int)Math.Round(px.Width * fit), h = (int)Math.Round(px.Height * fit);
        if (w <= 0 || h <= 0) return;
        var dest = new Rect((room.Width - w) / 2 / Scaling, (room.Height - h) / 2 / Scaling, w / Scaling, h / Scaling);
        context.DrawImage(bmp, new Rect(0, 0, px.Width, px.Height), dest);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _bitmap?.Dispose();
        _bitmap = null;
    }
}
