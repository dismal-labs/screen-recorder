using System.Diagnostics;

namespace ScreenRecorder.Core.Timing;

/// <summary>Monotonic clock source. On Windows Stopwatch ticks are raw QueryPerformanceCounter values.</summary>
public interface IClock
{
    long Now { get; }
    long Frequency { get; }
}

public sealed class StopwatchClock : IClock
{
    public static readonly StopwatchClock Instance = new();
    public long Now => Stopwatch.GetTimestamp();
    public long Frequency => Stopwatch.Frequency;
}

/// <summary>
/// The single master clock every track is aligned to. <see cref="T0"/> is the instant that is
/// frame 0 / sample 0 of every track; <see cref="T0Utc"/> anchors it to wall-clock time.
/// </summary>
public sealed class SessionClock
{
    public IClock Clock { get; }
    public long T0 { get; private set; }
    public DateTime T0Utc { get; private set; }
    public long? StopTicks { get; private set; }
    public bool IsStarted { get; private set; }

    public SessionClock(IClock clock) => Clock = clock;

    public long Frequency => Clock.Frequency;

    public void SetOrigin(long t0Ticks, DateTime t0Utc)
    {
        T0 = t0Ticks;
        T0Utc = DateTime.SpecifyKind(t0Utc, DateTimeKind.Utc);
        IsStarted = true;
    }

    public void SetStop(long stopTicks)
    {
        if (!IsStarted) throw new InvalidOperationException("Session clock not started.");
        StopTicks = Math.Max(stopTicks, T0);
    }

    public long Elapsed(long ticks) => ticks - T0;
    public double ToSeconds(long ticks) => (double)(ticks - T0) / Frequency;
    public long SecondsToTicks(double seconds) => (long)Math.Round(seconds * Frequency);

    public long? DurationTicks => StopTicks is { } s ? s - T0 : null;

    /// <summary>
    /// Computes a clock origin a little in the future (so all tracks are armed before it) and,
    /// optionally, snapped to the next whole UTC/local second. Returns (ticks, utc).
    /// </summary>
    public static (long Ticks, DateTime Utc) PlanOrigin(IClock clock, DateTime nowUtc, long nowTicks, TimeSpan minLead, bool snapToSecond)
    {
        var target = nowUtc + minLead;
        if (snapToSecond)
        {
            var whole = new DateTime(target.Ticks - target.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
            if (whole < target) whole = whole.AddSeconds(1);
            target = whole;
        }
        var delta = target - nowUtc;
        var ticks = nowTicks + (long)Math.Round(delta.TotalSeconds * clock.Frequency);
        return (ticks, target);
    }
}
