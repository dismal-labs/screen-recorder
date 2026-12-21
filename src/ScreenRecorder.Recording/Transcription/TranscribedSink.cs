using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Transcription;

namespace ScreenRecorder.Recording.Transcription;

/// <summary>
/// Sits between the aligner and the WAV file and passes a copy of the audio on for transcription. Because it's the
/// aligned audio, sample N is at T0 + N/rate, as in the file. The recording always comes first: if anything here fails,
/// only the transcript stops.
/// </summary>
internal sealed class TranscribedSink(IAudioSink inner, int sampleRate, int channels, Action<SpeechChunk> emit, Action<Exception> failed) : IAudioSink
{
    private readonly SpeechResampler _resampler = new(sampleRate, channels);
    private readonly SpeechSegmenter _segmenter = new(emit);
    private readonly List<float> _converted = [];
    private bool _done;

    public long FramesWritten => inner.FramesWritten;
    public void TruncateTo(long frames) => inner.TruncateTo(frames);

    public void Write(ReadOnlySpan<float> interleaved)
    {
        inner.Write(interleaved);
        if (_done) return;
        try
        {
            _resampler.Push(interleaved, _converted);
            PassOn();
        }
        catch (Exception ex) { Fail(ex); }
    }

    public void WriteSilence(long frames)
    {
        inner.WriteSilence(frames);
        if (_done) return;
        try
        {
            long skipped = _resampler.PushSilence(frames, _converted);
            PassOn();
            if (skipped > 0) _segmenter.PushSilence(skipped);
        }
        catch (Exception ex) { Fail(ex); }
    }

    /// <summary>Hands over what's still held back. Call once no more audio is written.</summary>
    public void Complete()
    {
        if (_done) return;
        _done = true;
        try { _segmenter.Complete(); }
        catch (Exception ex) { failed(ex); }
    }

    private void PassOn()
    {
        _segmenter.Push(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_converted));
        _converted.Clear();
    }

    private void Fail(Exception ex)
    {
        _done = true;
        failed(ex);
    }
}
