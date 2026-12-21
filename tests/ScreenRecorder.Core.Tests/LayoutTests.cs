using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Layout;
using ScreenRecorder.Core.Session;

namespace ScreenRecorder.Core.Tests;

public class LayoutTests
{
    private static BgraImage Solid(int w, int h, byte r, byte g, byte b)
    {
        var img = new BgraImage(w, h);
        img.Fill(new Rgb(r, g, b));
        return img;
    }

    private static (byte R, byte G, byte B) At(BgraImage img, double x, double y)
    {
        int o = ((int)y * img.Width + (int)x) * 4;
        return (img.Pixels[o + 2], img.Pixels[o + 1], img.Pixels[o]);
    }

    public static TheoryData<string, int, int> Canvases()
    {
        var data = new TheoryData<string, int, int>();
        foreach (var p in LayoutPreset.All)
            foreach (var (w, h) in new[] { (1280, 720), (160, 90), (1720, 720), (405, 720), (720, 720) })
                data.Add(p.Id, w, h);
        return data;
    }

    [Theory, MemberData(nameof(Canvases))]
    public void EveryLayoutStaysInsideTheCanvas(string id, int w, int h)
    {
        var plan = LayoutPreset.ById(id).Arrange(w, h, (double)w / h);
        foreach (var b in new[] { plan.Screen.Box, plan.Camera.Box, plan.Meter ?? plan.Camera.Box })
        {
            Assert.True(b.Width > 0 && b.Height > 0, $"{b}");
            Assert.True(b.X >= -0.01 && b.Y >= -0.01 && b.Right <= w + 0.01 && b.Bottom <= h + 0.01, $"{b}");
        }
        Assert.Equal((double)w / h, plan.Screen.Box.Width / plan.Screen.Box.Height, 3); // the recording is never cropped
        LayoutCompositor.Render(LayoutPreset.ById(id), new BgraImage(w, h), null, null, new VoiceMeter());
    }

    [Fact]
    public void CircleShowsCameraInsideAndScreenInTheCorners()
    {
        var canvas = new BgraImage(1280, 720);
        LayoutCompositor.Render(LayoutPreset.ById("circle-right"), canvas, Solid(1920, 1080, 10, 20, 200), Solid(640, 480, 200, 30, 10), new VoiceMeter());
        var cam = LayoutPreset.ById("circle-right").Arrange(1280, 720, 16.0 / 9).Camera.Box;
        Assert.Equal((200, 30, 10), At(canvas, cam.X + cam.Width / 2, cam.Y + cam.Height / 2));
        Assert.Equal((10, 20, 200), At(canvas, 5, 5));
        var corner = At(canvas, cam.X + 1, cam.Y + 1); // outside the circle: screen, maybe shadowed
        Assert.True(corner.B > corner.R, $"{corner}");
    }

    [Fact]
    public void ScalingIsExactAtFullSizeAndAveragesWhenShrinking()
    {
        var src = new BgraImage(64, 48);
        new Random(1).NextBytes(src.Pixels);
        var same = new BgraImage(64, 48);
        LayoutCompositor.DrawScaled(same, src, new Box(0, 0, 64, 48), 0);
        for (int i = 0; i < src.Pixels.Length; i++)
            if (i % 4 != 3) Assert.Equal(src.Pixels[i], same.Pixels[i]);

        var lines = new BgraImage(64, 64); // 1 px black/white stripes
        for (int i = 0; i < lines.Pixels.Length; i++) lines.Pixels[i] = (byte)(i / 4 % 2 * 255);
        var half = new BgraImage(32, 32);
        LayoutCompositor.DrawScaled(half, lines, new Box(0, 0, 32, 32), 0);
        Assert.InRange(At(half, 10, 10).R, 125, 130);

        var white = new BgraImage(37, 23);
        LayoutCompositor.DrawScaled(white, Solid(1001, 777, 255, 255, 255), new Box(0, 0, 37, 23), 0);
        Assert.Equal((255, 255, 255), At(white, 0, 0));
        Assert.Equal((255, 255, 255), At(white, 36, 22));
    }

    [Fact]
    public void MeterFollowsTheVoiceAndFallsBack()
    {
        Assert.Equal(0, VoiceMeter.ToLevel(0));
        Assert.Equal(0, VoiceMeter.ToLevel(0.0001f));
        Assert.Equal(1, VoiceMeter.ToLevel(1));
        Assert.Equal(0.6f, VoiceMeter.ToLevel(0.1f), 3); // -20 dBFS on a 50 dB scale

        var m = new VoiceMeter();
        m.Advance(0.1f, 0.06);
        Assert.Equal(0.6f, m.Level, 3);
        Assert.Equal(0.6f, m.History[^1], 3);
        m.Advance(0, 0.06);
        Assert.InRange(m.Level, 0.4f, 0.55f);
        m.Advance(0, 30);
        Assert.Equal(0, m.Level);
        Assert.All(m.History.ToArray(), v => Assert.Equal(0, v));
    }

    [Fact]
    public void PeakTapReturnsThePeakOnce()
    {
        var tap = new PeakTap();
        tap.Push([0.1f, -0.7f, 0.2f]);
        tap.Push([0.3f]);
        Assert.Equal(0.7f, tap.Take());
        Assert.Equal(0, tap.Take());
        tap.Push([float.NaN]);
        Assert.Equal(0, tap.Take());
    }

    [Fact]
    public void PreviewLayoutSurvivesSettingsRoundTrip()
    {
        var s = RecordingSettings.FromJson(new RecordingSettings { PreviewLayout = "presenter" }.ToJson());
        Assert.Equal("presenter", LayoutPreset.ById(s.PreviewLayout).Id);
        Assert.Equal(LayoutPreset.Default, LayoutPreset.ById("removed-in-a-later-version"));
    }

    // ───────────────────────── live engine ─────────────────────────

    private sealed class FakePicture(BgraImage image, List<string> released, string? failure = null) : IPreviewPicture
    {
        private volatile bool _started;
        public string Name => "fake";
        public int Width => image.Width;
        public int Height => image.Height;
        public string? Error => null;
        public void Start(CancellationToken ct)
        {
            Thread.Sleep(50);
            if (failure is not null) throw new InvalidOperationException(failure);
            _started = true;
        }
        public bool TryCopyLatest(Span<byte> destination)
        {
            if (_started) image.Pixels.CopyTo(destination);
            return _started;
        }
        public void Dispose() { lock (released) released.Add($"{image.Pixels[2]}"); }
    }

    private sealed class FakeMic(List<string> released) : IPreviewMicrophone
    {
        public string Name => "mic";
        public string? Error => null;
        public float TakePeak() => 0.5f;
        public void Dispose() { lock (released) released.Add("mic"); }
    }

    private sealed class FakeInputs : IPreviewInputs
    {
        public readonly List<string> Released = [];
        public string? CameraFailure;
        public bool ScreenFails;
        public IPreviewPicture? OpenScreen() => ScreenFails ? throw new InvalidOperationException("window is gone") : new FakePicture(Solid(320, 180, 1, 0, 255), Released);
        public int CameraCount => 2;
        public IPreviewPicture OpenCamera(int index) => new FakePicture(Solid(64, 48, (byte)(100 + index), 0, 0), Released, CameraFailure);
        public IReadOnlyList<IPreviewMicrophone> OpenMicrophones() => [new FakeMic(Released)];
        public IDisposable? RaiseTimerResolution() => null;
    }

    private static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 500; i++)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        Assert.Fail("Timed out.");
    }

    [Fact]
    public async Task EngineComposesSwitchesAndReleasesEverything()
    {
        var inputs = new FakeInputs();
        var engine = new LayoutPreviewEngine(inputs, _ => { }) { ViewSize = new(640, 480), TileSize = new(160, 90), Layout = LayoutPreset.ById("presenter") };
        engine.Start();
        (byte, byte, byte) Corner() { (byte, byte, byte) c = default; engine.WithFrame(f => c = At(f, 3, 3)); return c; }

        await Until(() => Corner() == (100, 0, 0)); // presenter: the camera fills the canvas
        engine.WithFrame(f => Assert.Equal((640, 360), (f.Width, f.Height)));
        bool tile = false;
        engine.WithTile(LayoutPreset.All.Count - 1, _ => tile = true);
        Assert.True(tile);

        engine.CameraIndex = 1;
        await Until(() => Corner() == (101, 0, 0));
        lock (inputs.Released) Assert.Equal(["100"], inputs.Released);

        engine.Layout = LayoutPreset.Default;
        await Until(() => Corner() == (1, 0, 255));

        engine.Stop();
        await engine.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["1", "100", "101", "mic"], inputs.Released.Order());
    }

    [Fact]
    public async Task EngineKeepsTheLastPicturesWhileTheDevicesAreLent()
    {
        FakeInputs first = new(), second = new();
        var engine = new LayoutPreviewEngine(first, _ => { }) { ViewSize = new(640, 480), Layout = LayoutPreset.ById("presenter") };
        int frames = 0;
        engine.FrameReady += _ => Interlocked.Increment(ref frames);
        engine.Start();
        (byte, byte, byte) Corner() { (byte, byte, byte) c = default; engine.WithFrame(f => c = At(f, 3, 3)); return c; }
        await Until(() => Corner() == (100, 0, 0));

        await engine.SwitchInputs(null).WaitAsync(TimeSpan.FromSeconds(5));
        lock (first.Released) Assert.Equal(["1", "100", "mic"], first.Released.Order());
        int before = Volatile.Read(ref frames);
        await Until(() => Volatile.Read(ref frames) > before + 2);
        Assert.Equal((100, 0, 0), Corner());

        _ = engine.SwitchInputs(second);
        before = Volatile.Read(ref frames);
        await Until(() => Volatile.Read(ref frames) > before + 2 && !engine.Status.Contains("Waiting"));
        Assert.Equal((100, 0, 0), Corner()); // also while they're opening
        engine.CameraIndex = 1;
        await Until(() => Corner() == (101, 0, 0));

        engine.Stop();
        await engine.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["1", "100", "101", "mic"], second.Released.Order());
        await engine.SwitchInputs(null).WaitAsync(TimeSpan.FromSeconds(5)); // a stopped engine holds nothing
    }

    /// <summary>Waits in Start like a system picker that nobody answers.</summary>
    private sealed class PendingPicture : IPreviewPicture
    {
        public volatile bool Waiting, Disposed;
        public string Name => "Screen";
        public int Width => throw new InvalidOperationException("The size isn't known before Start has returned.");
        public int Height => Width;
        public string? Error => null;
        public void Start(CancellationToken ct) { Waiting = true; ct.WaitHandle.WaitOne(); ct.ThrowIfCancellationRequested(); }
        public bool TryCopyLatest(Span<byte> destination) => false;
        public void Dispose() => Disposed = true;
    }

    private sealed class PendingInputs : IPreviewInputs
    {
        public readonly PendingPicture Screen = new();
        public IPreviewPicture? OpenScreen() => Screen;
        public int CameraCount => 0;
        public IPreviewPicture OpenCamera(int index) => throw new ArgumentOutOfRangeException(nameof(index));
        public IReadOnlyList<IPreviewMicrophone> OpenMicrophones() => [];
        public IDisposable? RaiseTimerResolution() => null;
    }

    [Fact]
    public async Task EngineDrawsAndStopsWhileASourceIsStillOpening()
    {
        var inputs = new PendingInputs();
        var engine = new LayoutPreviewEngine(inputs, _ => { }) { ViewSize = new(320, 180) };
        engine.Start();
        await Until(() => { bool drawn = false; engine.WithFrame(_ => drawn = true); return drawn && inputs.Screen.Waiting; });
        Assert.Contains("opening", engine.Status);
        engine.Stop();
        await engine.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(inputs.Screen.Disposed);
    }

    [Fact]
    public async Task EngineKeepsRunningWhenSourcesFail()
    {
        var engine = new LayoutPreviewEngine(new FakeInputs { ScreenFails = true, CameraFailure = "in use" }, _ => { }) { ViewSize = new(320, 180) };
        engine.Start();
        await Until(() => engine.Status.Contains("window is gone") && engine.Status.Contains("in use"));
        engine.Stop();
        await engine.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
