using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace ScreenRecorder.Core.Overlay;

/// <summary>PNG row filter applied to every scanline.</summary>
public enum PngFilter : byte
{
    None = 0,
    /// <summary>Difference to the pixel on the left: cheap and very effective for screen content.</summary>
    Sub = 1,
    /// <summary>Difference to the pixel above.</summary>
    Up = 2,
}

/// <summary>Minimal 8-bit RGB/RGBA PNG encoder (overlay previews, PNG-in-MOV frames).</summary>
public static class PngWriter
{
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        uint c = (uint)n;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static readonly byte[] Signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static void WriteBgra(string path, int width, int height, ReadOnlySpan<byte> bgra)
    {
        using var fs = File.Create(path);
        fs.Write(EncodeBgra(width, height, bgra, alpha: true, CompressionLevel.Optimal, PngFilter.None));
    }

    /// <summary>
    /// Encodes tightly packed BGRA as a PNG. With <paramref name="alpha"/> the image is RGBA (colour type 6,
    /// straight alpha); without it the alpha channel is dropped (RGB, colour type 2).
    /// </summary>
    public static byte[] EncodeBgra(int width, int height, ReadOnlySpan<byte> bgra, bool alpha,
        CompressionLevel level = CompressionLevel.Optimal, PngFilter filter = PngFilter.None)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (bgra.Length < width * height * 4) throw new ArgumentException("Source too small.", nameof(bgra));
        int bpp = alpha ? 4 : 3;
        int rowBytes = width * bpp;

        using var output = new MemoryStream(width * height / 8 + 1024);
        output.Write(Signature);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8;                    // bit depth
        ihdr[9] = (byte)(alpha ? 6 : 2); // colour type
        Chunk(output, "IHDR", ihdr);

        using var idat = new MemoryStream(width * height / 8 + 1024);
        using (var z = new ZLibStream(idat, level, leaveOpen: true))
        {
            var cur = new byte[rowBytes];
            var prev = new byte[rowBytes];
            var line = new byte[rowBytes + 1];
            line[0] = (byte)filter;
            for (int y = 0; y < height; y++)
            {
                var src = bgra.Slice(y * width * 4, width * 4);
                if (alpha)
                {
                    for (int x = 0, s = 0; x < width; x++, s += 4)
                    {
                        cur[s] = src[s + 2]; cur[s + 1] = src[s + 1]; cur[s + 2] = src[s]; cur[s + 3] = src[s + 3];
                    }
                }
                else
                {
                    for (int x = 0, s = 0, d = 0; x < width; x++, s += 4, d += 3)
                    {
                        cur[d] = src[s + 2]; cur[d + 1] = src[s + 1]; cur[d + 2] = src[s];
                    }
                }
                switch (filter)
                {
                    case PngFilter.Sub:
                        for (int i = 0; i < bpp; i++) line[1 + i] = cur[i];
                        for (int i = bpp; i < rowBytes; i++) line[1 + i] = (byte)(cur[i] - cur[i - bpp]);
                        break;
                    case PngFilter.Up:
                        for (int i = 0; i < rowBytes; i++) line[1 + i] = (byte)(cur[i] - prev[i]);
                        break;
                    default:
                        cur.CopyTo(line, 1);
                        break;
                }
                z.Write(line);
                (cur, prev) = (prev, cur);
            }
        }
        Chunk(output, "IDAT", idat.GetBuffer().AsSpan(0, (int)idat.Length));
        Chunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void Chunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        var t = Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        uint crc = 0xFFFFFFFF;
        foreach (var b in t) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        BinaryPrimitives.WriteUInt32BigEndian(len, crc ^ 0xFFFFFFFF);
        s.Write(len);
    }
}
