using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScreenRecorder.Core.Session;

/// <summary>
/// Machine-readable description of a recording session (session.json). Every track starts at the same
/// master-clock instant (t0) and ends at the same instant, and carries its start timecode, so an
/// editing tool can line them up either by timecode or simply by placing them all at the same start.
/// </summary>
public sealed class SessionManifest
{
    public string Format { get; set; } = "screen-recorder-session/1";
    public string Application { get; set; } = "ScreenRecorder";
    public string ApplicationVersion { get; set; } = "";
    public string Project { get; set; } = "";
    public string Machine { get; set; } = "";
    /// <summary>Starts the names of the take's media files; empty in sessions recorded before it existed.</summary>
    public string FilePrefix { get; set; } = "";
    public ClockInfo Clock { get; set; } = new();
    public TimecodeInfo Timecode { get; set; } = new();
    public double DurationSeconds { get; set; }
    /// <summary>Camera layout used in timeline.otio; null in sessions recorded before it existed (full frame).</summary>
    public CameraOverlaySettings? CameraOverlay { get; set; }
    public List<TrackInfo> Tracks { get; set; } = [];
    public List<string> Warnings { get; set; } = [];

    public sealed class ClockInfo
    {
        public string Source { get; set; } = "QueryPerformanceCounter";
        public long Frequency { get; set; }
        public long T0Ticks { get; set; }
        public long StopTicks { get; set; }
        public DateTime T0Utc { get; set; }
        public string T0Local { get; set; } = "";
        public string TimeZone { get; set; } = "";
    }

    public sealed class TimecodeInfo
    {
        public string Mode { get; set; } = "";
        /// <summary>Seconds after midnight (or after zero) that the session origin represents.</summary>
        public double OriginSeconds { get; set; }
        public string MasterRate { get; set; } = "";
        public string MasterStart { get; set; } = "";
        public bool DropFrame { get; set; }
    }

    public sealed class TrackInfo
    {
        public string Id { get; set; } = "";
        /// <summary>video | audio | mouse | transcript</summary>
        public string Kind { get; set; } = "";
        public string Role { get; set; } = "";
        public string File { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Source { get; set; }
        public string? StartTimecode { get; set; }
        /// <summary>Offset of the track's first frame/sample from t0. Always 0 by construction; kept explicit for tools.</summary>
        public double StartOffsetSeconds { get; set; }
        public double DurationSeconds { get; set; }

        // video
        public string? FrameRate { get; set; }
        public double? FrameRateValue { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
        public long? Frames { get; set; }
        public long? DuplicatedFrames { get; set; }
        public long? LateFrames { get; set; }
        /// <summary>Encoder preset id (e.g. mf-h264, x264, prores-4444).</summary>
        public string? Encoder { get; set; }
        /// <summary>The encoder that actually ran, e.g. "Media Foundation H.264: NVIDIA H.264 Encoder MFT (hardware)" or "ffmpeg libx264".</summary>
        public string? EncoderName { get; set; }
        public CaptureAreaInfo? CaptureArea { get; set; }

        // audio
        public int? SampleRate { get; set; }
        public int? Channels { get; set; }
        public string? SampleFormat { get; set; }
        public long? TimeReferenceSamples { get; set; }
        public long? SampleFrames { get; set; }
        public Dictionary<string, long>? Alignment { get; set; }

        // mouse
        public long? Rows { get; set; }
        public string? Columns { get; set; }
        public int? SampleRateHz { get; set; }

        // transcript (Rows = captions, Source = id of the audio track)
        /// <summary>The same subtitles with the timeline's timecode instead of times from zero.</summary>
        public string? TimecodeFile { get; set; }
        /// <summary>Language code, or "auto".</summary>
        public string? Language { get; set; }

        public string? Error { get; set; }
    }

    public sealed class CaptureAreaInfo
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public string Note { get; set; } = "";
        /// <summary>Display scaling of the captured monitor (1.5 = 150%), used to size a rendered cursor.</summary>
        public double? DisplayScale { get; set; }
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static SessionManifest FromJson(string json) => JsonSerializer.Deserialize<SessionManifest>(json, Options)!;
}
