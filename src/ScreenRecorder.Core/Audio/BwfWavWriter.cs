using System.Buffers.Binary;
using System.Security;
using System.Text;

namespace ScreenRecorder.Core.Audio;

public sealed class BwfMetadata
{
    public string Description { get; set; } = "";
    public string Originator { get; set; } = "ScreenRecorder";
    public string OriginatorReference { get; set; } = "";
    /// <summary>Local date/time the recording started.</summary>
    public DateTime OriginationLocal { get; set; } = DateTime.Now;
    /// <summary>Sample frames since midnight (or since timecode zero) of the first sample: the BWF timecode.</summary>
    public long TimeReferenceSamples { get; set; }
    public string CodingHistory { get; set; } = "";

    // iXML (read by Resolve, Premiere, Avid, Pro Tools, Wavelab...)
    public string Project { get; set; } = "";
    public string Scene { get; set; } = "";
    public string Take { get; set; } = "1";
    public string TrackName { get; set; } = "";
    /// <summary>Timecode rate as a rational, e.g. "60/1" or "30000/1001".</summary>
    public string TimecodeRate { get; set; } = "25/1";
    public bool TimecodeDropFrame { get; set; }
    public string Note { get; set; } = "";
}

/// <summary>
/// Streaming Broadcast-WAV writer (EBU Tech 3285) with bext timecode reference and an iXML chunk.
/// Reserves a JUNK chunk so the file is upgraded in place to RF64 (EBU Tech 3306) if it exceeds 4 GiB.
/// </summary>
public sealed class BwfWavWriter : IAudioSink, IDisposable
{
    private const int Ds64BodySize = 28;
    private const ushort FormatPcm = 1;
    private const ushort FormatFloat = 3;
    private const ushort FormatExtensible = 0xFFFE;

    private readonly Stream _stream;
    private readonly int _channels;
    private readonly OutputSampleFormat _format;
    private readonly int _blockAlign;
    private readonly long _junkOffset;
    private readonly long _factSamplesOffset = -1;
    private readonly long _dataSizeOffset;
    private readonly long _dataStart;
    private byte[] _buffer = new byte[64 * 1024];
    private long _framesWritten;
    private bool _disposed;

    public int SampleRate { get; }
    public int Channels => _channels;
    public OutputSampleFormat Format => _format;
    public long FramesWritten => _framesWritten;

    public BwfWavWriter(string path, int sampleRate, int channels, OutputSampleFormat format, BwfMetadata meta)
        : this(new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 20), sampleRate, channels, format, meta)
    {
    }

    public BwfWavWriter(Stream stream, int sampleRate, int channels, OutputSampleFormat format, BwfMetadata meta)
    {
        if (!stream.CanSeek) throw new ArgumentException("Stream must be seekable.", nameof(stream));
        _stream = stream;
        SampleRate = sampleRate;
        _channels = channels;
        _format = format;
        int bytesPerSample = SampleFormats.BytesPerSample(format);
        _blockAlign = bytesPerSample * channels;

        var w = new BinaryWriter(_stream, Encoding.ASCII, leaveOpen: true);
        w.Write("RIFF"u8);
        w.Write(0u); // patched
        w.Write("WAVE"u8);

        _junkOffset = _stream.Position;
        w.Write("JUNK"u8);
        w.Write((uint)Ds64BodySize);
        w.Write(new byte[Ds64BodySize]);

        WriteChunk(w, "bext", BuildBext(meta));
        WriteChunk(w, "iXML", Encoding.UTF8.GetBytes(BuildIxml(meta, sampleRate, channels, format)));

        // fmt
        bool isFloat = format == OutputSampleFormat.Float32;
        bool extensible = channels > 2;
        using (var fmt = new MemoryStream())
        using (var fw = new BinaryWriter(fmt))
        {
            fw.Write(extensible ? FormatExtensible : isFloat ? FormatFloat : FormatPcm);
            fw.Write((ushort)channels);
            fw.Write((uint)sampleRate);
            fw.Write((uint)(sampleRate * _blockAlign));
            fw.Write((ushort)_blockAlign);
            fw.Write((ushort)(bytesPerSample * 8));
            if (extensible)
            {
                fw.Write((ushort)22);
                fw.Write((ushort)(bytesPerSample * 8)); // valid bits
                fw.Write(0u); // channel mask: unspecified
                // KSDATAFORMAT_SUBTYPE_PCM / _IEEE_FLOAT: {0000000X-0000-0010-8000-00aa00389b71}
                fw.Write(isFloat ? FormatFloat : FormatPcm);
                fw.Write(new byte[] { 0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 });
            }
            else if (isFloat)
            {
                fw.Write((ushort)0);
            }
            WriteChunk(w, "fmt ", fmt.ToArray());
        }

        if (isFloat)
        {
            w.Write("fact"u8);
            w.Write(4u);
            _factSamplesOffset = _stream.Position;
            w.Write(0u);
        }

        w.Write("data"u8);
        _dataSizeOffset = _stream.Position;
        w.Write(0u);
        w.Flush();
        _dataStart = _stream.Position;
    }

    public void Write(ReadOnlySpan<float> interleaved)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int frames = interleaved.Length / _channels;
        int needed = frames * _blockAlign;
        if (_buffer.Length < needed) _buffer = new byte[needed];
        SampleFormats.FromFloat(interleaved[..(frames * _channels)], _format, _buffer);
        _stream.Write(_buffer, 0, needed);
        _framesWritten += frames;
    }

    public void WriteSilence(long frames)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (frames <= 0) return;
        Array.Clear(_buffer);
        long remaining = frames * _blockAlign;
        while (remaining > 0)
        {
            int n = (int)Math.Min(remaining, _buffer.Length);
            _stream.Write(_buffer, 0, n);
            remaining -= n;
        }
        _framesWritten += frames;
    }

    public void TruncateTo(long frames)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (frames < 0 || frames >= _framesWritten) return;
        _framesWritten = frames;
        _stream.SetLength(_dataStart + frames * _blockAlign);
        _stream.Position = _stream.Length;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        long dataSize = _framesWritten * (long)_blockAlign;
        _stream.Position = _dataStart + dataSize;
        if ((dataSize & 1) == 1) _stream.WriteByte(0); // pad byte
        _stream.SetLength(_stream.Position);
        long riffSize = _stream.Length - 8;

        var w = new BinaryWriter(_stream, Encoding.ASCII, leaveOpen: true);
        if (riffSize > uint.MaxValue)
        {
            _stream.Position = 0;
            w.Write("RF64"u8);
            w.Write(uint.MaxValue);
            _stream.Position = _junkOffset;
            w.Write("ds64"u8);
            w.Write((uint)Ds64BodySize);
            w.Write((ulong)riffSize);
            w.Write((ulong)dataSize);
            w.Write((ulong)_framesWritten);
            w.Write(0u); // table length
            _stream.Position = _dataSizeOffset;
            w.Write(uint.MaxValue);
            if (_factSamplesOffset >= 0) { _stream.Position = _factSamplesOffset; w.Write(uint.MaxValue); }
        }
        else
        {
            _stream.Position = 4;
            w.Write((uint)riffSize);
            _stream.Position = _dataSizeOffset;
            w.Write((uint)dataSize);
            if (_factSamplesOffset >= 0) { _stream.Position = _factSamplesOffset; w.Write((uint)_framesWritten); }
        }
        w.Flush();
        _stream.Dispose();
    }

    private static void WriteChunk(BinaryWriter w, string id, byte[] body)
    {
        w.Write(Encoding.ASCII.GetBytes(id));
        w.Write((uint)body.Length);
        w.Write(body);
        if ((body.Length & 1) == 1) w.Write((byte)0);
    }

    internal static byte[] BuildBext(BwfMetadata m)
    {
        var history = Encoding.ASCII.GetBytes(m.CodingHistory ?? "");
        var b = new byte[602 + history.Length];
        var s = b.AsSpan();
        PutAscii(s[..256], m.Description);
        PutAscii(s.Slice(256, 32), m.Originator);
        PutAscii(s.Slice(288, 32), m.OriginatorReference);
        PutAscii(s.Slice(320, 10), m.OriginationLocal.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        PutAscii(s.Slice(330, 8), m.OriginationLocal.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(338, 4), (uint)(m.TimeReferenceSamples & 0xFFFFFFFF));
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(342, 4), (uint)((ulong)m.TimeReferenceSamples >> 32));
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(346, 2), 1); // version 1, UMID left zero
        history.CopyTo(s[602..]);
        return b;
    }

    internal static string BuildIxml(BwfMetadata m, int sampleRate, int channels, OutputSampleFormat format)
    {
        static string X(string? v) => SecurityElement.Escape(v ?? "");
        var tsLow = (uint)(m.TimeReferenceSamples & 0xFFFFFFFF);
        var tsHigh = (uint)((ulong)m.TimeReferenceSamples >> 32);
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<BWFXML>\n");
        sb.Append("  <IXML_VERSION>2.10</IXML_VERSION>\n");
        sb.Append($"  <PROJECT>{X(m.Project)}</PROJECT>\n");
        sb.Append($"  <SCENE>{X(m.Scene)}</SCENE>\n");
        sb.Append($"  <TAKE>{X(m.Take)}</TAKE>\n");
        sb.Append($"  <NOTE>{X(m.Note)}</NOTE>\n");
        sb.Append("  <SPEED>\n");
        sb.Append($"    <TIMECODE_RATE>{X(m.TimecodeRate)}</TIMECODE_RATE>\n");
        sb.Append($"    <TIMECODE_FLAG>{(m.TimecodeDropFrame ? "DF" : "NDF")}</TIMECODE_FLAG>\n");
        sb.Append($"    <FILE_SAMPLE_RATE>{sampleRate}</FILE_SAMPLE_RATE>\n");
        sb.Append($"    <AUDIO_BIT_DEPTH>{SampleFormats.BytesPerSample(format) * 8}</AUDIO_BIT_DEPTH>\n");
        sb.Append($"    <TIMESTAMP_SAMPLE_RATE>{sampleRate}</TIMESTAMP_SAMPLE_RATE>\n");
        sb.Append($"    <TIMESTAMP_SAMPLES_SINCE_MIDNIGHT_HI>{tsHigh}</TIMESTAMP_SAMPLES_SINCE_MIDNIGHT_HI>\n");
        sb.Append($"    <TIMESTAMP_SAMPLES_SINCE_MIDNIGHT_LO>{tsLow}</TIMESTAMP_SAMPLES_SINCE_MIDNIGHT_LO>\n");
        sb.Append("  </SPEED>\n");
        sb.Append("  <TRACK_LIST>\n");
        sb.Append($"    <TRACK_COUNT>{channels}</TRACK_COUNT>\n");
        for (int c = 1; c <= channels; c++)
        {
            sb.Append("    <TRACK>\n");
            sb.Append($"      <CHANNEL_INDEX>{c}</CHANNEL_INDEX>\n");
            sb.Append($"      <INTERLEAVE_INDEX>{c}</INTERLEAVE_INDEX>\n");
            sb.Append($"      <NAME>{X(channels == 1 ? m.TrackName : $"{m.TrackName} {c}")}</NAME>\n");
            sb.Append("    </TRACK>\n");
        }
        sb.Append("  </TRACK_LIST>\n</BWFXML>\n");
        return sb.ToString();
    }

    private static void PutAscii(Span<byte> field, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        var bytes = Encoding.ASCII.GetBytes(value);
        bytes.AsSpan(0, Math.Min(bytes.Length, field.Length)).CopyTo(field);
    }
}
