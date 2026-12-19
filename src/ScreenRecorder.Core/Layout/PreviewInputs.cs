namespace ScreenRecorder.Core.Layout;

/// <summary>A live picture for the preview.</summary>
public interface IPreviewPicture : IDisposable
{
    string Name { get; }
    /// <summary>Frame size; known and fixed once <see cref="Start"/> has returned.</summary>
    int Width { get; }
    int Height { get; }
    /// <summary>
    /// Opens the device. Called once, on a thread-pool thread. It may block, even on a system dialog, but must return
    /// or throw soon after <paramref name="ct"/> is cancelled: nothing else can use the devices until it has.
    /// </summary>
    void Start(CancellationToken ct);
    /// <summary>Copies the newest frame as tightly packed BGRA; false while there is none.</summary>
    bool TryCopyLatest(Span<byte> destination);
    string? Error { get; }
}

/// <summary>A live microphone for the preview's voice meter.</summary>
public interface IPreviewMicrophone : IDisposable
{
    string Name { get; }
    /// <summary>The highest absolute sample (0..1) since the previous call.</summary>
    float TakePeak();
    string? Error { get; }
}

/// <summary>
/// What a platform supplies to <see cref="LayoutPreviewEngine"/>. The Open methods are called on the engine's
/// own thread and return quickly; the engine disposes what they return.
/// </summary>
public interface IPreviewInputs
{
    /// <summary>Null when the screen isn't recorded.</summary>
    IPreviewPicture? OpenScreen();
    int CameraCount { get; }
    IPreviewPicture OpenCamera(int index);
    IReadOnlyList<IPreviewMicrophone> OpenMicrophones();
    /// <summary>Finer timers while the preview runs, where the platform needs that.</summary>
    IDisposable? RaiseTimerResolution();
}
