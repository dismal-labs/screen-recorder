using System.Reflection;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Recording;

namespace ScreenRecorder.Platform.Tests;

/// <summary>A real recording with synthetic devices, and a preview that looks at it.</summary>
public sealed class SessionPreviewTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sr-session-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class Camera(int w, int h) : ICameraSource
    {
        private int _n;
        public int Disposed;
        public int Width => w;
        public int Height => h;
        public bool HasFrame => true;
        public string? Error => null;
        public string? ModeDescription => null;
        public void Start() { }
        public bool TryCopyLatest(Span<byte> destination, out bool isNew)
        {
            destination.Fill((byte)(1 + _n++ % 200));
            return isNew = true;
        }
        public void Dispose() => Disposed++;
    }

    private sealed class Audio : IAudioCapture
    {
        private Timer? _timer;
        public int SampleRate => 48000;
        public int Channels => 1;
        public string? Error => null;
        public long DiscontinuityPackets => 0;
        public long TimestampErrors => 0;
        public void Start(AudioPacketHandler onPacket, TimeSpan timeout) =>
            _timer = new Timer(_ => onPacket(Enumerable.Repeat(-0.5f, 480).ToArray(), System.Diagnostics.Stopwatch.GetTimestamp()), null, 0, 10);
        public void Stop() => _timer?.Dispose();
        public void Dispose() => Stop();
    }

    [Fact]
    public async Task The_preview_sees_what_is_recorded_without_touching_the_devices()
    {
        var camera = new Camera(64, 48);
        int cameras = 0, microphones = 0;
        var backend = PreviewInputsTests.Backend.Create((method, _) => method.Name switch
        {
            nameof(IPlatformBackend.OpenCamera) => ++cameras == 1 ? camera : throw new InvalidOperationException("in use"),
            nameof(IPlatformBackend.OpenAudio) => ++microphones <= 2 ? new Audio() : throw new InvalidOperationException("in use"),
            "get_" + nameof(IPlatformBackend.Capabilities) => new PlatformCapabilities(),
            nameof(IPlatformBackend.RaiseTimerResolution) => null,
            _ => throw new NotSupportedException(method.Name),
        });
        var s = new RecordingSettings { OutputFolder = _dir };
        s.Screen.Enabled = false;
        s.Mouse.Enabled = false;
        s.Timecode.AlignStartToWholeSecond = false;
        s.Cameras = [new() { DeviceName = "Cam", SymbolicLink = "cam", Width = 64, Height = 48, FrameRate = "30", EncoderPreset = "png" }];
        s.Audio.Devices = [new() { DeviceId = "out", Name = "Speakers", Loopback = true }, new() { DeviceId = "in", Name = "Mic" }];

        using IRecordingSession session = new RecordingSession(backend, s, null, null, _ => { });
        await session.StartAsync(default);
        var inputs = session.CreatePreviewInputs();
        Assert.Null(inputs.OpenScreen());
        Assert.Equal(1, inputs.CameraCount);
        var picture = inputs.OpenCamera(0);
        picture.Start(default);
        var mic = Assert.Single(inputs.OpenMicrophones());
        Assert.Equal("Mic", mic.Name);

        var frame = new byte[picture.Width * picture.Height * 4];
        var seen = new HashSet<byte>();
        float peak = 0;
        for (int i = 0; i < 300 && (seen.Count < 5 || peak == 0); i++)
        {
            if (picture.TryCopyLatest(frame))
            {
                Assert.True(frame.All(b => b == frame[0])); // never half of one frame and half of another
                seen.Add(frame[0]);
            }
            peak = Math.Max(peak, mic.TakePeak());
            await Task.Delay(10);
        }
        Assert.True(seen.Count >= 5);
        Assert.Equal(0.5f, peak);

        picture.Dispose(); // closing the preview
        mic.Dispose();
        Assert.Equal(0, camera.Disposed);
        long count = session.Status().Tracks[0].Count;
        await Task.Delay(200);
        Assert.True(session.Status().Tracks[0].Count > count);

        picture = inputs.OpenCamera(0); // and opening it again
        picture.Start(default);
        for (int i = 0; i < 300 && !picture.TryCopyLatest(frame); i++) await Task.Delay(10);
        Assert.True(picture.TryCopyLatest(frame));

        var manifest = await session.StopAsync();
        Assert.True(camera.Disposed > 0);
        Assert.All(manifest.Tracks, t => Assert.Null(t.Error));
        Assert.True(picture.TryCopyLatest(frame)); // holds the last one
        picture.Dispose();
    }

    [Fact]
    public void A_closed_tap_takes_nothing_and_an_open_one_only_what_is_asked_for()
    {
        var tap = new FrameTap(1, 1);
        var to = new byte[4];
        tap.Offer([1, 1, 1, 1]);
        Assert.False(tap.TryCopyLatest(to));
        tap.Open();
        tap.Offer([2, 2, 2, 2, 9]);
        tap.Offer([3, 3, 3, 3]); // nobody has read the first one yet
        Assert.True(tap.TryCopyLatest(to));
        Assert.Equal([2, 2, 2, 2], to);
        tap.Offer([4, 4, 4, 4]);
        Assert.True(tap.TryCopyLatest(to));
        Assert.Equal([4, 4, 4, 4], to);
        tap.Close();
        tap.Offer([5, 5, 5, 5]);
        Assert.False(tap.TryCopyLatest(to));
    }
}
