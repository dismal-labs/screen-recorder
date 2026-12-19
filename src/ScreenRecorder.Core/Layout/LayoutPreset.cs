namespace ScreenRecorder.Core.Layout;

/// <summary>A rectangle in canvas pixels.</summary>
public readonly record struct Box(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;

    /// <summary>The largest centred box with the given aspect ratio that fits inside this one.</summary>
    public Box Contain(double aspect)
    {
        double w = Math.Min(Width, Height * aspect), h = w / aspect;
        return new Box(X + (Width - w) / 2, Y + (Height - h) / 2, w, h);
    }
}

/// <summary>A picture placed on the canvas. It's cropped to fill <paramref name="Box"/> (never distorted).</summary>
/// <param name="Radius">Corner radius; half the size makes a circle.</param>
/// <param name="Framed">Draw a soft shadow and a thin light border.</param>
public sealed record PicturePlacement(Box Box, double Radius = 0, bool Framed = false);

/// <summary>Where everything goes for one canvas size. Pictures are drawn in order: back, front, meter.</summary>
/// <param name="VoiceRing">Draw a ring around the camera that grows with the voice level.</param>
/// <param name="Meter">Scrolling bars, newest on the right.</param>
public sealed record LayoutPlan(PicturePlacement Screen, PicturePlacement Camera, bool CameraBehindScreen, bool VoiceRing, Box? Meter);

/// <summary>A preconfigured arrangement of screen, camera and voice meter.</summary>
public sealed class LayoutPreset
{
    private readonly Func<double, double, double, LayoutPlan> _arrange;

    public string Id { get; }
    public string DisplayName { get; }

    private LayoutPreset(string id, string displayName, Func<double, double, double, LayoutPlan> arrange)
    {
        Id = id;
        DisplayName = displayName;
        _arrange = arrange;
    }

    /// <param name="screenAspect">Width / height of the screen recording.</param>
    public LayoutPlan Arrange(int width, int height, double screenAspect) => _arrange(width, height, screenAspect);

    public static LayoutPreset Default => All[0];
    public static LayoutPreset ById(string? id) => All.FirstOrDefault(p => p.Id == id) ?? Default;

    public static IReadOnlyList<LayoutPreset> All { get; } =
    [
        new("circle-right", "Circle right", (w, h, a) =>
        {
            var (d, m) = Circle(w, h);
            var cam = new Box(w - m - d, h - m - d, d, d);
            return new(Full(w, h, a), Round(cam), false, false, new Box(cam.X - m * 0.6 - d, cam.Y + d * 0.36, d, d * 0.28));
        }),
        new("circle-left", "Circle left", (w, h, a) =>
        {
            var (d, m) = Circle(w, h);
            var cam = new Box(m, h - m - d, d, d);
            return new(Full(w, h, a), Round(cam), false, false, new Box(cam.Right + m * 0.6, cam.Y + d * 0.36, d, d * 0.28));
        }),
        new("circle-ring", "Circle with voice ring", (w, h, a) =>
        {
            var (d, m) = Circle(w, h);
            m *= 1.5; // room for the ring
            return new(Full(w, h, a), Round(new Box(w - m - d, h - m - d, d, d)), false, true, null);
        }),
        new("circle-bar", "Circle and voice bar", (w, h, a) =>
        {
            var (d, m) = Circle(w, h);
            var cam = new Box(m, h - m - d, d, d);
            double bh = d * 0.34, x = cam.Right + d * 0.08;
            return new(Full(w, h, a), Round(cam), false, false, new Box(x, cam.Y + (d - bh) / 2, w - m - x, bh));
        }),
        new("card-right", "Camera card", (w, h, a) =>
        {
            double u = Math.Min(w, h), m = u * 0.04, cw = u * 0.44, ch = cw * 9 / 16, mh = u * 0.065;
            var cam = new Box(w - m - cw, h - m - mh - m * 0.4 - ch, cw, ch);
            return new(Full(w, h, a), new(cam, u * 0.025, true), false, false, new Box(cam.X, h - m - mh, cw, mh));
        }),
        new("side-by-side", "Side by side", (w, h, a) =>
        {
            double u = Math.Min(w, h), m = u * 0.035, col = w * 0.22, mh = u * 0.08;
            var area = new Box(m, m, w - col - 3 * m, h - 2 * m);
            var screen = area.Contain(a);
            // The camera column lines up with the top and bottom of the screen picture.
            double camH = Math.Min(Math.Max(screen.Height - mh - m, u * 0.2), col * 4 / 3), top = (h - camH - mh - m) / 2;
            return new(new(screen, u * 0.015, true), new(new Box(w - m - col, top, col, camH), u * 0.025, true),
                false, false, new Box(w - m - col, top + camH + m, col, mh));
        }),
        new("presenter", "Presenter", (w, h, a) =>
        {
            double u = Math.Min(w, h), m = u * 0.04;
            var slot = new Box(0, 0, w * 0.42, h * 0.42).Contain(a);
            var screen = new Box(w - m - slot.Width, h - m - slot.Height, slot.Width, slot.Height);
            return new(new(screen, u * 0.015, true), new(new Box(0, 0, w, h)), true, false, new Box(m, h - m - u * 0.09, u * 0.4, u * 0.09));
        }),
    ];

    private static (double Diameter, double Margin) Circle(double w, double h) => (Math.Min(w, h) * 0.28, Math.Min(w, h) * 0.04);
    private static PicturePlacement Full(double w, double h, double aspect) => new(new Box(0, 0, w, h).Contain(aspect));
    private static PicturePlacement Round(Box b) => new(b, b.Width / 2, true);
}
