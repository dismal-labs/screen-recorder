using System.Buffers.Binary;

namespace ScreenRecorder.Core.Video;

/// <summary>Annex-B byte-stream helpers for H.264 / HEVC.</summary>
public static class NalUnits
{
    /// <summary>
    /// Splits an Annex-B buffer (00 00 01 / 00 00 00 01 start codes) into NAL unit ranges, without start codes
    /// and without trailing zero bytes. Data before the first start code is ignored.
    /// </summary>
    public static List<Range> SplitAnnexB(ReadOnlySpan<byte> data)
    {
        var result = new List<Range>();
        int start = -1;
        int i = 0;
        while (i + 2 < data.Length)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                if (start >= 0) Add(result, data, start, i);
                i += 3;
                start = i;
                continue;
            }
            // Skip quickly: if data[i+2] > 1, no start code can begin at i, i+1 or i+2.
            i += data[i + 2] > 1 ? 3 : 1;
        }
        if (start >= 0) Add(result, data, start, data.Length);
        return result;

        static void Add(List<Range> list, ReadOnlySpan<byte> d, int s, int e)
        {
            while (e > s && d[e - 1] == 0) e--;
            if (e > s) list.Add(new Range(s, e));
        }
    }

    /// <summary>True when the buffer starts with an Annex-B start code.</summary>
    public static bool IsAnnexB(ReadOnlySpan<byte> data) =>
        (data.Length >= 3 && data[0] == 0 && data[1] == 0 && data[2] == 1) ||
        (data.Length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 1);

    /// <summary>Converts NAL units to the MP4/MOV sample format: each prefixed by its 4-byte big-endian length.</summary>
    public static byte[] ToLengthPrefixed(ReadOnlySpan<byte> data, IEnumerable<Range> nals)
    {
        var list = nals as IReadOnlyCollection<Range> ?? nals.ToList();
        int total = 0;
        foreach (var r in list) total += 4 + r.GetOffsetAndLength(data.Length).Length;
        var output = new byte[total];
        int pos = 0;
        foreach (var r in list)
        {
            var nal = data[r];
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(pos), (uint)nal.Length);
            nal.CopyTo(output.AsSpan(pos + 4));
            pos += 4 + nal.Length;
        }
        return output;
    }

    /// <summary>Removes emulation-prevention bytes (00 00 03 → 00 00) to get the RBSP.</summary>
    public static byte[] ToRbsp(ReadOnlySpan<byte> nal)
    {
        var output = new byte[nal.Length];
        int n = 0, zeros = 0;
        foreach (var b in nal)
        {
            if (zeros >= 2 && b == 3) { zeros = 0; continue; }
            output[n++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return output[..n];
    }

    /// <summary>Inserts emulation-prevention bytes into an RBSP (inverse of <see cref="ToRbsp"/>).</summary>
    public static byte[] FromRbsp(ReadOnlySpan<byte> rbsp)
    {
        var output = new List<byte>(rbsp.Length + 8);
        int zeros = 0;
        foreach (var b in rbsp)
        {
            if (zeros >= 2 && b <= 3) { output.Add(3); zeros = 0; }
            output.Add(b);
            zeros = b == 0 ? zeros + 1 : 0;
        }
        return output.ToArray();
    }

    public static int H264Type(byte header) => header & 0x1F;
    public static int HevcType(byte header0) => (header0 >> 1) & 0x3F;

    public const int H264Idr = 5, H264Sei = 6, H264Sps = 7, H264Pps = 8, H264Aud = 9, H264Filler = 12;
    public const int HevcVps = 32, HevcSps = 33, HevcPps = 34, HevcAud = 35, HevcFiller = 38;

    /// <summary>HEVC IRAP pictures (BLA/IDR/CRA, types 16–21) are random-access points.</summary>
    public static bool IsHevcIrap(int type) => type is >= 16 and <= 21;
}

/// <summary>MSB-first bit reader with Exp-Golomb support, over an RBSP.</summary>
public sealed class BitReader(byte[] data, int bytePosition = 0)
{
    private long _bit = bytePosition * 8L;

    public long BitsLeft => data.Length * 8L - _bit;

    public int ReadBit()
    {
        if (_bit >= data.Length * 8L) throw new InvalidDataException("Unexpected end of bitstream.");
        int v = (data[_bit >> 3] >> (7 - (int)(_bit & 7))) & 1;
        _bit++;
        return v;
    }

    public ulong ReadBits(int count)
    {
        ulong v = 0;
        for (int i = 0; i < count; i++) v = (v << 1) | (uint)ReadBit();
        return v;
    }

    public void Skip(int count) => _bit += count;

    /// <summary>Unsigned Exp-Golomb ue(v).</summary>
    public uint ReadUe()
    {
        int zeros = 0;
        while (ReadBit() == 0)
        {
            if (++zeros > 31) throw new InvalidDataException("Invalid Exp-Golomb code.");
        }
        return (uint)((1UL << zeros) - 1 + ReadBits(zeros));
    }

    /// <summary>Signed Exp-Golomb se(v).</summary>
    public int ReadSe()
    {
        uint k = ReadUe();
        return (k & 1) != 0 ? (int)((k + 1) / 2) : -(int)(k / 2);
    }
}
