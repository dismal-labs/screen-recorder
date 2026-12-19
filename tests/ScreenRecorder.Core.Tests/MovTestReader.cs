using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace ScreenRecorder.Core.Tests;

/// <summary>Independent, test-only QuickTime box parser (does not share code with the writer).</summary>
internal sealed class MovBox
{
    public string Type = "";
    public long Offset;
    public long Size;
    public int HeaderSize;
    public byte[] Payload = [];
    public List<MovBox> Children = [];

    public MovBox? Child(string type) => Children.FirstOrDefault(c => c.Type == type);
    public MovBox Get(string path)
    {
        var box = this;
        foreach (var part in path.Split('/'))
            box = box.Child(part) ?? throw new Xunit.Sdk.XunitException($"box '{part}' not found under '{box.Type}' (path {path}); children: {string.Join(",", box.Children.Select(c => c.Type))}");
        return box;
    }

    public uint U32(int at) => BinaryPrimitives.ReadUInt32BigEndian(Payload.AsSpan(at));
    public ulong U64(int at) => BinaryPrimitives.ReadUInt64BigEndian(Payload.AsSpan(at));
    public ushort U16(int at) => BinaryPrimitives.ReadUInt16BigEndian(Payload.AsSpan(at));
    public string FourCC(int at) => Encoding.ASCII.GetString(Payload, at, 4);
}

internal sealed class MovFile
{
    private static readonly HashSet<string> Containers = ["moov", "trak", "edts", "mdia", "minf", "dinf", "stbl", "gmhd", "udta", "tref"];

    public List<MovBox> Top = [];
    public string Path = "";

    public MovBox Get(string path)
    {
        var first = path.Split('/')[0];
        var top = Top.FirstOrDefault(b => b.Type == first) ?? throw new Xunit.Sdk.XunitException($"top-level '{first}' missing");
        return path.Contains('/') ? top.Get(path[(first.Length + 1)..]) : top;
    }

    public List<MovBox> Traks => Get("moov").Children.Where(c => c.Type == "trak").ToList();

    public MovBox TrakWithHandler(string subtype) =>
        Traks.First(t => t.Get("mdia/hdlr").FourCC(8) == subtype);

    public static MovFile Read(string path)
    {
        using var fs = File.OpenRead(path);
        var f = new MovFile { Path = path };
        f.Top = ReadBoxes(fs, 0, fs.Length, null);
        return f;
    }

    private static List<MovBox> ReadBoxes(Stream s, long start, long end, string? parent)
    {
        var list = new List<MovBox>();
        long pos = start;
        var hdr = new byte[16];
        while (pos + 8 <= end)
        {
            s.Position = pos;
            s.ReadExactly(hdr, 0, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(hdr);
            var type = Encoding.Latin1.GetString(hdr, 4, 4);
            int headerSize = 8;
            if (size == 1)
            {
                s.ReadExactly(hdr, 8, 8);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(hdr.AsSpan(8));
                headerSize = 16;
            }
            else if (size == 0) size = end - pos;
            if (size < headerSize || pos + size > end) throw new Xunit.Sdk.XunitException($"bad box size {size} for '{type}' at {pos} (end {end})");
            var box = new MovBox { Type = type, Offset = pos, Size = size, HeaderSize = headerSize };
            bool container = Containers.Contains(type) || (type == "tmcd" && parent == "gmhd");
            if (container)
                box.Children = ReadBoxes(s, pos + headerSize, pos + size, type);
            else if (type != "mdat")
            {
                box.Payload = new byte[size - headerSize];
                s.ReadExactly(box.Payload);
            }
            list.Add(box);
            pos += size;
        }
        if (pos != end) throw new Xunit.Sdk.XunitException($"boxes under '{parent}' don't add up ({pos} != {end})");
        return list;
    }

    public byte[] ReadAt(long offset, int count)
    {
        using var fs = File.OpenRead(Path);
        fs.Position = offset;
        var b = new byte[count];
        fs.ReadExactly(b);
        return b;
    }

    /// <summary>Sample sizes and absolute offsets of a track, resolved through stsc/stco/co64/stsz.</summary>
    public static List<(long Offset, int Size)> Samples(MovBox trak)
    {
        var stbl = trak.Get("mdia/minf/stbl");
        var stsz = stbl.Get("stsz");
        uint constSize = stsz.U32(4), count = stsz.U32(8);
        var sizes = new List<int>();
        for (int i = 0; i < count; i++) sizes.Add((int)(constSize != 0 ? constSize : stsz.U32(12 + i * 4)));

        var offsets = new List<long>();
        if (stbl.Child("co64") is { } co64)
            for (int i = 0; i < co64.U32(4); i++) offsets.Add((long)co64.U64(8 + i * 8));
        else
        {
            var stco = stbl.Get("stco");
            for (int i = 0; i < stco.U32(4); i++) offsets.Add(stco.U32(8 + i * 4));
        }

        var stsc = stbl.Get("stsc");
        var runs = new List<(int First, int Per)>();
        for (int i = 0; i < stsc.U32(4); i++) runs.Add(((int)stsc.U32(8 + i * 12), (int)stsc.U32(12 + i * 12)));

        var result = new List<(long, int)>();
        int sample = 0;
        for (int chunk = 1; chunk <= offsets.Count; chunk++)
        {
            int per = runs.Last(r => r.First <= chunk).Per;
            long off = offsets[chunk - 1];
            for (int k = 0; k < per && sample < sizes.Count; k++, sample++)
            {
                result.Add((off, sizes[sample]));
                off += sizes[sample];
            }
        }
        Xunit.Assert.Equal(sizes.Count, result.Count);
        return result;
    }
}

/// <summary>Test-only PNG decoder for 8-bit RGB/RGBA with filters 0–4; returns BGRA.</summary>
internal static class PngTestDecoder
{
    public static (int W, int H, int ColorType, byte[] Bgra) Decode(byte[] png)
    {
        Xunit.Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], png[..8]);
        int pos = 8, w = 0, h = 0, ct = 0;
        using var idat = new MemoryStream();
        while (pos < png.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            var type = Encoding.ASCII.GetString(png, pos + 4, 4);
            var data = png.AsSpan(pos + 8, len);
            uint crc = Crc(png.AsSpan(pos + 4, len + 4));
            Xunit.Assert.Equal(crc, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos + 8 + len)));
            if (type == "IHDR") { w = BinaryPrimitives.ReadInt32BigEndian(data); h = BinaryPrimitives.ReadInt32BigEndian(data[4..]); Xunit.Assert.Equal(8, data[8]); ct = data[9]; }
            else if (type == "IDAT") idat.Write(data);
            else if (type == "IEND") break;
            pos += 12 + len;
        }
        int bpp = ct == 6 ? 4 : 3;
        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        var raw = new MemoryStream();
        z.CopyTo(raw);
        var r = raw.ToArray();
        int stride = w * bpp;
        Xunit.Assert.Equal(h * (stride + 1), r.Length);
        var prev = new byte[stride];
        var cur = new byte[stride];
        var outp = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int f = r[y * (stride + 1)];
            for (int i = 0; i < stride; i++)
            {
                int x = r[y * (stride + 1) + 1 + i];
                int a = i >= bpp ? cur[i - bpp] : 0, b = prev[i], c = i >= bpp ? prev[i - bpp] : 0;
                cur[i] = (byte)(f switch
                {
                    0 => x,
                    1 => x + a,
                    2 => x + b,
                    3 => x + (a + b) / 2,
                    4 => x + Paeth(a, b, c),
                    _ => throw new Xunit.Sdk.XunitException("bad filter " + f),
                });
            }
            for (int px = 0; px < w; px++)
            {
                int o = (y * w + px) * 4;
                outp[o] = cur[px * bpp + 2]; outp[o + 1] = cur[px * bpp + 1]; outp[o + 2] = cur[px * bpp];
                outp[o + 3] = bpp == 4 ? cur[px * bpp + 3] : (byte)255;
            }
            (prev, cur) = (cur, prev);
        }
        return (w, h, ct, outp);
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var d in data)
        {
            crc ^= d;
            for (int k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return crc ^ 0xFFFFFFFF;
    }
}

/// <summary>MSB-first bit writer used to build synthetic SPS NAL units in tests.</summary>
internal sealed class TestBitWriter
{
    private readonly List<byte> _bytes = [];
    private int _bit;

    public TestBitWriter Bits(ulong value, int count)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            if (_bit == 0) _bytes.Add(0);
            if (((value >> i) & 1) != 0) _bytes[^1] |= (byte)(0x80 >> _bit);
            _bit = (_bit + 1) & 7;
        }
        return this;
    }

    public TestBitWriter Ue(uint v)
    {
        ulong x = (ulong)v + 1;
        int len = 64 - System.Numerics.BitOperations.LeadingZeroCount(x);
        Bits(0, len - 1);
        return Bits(x, len);
    }

    /// <summary>rbsp_trailing_bits and the byte array.</summary>
    public byte[] Finish()
    {
        Bits(1, 1);
        while (_bit != 0) Bits(0, 1);
        return _bytes.ToArray();
    }
}
