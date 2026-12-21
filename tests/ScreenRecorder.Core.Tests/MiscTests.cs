using System.Text.Json.Nodes;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.Core.Tests;

public class MouseTrackWriterTests
{
    [Fact]
    public void WritesRowsRelativeToCaptureArea()
    {
        var clock = new SessionClock(new FakeClock());
        clock.SetOrigin(1_000_000, DateTime.UtcNow);
        var sw = new StringWriter();
        var tc = Timecode.FromFrameCount(60L * 3600, 60, false); // 01:00:00:00
        var w = new MouseTrackWriter(sw, clock, FrameRate.Fps60, tc, () => new RectI(100, 200, 1280, 720), 1280, 720);

        Assert.False(w.Write(new MouseEvent(999_999, MouseEventKind.Sample, 0, 0)));            // before T0
        Assert.True(w.Write(new MouseEvent(1_000_000 + 5_000_000, MouseEventKind.Sample, 740, 560))); // 0.5 s
        Assert.True(w.Write(new MouseEvent(1_000_000 + 5_000_000, MouseEventKind.Down, 740, 560, MouseButton.Left)));
        Assert.True(w.Write(new MouseEvent(1_000_000 + 6_000_000, MouseEventKind.Wheel, 50, 50, WheelDelta: -120)));

        var lines = sw.ToString().TrimEnd().Split(Environment.NewLine);
        Assert.Equal(MouseTrackWriter.Header, lines[0]);
        Assert.Equal("0.500000,30,01:00:00:30,sample,,0,740,560,640,360,0.500000,0.500000,1,", lines[1]);
        Assert.EndsWith(",1,left", lines[2]);
        Assert.Equal("0.600000,36,01:00:00:36,wheel,,-120,50,50,-50,-150,-0.039063,-0.208333,0,left", lines[3]);
        Assert.Equal(3, w.Rows);
    }

    [Fact]
    public void StopsAtStopTime()
    {
        var clock = new SessionClock(new FakeClock());
        clock.SetOrigin(0, DateTime.UtcNow);
        clock.SetStop(100);
        var w = new MouseTrackWriter(new StringWriter(), clock, FrameRate.Fps30, default, () => new RectI(0, 0, 10, 10), 10, 10);
        Assert.True(w.Write(new MouseEvent(99, MouseEventKind.Sample, 1, 1)));
        Assert.False(w.Write(new MouseEvent(100, MouseEventKind.Sample, 1, 1)));
    }
}

public class ScaledMouseTrackTests
{
    [Fact]
    public void DesktopPointsAreScaledToVideoPixels()
    {
        var clock = new SessionClock(new FakeClock());
        clock.SetOrigin(0, DateTime.UtcNow);
        var sw = new StringWriter();
        // Retina display: 100x50 points recorded as 200x100 pixels.
        var w = new MouseTrackWriter(sw, clock, FrameRate.Fps60, default, () => new RectI(10, 20, 100, 50), 200, 100);
        w.Write(new MouseEvent(0, MouseEventKind.Sample, 60.5, 30.5));
        w.Write(new MouseEvent(0, MouseEventKind.Sample, 110, 30));
        var rows = sw.ToString().Split(Environment.NewLine);
        Assert.Equal(["60", "30", "101", "21", "0.505000", "0.210000", "1"], rows[1].Split(',')[6..13]);
        Assert.Equal("0", rows[2].Split(',')[12]); // right edge is outside
    }
}

public class DshowParserTests
{
    private const string NewStyle = """
        [dshow @ 000001f4c] "Integrated Camera" (video)
        [dshow @ 000001f4c]   Alternative name "@device_pnp_\\?\usb#vid_04f2&pid_b6ea"
        [dshow @ 000001f4c] "OBS Virtual Camera" (none)
        [dshow @ 000001f4c] "Cam Link 4K" (video)
        [dshow @ 000001f4c]   Alternative name "@device_pnp_\\?\usb#vid_0fd9"
        [dshow @ 000001f4c] "Microphone (Realtek(R) Audio)" (audio)
        dummy: Immediate exit requested
        """;

    private const string OldStyle = """
        [dshow @ 02cec400] DirectShow video devices (some may be both video and audio devices)
        [dshow @ 02cec400]  "USB2.0 HD UVC WebCam"
        [dshow @ 02cec400]     Alternative name "@device_pnp_abc"
        [dshow @ 02cec400] DirectShow audio devices
        [dshow @ 02cec400]  "Microphone Array"
        """;

    [Fact]
    public void ParsesNewStyleListing()
    {
        var d = DshowParser.ParseDevices(NewStyle);
        Assert.Equal(["Integrated Camera", "Cam Link 4K", "Microphone (Realtek(R) Audio)"], d.Select(x => x.Name));
        Assert.Equal("video", d[0].Kind);
        Assert.Equal("audio", d[2].Kind);
        Assert.StartsWith("@device_pnp_", d[0].AlternativeName);
    }

    [Fact]
    public void ParsesOldStyleListing()
    {
        var d = DshowParser.ParseDevices(OldStyle);
        Assert.Equal(2, d.Count);
        Assert.Equal(("USB2.0 HD UVC WebCam", "video"), (d[0].Name, d[0].Kind));
        Assert.Equal(("Microphone Array", "audio"), (d[1].Name, d[1].Kind));
    }

    [Fact]
    public void ParsesModesAndPicksBest()
    {
        const string opts = """
            [dshow @ 0] DirectShow video device options (from video devices)
            [dshow @ 0]  Pin "Capture" (alternative pin name "0")
            [dshow @ 0]   vcodec=mjpeg  min s=1920x1080 fps=5 max s=1920x1080 fps=30
            [dshow @ 0]   vcodec=mjpeg  min s=1280x720 fps=5 max s=1280x720 fps=60
            [dshow @ 0]   pixel_format=yuyv422  min s=1280x720 fps=5 max s=1280x720 fps=10
            [dshow @ 0]   pixel_format=yuyv422  min s=640x480 fps=5 max s=640x480 fps=30
            """;
        var modes = DshowParser.ParseVideoModes(opts);
        Assert.Equal(4, modes.Count);
        Assert.Equal(1920, modes[0].Width);
        var best = DshowParser.BestMode(modes, 1280, 720, FrameRate.Fps60);
        Assert.Equal("vcodec=mjpeg", best!.Format);
        var raw = DshowParser.BestMode(modes, 1280, 720, new FrameRate(10));
        Assert.Equal("pixel_format=yuyv422", raw!.Format);
    }
}

public class FfmpegArgsTests
{
    [Fact]
    public void RawEncodeIncludesRateTimecodeAndGop()
    {
        var job = new RawVideoEncodeJob(1920, 1080, new FrameRate(30000, 1001), EncoderPreset.ById("x264"),
            Timecode.FromFrameCount(107892, 30, true), new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc),
            "Screen", @"C:\out\screen.mov", "-tune \"film grain\"");
        var a = FfmpegArgs.ForRawEncode(job);
        Assert.Equal("30000/1001", a[a.IndexOf("-framerate") + 1]);
        Assert.Equal("1920x1080", a[a.IndexOf("-video_size") + 1]);
        Assert.Equal("01:00:00;00", a[a.IndexOf("-timecode") + 1]);
        Assert.Equal("30", a[a.IndexOf("-g") + 1]);
        Assert.Equal("film grain", a[a.IndexOf("-tune") + 1]);
        Assert.Equal(@"C:\out\screen.mov", a[^1]);
        // Frames arrive converted, so ffmpeg must neither convert them nor guess their colours.
        Assert.DoesNotContain("-vf", a);
        Assert.Equal("nv12", a[a.IndexOf("-pix_fmt") + 1]);
        Assert.Equal("nv12", a[a.LastIndexOf("-pix_fmt") + 1]);
        Assert.InRange(a.IndexOf("-colorspace"), 0, a.IndexOf("-i"));
    }

    [Theory]
    [InlineData(1920, 1080, "60", "p5")]
    [InlineData(3840, 2160, "30", "p5")]
    [InlineData(3840, 2160, "59.94", "p1")]
    public void NvencUsesItsFastPresetWhereTheOthersCantKeepUp(int width, int height, string fps, string preset)
    {
        foreach (var p in EncoderPreset.All.Where(p => p.Id.StartsWith("nvenc-")))
        {
            var a = FfmpegArgs.ForRawEncode(new RawVideoEncodeJob(width, height, FrameRate.Parse(fps), p, default, DateTime.UtcNow, "t", "o.mov"));
            Assert.Equal(preset, a[a.IndexOf("-preset") + 1]);
            a = FfmpegArgs.ForRawEncode(new RawVideoEncodeJob(width, height, FrameRate.Parse(fps), p, default, DateTime.UtcNow, "t", "o.mov", Live: false));
            Assert.Equal("p5", a[a.IndexOf("-preset") + 1]);
        }
    }

    [Theory]
    [InlineData("nvenc-h264", 3840, null, true)]
    [InlineData("nvenc-h264", 3840, "-pix_fmt yuv444p", false)]
    [InlineData("x264", 1920, "-vf hflip", false)]
    [InlineData("x264", 1921, null, false)]
    [InlineData("prores-hq", 1920, null, false)]
    [InlineData("ffv1", 1920, null, false)]
    public void OnlyPlain420PresetsArePipedAsNv12(string preset, int width, string? extra, bool nv12)
    {
        var job = new RawVideoEncodeJob(width, 1080, FrameRate.Fps60, EncoderPreset.All.First(p => p.Id == preset), default, DateTime.UtcNow, "t", "o.mov", extra);
        Assert.Equal(nv12, FfmpegArgs.PipesNv12(job));
        var a = FfmpegArgs.ForRawEncode(job);
        Assert.Equal(nv12 ? "nv12" : "bgra", a[a.IndexOf("-pix_fmt") + 1]);
    }

    [Fact]
    public void LosslessPresetSkipsYuvConversion()
    {
        var job = new RawVideoEncodeJob(100, 100, FrameRate.Fps30, EncoderPreset.ById("ffv1"), default, DateTime.UtcNow, "t", "o.mkv");
        Assert.DoesNotContain("-vf", FfmpegArgs.ForRawEncode(job));
    }

    [Theory]
    [InlineData("simple", "simple")]
    [InlineData("has space", "\"has space\"")]
    [InlineData("video=Cam \"1\"", "\"video=Cam \\\"1\\\"\"")]
    [InlineData(@"C:\dir with space\", "\"C:\\dir with space\\\\\"")]
    [InlineData("", "\"\"")]
    public void QuotesForWindows(string arg, string expected) => Assert.Equal(expected, FfmpegArgs.Quote(arg));

    [Fact]
    public void CameraArgs()
    {
        var a = FfmpegArgs.ForDshowCameraToRaw("Cam Link 4K", 1920, 1080, FrameRate.Fps30, true, "vcodec=mjpeg");
        Assert.Equal("video=Cam Link 4K", a[a.IndexOf("-i") + 1]);
        Assert.Equal("mjpeg", a[a.IndexOf("-vcodec") + 1]);
        Assert.Equal("pipe:1", a[^1]);
    }
}

public class SessionTests
{
    [Fact]
    public void SettingsRoundTripAndValidate()
    {
        var s = new RecordingSettings();
        s.Cameras.Add(new CameraSettings { DeviceName = "Cam", FrameRate = "29.97" });
        s.Audio.Devices.Add(new AudioDeviceSelection { DeviceId = "{id}", Name = "Speakers", Loopback = true });
        var back = RecordingSettings.FromJson(s.ToJson());
        Assert.Equal("29.97", back.Cameras[0].FrameRate);
        Assert.True(back.Audio.Devices[0].Loopback);
        Assert.Empty(back.Validate());

        back.Screen.FrameRate = "nope";
        back.Cameras[0].Width = 1281;
        Assert.Equal(2, back.Validate().Count);
    }

    [Fact]
    public void Geometry()
    {
        Assert.Equal((1280, 720), CaptureGeometry.EvenSize(1281, 721));
        var monitors = new List<RectI> { new(0, 0, 1920, 1080), new(1920, 0, 2560, 1440) };
        Assert.Equal(1, CaptureGeometry.BestMonitorIndex(new RectI(1800, 100, 800, 600), monitors));
        Assert.Equal(new RectI(1920, 100, 680, 600), CaptureGeometry.ClampRegionToMonitor(new RectI(1800, 100, 800, 600), monitors[1]));
        Assert.Null(CaptureGeometry.ClampRegionToMonitor(new RectI(5000, 0, 10, 10), monitors[0]));
    }

    [Fact]
    public void SanitizesFileNames()
    {
        Assert.Equal("Speakers_(Realtek_R_Audio)", FileNames.Sanitize("Speakers (Realtek|R| Audio)"));
        Assert.Equal("untitled", FileNames.Sanitize("::"));
    }

    [Fact]
    public void OtioTimelineStacksTracksAtMasterStart()
    {
        var m = new SessionManifest
        {
            Project = "Demo",
            DurationSeconds = 10,
            Timecode = { OriginSeconds = 3600, MasterRate = "60/1", MasterStart = "01:00:00:00" },
            Tracks =
            {
                new() { Id = "screen", Kind = "video", File = "screen.mov", Name = "Screen" },
                new() { Id = "cam1", Kind = "video", File = "camera-1.mov", Name = "Camera" },
                new() { Id = "a1", Kind = "audio", File = "audio-1.wav", Name = "System" },
                new() { Id = "mouse", Kind = "mouse", File = "mouse.csv", Name = "Mouse" },
            },
        };
        var json = JsonNode.Parse(OtioWriter.Build(m, Path.GetTempPath(), FrameRate.Fps60))!;
        Assert.Equal("Timeline.1", (string?)json["OTIO_SCHEMA"]);
        Assert.Equal(216000, (double)json["global_start_time"]!["value"]!);
        var tracks = json["tracks"]!["children"]!.AsArray();
        Assert.Equal(3, tracks.Count);
        Assert.Equal("Audio", (string?)tracks[2]!["kind"]);
        var clip = tracks[0]!["children"]![0]!;
        Assert.Equal(600, (double)clip["source_range"]!["duration"]!["value"]!);
        Assert.StartsWith("file://", (string?)clip["media_reference"]!["target_url"]);
    }

    private static SessionManifest CameraTake(params (int W, int H)[] cameras)
    {
        var m = new SessionManifest
        {
            DurationSeconds = 10, CameraOverlay = new(),
            Timecode = { OriginSeconds = 3600, MasterRate = "60/1" },
            Tracks = { new() { Id = "screen", Kind = "video", Role = "screen", File = "screen.mov", Name = "Screen", Width = 1920, Height = 1080 } },
        };
        for (int i = 0; i < cameras.Length; i++)
            m.Tracks.Add(new() { Id = $"camera-{i + 1}", Kind = "video", Role = "camera", File = $"camera-{i + 1}.mov", Name = $"Cam{i + 1}", Width = cameras[i].W, Height = cameras[i].H });
        return m;
    }

    private static List<string?> Names(SessionManifest m) =>
        JsonNode.Parse(OtioWriter.Build(m, Path.GetTempPath(), FrameRate.Fps60))!["tracks"]!["children"]!.AsArray().Select(t => (string?)t!["name"]).ToList();

    [Fact]
    public void CircleCameraIsAForegroundClipDirectlyAboveItsMatte()
    {
        var m = CameraTake((1280, 720), (640, 480));
        Assert.Equal(["Screen", "Cam1 (circle matte)", "Cam1", "Cam2 (circle matte)", "Cam2"], Names(m));

        var text = OtioWriter.Build(m, Path.GetTempPath(), FrameRate.Fps60);
        var tracks = JsonNode.Parse(text)!["tracks"]!["children"]!.AsArray();
        JsonNode Fx(int track, int i) => tracks[track]!["children"]![0]!["effects"]![i]!["metadata"]!["Resolve_OTIO"]!;
        Assert.Empty(tracks[0]!["children"]![0]!["effects"]!.AsArray());
        Assert.Equal(28, (int)Fx(1, 2)["Parameters"]![0]!["Parameter Value"]!); // Alpha
        Assert.Equal(27, (int)Fx(2, 2)["Parameters"]![0]!["Parameter Value"]!); // Foreground
        Assert.Equal(Fx(1, 0).ToJsonString(), Fx(2, 0).ToJsonString());         // same transform
        Assert.Contains("\"Default Parameter Value\": 1.0", text);              // Doubles keep their decimal point

        var matte = tracks[1]!["children"]![0]!;
        Assert.Equal(0, (double)matte["source_range"]!["start_time"]!["value"]!);
        Assert.Equal(600, (double)matte["source_range"]!["duration"]!["value"]!);
    }

    [Theory]
    [InlineData(1280, 720, 1920, 1080)]
    [InlineData(640, 480, 1920, 1080)]
    [InlineData(1080, 1920, 1920, 1080)]
    [InlineData(1920, 1080, 1080, 1920)]
    public void CirclePlacementPutsTheCircleInTheCorner(int cw, int ch, int tw, int th)
    {
        var o = new CameraOverlaySettings { SizePercent = 20, MarginPercent = 5, TimelineWidth = tw, TimelineHeight = th };
        double fit = Math.Min((double)tw / cw, (double)th / ch), w = cw * fit, h = ch * fit;
        for (int i = 0; i < 2; i++)
        {
            var p = CameraPlacement.Circle(o, cw, ch, i);
            double d = Math.Min(w, h) * p.Zoom, x = tw / 2.0 + p.Pan * w, y = th / 2.0 - p.Tilt * h;
            Assert.Equal(0.20 * th, d, 6);
            Assert.Equal(tw - 0.05 * th - i * 0.25 * th, x + d / 2, 6);
            Assert.Equal(th - 0.05 * th, y + d / 2, 6);
        }
    }

    [Fact]
    public void CamerasStayFullFrameWithoutScreenOrWhenTurnedOff()
    {
        var cameraOnly = CameraTake((1280, 720));
        cameraOnly.Tracks.RemoveAt(0);
        Assert.Equal(["Cam1"], Names(cameraOnly));

        var off = CameraTake((1280, 720));
        off.CameraOverlay!.Style = CameraOverlayStyle.FullFrame;
        Assert.Equal(["Screen", "Cam1"], Names(off));

        var old = CameraTake((1280, 720));
        old.CameraOverlay = null; // session.json from an older version
        Assert.Equal(["Screen", "Cam1"], Names(old));
    }

    [Fact]
    public void TakesShareNoMediaNames()
    {
        // Resolve reuses media of the same name and timecode, from whatever folder.
        static HashSet<string> Media(DateTime at)
        {
            var m = CameraTake((1920, 1080));
            m.FilePrefix = FileNames.TakePrefix(at);
            foreach (var t in m.Tracks) t.File = m.FilePrefix + t.File;
            var names = JsonNode.Parse(OtioWriter.Build(m, Path.GetTempPath(), FrameRate.Fps60))!["tracks"]!["children"]!.AsArray()
                .Select(t => (string)t!["children"]![0]!["media_reference"]!["name"]!).Append(OtioWriter.FileName(m)).ToHashSet();
            Assert.Equal(4, names.Count); // screen, matte, camera, timeline
            return names;
        }
        var at = new DateTime(2026, 12, 21, 17, 45, 6);
        Assert.Empty(Media(at).Intersect(Media(at.AddSeconds(1))));
        Assert.Contains("20261221_174506_camera-1_circle-matte.png", Media(at));
        Assert.Equal("timeline.otio", OtioWriter.FileName(new SessionManifest())); // older takes keep their names
    }

    [Fact]
    public async Task WritesMatteNextToTimelineAndKeepsLayoutInManifest()
    {
        var dir = Directory.CreateTempSubdirectory("sr-otio-").FullName;
        try
        {
            var m = SessionManifest.FromJson(CameraTake((64, 48)).ToJson());
            Assert.Equal(CameraOverlayStyle.CircleBottomRight, m.CameraOverlay!.Style);
            await OtioWriter.WriteAsync(Path.Combine(dir, "timeline.otio"), m, dir, FrameRate.Fps60);
            var png = File.ReadAllBytes(Path.Combine(dir, "camera-1_circle-matte.png"));
            Assert.Equal(64, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
            Assert.Equal(48, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
            Assert.Equal(6, png[25]); // RGBA
        }
        finally { Directory.Delete(dir, true); }
    }
}

public class MouseTrackFileTests
{
    [Fact]
    public void SortsStablyByTime()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(path, [MouseTrackWriter.Header, "0.200000,a", "0.100000,b", "0.200000,c", "0.050000,d"]);
            MouseTrackFile.SortByTime(path);
            Assert.Equal([MouseTrackWriter.Header, "0.050000,d", "0.100000,b", "0.200000,a", "0.200000,c"], File.ReadAllLines(path));
        }
        finally { File.Delete(path); }
    }
}

public class ValidationTests
{
    [Fact]
    public void CameraOnlyTakeIsValidEvenWithMouseTrackTicked()
    {
        var s = new RecordingSettings { Screen = { Enabled = false }, Mouse = { Enabled = true } };
        s.Cameras.Add(new CameraSettings { DeviceName = "Cam" });
        Assert.Empty(s.Validate());
    }

    [Fact]
    public void MouseAloneIsNotARecording()
    {
        var s = new RecordingSettings { Screen = { Enabled = false }, Mouse = { Enabled = true } };
        Assert.Single(s.Validate());
    }
}

public class EncoderPresetTests
{
    [Fact]
    public void ProRes4444KeepsFullChroma()
    {
        var a = FfmpegArgs.ForRawEncode(new RawVideoEncodeJob(1920, 1080, FrameRate.Fps60, EncoderPreset.ById("prores-4444"),
            default, DateTime.UtcNow, "s", "s.mov"));
        Assert.Equal("yuv444p10le", a[a.IndexOf("-pix_fmt", a.IndexOf("-c:v")) + 1]);
    }
}
