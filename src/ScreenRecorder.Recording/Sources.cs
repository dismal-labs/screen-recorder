using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.Recording;

/// <summary>A live video source that always holds its most recent frame.</summary>
public interface IFrameSource : IDisposable
{
    /// <summary>Frame size in pixels; fixed for the life of the source.</summary>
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

public interface IScreenSource : IFrameSource
{
    /// <summary>
    /// The captured area in desktop coordinates (the mouse source's coordinates). It may be a different size from
    /// the frame on scaled displays. For windows it follows the window; the last position is kept once it's gone.
    /// Called from the mouse writer thread.
    /// </summary>
    RectI CurrentArea();
    /// <summary>Display scaling of the captured monitor (1.5 = 150%), used to size a rendered cursor.</summary>
    double DisplayScale { get; }
    /// <summary>What was captured, for session.json.</summary>
    string Description { get; }
    /// <summary>Non-fatal remarks, e.g. that the region was clipped.</summary>
    IReadOnlyList<string> Warnings { get; }
    /// <summary>The captured window or stream went away; the last frame is held.</summary>
    event Action? Closed;
}

public interface ICameraSource : IFrameSource
{
    /// <summary>The camera mode actually used, for logs and session.json.</summary>
    string? ModeDescription { get; }
}

/// <summary>A picture in the camera's own format: address of its top row, bytes per row, and arrival on the master clock.</summary>
public delegate void RawFrameHandler(nint pixels, int pitch, long ticks);

/// <summary>A camera that hands over its uncompressed pictures untouched.</summary>
public interface IRawCamera : IDisposable
{
    /// <summary>Opens the camera; returns once it's open or has failed. The handler runs on the camera's thread and must be quick.</summary>
    void Start(RawFrameHandler onFrame);
    /// <summary>Null until it's open, or if this mode isn't uncompressed.</summary>
    RawVideoFormat? Format { get; }
    double FramesPerSecond { get; }
    string? ModeDescription { get; }
    string? Error { get; }
}

/// <summary>Interleaved samples and the master-clock time (Stopwatch ticks) of their first frame.</summary>
public delegate void AudioPacketHandler(ReadOnlySpan<float> interleaved, long firstFrameTicks);

/// <summary>One audio device being captured. Format and errors are known once <see cref="Start"/> returns.</summary>
public interface IAudioCapture : IDisposable
{
    int SampleRate { get; }
    int Channels { get; }
    string? Error { get; }
    long DiscontinuityPackets { get; }
    long TimestampErrors { get; }
    /// <summary>Opens the device and starts delivering packets on a background thread.</summary>
    void Start(AudioPacketHandler onPacket, TimeSpan timeout);
    /// <summary>Stops capturing; no packets are delivered after it returns.</summary>
    void Stop();
}

/// <summary>Mouse position plus button/wheel events, in the desktop coordinates of the screen source.</summary>
public interface IMouseSource : IDisposable
{
    /// <summary>Starts reporting buttons and wheel, and every raw move if <paramref name="rawMoves"/>. Events carry Stopwatch ticks.</summary>
    void Start(Action<MouseEvent> onEvent, bool rawMoves);
    /// <summary>The pointer's position now. False if unknown.</summary>
    bool TryGetPosition(out double x, out double y);
    void Stop();
    string? Error { get; }
    /// <summary>Something this source can't record here although it works, known after <see cref="Start"/>.</summary>
    string? Warning => null;
}
