using ScreenRecorder.Core.Session;

namespace ScreenRecorder.Recording;

/// <summary>One take, as the UI sees it.</summary>
public interface IRecordingSession : IDisposable
{
    string Folder { get; }
    /// <summary>Opens all sources and starts recording; returns at the session origin. Throws (after cleaning up) if it can't start.</summary>
    Task StartAsync(CancellationToken ct);
    Task<SessionManifest> StopAsync(IProgress<string>? progress = null);
    /// <summary>True while <see cref="StopAsync"/> only waits for the transcript; <see cref="SkipTranscript"/> ends that.</summary>
    bool IsFinishingTranscript => false;
    /// <summary>Keeps the transcript as far as it got.</summary>
    void SkipTranscript() { }
    /// <summary>A snapshot for the UI; cheap enough to poll several times a second.</summary>
    RecordingStatus Status();
    /// <summary>
    /// The pictures and microphone levels being recorded, for a layout preview, without opening any device again.
    /// Call it after <see cref="StartAsync"/> has returned, and use one at a time.
    /// </summary>
    Core.Layout.IPreviewInputs CreatePreviewInputs();
}

public enum RecordingPhase { Arming, Countdown, Recording, Stopping }

public enum TrackKind { Video, Audio, Mouse, Transcript }

/// <param name="Count">Frames, audio sample frames, mouse rows or captions written so far.</param>
/// <param name="Behind">Transcript: seconds of speech waiting to be transcribed.</param>
public sealed record TrackStatus(string Id, TrackKind Kind, string Name, long Count, long LateFrames, string? Error, double Behind = 0)
{
    public string CountText => Kind switch
    {
        TrackKind.Video => $"{Count} frames" + (LateFrames > 0 ? $" ({LateFrames} late)" : ""),
        TrackKind.Audio => $"{Count} samples",
        TrackKind.Transcript => $"{Count} captions" + (Behind >= 30 ? $" ({Behind:0} s behind)" : ""),
        _ => $"{Count} rows",
    };
}

/// <param name="Countdown">Seconds until recording starts (phase <see cref="RecordingPhase.Countdown"/>).</param>
/// <param name="Timecode">Master timecode now, once recording.</param>
public sealed record RecordingStatus(RecordingPhase Phase, double Countdown, TimeSpan Elapsed, string? Timecode, IReadOnlyList<TrackStatus> Tracks)
{
    /// <summary>The newest words of the transcript.</summary>
    public string? Caption { get; init; }
}
