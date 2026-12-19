using ScreenRecorder.Core.Mouse;

namespace ScreenRecorder.UI.Backend;

/// <summary>Window-level services the view models need; implemented by the main window (and faked in tests).</summary>
public interface IShell
{
    nint WindowHandle { get; }
    Task<string?> PickFolderAsync(string title, string? start);
    Task<string?> PickFileAsync(string title);
    /// <summary>Hides the recorder and lets the user drag a rectangle. Physical virtual-desktop pixels; null if cancelled.</summary>
    Task<RectI?> SelectRegionAsync();
    /// <summary>Brings the window to the front, e.g. for an error after a hotkey press while minimized.</summary>
    void Activate();
    void Close();
}
