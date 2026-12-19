using System.Runtime.InteropServices;
using System.Text;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Recording;

namespace ScreenRecorder.Platform.Linux.Video;

/// <summary>Camera enumeration and modes through V4L2 ioctls.</summary>
internal static unsafe partial class V4l2Cameras
{
    [LibraryImport("libc", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)] private static partial int open(string path, int flags);
    [LibraryImport("libc")] private static partial int close(int fd);
    [LibraryImport("libc", SetLastError = true)] private static partial int ioctl(int fd, nuint request, void* arg);

    private const int O_RDWR = 2, O_NONBLOCK = 0x800, O_CLOEXEC = 0x80000;
    private const uint CapVideoCapture = 1, CapDeviceCaps = 0x80000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct Capability
    {
        public fixed byte Driver[16];
        public fixed byte Card[32];
        public fixed byte BusInfo[32];
        public uint Version, Capabilities, DeviceCaps;
        public fixed uint Reserved[3];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FmtDesc
    {
        public uint Index, Type, Flags;
        public fixed byte Description[32];
        public uint PixelFormat, MbusCode;
        public fixed uint Reserved[3];
    }

    /// <summary>v4l2_frmsizeenum: values are w,h (discrete) or min_w,max_w,step_w,min_h,max_h,step_h.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FrmSize
    {
        public uint Index, PixelFormat, Type;
        public fixed uint V[6];
        public fixed uint Reserved[2];
    }

    /// <summary>v4l2_frmivalenum: values are num,den (discrete) or the min, max and step fractions.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FrmIval
    {
        public uint Index, PixelFormat, Width, Height, Type;
        public fixed uint V[6];
        public fixed uint Reserved[2];
    }

    private static nuint Iowr(int nr, int size) => (nuint)(0xC0000000u | ((uint)size << 16) | ((uint)'V' << 8) | (uint)nr);
    private static readonly nuint QueryCap = Iowr(0, sizeof(Capability)) & 0x3FFFFFFF | 0x80000000;
    private static readonly nuint EnumFmt = Iowr(2, sizeof(FmtDesc));
    private static readonly nuint EnumFrameSizes = Iowr(74, sizeof(FrmSize));
    private static readonly nuint EnumFrameIntervals = Iowr(75, sizeof(FrmIval));

    public static List<CameraDevice> List()
    {
        var devices = new List<CameraDevice>();
        if (!Directory.Exists("/dev")) return devices;
        // /dev/v4l/by-id links survive replugging; map them to their /dev/videoN.
        var stable = new Dictionary<string, string>();
        if (Directory.Exists("/dev/v4l/by-id"))
            foreach (var link in Directory.EnumerateFileSystemEntries("/dev/v4l/by-id").Order())
                if (File.ResolveLinkTarget(link, true)?.FullName is { } node) stable.TryAdd(node, link);

        foreach (var node in Directory.EnumerateFileSystemEntries("/dev", "video*").OrderBy(n => int.TryParse(n["/dev/video".Length..], out var i) ? i : 999))
        {
            int fd = open(node, O_RDWR | O_NONBLOCK | O_CLOEXEC);
            if (fd < 0) continue;
            try
            {
                Capability cap = default;
                if (ioctl(fd, QueryCap, &cap) != 0) continue;
                uint caps = (cap.Capabilities & CapDeviceCaps) != 0 ? cap.DeviceCaps : cap.Capabilities;
                if ((caps & CapVideoCapture) == 0) continue;
                FmtDesc fmt = new() { Type = 1 };
                if (ioctl(fd, EnumFmt, &fmt) != 0) continue; // e.g. the metadata node of a UVC camera
                var name = Text(cap.Card, 32);
                devices.Add(new CameraDevice(name.Length > 0 ? name : node, stable.GetValueOrDefault(node, node)));
            }
            finally { close(fd); }
        }
        return CameraDevice.Distinguish(devices);
    }

    private static string Text(byte* p, int max)
    {
        int n = 0;
        while (n < max && p[n] != 0) n++;
        return Encoding.UTF8.GetString(p, n).Trim();
    }

    public static List<CameraMode> ListModes(string device)
    {
        int fd = open(device, O_RDWR | O_NONBLOCK | O_CLOEXEC);
        if (fd < 0)
            throw new InvalidOperationException($"Could not open {device}: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}. " +
                                                "Your user may need to be in the 'video' group.");
        try
        {
            var modes = new List<CameraMode>();
            FmtDesc fmt = new() { Type = 1 };
            for (; ioctl(fd, EnumFmt, &fmt) == 0; fmt.Index++)
            {
                var name = CameraModes.SubtypeName(fmt.PixelFormat);
                FrmSize size = new() { PixelFormat = fmt.PixelFormat };
                for (; ioctl(fd, EnumFrameSizes, &size) == 0; size.Index++)
                {
                    if (size.Type == 1) AddRates(fd, modes, name, fmt.PixelFormat, size.V[0], size.V[1]);
                    else
                    {
                        // A range (e.g. virtual cameras): offer the usual sizes inside it.
                        foreach (var (w, h) in new (uint, uint)[] { (3840, 2160), (2560, 1440), (1920, 1080), (1280, 720), (640, 480), (size.V[1], size.V[4]) }.Distinct())
                            if (w >= size.V[0] && w <= size.V[1] && h >= size.V[3] && h <= size.V[4]) AddRates(fd, modes, name, fmt.PixelFormat, w, h);
                        break;
                    }
                }
            }
            return CameraModes.Sort(modes);
        }
        finally { close(fd); }
    }

    private static void AddRates(int fd, List<CameraMode> modes, string name, uint pixelFormat, uint w, uint h)
    {
        FrmIval ival = new() { PixelFormat = pixelFormat, Width = w, Height = h };
        bool any = false;
        for (; ioctl(fd, EnumFrameIntervals, &ival) == 0; ival.Index++)
        {
            // The frame rate is the inverse of the interval; the first fraction of a range is the shortest one.
            if (ival.V[0] == 0) break;
            modes.Add(new CameraMode(name, (int)w, (int)h, (int)ival.V[1], (int)ival.V[0]));
            any = true;
            if (ival.Type != 1) break;
        }
        if (!any) modes.Add(new CameraMode(name, (int)w, (int)h, 30, 1));
    }
}
