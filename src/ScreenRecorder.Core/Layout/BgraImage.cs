namespace ScreenRecorder.Core.Layout;

/// <summary>A tightly packed 8-bit BGRA picture. Alpha is ignored when it's used as a source.</summary>
public sealed class BgraImage
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Pixels { get; }

    public BgraImage(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Width = width;
        Height = height;
        Pixels = new byte[width * height * 4];
    }

    public double Aspect => (double)Width / Height;

    public void Fill(Rgb c)
    {
        for (int i = 0; i < Pixels.Length; i += 4)
            (Pixels[i], Pixels[i + 1], Pixels[i + 2], Pixels[i + 3]) = (c.B, c.G, c.R, 255);
    }
}

public readonly record struct Rgb(byte R, byte G, byte B)
{
    public static Rgb Lerp(Rgb a, Rgb b, double t) =>
        new((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
}
