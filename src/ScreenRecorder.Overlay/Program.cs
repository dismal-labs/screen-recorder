using System.Globalization;
using ScreenRecorder.Core;
using ScreenRecorder.Core.Overlay;
using ScreenRecorder.Core.Tools;

const string Usage = """
    cursor-overlay <session-folder> [options]

    Renders mouse.csv into cursor-overlay.mov: a transparent video with the same size, frame rate,
    length and start timecode as screen.mov. Put it on the track above the screen in your editor.

    Options:
      --scale <n>          cursor size multiplier (default: the recorded display scaling, e.g. 1.5 at 150%)
      --codec <c>          png-builtin (default without ffmpeg; no external tools needed)
                           | prores4444 (default when ffmpeg is found) | animation | png (via ffmpeg)
                           | fusion (cursor.comp: a keyframed shape for DaVinci Resolve instead of a video)
      --key-every <s>      seconds between position keyframes with --codec fusion (default 1)
      --no-clicks          don't draw click ripples
      --no-held            don't draw the disc while a button is held
      --left-color <hex>   ARGB/RGB click colour for left button (default FFB300)
      --right-color <hex>  click colour for right button (default 2F8CFF)
      --ffmpeg <path>      ffmpeg executable (default: next to this tool, the recorder's download, then PATH)
      --preview <seconds>  write cursor-preview.png of one frame (over a checkerboard) instead of a video
      --version            print the version
    """;

if (args.Contains("--version")) { Console.WriteLine("cursor-overlay " + AppVersion.Display); return 0; }
if (args.Length == 0 || args.Contains("-h") || args.Contains("--help")) { Console.WriteLine(Usage); return 0; }

var folder = args[0];
var options = new CursorOverlayOptions { Scale = 0 }; // 0 = automatic
OverlayCodec? codec = null;
string? ffmpeg = FfmpegLocator.Locate(null, AppContext.BaseDirectory);
double? preview = null;
try
{
    for (int i = 1; i < args.Length; i++)
    {
        string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
        switch (args[i])
        {
            case "--scale": options.Scale = double.Parse(Next(), CultureInfo.InvariantCulture); break;
            case "--codec":
                codec = Next().ToLowerInvariant() switch
                {
                    "prores4444" or "prores" => OverlayCodec.ProRes4444,
                    "animation" or "qtrle" => OverlayCodec.QtAnimation,
                    "png" => OverlayCodec.PngMov,
                    "png-builtin" or "builtin" => OverlayCodec.PngBuiltin,
                    "fusion" => OverlayCodec.FusionComp,
                    var c => throw new ArgumentException($"unknown codec '{c}'"),
                };
                break;
            case "--key-every": options.KeyframeSeconds = double.Parse(Next(), CultureInfo.InvariantCulture); break;
            case "--no-clicks": options.ShowClicks = false; break;
            case "--no-held": options.ShowHeld = false; break;
            case "--left-color": options.LeftClickColor = ParseColor(Next()); break;
            case "--right-color": options.RightClickColor = ParseColor(Next()); break;
            case "--ffmpeg":
                ffmpeg = Next();
                if (!File.Exists(ffmpeg)) throw new ArgumentException($"ffmpeg not found at '{ffmpeg}'");
                break;
            case "--preview": preview = double.Parse(Next(), CultureInfo.InvariantCulture); break;
            default: throw new ArgumentException($"unknown option '{args[i]}'");
        }
    }

    if (preview is { } t)
    {
        var (_, src) = CursorOverlayExporter.LoadSession(folder);
        var png = Path.Combine(folder, "cursor-preview.png");
        CursorOverlayExporter.RenderPreview(src, options, t, png, checkerboard: true);
        Console.WriteLine(png);
        return 0;
    }

    var requested = codec ?? (ffmpeg is null ? OverlayCodec.PngBuiltin : OverlayCodec.ProRes4444);
    var effective = CursorOverlayExporter.EffectiveCodec(requested, ffmpeg is not null);
    if (effective != requested)
        Console.Error.WriteLine($"ffmpeg not found: writing PNG-in-MOV with the built-in encoder instead of {requested}.");
    var progress = new Progress<double>(p => Console.Write($"\rRendering cursor overlay… {p:P0}   "));
    var output = await CursorOverlayExporter.ExportSessionAsync(folder, ffmpeg, options, effective, progress);
    Console.WriteLine($"\rWrote {output}                  ");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("error: " + ex.Message);
    return 1;
}

static uint ParseColor(string hex)
{
    hex = hex.TrimStart('#');
    var v = uint.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
    return hex.Length <= 6 ? 0xFF000000 | v : v;
}
