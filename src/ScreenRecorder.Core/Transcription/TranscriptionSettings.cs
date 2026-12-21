namespace ScreenRecorder.Core.Transcription;

public enum TranscriptionSources
{
    /// <summary>Every recorded microphone / line input.</summary>
    Microphones,
    SystemAudio,
    All,
}

public sealed class TranscriptionSettings
{
    public bool Enabled { get; set; }
    public TranscriptionSources Sources { get; set; } = TranscriptionSources.Microphones;
    /// <summary>A <see cref="WhisperModel.Id"/>, or <see cref="WhisperModel.CustomId"/> for <see cref="CustomModelPath"/>.</summary>
    public string Model { get; set; } = WhisperModel.Default.Id;
    /// <summary>A whisper.cpp (GGML) model file of the user's own.</summary>
    public string CustomModelPath { get; set; } = "";
    /// <summary>Whisper language code, or "auto".</summary>
    public string Language { get; set; } = "auto";
    /// <summary>Off by default: a faulty GPU driver could take the whole recording down with it.</summary>
    public bool UseGpu { get; set; }

    public bool Includes(bool loopback) => Enabled && Sources switch
    {
        TranscriptionSources.Microphones => !loopback,
        TranscriptionSources.SystemAudio => loopback,
        _ => true,
    };

    /// <summary>The model file these settings use. It may not exist yet.</summary>
    public string ModelPath(string? modelDir = null) =>
        Model == WhisperModel.CustomId ? CustomModelPath : WhisperModel.ById(Model).PathIn(modelDir);
}
