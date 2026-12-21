using ScreenRecorder.Core.Session;

namespace ScreenRecorder.Recording;

/// <summary>One take, as the UI sees it.</summary>
public interface IRecordingSession : IDisposable
{
    string Folder { get; }
    /// <summary>Opens all sources and starts recording; returns at the session origin. Throws (after cleaning up) if it can't start.</summary>
    Task StartAsync(CancellationToken ct);
    Task<SessionManifest> StopAsync(IProgress<string>? progress = null);
    /// <summary>A snapshot for the UI; cheap enough to poll several times a second.</summary>
    RecordingStatus Status();
    /// <summary>
    /// The pictures and microphone levels being recorded, for a layout preview, without opening any device again.
    /// Call it after <see cref="StartAsync"/> has returned, and use one at a time.
    /// </summary>
    Core.Layout.IPreviewInputs CreatePreviewInputs();
}

public enum RecordingPhase { Arming, Countdown, Recording, Stopping }

public enum TrackKind { Video, Audio, Mouse }

/// <param name="Count">Frames, audio sample frames or mouse rows written so far.</param>
public sealed record TrackStatus(string Id, TrackKind Kind, string Name, long Count, long LateFrames, string? Error)
{
    public string CountText => Kind switch
    {
        TrackKind.Video => $"{Count} frames" + (LateFrames > 0 ? $" ({LateFrames} late)" : ""),
        TrackKind.Audio => $"{Count} samples",
        _ => $"{Count} rows",
    };
}

/// <param name="Countdown">Seconds until recording starts (phase <see cref="RecordingPhase.Countdown"/>).</param>
/// <param name="Timecode">Master timecode now, once recording.</param>
public sealed record RecordingStatus(RecordingPhase Phase, double Countdown, TimeSpan Elapsed, string? Timecode, IReadOnlyList<TrackStatus> Tracks);
