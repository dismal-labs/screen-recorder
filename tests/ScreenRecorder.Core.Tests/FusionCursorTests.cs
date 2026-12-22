using System.Globalization;
using System.Text.RegularExpressions;
using ScreenRecorder.Core.Overlay;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Tests;

public class FusionCursorTests
{
    private static readonly FrameRate Rate = FrameRate.Fps60;

    /// <summary>Samples every 10 ms along <paramref name="at"/>.</summary>
    private static List<MouseRow> Samples(double seconds, Func<double, (double X, double Y)> at) =>
        Enumerable.Range(0, (int)(seconds * 100) + 1).Select(i => i / 100.0).Select(t => new MouseRow(t, "sample", "", at(t).X, at(t).Y)).ToList();

    private static OverlaySource Source(long frames) => new(1920, 1080, Rate, frames, Timecode.FromFrameCount(0, 60, false), "", 1.5);

    [Fact]
    public void SteadyMovementGetsOneKeyframePerSecond()
    {
        var path = new CursorPath(Samples(4, t => (t * 300, t * 200)));
        Assert.Equal([0, 60, 120, 180, 239], FusionCursorWriter.KeyFrames(path, Rate, 240, 1));
        Assert.Equal([0, 120, 239], FusionCursorWriter.KeyFrames(path, Rate, 240, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => FusionCursorWriter.KeyFrames(path, Rate, 240, 0));
    }

    [Fact]
    public void ClicksAndStopsGetTheirOwnKeyframes()
    {
        // Rests at 100, moves between 1.2 s and 1.5 s, rests at 700; pressed 2.25 s to 2.4 s.
        var rows = Samples(4, t => (t < 1.2 ? 100 : t < 1.5 ? 100 + (t - 1.2) * 2000 : 700, 500));
        rows.Add(new MouseRow(2.25, "down", "left", 700, 500));
        rows.Add(new MouseRow(2.4, "up", "left", 700, 500));
        var path = new CursorPath(rows.OrderBy(r => r.Time).ToList());
        var keys = FusionCursorWriter.KeyFrames(path, Rate, 240, 1);
        Assert.Equal([0, 60, 72, 90, 120, 135, 144, 180, 239], keys);

        // It doesn't drift while resting, and moves without overshooting.
        var spline = FusionCursorWriter.Smooth(keys, keys.Select(f => path.PositionAt(f / 60.0).X).ToList());
        double previous = 0;
        for (int f = 0; f < 240; f++)
        {
            double x = Evaluate(spline, f);
            Assert.True(x >= previous - 1e-6, $"frame {f} goes back");
            if (f is <= 72 or >= 90) Assert.Equal(path.PositionAt(f / 60.0).X, x, 3);
            previous = x;
        }
    }

    private static double Evaluate(IReadOnlyList<SplineKey> keys, double frame)
    {
        int i = Math.Max(0, keys.Count(k => k.Frame <= frame) - 1);
        if (i == keys.Count - 1) return keys[i].Value;
        var (a, b) = (keys[i], keys[i + 1]);
        double h = b.Frame - a.Frame, u = (frame - a.Frame) / h, v = 1 - u;
        return v * v * v * a.Value + 3 * v * v * u * (a.Value + a.SlopeOut * h / 3) + 3 * v * u * u * (b.Value - b.SlopeIn * h / 3) + u * u * u * b.Value;
    }

    private static string Block(string comp, string name)
    {
        var start = comp.IndexOf($"\t\t{name} = ", StringComparison.Ordinal);
        Assert.True(start >= 0, $"{name} is missing");
        return comp[start..comp.IndexOf("},\n\t\t", start + 1, StringComparison.Ordinal)];
    }

    private static List<(int Frame, double Value)> Keys(string comp, string name)
    {
        var start = comp.IndexOf($"\t\t{name} = BezierSpline", StringComparison.Ordinal);
        Assert.True(start >= 0, $"{name} is missing");
        return Regex.Matches(comp[start..comp.IndexOf("\t\t}, },\n", start, StringComparison.Ordinal)], @"\[(\d+)\] = \{ ([-\d.]+)")
            .Select(m => (int.Parse(m.Groups[1].Value), double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))).ToList();
    }

    [Fact]
    public void CompositionAnimatesTheArrowAndTheClicks()
    {
        var rows = Samples(4, _ => (480, 270));
        rows.AddRange([new(1, "down", "left", 480, 270), new(1.2, "down", "left", 480, 270), new(3, "down", "right", 480, 270)]);
        var comp = FusionCursorWriter.Build(Source(240), new CursorPath(rows.OrderBy(r => r.Time).ToList()), new CursorOverlayOptions { Scale = 0 });

        Assert.Equal(comp.Count(c => c == '{'), comp.Count(c => c == '}'));
        Assert.DoesNotContain("MediaIn", comp); // the clip it is put on must not show
        Assert.Contains("Rate = 60,", comp);
        Assert.Contains("Input = Input { SourceOp = \"Cursor\"", comp);
        Assert.Contains("Center = Input { SourceOp = \"CursorPosition\", Source = \"Value\", }, Size = Input { Value = 0.75, }", Block(comp, "Cursor"));
        Assert.All(Keys(comp, "CursorPositionX"), k => Assert.Equal(0.25, k.Value));
        Assert.All(Keys(comp, "CursorPositionY"), k => Assert.Equal(0.75, k.Value)); // from the bottom

        // The second click cuts the first ring short.
        Assert.Equal([(59, 0), (60, 0.9), (71, 0), (72, 0.9), (99, 0)], Keys(comp, "LeftClickOpacity"));
        Assert.Equal([(179, 0), (180, 0.9), (207, 0)], Keys(comp, "RightClickOpacity"));
        Assert.DoesNotContain("OtherClick", comp);
        Assert.Contains("Background = Input { SourceOp = \"RightClick\"", Block(comp, "Cursor"));

        var plain = FusionCursorWriter.Build(Source(240), new CursorPath(rows.OrderBy(r => r.Time).ToList()), new CursorOverlayOptions { ShowClicks = false });
        Assert.DoesNotContain("Click", plain);
        Assert.Contains("Background = Input { SourceOp = \"Canvas\"", Block(plain, "Cursor"));
    }

    [Fact]
    public void NumbersDontDependOnTheCulture()
    {
        var before = CultureInfo.CurrentCulture;
        var path = new CursorPath(Samples(2, t => (t * 333, t * 77)));
        var expected = FusionCursorWriter.Build(Source(120), path, new CursorOverlayOptions());
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal(expected, FusionCursorWriter.Build(Source(120), path, new CursorOverlayOptions()));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public async Task ExportWritesOnlyTheCompositionEvenWithoutFfmpeg()
    {
        var dir = Directory.CreateTempSubdirectory("sr-fusion-").FullName;
        try
        {
            File.WriteAllLines(Path.Combine(dir, "t_mouse.csv"),
                ["time_s,event,button,video_x,video_y", "0,sample,,20,20", "0.5,down,left,30,30"]);
            var json = new SessionManifest
            {
                FilePrefix = "t_", DurationSeconds = 1, Timecode = { MasterRate = "30/1" },
                Tracks =
                {
                    new() { Id = "screen", Kind = "video", Role = "screen", File = "t_screen.mov", Width = 64, Height = 48, Frames = 30, FrameRate = "30/1", StartTimecode = "00:00:00:00" },
                    new() { Id = "mouse", Kind = "mouse", File = "t_mouse.csv" },
                },
            }.ToJson();
            File.WriteAllText(Path.Combine(dir, "session.json"), json);
            var file = await CursorOverlayExporter.ExportSessionAsync(dir, null, new CursorOverlayOptions(), OverlayCodec.FusionComp);
            Assert.Equal("t_cursor.comp", Path.GetFileName(file));
            Assert.StartsWith("Composition {", File.ReadAllText(file));
            Assert.Equal(json, File.ReadAllText(Path.Combine(dir, "session.json")));
            Assert.Equal(3, Directory.GetFiles(dir).Length);
        }
        finally { Directory.Delete(dir, true); }
    }
}
