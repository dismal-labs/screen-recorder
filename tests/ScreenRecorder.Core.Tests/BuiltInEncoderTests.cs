using System.IO.Compression;
using ScreenRecorder.Core.Overlay;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Tools;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.Core.Tests;

public class Nv12ConverterTests
{
    private static byte[] Solid(int w, int h, byte r, byte g, byte b)
    {
        var f = new byte[w * h * 4];
        for (int i = 0; i < f.Length; i += 4) { f[i] = b; f[i + 1] = g; f[i + 2] = r; f[i + 3] = 255; }
        return f;
    }

    [Theory]
    // Standard BT.709 limited-range values for 8-bit full-range RGB inputs.
    [InlineData(255, 255, 255, 235, 128, 128)]
    [InlineData(0, 0, 0, 16, 128, 128)]
    [InlineData(255, 0, 0, 63, 102, 240)]
    [InlineData(0, 255, 0, 173, 42, 26)]
    [InlineData(0, 0, 255, 32, 240, 118)]
    [InlineData(255, 255, 0, 219, 16, 138)]
    [InlineData(0, 255, 255, 188, 154, 16)]
    [InlineData(255, 0, 255, 78, 214, 230)]
    [InlineData(128, 128, 128, 126, 128, 128)]
    public void KnownColours(byte r, byte g, byte b, byte y, byte cb, byte cr)
    {
        Assert.Equal((y, cb, cr), Nv12Converter.Reference(r, g, b));
        const int w = 4, h = 2;
        var nv12 = new byte[Nv12Converter.BufferSize(w, h)];
        Nv12Converter.Convert(Solid(w, h, r, g, b), w, h, nv12);
        Assert.All(nv12[..(w * h)], v => Assert.Equal(y, v));
        for (int i = w * h; i < nv12.Length; i += 2)
        {
            Assert.Equal(cb, nv12[i]);
            Assert.Equal(cr, nv12[i + 1]);
        }
    }

    [Fact]
    public void MatchesReferenceWithinOneForRandomColours()
    {
        var rng = new Random(7);
        var px = new byte[4];
        var nv12 = new byte[Nv12Converter.BufferSize(2, 2)];
        for (int i = 0; i < 5000; i++)
        {
            rng.NextBytes(px);
            var frame = Solid(2, 2, px[0], px[1], px[2]);
            Nv12Converter.Convert(frame, 2, 2, nv12);
            var (y, cb, cr) = Nv12Converter.Reference(px[0], px[1], px[2]);
            Assert.InRange(nv12[0] - y, -1, 1);
            Assert.InRange(nv12[4] - cb, -1, 1);
            Assert.InRange(nv12[5] - cr, -1, 1);
        }
    }

    [Fact]
    public void ChromaIsTheAverageOfEach2x2Block()
    {
        // Left 2x2 block: two white, two black pixels -> mid grey chroma = 128; right block: red/blue mix.
        var f = new byte[4 * 2 * 4];
        void Set(int x, int y, byte r, byte g, byte b) { int o = (y * 4 + x) * 4; f[o] = b; f[o + 1] = g; f[o + 2] = r; f[o + 3] = 255; }
        Set(0, 0, 255, 255, 255); Set(1, 0, 0, 0, 0); Set(0, 1, 0, 0, 0); Set(1, 1, 255, 255, 255);
        Set(2, 0, 255, 0, 0); Set(3, 0, 255, 0, 0); Set(2, 1, 0, 0, 255); Set(3, 1, 0, 0, 255);
        var nv12 = new byte[Nv12Converter.BufferSize(4, 2)];
        Nv12Converter.Convert(f, 4, 2, nv12);
        Assert.Equal([235, 16, 16, 235], new[] { nv12[0], nv12[1], nv12[4], nv12[5] });
        Assert.Equal([128, 128], nv12[8..10]);
        var (_, cb, cr) = Nv12Converter.Reference(128, 0, 128); // average of red and blue
        Assert.InRange(nv12[10] - cb, -1, 1);
        Assert.InRange(nv12[11] - cr, -1, 1);
    }

    [Fact]
    public unsafe void StridedParallelConversionEqualsPackedSerial()
    {
        const int w = 642, h = 362, pitch = 704;
        var rng = new Random(3);
        var src = new byte[w * h * 4];
        rng.NextBytes(src);
        var packed = new byte[Nv12Converter.BufferSize(w, h)];
        fixed (byte* s = src)
        fixed (byte* d = packed)
            Nv12Converter.Convert(s, w * 4, w, h, d, w, d + w * h, w, parallel: false);

        var pitched = new byte[pitch * h + pitch * h / 2];
        fixed (byte* s = src)
        fixed (byte* d = pitched)
            Nv12Converter.Convert(s, w * 4, w, h, d, pitch, d + pitch * h, pitch, parallel: true);
        for (int y = 0; y < h; y++)
            Assert.Equal(packed.AsSpan(y * w, w).ToArray(), pitched.AsSpan(y * pitch, w).ToArray());
        for (int y = 0; y < h / 2; y++)
            Assert.Equal(packed.AsSpan(w * h + y * w, w).ToArray(), pitched.AsSpan(pitch * h + y * pitch, w).ToArray());
    }

    [Fact]
    public void OddSizesDuplicateTheEdge()
    {
        var nv12 = new byte[Nv12Converter.BufferSize(3, 3)];
        Assert.Equal(9 + 2 * 2 * 2, nv12.Length);
        Nv12Converter.Convert(Solid(3, 3, 255, 0, 0), 3, 3, nv12);
        Assert.All(nv12[..9], v => Assert.Equal(63, v));
        Assert.Equal([102, 240, 102, 240, 102, 240, 102, 240], nv12[9..]);
    }
}

public class PngEncoderTests
{
    [Theory]
    [InlineData(true, PngFilter.None)]
    [InlineData(true, PngFilter.Sub)]
    [InlineData(true, PngFilter.Up)]
    [InlineData(false, PngFilter.Sub)]
    [InlineData(false, PngFilter.Up)]
    public void RoundTripsThroughAnIndependentDecoder(bool alpha, PngFilter filter)
    {
        const int w = 37, h = 11;
        var bgra = new byte[w * h * 4];
        new Random(w * h + (int)filter).NextBytes(bgra);
        if (!alpha) for (int i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
        var png = PngWriter.EncodeBgra(w, h, bgra, alpha, CompressionLevel.Fastest, filter);
        var (dw, dh, ct, decoded) = PngTestDecoder.Decode(png);
        Assert.Equal((w, h, alpha ? 6 : 2), (dw, dh, ct));
        Assert.Equal(bgra, decoded);
    }

    [Fact]
    public void TransparentFramesAreTiny()
    {
        var png = PngWriter.EncodeBgra(1920, 1080, new byte[1920 * 1080 * 4], alpha: true);
        Assert.True(png.Length < 40_000, $"{png.Length} bytes");
    }
}

public class CameraModeTests
{
    [Theory]
    [InlineData(0x3231564Eu, "NV12")]
    [InlineData(0x32595559u, "YUY2")]
    [InlineData(0x47504A4Du, "MJPG")]
    [InlineData(0x34363248u, "H264")]
    [InlineData(22u, "RGB32")]
    [InlineData(20u, "RGB24")]
    [InlineData(21u, "ARGB32")]
    [InlineData(0x00000001u, "0x00000001")]
    public void SubtypeNames(uint data1, string name) => Assert.Equal(name, CameraModes.SubtypeName(data1));

    private static readonly List<CameraMode> Modes =
    [
        new("MJPG", 1920, 1080, 30, 1),
        new("YUY2", 1920, 1080, 5, 1),
        new("NV12", 1280, 720, 30, 1),
        new("MJPG", 1280, 720, 60, 1),
        new("YUY2", 1280, 720, 10, 1),
        new("YUY2", 640, 480, 30, 1),
        new("NV12", 640, 480, 30000, 1001),
    ];

    [Fact]
    public void BestPrefersExactSizeEnoughFpsAndUncompressed()
    {
        Assert.Equal(new CameraMode("NV12", 1280, 720, 30, 1), CameraModes.Best(Modes, 1280, 720, FrameRate.Fps30));
        Assert.Equal(new CameraMode("MJPG", 1280, 720, 60, 1), CameraModes.Best(Modes, 1280, 720, FrameRate.Fps60));
        Assert.Equal(new CameraMode("MJPG", 1920, 1080, 30, 1), CameraModes.Best(Modes, 1920, 1080, FrameRate.Fps30));
        Assert.Equal(new CameraMode("NV12", 640, 480, 30000, 1001), CameraModes.Best(Modes, 640, 480, new FrameRate(30000, 1001)));
        Assert.Equal(new CameraMode("MJPG", 1920, 1080, 30, 1), CameraModes.Best(Modes, 1920, 1080, FrameRate.Fps60)); // fastest of that size
        Assert.Equal(new CameraMode("NV12", 1280, 720, 30, 1), CameraModes.Best(Modes, 800, 600, FrameRate.Fps30));    // smallest larger
        Assert.Equal(new CameraMode("MJPG", 1920, 1080, 30, 1), CameraModes.Best(Modes, 3840, 2160, FrameRate.Fps30)); // largest
        Assert.Null(CameraModes.Best([], 640, 480, FrameRate.Fps30));
    }

    [Fact]
    public void SortKeyAndText()
    {
        var sorted = CameraModes.Sort(Modes.Concat([Modes[0]]));
        Assert.Equal(Modes.Count, sorted.Count);
        Assert.Equal(new CameraMode("MJPG", 1920, 1080, 30, 1), sorted[0]);
        var m = new CameraMode("NV12", 640, 480, 30000, 1001);
        Assert.Equal("640x480 @ 29.97 fps (NV12)", m.ToString());
        Assert.Equal("29.97", m.FpsText);
        Assert.True(FrameRate.TryParse(m.FpsText, out var r) && r == new FrameRate(30000, 1001));
        Assert.Equal(m, CameraModes.ByKey(Modes, m.Key));
        Assert.True(new CameraMode("MJPG", 1, 1, 1, 1).IsCompressed);
        Assert.False(m.IsCompressed);
    }
}

public class BgraScalerTests
{
    [Fact]
    public void SameSizeCopiesAndForcesOpaque()
    {
        var src = new byte[4 * 2 * 4];
        new Random(1).NextBytes(src);
        var dst = new byte[src.Length];
        BgraScaler.Letterbox(src, 4, 2, 16, dst, 4, 2);
        for (int i = 0; i < src.Length; i++) Assert.Equal(i % 4 == 3 ? 255 : src[i], dst[i]);
    }

    [Fact]
    public void WiderSourceGetsBarsTopAndBottom()
    {
        // 8x2 red into 4x4: content 4x1 (rounded) centred vertically.
        var src = new byte[8 * 2 * 4];
        for (int i = 0; i < src.Length; i += 4) { src[i + 2] = 200; src[i + 3] = 255; }
        var dst = new byte[4 * 4 * 4];
        BgraScaler.Letterbox(src, 8, 2, 32, dst, 4, 4);
        byte R(int x, int y) => dst[(y * 4 + x) * 4 + 2];
        byte A(int x, int y) => dst[(y * 4 + x) * 4 + 3];
        Assert.Equal(0, R(0, 0));
        Assert.Equal(255, A(0, 0));
        Assert.Equal(200, R(0, 1));
        Assert.Equal(200, R(3, 1));
        Assert.Equal(0, R(2, 2));
        Assert.Equal(0, R(2, 3));
    }

    [Fact]
    public void DownscaleKeepsUniformColour()
    {
        var src = new byte[64 * 48 * 4];
        for (int i = 0; i < src.Length; i += 4) { src[i] = 10; src[i + 1] = 20; src[i + 2] = 30; }
        var dst = new byte[32 * 24 * 4];
        BgraScaler.Letterbox(src, 64, 48, 256, dst, 32, 24);
        for (int i = 0; i < dst.Length; i += 4) Assert.Equal([10, 20, 30, 255], dst[i..(i + 4)]);
    }
}

public class BuiltInPresetTests
{
    [Fact]
    public void BuiltInsComeFirstAndIdsAreUnique()
    {
        var firstFfmpeg = EncoderPreset.All.ToList().FindIndex(p => p.RequiresFfmpeg);
        Assert.All(EncoderPreset.All.Take(firstFfmpeg), p => Assert.True(p.IsBuiltIn));
        Assert.All(EncoderPreset.All.Skip(firstFfmpeg), p => Assert.True(p.RequiresFfmpeg));
        Assert.Equal(EncoderPreset.All.Count, EncoderPreset.All.Select(p => p.Id).Distinct().Count());
        Assert.Equal(EncoderBackend.PngMov, EncoderPreset.ById("png").Backend);
    }

    [Theory]
    [InlineData(DesktopPlatform.Windows, true, "mf-h264")]
    [InlineData(DesktopPlatform.Windows, false, "mf-h264")]
    [InlineData(DesktopPlatform.MacOS, false, "vt-h264")]
    [InlineData(DesktopPlatform.Linux, true, "x264")]
    [InlineData(DesktopPlatform.Linux, false, "png")]
    public void DefaultPerPlatform(DesktopPlatform platform, bool ffmpeg, string id)
    {
        var p = EncoderPreset.DefaultFor(platform, ffmpeg);
        Assert.Equal(id, p.Id);
        Assert.Contains(p, EncoderPreset.For(platform));
        if (!ffmpeg) Assert.False(p.RequiresFfmpeg);
    }

    [Fact]
    public void PresetsAreLimitedToTheirPlatform()
    {
        Assert.All(EncoderPreset.For(DesktopPlatform.Linux), p => Assert.NotEqual(EncoderBackend.Native, p.Backend));
        Assert.DoesNotContain(EncoderPreset.For(DesktopPlatform.MacOS), p => p.Id.StartsWith("mf-") || p.Id.Contains("nvenc"));
        Assert.DoesNotContain(EncoderPreset.For(DesktopPlatform.Windows), p => p.Id.StartsWith("vt-"));
        // Settings copied from another OS fall back to this one's default.
        Assert.Equal(EncoderPreset.Default, EncoderPreset.ById(OperatingSystem.IsWindows() ? "vt-h264" : "mf-h264"));
        Assert.Equal(EncoderPreset.Default, EncoderPreset.ById("no-such-preset"));
    }

    [Fact]
    public void DisplayNameMarksFfmpegPresetsWhenMissing()
    {
        var x264 = EncoderPreset.ById("x264");
        Assert.EndsWith("[needs ffmpeg]", x264.DisplayNameFor(false));
        Assert.Equal(x264.DisplayName, x264.DisplayNameFor(true));
        var png = EncoderPreset.ById("png");
        Assert.Equal(png.DisplayName, png.DisplayNameFor(false));
    }

    [Fact]
    public void BitrateScalesWithPixelsAndIsClamped()
    {
        var p = EncoderPreset.DefaultFor(DesktopPlatform.Windows);
        Assert.Equal((long)(0.15 * 1920 * 1080 * 60), p.BitrateFor(1920, 1080, 60));
        Assert.Equal(4_000_000, p.BitrateFor(320, 240, 15));
        Assert.Equal(200_000_000, p.BitrateFor(7680, 4320, 120));
    }

    [Fact]
    public void ValidationReportsFfmpegPresetsOnlyWhenFfmpegIsMissing()
    {
        var s = new RecordingSettings();
        Assert.Equal(EncoderPreset.Default.Id, s.Screen.EncoderPreset);
        s.Screen.EncoderPreset = "png";
        Assert.Equal(OverlayCodec.PngBuiltin, s.Mouse.OverlayCodec);
        Assert.Empty(s.Validate(ffmpegAvailable: false));

        s.Screen.EncoderPreset = "prores-4444";
        s.Cameras.Add(new CameraSettings { DeviceName = "Cam", EncoderPreset = "x264" });
        Assert.Empty(s.Validate(ffmpegAvailable: true));
        var errors = s.Validate(ffmpegAvailable: false);
        Assert.Equal(2, errors.Count);
        Assert.Contains("needs ffmpeg", errors[0]);
        Assert.Contains("Cam", errors[1]);
    }

    [Fact]
    public void OldSettingsFilesStillLoad()
    {
        var s = RecordingSettings.FromJson("""
            { "screen": { "encoderPreset": "x264" }, "cameras": [ { "deviceName": "Cam", "inputFormat": "vcodec=mjpeg" } ],
              "mouse": { "overlayCodec": "proRes4444" } }
            """);
        Assert.Equal("x264", s.Screen.EncoderPreset);
        Assert.Equal("Cam", s.Cameras[0].Key);
        Assert.Equal(OverlayCodec.ProRes4444, s.Mouse.OverlayCodec);
        s.Cameras[0].SymbolicLink = @"\\?\usb#vid_046d";
        Assert.Equal(@"\\?\usb#vid_046d", s.Cameras[0].Key);
        Assert.DoesNotContain("\"key\"", s.ToJson());
    }

    [Fact]
    public void OverlayFallsBackToBuiltInWithoutFfmpeg()
    {
        Assert.Equal(OverlayCodec.PngBuiltin, CursorOverlayExporter.EffectiveCodec(OverlayCodec.ProRes4444, ffmpegAvailable: false));
        Assert.Equal(OverlayCodec.ProRes4444, CursorOverlayExporter.EffectiveCodec(OverlayCodec.ProRes4444, ffmpegAvailable: true));
        Assert.Equal(OverlayCodec.PngBuiltin, CursorOverlayExporter.EffectiveCodec(OverlayCodec.PngBuiltin, ffmpegAvailable: true));
    }

    [Fact]
    public void LocatorFindsFfmpegOnPathOrReturnsNull()
    {
        var dir = Directory.CreateTempSubdirectory("sr-loc-").FullName;
        var empty = Directory.CreateTempSubdirectory("sr-loc-empty-").FullName;
        try
        {
            Assert.Null(FfmpegLocator.Locate(null, empty, pathVariable: empty, installDir: empty));
            var exe = Path.Combine(dir, FfmpegLocator.ExeName);
            File.WriteAllText(exe, "");
            Assert.Equal(exe, FfmpegLocator.Locate(null, empty, pathVariable: string.Join(Path.PathSeparator, empty, dir), installDir: empty));
            Assert.Equal(exe, FfmpegLocator.Locate(null, dir, pathVariable: "", installDir: empty));
            Assert.Equal(exe, FfmpegLocator.Locate(exe, empty, pathVariable: "", installDir: empty));
        }
        finally
        {
            Directory.Delete(dir, true);
            Directory.Delete(empty, true);
        }
    }
}

public class BuiltInOverlayExportTests
{
    private const string Header = "time_s,frame,timecode,event,button,wheel_delta,screen_x,screen_y,video_x,video_y,norm_x,norm_y,inside,buttons_down";

    [Fact]
    public async Task ExportsPngMovWithAlphaAndTimecodeWithoutFfmpeg()
    {
        var dir = Directory.CreateTempSubdirectory("sr-overlay-builtin-").FullName;
        try
        {
            File.WriteAllLines(Path.Combine(dir, "mouse.csv"),
                [Header, "0.000000,0,x,sample,,0,20,20,20,20,0,0,1,", "0.500000,0,x,down,left,0,30,30,30,30,0,0,1,left"]);
            var m = new SessionManifest
            {
                DurationSeconds = 1, Timecode = { MasterRate = "30000/1001" },
                Tracks =
                {
                    new() { Id = "screen", Kind = "video", Role = "screen", File = "screen.mov", Name = "Screen", Width = 64, Height = 48,
                        Frames = 30, FrameRate = "30000/1001", StartTimecode = "01:00:00;00", DurationSeconds = 1.001 },
                    new() { Id = "mouse", Kind = "mouse", File = "mouse.csv", Name = "Mouse" },
                },
            };
            File.WriteAllText(Path.Combine(dir, "session.json"), m.ToJson());

            var output = await CursorOverlayExporter.ExportSessionAsync(dir, ffmpeg: null, new CursorOverlayOptions { Scale = 1 }, OverlayCodec.ProRes4444);

            var file = MovFile.Read(output);
            var video = file.TrakWithHandler("vide");
            var stsd = video.Get("mdia/minf/stbl/stsd");
            Assert.Equal("png ", stsd.FourCC(12));
            Assert.Equal(32, stsd.U16(8 + 82));
            var samples = MovFile.Samples(video);
            Assert.Equal(30, samples.Count);
            var (w, h, ct, bgra) = PngTestDecoder.Decode(file.ReadAt(samples[0].Offset, samples[0].Size));
            Assert.Equal((64, 48, 6), (w, h, ct));
            Assert.Equal(0, bgra[(5 * 64 + 5) * 4 + 3]);               // transparent background
            Assert.True(bgra[(30 * 64 + 22) * 4 + 3] > 200);          // opaque cursor body near (20,20)

            var tmcd = file.TrakWithHandler("tmcd");
            var tcSample = MovFile.Samples(tmcd).Single();
            Assert.Equal(107892u, System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(file.ReadAt(tcSample.Offset, 4)));
            Assert.Equal(0x3u, tmcd.Get("mdia/minf/stbl/stsd").U32(8 + 20));

            var manifest = SessionManifest.FromJson(File.ReadAllText(Path.Combine(dir, "session.json")));
            var track = manifest.Tracks.Single(t => t.Id == "cursor-overlay");
            Assert.Equal("PngBuiltin", track.Encoder);
            Assert.Contains("built-in", track.EncoderName);
        }
        finally { Directory.Delete(dir, true); }
    }
}
