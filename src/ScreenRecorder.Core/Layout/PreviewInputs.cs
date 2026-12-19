namespace ScreenRecorder.Core.Layout;

/// <summary>A live picture for the preview. Width and height are fixed.</summary>
public interface IPreviewPicture : IDisposable
{
    string Name { get; }
    int Width { get; }
    int Height { get; }
    /// <summary>Opens the device; may block. Called once, on a thread-pool thread.</summary>
    void Start();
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
