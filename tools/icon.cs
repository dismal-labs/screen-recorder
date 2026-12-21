#!/usr/bin/env dotnet
#:package SkiaSharp@3.119.4
#:package SkiaSharp.NativeAssets.Linux.NoDependencies@3.119.4
#:property PublishAot=false
// Draws the app icon and writes every format of it to assets/. Run from the repository root: dotnet run tools/icon.cs
// The picture is the app's own output: a screen holding separate tracks, with the camera circle, in record red, in its corner.
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using SkiaSharp;

const string Out = "assets";
if (!Directory.Exists(Out)) { Console.Error.WriteLine("Run this from the repository root."); return 1; }

File.WriteAllText($"{Out}/ScreenRecorder.svg", Svg(Shapes(256)));
File.WriteAllBytes($"{Out}/ScreenRecorder.png", Png(512));
File.WriteAllBytes($"{Out}/ScreenRecorder.ico", Ico([16, 20, 24, 32, 40, 48, 64, 128, 256]));
File.WriteAllBytes($"{Out}/ScreenRecorder.icns", Icns());
return 0;

// All in a 256 x 256 box. Small sizes get fewer, larger shapes, so they stay readable.
static List<Shape> Shapes(int size)
{
    const string tileTop = "#3A414D", tileBottom = "#171A20", screen = "#F3F4F6", red = "#E5393B";
    var shapes = new List<Shape> { new(0, 0, 256, 256, 56, tileTop, tileBottom) };
    if (size < 32)
    {
        shapes.Add(new(32, 48, 176, 128, 16, screen));
        shapes.Add(new(112, 96, 128, 128, 64, tileBottom));
        shapes.Add(new(128, 112, 96, 96, 48, red));
        return shapes;
    }
    shapes.Add(new(32, 48, 176, 136, 16, screen));
    shapes.Add(new(48, 64, 144, 24, 6, "#4C86E8"));
    shapes.Add(new(48, 96, 144, 24, 6, "#2BA88F"));
    shapes.Add(new(48, 128, 144, 24, 6, "#EBA834"));
    shapes.Add(new(116, 100, 120, 120, 60, "#20242B"));
    shapes.Add(new(130, 114, 92, 92, 46, red));
    return shapes;
}

// scale < 1 leaves a transparent margin, which macOS icons have and others don't.
static SKBitmap Draw(int size, float scale = 1, int? detail = null)
{
    var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
    using var canvas = new SKCanvas(bitmap);
    canvas.Clear(SKColors.Transparent);
    canvas.Translate(size * (1 - scale) / 2, size * (1 - scale) / 2);
    canvas.Scale(size * scale / 256);
    foreach (var s in Shapes(detail ?? size))
    {
        using var paint = new SKPaint { IsAntialias = true, Color = SKColor.Parse(s.Fill) };
        using var shader = s.FillBottom is null ? null : SKShader.CreateLinearGradient(new(0, s.Y), new(0, s.Y + s.H),
            [SKColor.Parse(s.Fill), SKColor.Parse(s.FillBottom)], SKShaderTileMode.Clamp);
        paint.Shader = shader;
        canvas.DrawRoundRect(s.X, s.Y, s.W, s.H, s.R, s.R, paint);
    }
    return bitmap;
}

static byte[] Png(int size, float scale = 1, int? detail = null)
{
    using var bitmap = Draw(size, scale, detail);
    using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
    return data.ToArray();
}

static string Svg(List<Shape> shapes)
{
    var b = new StringBuilder("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"256\" height=\"256\" viewBox=\"0 0 256 256\">\n");
    foreach (var s in shapes)
    {
        var fill = s.Fill;
        if (s.FillBottom is not null)
        {
            b.Append($"  <linearGradient id=\"tile\" x2=\"0\" y2=\"1\"><stop stop-color=\"{s.Fill}\"/><stop offset=\"1\" stop-color=\"{s.FillBottom}\"/></linearGradient>\n");
            fill = "url(#tile)";
        }
        b.Append(CultureInfo.InvariantCulture, $"  <rect x=\"{s.X}\" y=\"{s.Y}\" width=\"{s.W}\" height=\"{s.H}\" rx=\"{s.R}\" fill=\"{fill}\"/>\n");
    }
    return b.Append("</svg>\n").ToString();
}

// 256 px as PNG, the rest as 32-bit bitmaps, which every reader of .ico files understands.
static byte[] Ico(int[] sizes)
{
    var images = sizes.Select(s => s >= 256 ? Png(s) : Dib(s)).ToList();
    using var stream = new MemoryStream();
    using var w = new BinaryWriter(stream);
    w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)sizes.Length);
    var offset = 6 + 16 * sizes.Length;
    for (var i = 0; i < sizes.Length; i++)
    {
        w.Write((byte)sizes[i]); w.Write((byte)sizes[i]); // 256 is stored as 0
        w.Write((ushort)0); w.Write((ushort)1); w.Write((ushort)32);
        w.Write(images[i].Length); w.Write(offset);
        offset += images[i].Length;
    }
    foreach (var image in images) w.Write(image);
    w.Flush();
    return stream.ToArray();
}

static byte[] Dib(int size)
{
    using var bitmap = Draw(size);
    using var stream = new MemoryStream();
    using var w = new BinaryWriter(stream);
    var maskStride = (size + 31) / 32 * 4;
    w.Write(40); w.Write(size); w.Write(size * 2); // height counts the mask too
    w.Write((ushort)1); w.Write((ushort)32); w.Write(0); w.Write(size * size * 4 + maskStride * size);
    w.Write(0); w.Write(0); w.Write(0); w.Write(0);
    var mask = new byte[maskStride * size];
    for (var row = 0; row < size; row++)
        for (var x = 0; x < size; x++)
        {
            var c = bitmap.GetPixel(x, size - 1 - row); // bottom-up, straight alpha
            w.Write(c.Blue); w.Write(c.Green); w.Write(c.Red); w.Write(c.Alpha);
            if (c.Alpha == 0) mask[row * maskStride + x / 8] |= (byte)(0x80 >> (x % 8));
        }
    w.Write(mask);
    w.Flush();
    return stream.ToArray();
}

// Each entry is a PNG. The 1x 16 and 32 pt entries need another encoding; macOS scales the 2x ones down instead.
static byte[] Icns()
{
    (string Type, int Pixels, int Points)[] entries =
        [("ic11", 32, 16), ("ic12", 64, 32), ("ic07", 128, 128), ("ic13", 256, 128), ("ic08", 256, 256), ("ic14", 512, 256), ("ic09", 512, 512), ("ic10", 1024, 512)];
    using var stream = new MemoryStream();
    void Chunk(string type, int length)
    {
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, length);
        stream.Write(Encoding.ASCII.GetBytes(type));
        stream.Write(size);
    }
    var images = entries.Select(e => Png(e.Pixels, 824f / 1024, e.Points)).ToList(); // 824 of 1024: Apple's icon grid
    Chunk("icns", 8 + images.Sum(i => 8 + i.Length));
    for (var i = 0; i < images.Count; i++) { Chunk(entries[i].Type, 8 + images[i].Length); stream.Write(images[i]); }
    return stream.ToArray();
}

/// <summary>A rounded rectangle; a circle is one with R = W / 2. FillBottom makes the fill a vertical gradient.</summary>
internal sealed record Shape(float X, float Y, float W, float H, float R, string Fill, string? FillBottom = null);
