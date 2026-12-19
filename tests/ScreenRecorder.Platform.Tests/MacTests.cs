using System.Runtime.CompilerServices;
using ScreenRecorder.Platform.MacOS.Native;

namespace ScreenRecorder.Platform.Tests;

/// <summary>Native struct layouts, which can be checked on any OS. A wrong size would corrupt memory on a Mac.</summary>
public class MacTests
{
    [Fact]
    public void Struct_sizes_match_the_SDK_headers()
    {
        Assert.Equal(24, Unsafe.SizeOf<CMTime>());
        Assert.Equal(32, Unsafe.SizeOf<CGRect>());
        Assert.Equal(40, Unsafe.SizeOf<Mac.AudioFormat>());
        Assert.Equal(64, Unsafe.SizeOf<Mac.AudioTimeStamp>());
        Assert.Equal(12, Unsafe.SizeOf<Mac.AudioAddress>());
    }

    [Fact]
    public void Host_times_convert_without_overflow()
    {
        // A year of uptime in nanoseconds
        var t = new CMTime(31_536_000_000_000_123, 1_000_000_000);
        Assert.Equal((long)(31_536_000.000000123m * System.Diagnostics.Stopwatch.Frequency), t.Ticks);
        Assert.True(t.IsValid);
        Assert.False(default(CMTime).IsValid);
    }
}
