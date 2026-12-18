using System.Buffers.Binary;

namespace ScreenRecorder.Core.Audio;

public enum OutputSampleFormat
{
    Float32,
    Pcm24,
    Pcm16,
}

public static class SampleFormats
{
    public static int BytesPerSample(OutputSampleFormat f) => f switch
    {
        OutputSampleFormat.Float32 => 4,
        OutputSampleFormat.Pcm24 => 3,
        OutputSampleFormat.Pcm16 => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(f)),
    };

    /// <summary>
    /// Converts interleaved device bytes to float samples in [-1, 1].
    /// Supports IEEE float 32/64 and integer PCM 8/16/24/32.
    /// </summary>
    public static int ToFloat(ReadOnlySpan<byte> src, int bitsPerSample, bool isFloat, Span<float> dst)
    {
        int bytes = bitsPerSample / 8;
        int count = src.Length / bytes;
        if (dst.Length < count) throw new ArgumentException("Destination too small.", nameof(dst));

        if (isFloat)
        {
            if (bitsPerSample == 32)
            {
                for (int i = 0; i < count; i++)
                    dst[i] = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(i * 4, 4));
            }
            else if (bitsPerSample == 64)
            {
                for (int i = 0; i < count; i++)
                    dst[i] = (float)BinaryPrimitives.ReadDoubleLittleEndian(src.Slice(i * 8, 8));
            }
            else throw new NotSupportedException($"Float with {bitsPerSample} bits.");
            return count;
        }

        switch (bitsPerSample)
        {
            case 8:
                for (int i = 0; i < count; i++) dst[i] = (src[i] - 128) / 128f;
                break;
            case 16:
                for (int i = 0; i < count; i++)
                    dst[i] = BinaryPrimitives.ReadInt16LittleEndian(src.Slice(i * 2, 2)) / 32768f;
                break;
            case 24:
                for (int i = 0; i < count; i++)
                {
                    int o = i * 3;
                    int v = src[o] | (src[o + 1] << 8) | ((sbyte)src[o + 2] << 16);
                    dst[i] = v / 8388608f;
                }
                break;
            case 32:
                for (int i = 0; i < count; i++)
                    dst[i] = BinaryPrimitives.ReadInt32LittleEndian(src.Slice(i * 4, 4)) / 2147483648f;
                break;
            default:
                throw new NotSupportedException($"PCM with {bitsPerSample} bits.");
        }
        return count;
    }

    /// <summary>Encodes float samples into the output sample format. Returns bytes written.</summary>
    public static int FromFloat(ReadOnlySpan<float> src, OutputSampleFormat format, Span<byte> dst)
    {
        int bps = BytesPerSample(format);
        if (dst.Length < src.Length * bps) throw new ArgumentException("Destination too small.", nameof(dst));
        switch (format)
        {
            case OutputSampleFormat.Float32:
                for (int i = 0; i < src.Length; i++)
                    BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(i * 4, 4), src[i]);
                break;
            case OutputSampleFormat.Pcm24:
                for (int i = 0; i < src.Length; i++)
                {
                    int v = (int)Math.Round(Math.Clamp(src[i], -1f, 1f) * 8388607f);
                    int o = i * 3;
                    dst[o] = (byte)v;
                    dst[o + 1] = (byte)(v >> 8);
                    dst[o + 2] = (byte)(v >> 16);
                }
                break;
            case OutputSampleFormat.Pcm16:
                for (int i = 0; i < src.Length; i++)
                {
                    short v = (short)Math.Round(Math.Clamp(src[i], -1f, 1f) * 32767f);
                    BinaryPrimitives.WriteInt16LittleEndian(dst.Slice(i * 2, 2), v);
                }
                break;
        }
        return src.Length * bps;
    }
}
