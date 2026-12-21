using System.Numerics;

namespace ScreenRecorder.Core.Transcription;

/// <summary>
/// Streaming conversion of interleaved audio to the 16 kHz mono that speech models take. Output sample k is the input
/// at exactly k/16000 s, so positions in the output are positions on the session timeline.
/// </summary>
public sealed class SpeechResampler
{
    public const int OutputRate = 16000;
    private const int ZeroCrossings = 12;

    private readonly int _channels, _half, _up, _down;
    private readonly float[][] _phases;
    private float[] _buffer;      // mono input; _buffer[0] is input frame _bufferStart
    private int _count;
    private long _bufferStart, _next;

    public SpeechResampler(int sampleRate, int channels)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        _channels = channels;
        int g = (int)BigInteger.GreatestCommonDivisor(sampleRate, OutputRate);
        (_up, _down) = (OutputRate / g, sampleRate / g);

        // Low-pass at 90% of the lower Nyquist frequency (relative to the input's).
        double cutoff = Math.Min(1.0, (double)OutputRate / sampleRate) * 0.9;
        _half = (int)Math.Ceiling(ZeroCrossings / cutoff);
        _phases = new float[_up][];
        for (int p = 0; p < _up; p++)
        {
            var taps = new double[_half * 2];
            for (int i = 0; i < taps.Length; i++)
            {
                double x = i - (_half - 1) - (double)p / _up;
                double window = 0.5 + 0.5 * Math.Cos(Math.PI * x / _half);
                double a = Math.PI * x * cutoff;
                taps[i] = (Math.Abs(a) < 1e-9 ? 1 : Math.Sin(a) / a) * window;
            }
            double sum = taps.Sum();
            _phases[p] = taps.Select(t => (float)(t / sum)).ToArray();
        }
        // Silence before the first frame, so output 0 can be centred on input 0.
        _buffer = new float[_half * 4];
        _count = _half;
        _bufferStart = -_half;
    }

    public long OutputCount => _next;

    public void Push(ReadOnlySpan<float> interleaved, List<float> output)
    {
        int frames = interleaved.Length / _channels;
        Reserve(frames);
        for (int f = 0; f < frames; f++)
        {
            float sum = 0;
            for (int c = 0; c < _channels; c++) sum += interleaved[f * _channels + c];
            _buffer[_count + f] = sum / _channels;
        }
        _count += frames;
        Produce(output);
    }

    /// <summary>
    /// Adds silent frames in constant time, however many: only the filter's tail is written to
    /// <paramref name="output"/>. Returns how many further (exactly silent) output samples were skipped.
    /// </summary>
    public long PushSilence(long frames, List<float> output)
    {
        int tail = (int)Math.Min(frames, _half * 4);
        Reserve(tail);
        Array.Clear(_buffer, _count, tail);
        _count += tail;
        Produce(output);
        frames -= tail;
        if (frames <= 0) return 0;

        // The filter now only sees zeros: continue at the new end with an all-zero history.
        long end = _bufferStart + _count + frames, before = _next;
        long last = end - _half - 1; // the newest input frame an output can be centred on
        _next = Math.Max(_next, FloorDiv(last * _up + _up - 1, _down) + 1);
        _count = Math.Min(_buffer.Length, _half * 2 + _down / _up + 2);
        Array.Clear(_buffer, 0, _count);
        _bufferStart = end - _count;
        return _next - before;
    }

    private static long FloorDiv(long a, long b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var sum = Vector<float>.Zero;
        int i = 0;
        for (; i <= a.Length - Vector<float>.Count; i += Vector<float>.Count) sum += new Vector<float>(a[i..]) * new Vector<float>(b[i..]);
        float total = Vector.Sum(sum);
        for (; i < a.Length; i++) total += a[i] * b[i];
        return total;
    }

    private void Reserve(int frames)
    {
        if (_count + frames > _buffer.Length) Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _count + frames));
    }

    private void Produce(List<float> output)
    {
        while (true)
        {
            long position = _next * _down;
            long center = position / _up;
            int first = (int)(center - (_half - 1) - _bufferStart);
            if (first + _half * 2 > _count) break;
            var taps = _phases[position % _up];
            output.Add(Dot(_buffer.AsSpan(first, taps.Length), taps));
            _next++;
        }
        int used = (int)Math.Clamp(_next * _down / _up - (_half - 1) - _bufferStart, 0, _count);
        if (used == 0) return;
        _buffer.AsSpan(used, _count - used).CopyTo(_buffer);
        _count -= used;
        _bufferStart += used;
    }
}
