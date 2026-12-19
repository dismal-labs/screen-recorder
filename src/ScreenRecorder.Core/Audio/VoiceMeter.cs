namespace ScreenRecorder.Core.Audio;

/// <summary>Collects the peak of one live audio source. Written by its capture thread, read by the preview.</summary>
public sealed class PeakTap
{
    private readonly object _lock = new();
    private float _peak;

    public void Push(ReadOnlySpan<float> samples)
    {
        float peak = 0;
        foreach (var s in samples) peak = Math.Max(peak, Math.Abs(s)); // Math.Max propagates NaN; see Take
        lock (_lock) _peak = Math.Max(_peak, peak);
    }

    /// <summary>Returns the highest absolute sample since the previous call and resets it.</summary>
    public float Take()
    {
        lock (_lock)
        {
            var p = _peak;
            _peak = 0;
            return float.IsFinite(p) ? p : 0;
        }
    }
}

/// <summary>
/// Display state of a voice meter: a level with fast attack and slow release, plus a scrolling history.
/// Levels are 0..1 on a dB scale (<see cref="FloorDb"/>..0 dBFS).
/// </summary>
public sealed class VoiceMeter
{
    public const double FloorDb = -50;
    /// <summary>History bins per second.</summary>
    public const int BinsPerSecond = 20;
    public const int HistoryLength = 128;
    /// <summary>Release speed: full scale to zero takes this long.</summary>
    private const double ReleaseSeconds = 0.6;

    private readonly float[] _history = new float[HistoryLength];
    private double _binTime;
    private float _binPeak;

    public float Level { get; private set; }
    /// <summary>Recent levels, oldest first.</summary>
    public ReadOnlySpan<float> History => _history;

    public static float ToLevel(float peak) =>
        peak <= 0 ? 0 : (float)Math.Clamp((20 * Math.Log10(peak) - FloorDb) / -FloorDb, 0, 1);

    /// <summary>Feeds the linear peak measured over the last <paramref name="seconds"/>.</summary>
    public void Advance(float peak, double seconds)
    {
        var level = ToLevel(peak);
        Level = Math.Max(level, Level - (float)(seconds / ReleaseSeconds));
        _binPeak = Math.Max(_binPeak, level);
        _binTime += seconds;
        const double bin = 1.0 / BinsPerSecond;
        if (_binTime < bin) return;
        // After a long stall the skipped bins repeat the newest level instead of catching up one per call.
        int bins = (int)Math.Min(_binTime / bin, HistoryLength);
        _binTime = _binTime % bin;
        Array.Copy(_history, bins, _history, 0, HistoryLength - bins);
        Array.Fill(_history, _binPeak, HistoryLength - bins, bins);
        _binPeak = 0;
    }
}
