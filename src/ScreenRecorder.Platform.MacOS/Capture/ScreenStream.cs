using ScreenRecorder.Platform.MacOS.Native;

namespace ScreenRecorder.Platform.MacOS.Capture;

/// <summary>A ScreenCaptureKit stream: one filter, one configuration, one output type.</summary>
internal sealed class ScreenStream : IDisposable
{
    public const nint Screen = 0, Audio = 1;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly ObjC.Receiver _receiver;
    private readonly nint _stream, _queue, _type;
    private bool _running, _disposed;

    /// <param name="filter">Retained by the stream.</param>
    public ScreenStream(nint filter, nint configuration, nint type, Action<nint> onSample, Action<string> onStopped)
    {
        _type = type;
        _receiver = new ObjC.Receiver((sample, t) => { if (t == type) onSample(sample); }, onStopped);
        _queue = Mac.dispatch_queue_create("screenrecorder.capture", 0);
        _stream = ObjC.Send(ObjC.Send(ObjC.Class("SCStream"), "alloc"), "initWithFilter:configuration:delegate:", filter, configuration, _receiver.Handle);
    }

    public unsafe void Start()
    {
        using var pool = new ObjC.Pool();
        nint error = 0;
        if (!ObjC.SendBool(_stream, "addStreamOutput:type:sampleHandlerQueue:error:", _receiver.Handle, _type, _queue, (nint)(&error)))
            throw new InvalidOperationException("Could not set up screen capture: " + ObjC.ErrorText(error));
        ObjC.AwaitError(block => ObjC.Send(_stream, "startCaptureWithCompletionHandler:", block), Timeout, "Starting screen capture");
        _running = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_running)
        {
            // It may already have been stopped by the user or because the window closed.
            try { ObjC.AwaitError(block => ObjC.Send(_stream, "stopCaptureWithCompletionHandler:", block), TimeSpan.FromSeconds(5), "Stopping screen capture"); }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException) { }
        }
        Mac.Drain(_queue);
        ObjC.Release(_stream);
        _receiver.Dispose();
        Mac.dispatch_release(_queue);
    }

    /// <summary>What can be captured (an SCShareableContent the caller must release).</summary>
    public static nint GetShareableContent()
    {
        Mac.CGMainDisplayID(); // connects to the window server, which ScreenCaptureKit needs outside of GUI apps
        var cls = ObjC.Class("SCShareableContent");
        if (cls == 0) throw new PlatformNotSupportedException("Screen capture needs macOS 13 or later.");
        var (content, error) = ObjC.Await(block => ObjC.Send(cls, "getShareableContentExcludingDesktopWindows:onScreenWindowsOnly:completionHandler:", 0, 0, block),
            Timeout, "The macOS screen capture service");
        if (content != 0) return content;
        throw new InvalidOperationException("macOS doesn't allow screen capture: " + ObjC.ErrorText(error) +
            ". Allow ScreenRecorder in System Settings → Privacy & Security → Screen & System Audio Recording, then restart it.");
    }

    /// <summary>A filter for a whole display. The caller releases it.</summary>
    public static nint DisplayFilter(nint content, uint displayId, bool excludeOwnWindows)
    {
        var displays = ObjC.Items(ObjC.Send(content, "displays")).ToList();
        var display = displays.FirstOrDefault(d => (uint)ObjC.Send(d, "displayID") == displayId);
        if (display == 0) throw new InvalidOperationException("The chosen display is no longer connected.");
        var own = excludeOwnWindows
            ? ObjC.Items(ObjC.Send(content, "applications")).Where(a => (int)ObjC.Send(a, "processID") == Environment.ProcessId).ToArray() : [];
        return ObjC.Send(ObjC.Send(ObjC.Class("SCContentFilter"), "alloc"), "initWithDisplay:excludingApplications:exceptingWindows:",
            display, ObjC.Array(own), ObjC.Array());
    }

    /// <summary>A filter for one window, captured even when it's covered. The caller releases it.</summary>
    public static nint WindowFilter(nint content, uint windowId)
    {
        var window = ObjC.Items(ObjC.Send(content, "windows")).FirstOrDefault(w => (uint)ObjC.Send(w, "windowID") == windowId);
        if (window == 0) throw new InvalidOperationException("The chosen window is no longer open.");
        return ObjC.Send(ObjC.Send(ObjC.Class("SCContentFilter"), "alloc"), "initWithDesktopIndependentWindow:", window);
    }
}
