using ScreenRecorder.Core.Overlay;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Tests;

public class OverlayTests
{
    private const string Header = "time_s,frame,timecode,event,button,wheel_delta,screen_x,screen_y,video_x,video_y,norm_x,norm_y,inside,buttons_down";

    private static List<MouseRow> Rows(params string[] lines) => MouseTrackReader.Parse(new[] { Header }.Concat(lines));

    private static string Row(double t, string ev, string button, int x, int y) =>
        $"{t:0.000000},0,00:00:00:00,{ev},{button},0,{x},{y},{x},{y},0,0,1,";

    [Fact]
    public void ReaderFindsColumnsByNameAndSorts()
    {
        var rows = Rows(Row(0.2, "sample", "", 5, 6), Row(0.1, "down", "left", 1, 2));
        Assert.Equal(0.1, rows[0].Time);
        Assert.Equal(("down", "left", 1.0, 2.0), (rows[0].Event, rows[0].Button, rows[0].X, rows[0].Y));
    }

    [Fact]
    public void PathInterpolatesAndHoldsAcrossGaps()
    {
        var path = new CursorPath(Rows(Row(0, "sample", "", 0, 0), Row(0.1, "sample", "", 100, 50), Row(2.0, "sample", "", 500, 500)));
        Assert.Equal((50.0, 25.0), path.PositionAt(0.05));
        Assert.Equal((0.0, 0.0), path.PositionAt(0.05, interpolate: false));
        Assert.Equal((100.0, 50.0), path.PositionAt(1.0)); // gap > 0.25 s: hold
        Assert.Equal((500.0, 500.0), path.PositionAt(9));
        Assert.Equal((0.0, 0.0), path.PositionAt(-1));
    }

    [Fact]
    public void HoldsSpanDownToUp()
    {
        var path = new CursorPath(Rows(Row(1, "down", "left", 0, 0), Row(2, "up", "left", 0, 0), Row(3, "down", "right", 0, 0)));
        Assert.Equal([(1.0, 2.0, "left"), (3.0, double.MaxValue, "right")], path.Holds);
        Assert.Equal(2, path.Clicks.Count);
    }

    private static byte A(byte[] f, int w, int x, int y) => f[(y * w + x) * 4 + 3];
    private static byte G(byte[] f, int w, int x, int y) => f[(y * w + x) * 4 + 1];

    [Fact]
    public void DrawsArrowAtHotspotAndClearsWhenItMoves()
    {
        const int w = 200, h = 120;
        var path = new CursorPath(Rows(Row(0, "sample", "", 50, 40), Row(0.1, "sample", "", 150, 80)));
        var r = new CursorOverlayRenderer(w, h, path, new CursorOverlayOptions { Interpolate = false });
        var f = new byte[w * h * 4];

        r.RenderFrame(0, f);
        Assert.True(A(f, w, 52, 50) > 200, "body is opaque");
        Assert.True(G(f, w, 52, 50) > 200, "body is white");
        Assert.True(A(f, w, 50, 40) > 100, "tip touches hotspot");
        Assert.True(G(f, w, 49, 45) < 60 && A(f, w, 49, 45) > 100, "outline is dark");
        Assert.Equal(0, A(f, w, 10, 10));
        Assert.Equal(0, A(f, w, 70, 40));

        r.RenderFrame(0.1, f);
        Assert.Equal(0, A(f, w, 52, 50)); // old position cleared
        Assert.True(A(f, w, 152, 90) > 200);
        Assert.Equal(f.Length / 4, CountTransparent(f) + CountOpaqueish(f));
    }

    private static int CountTransparent(byte[] f) { int n = 0; for (int i = 3; i < f.Length; i += 4) if (f[i] == 0) n++; return n; }
    private static int CountOpaqueish(byte[] f) { int n = 0; for (int i = 3; i < f.Length; i += 4) if (f[i] != 0) n++; return n; }

    [Fact]
    public void ClickRippleAppearsThenFades()
    {
        const int w = 200, h = 200;
        var path = new CursorPath(Rows(Row(0, "sample", "", 100, 100), Row(1.0, "down", "left", 100, 100), Row(1.05, "up", "left", 100, 100)));
        var opts = new CursorOverlayOptions { ShowHeld = false };
        var r = new CursorOverlayRenderer(w, h, path, opts);
        var f = new byte[w * h * 4];

        int RingPixels() { int n = 0; for (int y = 0; y < h; y++) for (int x = 0; x < w; x++) { if (Math.Abs(x - 100) < 30 && Math.Abs(y - 100) < 30 && x >= 98 && y >= 98 && x < 115 && y < 122) continue; if (A(f, w, x, y) > 0) n++; } return n; }

        r.RenderFrame(0.9, f);
        Assert.Equal(0, RingPixels());
        r.RenderFrame(1.15, f);
        Assert.True(RingPixels() > 50);
        int amberPixel = 0;
        for (int i = 0; i < f.Length; i += 4) if (f[i + 3] > 0 && f[i + 2] > 200 && f[i + 1] > 120 && f[i] < 80) amberPixel++;
        Assert.True(amberPixel > 0, "left click ripple is amber");
        r.RenderFrame(1.5, f);
        Assert.Equal(0, RingPixels());
    }

    [Fact]
    public void ClipsAtFrameEdges()
    {
        const int w = 64, h = 48;
        var path = new CursorPath(Rows(Row(0, "sample", "", 60, 45), Row(0.5, "down", "left", -5, -5)));
        var r = new CursorOverlayRenderer(w, h, path, new CursorOverlayOptions { Scale = 3 });
        var f = new byte[w * h * 4];
        r.RenderFrame(0, f);
        r.RenderFrame(0.6, f); // ring centred off-frame
    }

    [Fact]
    public void FfmpegArgsCarryAlphaAndTimecode()
    {
        var tc = Timecode.FromFrameCount(216000, 60, false);
        var a = CursorOverlayExporter.FfmpegArgs(1920, 1080, FrameRate.Fps60, tc, OverlayCodec.ProRes4444, "o.mov");
        Assert.Equal("yuva444p10le", a[a.IndexOf("-pix_fmt", a.IndexOf("-c:v")) + 1]);
        Assert.Equal("4444", a[a.IndexOf("-profile:v") + 1]);
        Assert.Equal("01:00:00:00", a[a.IndexOf("-timecode") + 1]);
        Assert.Contains("argb", CursorOverlayExporter.FfmpegArgs(8, 8, FrameRate.Fps30, tc, OverlayCodec.QtAnimation, "o.mov"));
    }

    [Fact]
    public void PreviewWritesPngAndOtioPutsOverlayAboveScreen()
    {
        var dir = Directory.CreateTempSubdirectory("sr-overlay-").FullName;
        try
        {
            File.WriteAllLines(Path.Combine(dir, "mouse.csv"), [Header, Row(0, "sample", "", 20, 20), Row(0.5, "down", "left", 30, 30)]);
            var m = new SessionManifest
            {
                DurationSeconds = 1, Timecode = { MasterRate = "30/1" },
                Tracks =
                {
                    new() { Id = "camera-1", Kind = "video", Role = "camera", File = "camera-1.mov", Name = "Cam" },
                    new() { Id = "screen", Kind = "video", Role = "screen", File = "screen.mov", Name = "Screen", Width = 64, Height = 48, Frames = 30, FrameRate = "30/1", StartTimecode = "00:00:00:00" },
                    new() { Id = "mouse", Kind = "mouse", File = "mouse.csv", Name = "Mouse" },
                },
            };
            File.WriteAllText(Path.Combine(dir, "session.json"), m.ToJson());
            var (_, src) = CursorOverlayExporter.LoadSession(dir);
            Assert.Equal((64, 48, 30L), (src.Width, src.Height, src.Frames));

            var png = Path.Combine(dir, "p.png");
            CursorOverlayExporter.RenderPreview(src, new CursorOverlayOptions(), 0.6, png, checkerboard: true);
            var bytes = File.ReadAllBytes(png);
            Assert.Equal(0x89, bytes[0]);
            Assert.Equal("IHDR", System.Text.Encoding.ASCII.GetString(bytes, 12, 4));

            m.Tracks.Add(new() { Id = "cursor-overlay", Kind = "video", Role = "cursor-overlay", File = "cursor-overlay.mov", Name = "Cursor overlay" });
            var otio = System.Text.Json.Nodes.JsonNode.Parse(OtioWriter.Build(m, dir, FrameRate.Fps30))!;
            var names = otio["tracks"]!["children"]!.AsArray().Select(t => (string?)t!["name"]).ToList();
            Assert.Equal(["Screen", "Cursor overlay", "Cam"], names);
        }
        finally { Directory.Delete(dir, true); }
    }
}
