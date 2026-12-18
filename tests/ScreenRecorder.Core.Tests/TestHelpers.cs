using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Tests;

internal sealed class FakeClock : IClock
{
    public long Now { get; set; }
    public long Frequency { get; } = 10_000_000;
}

internal sealed class MemorySink : IAudioSink
{
    public readonly List<float> Samples = new();
    public int Channels { get; }
    public MemorySink(int channels) => Channels = channels;
    public long FramesWritten => Samples.Count / Channels;
    public void Write(ReadOnlySpan<float> interleaved) => Samples.AddRange(interleaved.ToArray());
    public void WriteSilence(long frames) => Samples.AddRange(new float[frames * Channels]);
    public void TruncateTo(long frames) => Samples.RemoveRange((int)(frames * Channels), Samples.Count - (int)(frames * Channels));
}
