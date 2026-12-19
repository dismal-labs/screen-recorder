using System.Buffers.Binary;
using System.Text;

namespace ScreenRecorder.Core.Mov;

/// <summary>Big-endian writer for building QuickTime / ISO-BMFF boxes in memory.</summary>
internal sealed class BoxWriter
{
    private readonly MemoryStream _ms = new();
    private readonly Stack<long> _open = new();

    public long Length => _ms.Length;

    public BoxWriter U8(int v) { _ms.WriteByte((byte)v); return this; }

    public BoxWriter U16(int v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)v);
        _ms.Write(b);
        return this;
    }

    public BoxWriter U24(int v) => U8(v >> 16).U8(v >> 8).U8(v);

    public BoxWriter U32(uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        _ms.Write(b);
        return this;
    }

    public BoxWriter I32(int v) => U32(unchecked((uint)v));

    public BoxWriter U64(ulong v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(b, v);
        _ms.Write(b);
        return this;
    }

    public BoxWriter Bytes(ReadOnlySpan<byte> data) { _ms.Write(data); return this; }

    public BoxWriter Zeros(int count)
    {
        for (int i = 0; i < count; i++) _ms.WriteByte(0);
        return this;
    }

    public BoxWriter FourCC(string code)
    {
        if (code.Length != 4) throw new ArgumentException("FourCC must have 4 characters.", nameof(code));
        foreach (var c in code) _ms.WriteByte((byte)c);
        return this;
    }

    /// <summary>Version (8 bits) + flags (24 bits) of a full box.</summary>
    public BoxWriter FullBoxHeader(int version, int flags) => U8(version).U24(flags);

    /// <summary>QuickTime counted (Pascal) string.</summary>
    public BoxWriter Pascal(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        if (bytes.Length > 255) bytes = bytes[..255];
        U8(bytes.Length);
        return Bytes(bytes);
    }

    /// <summary>Fixed-size Pascal string field (e.g. the 32-byte compressor name).</summary>
    public BoxWriter PascalFixed(string s, int fieldSize)
    {
        var bytes = Encoding.ASCII.GetBytes(s);
        int n = Math.Min(bytes.Length, fieldSize - 1);
        U8(n);
        Bytes(bytes.AsSpan(0, n));
        return Zeros(fieldSize - 1 - n);
    }

    /// <summary>Starts a box; its 32-bit size is patched by <see cref="End"/>.</summary>
    public BoxWriter Begin(string type)
    {
        _open.Push(_ms.Position);
        U32(0);
        return FourCC(type);
    }

    public BoxWriter End()
    {
        var start = _open.Pop();
        var end = _ms.Position;
        var size = end - start;
        if (size > uint.MaxValue) throw new InvalidOperationException("Box larger than 4 GB.");
        _ms.Position = start;
        U32((uint)size);
        _ms.Position = end;
        return this;
    }

    public byte[] ToArray()
    {
        if (_open.Count != 0) throw new InvalidOperationException("Unclosed box.");
        return _ms.ToArray();
    }

    public void CopyTo(Stream s)
    {
        if (_open.Count != 0) throw new InvalidOperationException("Unclosed box.");
        _ms.Position = 0;
        _ms.CopyTo(s);
    }
}
