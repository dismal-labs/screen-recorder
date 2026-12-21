using System.Text.Json.Serialization;
using ScreenRecorder.Core.Overlay;

namespace ScreenRecorder.Core.Session;

[JsonConverter(typeof(JsonStringEnumConverter<CameraOverlayStyle>))]
public enum CameraOverlayStyle
{
    /// <summary>Cameras are stacked untouched, filling the frame.</summary>
    FullFrame = 0,
    /// <summary>Each camera is a circle in the bottom-right corner; further cameras go to its left.</summary>
    CircleBottomRight = 1,
}

/// <summary>How timeline.otio places the cameras over the screen. The recorded files are never changed.</summary>
public sealed class CameraOverlaySettings
{
    public CameraOverlayStyle Style { get; set; } = CameraOverlayStyle.CircleBottomRight;
    /// <summary>Circle diameter as a percentage of the timeline height.</summary>
    public double SizePercent { get; set; } = 25;
    /// <summary>Gap to the frame edges (and between cameras) as a percentage of the timeline height.</summary>
    public double MarginPercent { get; set; } = 4;
    /// <summary>
    /// Shape of the timeline the .otio is imported into. The file can't carry it, and editors use the project's
    /// resolution, so the corner is computed for this. Only the ratio matters.
    /// </summary>
    public int TimelineWidth { get; set; } = 1920;
    public int TimelineHeight { get; set; } = 1080;
}

/// <summary>
/// Placement of a camera in DaVinci Resolve's units: zoom multiplies the picture fitted to the frame; pan (right)
/// and tilt (up) are fractions of that fitted picture's width and height, before the zoom.
/// </summary>
public readonly record struct CameraPlacement(double Zoom, double Pan, double Tilt)
{
    /// <param name="index">0 = in the corner, 1 = the next one to its left, …</param>
    public static CameraPlacement Circle(CameraOverlaySettings o, int cameraWidth, int cameraHeight, int index)
    {
        // Everything in units of the timeline height, so the frame is aspect x 1.
        double aspect = (double)o.TimelineWidth / o.TimelineHeight;
        double camera = (double)cameraWidth / cameraHeight;
        double fitW = Math.Min(aspect, camera), fitH = fitW / camera;

        double diameter = Math.Clamp(o.SizePercent, 1, 100) / 100;
        double margin = Math.Clamp(o.MarginPercent, 0, 50) / 100;
        double right = aspect / 2 - margin - diameter / 2;
        double x = Math.Max(right - index * (diameter + margin), -right); // stop at the left edge
        double y = 0.5 - margin - diameter / 2;                           // down
        return new CameraPlacement(diameter / Math.Min(fitW, fitH), x / fitW, -y / fitH);
    }
}

/// <summary>
/// Circle matte with the same size as the camera picture. Given the same transform as the camera it stays aligned
/// with it at any timeline resolution.
/// </summary>
public static class CircleMatte
{
    public static string FileName(SessionManifest take, string trackId) => $"{take.FilePrefix}{trackId}_circle-matte.png";

    public static void Write(string path, int width, int height)
    {
        var bgra = new byte[width * height * 4];
        double radius = Math.Min(width, height) / 2.0;
        for (int y = 0, o = 0; y < height; y++)
        for (int x = 0; x < width; x++, o += 4)
        {
            double dx = x + 0.5 - width / 2.0, dy = y + 0.5 - height / 2.0;
            double coverage = Math.Clamp(radius - Math.Sqrt(dx * dx + dy * dy) + 0.5, 0, 1);
            bgra[o] = bgra[o + 1] = bgra[o + 2] = 255;
            bgra[o + 3] = (byte)Math.Round(coverage * 255);
        }
        PngWriter.WriteBgra(path, width, height, bgra);
    }
}
