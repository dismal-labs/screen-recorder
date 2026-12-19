using System.Buffers.Binary;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Platform.Linux;
using ScreenRecorder.Platform.Linux.Audio;
using ScreenRecorder.Platform.Linux.Input;
using ScreenRecorder.Platform.Linux.Wayland;

namespace ScreenRecorder.Platform.Tests;

/// <summary>The parts of the Linux backend that need no display, sound server or devices.</summary>
public class LinuxTests
{
    [Fact]
    public void Pod_properties_are_aligned_and_read_back()
    {
        var pod = new SpaPod.ObjectBuilder(SpaPod.ObjectFormat, SpaPod.ParamEnumFormat)
            .Id(SpaPod.KeyMediaType, 2)
            .EnumId(SpaPod.KeyVideoFormat, SpaPod.BGRx, SpaPod.BGRx, SpaPod.RGBA, SpaPod.BGRA)
            .RangeRectangle(SpaPod.KeyVideoSize, (1920, 1080), (1, 1), (8192, 8192))
            .Fraction(SpaPod.KeyVideoFramerate, 60, 1)
            .Build();

        Assert.Equal(0, pod.Length % 8);
        Assert.Equal((uint)pod.Length - 8, BinaryPrimitives.ReadUInt32LittleEndian(pod));
        var read = SpaPod.ReadObject(pod);
        Assert.Equal([2u], read[SpaPod.KeyMediaType]);
        Assert.Equal([SpaPod.BGRx], read[SpaPod.KeyVideoFormat]);
        Assert.Equal([1920u, 1080u], read[SpaPod.KeyVideoSize]);
        Assert.Equal([60u, 1u], read[SpaPod.KeyVideoFramerate]);
    }

    [Fact]
    public void A_truncated_pod_is_not_read_past_its_end()
    {
        var pod = new SpaPod.ObjectBuilder(SpaPod.ObjectFormat, SpaPod.ParamFormat).Id(SpaPod.KeyMediaType, 2).Fraction(SpaPod.KeyVideoFramerate, 60, 1).Build();
        for (int n = 0; n < pod.Length; n++) SpaPod.ReadObject(pod.AsSpan(0, n));
    }

    [Fact]
    public void Latency_settles_only_after_the_first_estimate_has_been_corrected()
    {
        // What PulseAudio reports after a monitor stream opens: a wrong plateau that slides to the real value.
        var settler = new PulseAudio.LatencySettler();
        for (int i = 0; i < 40; i++) Assert.False(settler.Add(280));
        for (double ms = 280; ms > 5; ms -= 10) Assert.False(settler.Add(ms));
        int packets = 0;
        while (!settler.Add(2 + packets % 3)) Assert.True(++packets < 60);
        Assert.InRange(packets, 40, 55);
    }

    [Theory]
    [InlineData(0x110, 1, MouseEventKind.Down, MouseButton.Left)]
    [InlineData(0x111, 0, MouseEventKind.Up, MouseButton.Right)]
    [InlineData(0x112, 1, MouseEventKind.Down, MouseButton.Middle)]
    public void Evdev_buttons_are_translated(int code, int value, MouseEventKind kind, MouseButton button)
    {
        var e = EvdevButtons.Translate(1, code, value);
        Assert.Equal((kind, button), (e!.Value.Kind, e.Value.Button));
    }

    [Fact]
    public void Evdev_key_repeat_and_keyboard_keys_are_ignored()
    {
        Assert.Null(EvdevButtons.Translate(1, 0x110, 2));
        Assert.Null(EvdevButtons.Translate(1, 30, 1));
    }

    [Fact]
    public unsafe void A_cursor_partly_outside_the_frame_is_clipped()
    {
        var frame = new byte[4 * 4 * 4];
        fixed (byte* p = frame) CursorBlend.Premultiplied(p, 16, 4, 4, -1, 3, 3, 3, (_, _) => 0xFFFFFFFF);
        Assert.Equal(2, Enumerable.Range(0, 16).Count(i => frame[i * 4] == 255));
        Assert.Equal((255, 255, 0), (frame[12 * 4], frame[13 * 4], frame[14 * 4]));
    }

    [Fact]
    public void Wayland_leaves_the_choice_to_the_desktop()
    {
        using var backend = new LinuxBackend(wayland: true);
        Assert.True(backend.Capabilities.SystemPicker);
        Assert.False(backend.Capabilities.RegionCapture);
        Assert.NotNull(Assert.Single(backend.Monitors()).Label);
        Assert.NotNull(Assert.Single(backend.Windows()).Label);
    }
}
