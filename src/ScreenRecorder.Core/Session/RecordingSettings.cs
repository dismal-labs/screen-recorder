using System.Text.Json;
using System.Text.Json.Serialization;
using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Transcription;

namespace ScreenRecorder.Core.Session;

public enum CaptureSourceKind { Monitor, Window, Region }

public sealed class ScreenSettings
{
    public bool Enabled { get; set; } = true;
    public CaptureSourceKind Source { get; set; } = CaptureSourceKind.Monitor;
    /// <summary>Monitor device name (e.g. \\.\DISPLAY1) for Monitor capture.</summary>
    public string? MonitorDevice { get; set; }
    /// <summary>Region in desktop coordinates (physical pixels; points on macOS).</summary>
    public int RegionX { get; set; }
    public int RegionY { get; set; }
    public int RegionWidth { get; set; } = 1280;
    public int RegionHeight { get; set; } = 720;
    public string FrameRate { get; set; } = "60";
    public string EncoderPreset { get; set; } = Video.EncoderPreset.Default.Id;
    /// <summary>Extra ffmpeg output arguments (ffmpeg presets only).</summary>
    public string? ExtraFfmpegArgs { get; set; }
    public bool CaptureCursor { get; set; }
    public bool HideCaptureBorder { get; set; } = true;
}

public sealed class CameraSettings
{
    /// <summary>Friendly name (shown in the UI, used in the file name).</summary>
    public string DeviceName { get; set; } = "";
    /// <summary>Device id: Media Foundation symbolic link, V4L2 /dev path or AVFoundation unique id.</summary>
    public string? SymbolicLink { get; set; }
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 720;
    public string FrameRate { get; set; } = "30";
    public string EncoderPreset { get; set; } = Video.EncoderPreset.Default.Id;
    /// <summary>Native capture mode (<see cref="Video.CameraMode.Key"/>), or null for automatic.</summary>
    public string? ModeKey { get; set; }
    /// <summary>Legacy (ffmpeg/DirectShow) input format from older settings files; no longer used.</summary>
    public string? InputFormat { get; set; }

    /// <summary>Settings key: the symbolic link when known, else the name.</summary>
    [JsonIgnore]
    public string Key => string.IsNullOrEmpty(SymbolicLink) ? DeviceName : SymbolicLink;
}

public sealed class AudioDeviceSelection
{
    public string DeviceId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>True: record what the device plays (loopback). False: record the input (microphone / line in).</summary>
    public bool Loopback { get; set; }
}

public sealed class AudioSettings
{
    public List<AudioDeviceSelection> Devices { get; set; } = [];
    public OutputSampleFormat SampleFormat { get; set; } = OutputSampleFormat.Pcm24;
    /// <summary>Play inaudible silence to loopback devices so WASAPI delivers a continuous, well-clocked stream.</summary>
    public bool KeepAliveLoopback { get; set; } = true;
    public double LatencyCompensationMs { get; set; }
}

public sealed class MouseSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>Regular position samples per second (0 disables sampling).</summary>
    public int SampleRateHz { get; set; } = 120;
    /// <summary>Also log every raw move reported by the low-level hook.</summary>
    public bool RecordRawMoves { get; set; }
    /// <summary>After recording, render cursor-overlay.mov (transparent cursor video) from the mouse track.</summary>
    public bool RenderOverlay { get; set; } = true;
    /// <summary>Cursor size multiplier; 0 = match the captured monitor's display scaling.</summary>
    public double OverlayScale { get; set; }
    public bool OverlayClicks { get; set; } = true;
    /// <summary>Codec of cursor-overlay.mov. ffmpeg codecs fall back to the built-in PNG writer when ffmpeg is missing.</summary>
    public Overlay.OverlayCodec OverlayCodec { get; set; } = Overlay.OverlayCodec.PngBuiltin;
}

public sealed class RecordingSettings
{
    public string OutputFolder { get; set; } = Path.Combine(VideosFolder(), "ScreenRecorder");

    private static string VideosFolder()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (videos.Length > 0) return videos;
        // Linux without an XDG videos directory.
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
    }

    public string FfmpegPath { get; set; } = "";
    public string Project { get; set; } = "";
    public ScreenSettings Screen { get; set; } = new();
    public List<CameraSettings> Cameras { get; set; } = [];
    public AudioSettings Audio { get; set; } = new();
    public MouseSettings Mouse { get; set; } = new();
    public TranscriptionSettings Transcription { get; set; } = new();
    public TimecodeSettings Timecode { get; set; } = new();
    public bool ExcludeRecorderWindowFromCapture { get; set; } = true;
    public bool WriteOtioTimeline { get; set; } = true;
    /// <summary>Look for a newer release on GitHub when the app starts.</summary>
    public bool CheckForUpdates { get; set; } = true;
    /// <summary>Layout last shown in the preview (<see cref="Layout.LayoutPreset.Id"/>). Doesn't affect recordings.</summary>
    public string PreviewLayout { get; set; } = Layout.LayoutPreset.Default.Id;
    public bool PreviewMirrored { get; set; }
    public CameraOverlaySettings CameraOverlay { get; set; } = new();

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static RecordingSettings FromJson(string json) =>
        JsonSerializer.Deserialize<RecordingSettings>(json, JsonOptions) ?? new RecordingSettings();

    public static RecordingSettings LoadOrDefault(string path)
    {
        try { return File.Exists(path) ? FromJson(File.ReadAllText(path)) : new RecordingSettings(); }
        catch (Exception) { return new RecordingSettings(); }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, ToJson());
    }

    /// <summary>
    /// Returns human-readable problems that would prevent recording. With <paramref name="ffmpegAvailable"/>
    /// false, presets that need ffmpeg are reported.
    /// </summary>
    public List<string> Validate(bool ffmpegAvailable = true)
    {
        var errors = new List<string>();
        if (Screen.Enabled)
        {
            if (!FrameRate.TryParse(Screen.FrameRate, out var r) || r.Value > 240)
                errors.Add($"Screen frame rate '{Screen.FrameRate}' is invalid (1-240 fps).");
            if (Screen.Source == CaptureSourceKind.Region && (Screen.RegionWidth < 16 || Screen.RegionHeight < 16))
                errors.Add("Capture region must be at least 16x16 pixels.");
        }
        foreach (var c in Cameras)
        {
            if (!FrameRate.TryParse(c.FrameRate, out var r) || r.Value > 240)
                errors.Add($"Camera '{c.DeviceName}' frame rate '{c.FrameRate}' is invalid.");
            if (c.Width < 16 || c.Height < 16 || c.Width % 2 != 0 || c.Height % 2 != 0)
                errors.Add($"Camera '{c.DeviceName}' size must be even and at least 16x16.");
        }
        if (Timecode.Mode == TimecodeMode.Custom && !Timing.Timecode.TryParse(Timecode.CustomStart, out _))
            errors.Add($"Custom start timecode '{Timecode.CustomStart}' is not HH:MM:SS:FF.");
        // The mouse track is relative to the screen video, so on its own it doesn't count as a track.
        if (!Screen.Enabled && Cameras.Count == 0 && Audio.Devices.Count == 0)
            errors.Add("Nothing selected to record.");
        // Without a device to listen to there's just no transcript; that doesn't stop a recording.
        if (Audio.Devices.Any(d => Transcription.Includes(d.Loopback)) && !File.Exists(Transcription.ModelPath()))
            errors.Add(Transcription.Model == WhisperModel.CustomId
                ? "The transcript's model file was not found. Choose another under Transcript."
                : $"The transcript's speech model '{WhisperModel.ById(Transcription.Model).Name}' isn't downloaded yet. Download it under Transcript.");
        if (!ffmpegAvailable)
        {
            if (Screen.Enabled && Video.EncoderPreset.ById(Screen.EncoderPreset) is { RequiresFfmpeg: true } sp)
                errors.Add($"Screen encoder '{sp.DisplayName}' needs ffmpeg, which isn't installed. Pick a built-in encoder, or use 'Download ffmpeg' under Output.");
            foreach (var c in Cameras)
                if (Video.EncoderPreset.ById(c.EncoderPreset) is { RequiresFfmpeg: true } cp)
                    errors.Add($"Camera '{c.DeviceName}' encoder '{cp.DisplayName}' needs ffmpeg, which isn't installed. Pick a built-in encoder, or use 'Download ffmpeg' under Output.");
        }
        return errors;
    }
}
