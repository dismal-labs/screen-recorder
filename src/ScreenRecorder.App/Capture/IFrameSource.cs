namespace ScreenRecorder.App.Capture;

/// <summary>A live video source that always holds its most recent frame.</summary>
public interface IFrameSource : IDisposable
{
    int Width { get; }
    int Height { get; }
    /// <summary>Starts producing frames (called while arming, before the session origin).</summary>
    void Start();
    /// <summary>True once at least one frame has been received.</summary>
    bool HasFrame { get; }
    /// <summary>
    /// Copies the latest frame as tightly packed BGRA (Width*Height*4). Returns false if no frame has
    /// arrived yet. <paramref name="isNew"/> is false when it's the same frame as the previous call.
    /// </summary>
    bool TryCopyLatest(Span<byte> destination, out bool isNew);
    string? Error { get; }
}
