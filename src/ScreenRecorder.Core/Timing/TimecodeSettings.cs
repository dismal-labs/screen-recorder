namespace ScreenRecorder.Core.Timing;

public enum TimecodeMode
{
    /// <summary>Start timecode is the local time of day when recording started (free-run TOD).</summary>
    TimeOfDay,
    /// <summary>Every take starts at 00:00:00:00.</summary>
    Zero,
    /// <summary>A user supplied start label, e.g. 01:00:00:00.</summary>
    Custom,
}

public sealed class TimecodeSettings
{
    public TimecodeMode Mode { get; set; } = TimecodeMode.TimeOfDay;
    public string CustomStart { get; set; } = "01:00:00:00";

    /// <summary>Use drop-frame labels for tracks running at 29.97 / 59.94.</summary>
    public bool DropFrame { get; set; }

    /// <summary>
    /// Delay the session origin to the next whole wall-clock second (TimeOfDay mode). With integer
    /// frame rates this makes every track's start timecode land exactly on frame 00, so tracks
    /// recorded at different rates line up with zero sub-frame error.
    /// </summary>
    public bool AlignStartToWholeSecond { get; set; } = true;

    /// <summary>
    /// The timecode origin in seconds for a session whose clock origin is <paramref name="t0Local"/>.
    /// </summary>
    public double OriginSeconds(DateTime t0Local, FrameRate masterRate)
    {
        switch (Mode)
        {
            case TimecodeMode.Zero:
                return 0;
            case TimecodeMode.Custom:
                if (!Timecode.TryParse(CustomStart, out var tc))
                    throw new FormatException($"Invalid custom start timecode '{CustomStart}'.");
                tc = tc with { DropFrame = tc.DropFrame && masterRate.SupportsDropFrame };
                return tc.ToSeconds(masterRate);
            default:
                return t0Local.TimeOfDay.TotalSeconds;
        }
    }
}
