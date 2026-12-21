namespace ScreenRecorder.Core.Transcription;

/// <summary>A stretch of 16 kHz mono audio with speech in it. <paramref name="Start"/> is its first sample on the session timeline.</summary>
public sealed record SpeechChunk(long Start, float[] Samples)
{
    public double StartSeconds => (double)Start / SpeechResampler.OutputRate;
    public double EndSeconds => (double)(Start + Samples.Length) / SpeechResampler.OutputRate;
}

/// <summary>
/// Cuts a live 16 kHz stream into chunks for a speech model, at pauses. Silence is dropped: it costs as much to
/// transcribe as speech, and models invent words in it.
/// </summary>
public sealed class SpeechSegmenter(Action<SpeechChunk> emit)
{
    private const int Rate = SpeechResampler.OutputRate;
    private const int Frame = Rate / 50;              // 20 ms
    private const int PreRoll = Rate * 3 / 10;        // kept before the first voiced frame
    private const int Hangover = Rate * 4 / 10;       // kept after the last one
    private const int ShortPause = Rate / 2;          // ends a chunk of at least PreferredLength
    private const int LongPause = Rate * 3 / 2;       // ends any chunk
    private const int PreferredLength = Rate * 8;     // a chunk costs the same however short, so short ones waste time
    private const int MaxLength = Rate * 25;          // models take 30 s at most
    private const int MinVoicedFrames = 8;            // less is a click or a cough
    private const float MinThreshold = 0.0018f, MaxThreshold = 0.02f; // -55 and -34 dBFS

    private readonly List<float> _chunk = [];
    private readonly Queue<float> _recentLevels = new(); // 20 ms levels of the last 5 s
    private readonly List<float> _levels = [];           // of the frames of _chunk
    private long _chunkStart;
    private int _filled, _voiced, _lastVoicedEnd;
    private readonly float[] _frame = new float[Frame];

    /// <summary>Samples taken in so far.</summary>
    public long Position { get; private set; }

    public void Push(ReadOnlySpan<float> samples)
    {
        while (samples.Length > 0)
        {
            int n = Math.Min(Frame - _filled, samples.Length);
            samples[..n].CopyTo(_frame.AsSpan(_filled));
            samples = samples[n..];
            _filled += n;
            Position += n;
            if (_filled < Frame) return;
            _filled = 0;
            OnFrame();
        }
    }

    /// <summary>Exact silence, without looking at each sample.</summary>
    public void PushSilence(long samples)
    {
        int real = (int)Math.Min(samples, LongPause + Frame * 2);
        Push(new float[real]);
        samples -= real;
        if (samples <= 0) return;
        // Whatever was being said has been emitted by now.
        Reset(Position + samples - _filled);
        Position += samples;
    }

    /// <summary>Emits what's left at the end of the stream.</summary>
    public void Complete()
    {
        if (_filled > 0)
        {
            Array.Clear(_frame, _filled, Frame - _filled);
            Position += Frame - _filled;
            _filled = 0;
            OnFrame();
        }
        Emit(_lastVoicedEnd + Hangover);
    }

    private void OnFrame()
    {
        float energy = 0;
        foreach (var s in _frame) energy += s * s;
        float level = MathF.Sqrt(energy / Frame);

        // Speech has gaps, so the quietest recent moment is the background noise.
        _recentLevels.Enqueue(level);
        if (_recentLevels.Count > 250) _recentLevels.Dequeue();
        bool voiced = level > Math.Clamp(_recentLevels.Min() * 3, MinThreshold, MaxThreshold);

        _chunk.AddRange(_frame);
        _levels.Add(level);
        if (voiced)
        {
            _voiced++;
            _lastVoicedEnd = _chunk.Count;
        }
        if (_voiced == 0)
        {
            int extra = _chunk.Count - PreRoll;
            if (extra >= Frame) Discard(extra / Frame * Frame);
            return;
        }
        int pause = _chunk.Count - _lastVoicedEnd;
        if (pause >= LongPause || (pause >= ShortPause && _chunk.Count >= PreferredLength)) Emit(_lastVoicedEnd + Hangover);
        else if (_chunk.Count >= MaxLength) SplitAtQuietestPoint();
    }

    /// <summary>Someone talks without a pause: cut in the last 5 s where it's quietest, and keep the rest.</summary>
    private void SplitAtQuietestPoint()
    {
        int best = _levels.Count - 1;
        for (int i = _levels.Count - 250; i < _levels.Count; i++)
            if (_levels[i] < _levels[best]) best = i;
        int cut = best * Frame + Frame / 2;
        var rest = _chunk.GetRange(cut, _chunk.Count - cut);
        long restStart = _chunkStart + cut;
        emit(new SpeechChunk(_chunkStart, [.. _chunk.GetRange(0, cut)]));
        // Realign the rest to whole frames.
        int partial = Frame - rest.Count % Frame;
        if (partial < Frame)
        {
            rest.RemoveRange(0, Frame - partial);
            restStart += Frame - partial;
        }
        var levels = _levels.GetRange(_levels.Count - rest.Count / Frame, rest.Count / Frame);
        Reset(restStart);
        _chunk.AddRange(rest);
        _levels.AddRange(levels);
        _voiced = levels.Count;
        _lastVoicedEnd = _chunk.Count;
    }

    private void Emit(int length)
    {
        length = Math.Min(length, _chunk.Count);
        if (_voiced >= MinVoicedFrames) emit(new SpeechChunk(_chunkStart, [.. _chunk.GetRange(0, length)]));
        Reset(_chunkStart + _chunk.Count);
    }

    private void Discard(int samples)
    {
        _chunk.RemoveRange(0, samples);
        _levels.RemoveRange(0, samples / Frame);
        _chunkStart += samples;
    }

    private void Reset(long start)
    {
        _chunk.Clear();
        _levels.Clear();
        (_voiced, _lastVoicedEnd, _chunkStart) = (0, 0, start);
    }
}
