using ScreenRecorder.Core.Transcription;

namespace ScreenRecorder.Recording.Transcription;

/// <summary>Turns speech into text on this computer. Used by one thread at a time.</summary>
public interface ISpeechRecognizer : IDisposable
{
    /// <summary>E.g. "Whisper small (CPU)".</summary>
    string Description { get; }
    /// <summary>Recognises up to 30 s of 16 kHz mono audio. Times are seconds from its start.</summary>
    Task<IReadOnlyList<SpokenText>> RecognizeAsync(float[] samples, CancellationToken ct);
}
