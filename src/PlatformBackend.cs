using ScreenRecorder.Recording;

/// <summary>Picks the backend for the OS the process runs on (shared by the executables, see PlatformBackends.props).</summary>
internal static class PlatformBackend
{
    public static IPlatformBackend Create()
    {
#if WINDOWS
        return new ScreenRecorder.Platform.Windows.WindowsBackend();
#else
        if (OperatingSystem.IsLinux()) return new ScreenRecorder.Platform.Linux.LinuxBackend();
        //MAC if (OperatingSystem.IsMacOS()) return new ScreenRecorder.Platform.MacOS.MacBackend();
        throw new PlatformNotSupportedException(OperatingSystem.IsWindows()
            ? "This is the Linux/macOS build. Use the net10.0-windows build on Windows."
            : "ScreenRecorder runs on Windows, macOS and Linux.");
#endif
    }
}
