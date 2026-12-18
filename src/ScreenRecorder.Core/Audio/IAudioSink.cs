namespace ScreenRecorder.Core.Audio;

/// <summary>Destination for aligned, interleaved float audio.</summary>
public interface IAudioSink
{
    void Write(ReadOnlySpan<float> interleaved);
    void WriteSilence(long frames);
    /// <summary>Shortens the written audio to exactly <paramref name="frames"/> sample frames.</summary>
    void TruncateTo(long frames);
    long FramesWritten { get; }
}
