using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Session;

/// <summary>
/// Writes an OpenTimelineIO (.otio) timeline with every video and audio track stacked at the same start,
/// using the master timecode as the timeline's global start. DaVinci Resolve, Avid (via adapters),
/// Hiero/Nuke Studio and OTIO tooling can import it directly.
///
/// With <see cref="CameraOverlayStyle.CircleBottomRight"/> cameras also carry DaVinci Resolve's own Inspector
/// settings ("Resolve Effect" blocks, the form Resolve reads and writes; other tools ignore them). They only place the
/// picture: OTIO can't hold a Fusion comp, so the circle itself (an Ellipse mask on the clip's MediaIn) is added after
/// importing by "resolve/ScreenRecorder Circle Cameras.lua".
/// </summary>
public static class OtioWriter
{
    private const int ScaleFit = 2;

    public static Task WriteAsync(string path, SessionManifest manifest, string sessionFolder, FrameRate masterRate, CancellationToken ct = default) =>
        File.WriteAllTextAsync(path, Build(manifest, sessionFolder, masterRate), ct);

    /// <summary>An overlay needs a picture below it, so camera-only takes stay full frame.</summary>
    private static bool IsCircle(SessionManifest m, SessionManifest.TrackInfo t) =>
        m.CameraOverlay is { Style: CameraOverlayStyle.CircleBottomRight, TimelineWidth: > 0, TimelineHeight: > 0 }
        && t is { Kind: "video", Role: "camera", Error: null, Width: > 0, Height: > 0 }
        && m.Tracks.Any(s => s is { Kind: "video", Role: "screen", Error: null });

    // Resolve is strict about types: a Double must be written with a decimal point.
    private static JsonNode Dbl(double v) => JsonNode.Parse(v.ToString("0.0#######", CultureInfo.InvariantCulture))!;

    private static JsonObject Param(string id, JsonNode value, JsonNode usual, string type, (double Min, double Max)? range = null)
    {
        var p = new JsonObject
        {
            ["Default Parameter Value"] = usual,
            ["Key Frames"] = new JsonObject(),
            ["Parameter ID"] = id,
            ["Parameter Value"] = value,
            ["Variant Type"] = type,
        };
        if (range is { } r) (p["minValue"], p["maxValue"]) = (Dbl(r.Min), Dbl(r.Max));
        return p;
    }

    private static JsonObject ResolveEffect(string name, int type, params JsonNode[] parameters) => new()
    {
        ["OTIO_SCHEMA"] = "Effect.1",
        ["metadata"] = new JsonObject
        {
            ["Resolve_OTIO"] = new JsonObject
            {
                ["Display Type"] = 1,
                ["Effect Name"] = name,
                ["Enabled"] = true,
                ["Name"] = name,
                ["Parameters"] = new JsonArray(parameters),
                ["Type"] = type,
            },
        },
        ["name"] = "",
        ["effect_name"] = "Resolve Effect",
    };

    private static JsonArray ResolveEffects(CameraPlacement p) =>
    [
        ResolveEffect("Transform", 2,
            Param("transformationZoomX", Dbl(p.Zoom), Dbl(1), "Double", (0, 100)),
            Param("transformationZoomY", Dbl(p.Zoom), Dbl(1), "Double", (0, 100)),
            Param("transformationPan", Dbl(p.Pan), Dbl(0), "Double", (-4, 4)),
            Param("transformationTilt", Dbl(p.Tilt), Dbl(0), "Double", (-4, 4))),
        // The placement assumes a fitted picture, whatever the project's input scaling is.
        ResolveEffect("Retime and Scaling", 22, Param("scale", ScaleFit, 0, "UInt")),
    ];

    public static string Build(SessionManifest manifest, string sessionFolder, FrameRate masterRate)
    {
        double rate = masterRate.Value;
        double originFrames = Math.Floor(manifest.Timecode.OriginSeconds * rate + 1e-7);
        double durationFrames = Math.Round(manifest.DurationSeconds * rate);

        JsonObject Rt(double value) => new()
        {
            ["OTIO_SCHEMA"] = "RationalTime.1",
            ["rate"] = rate,
            ["value"] = value,
        };

        JsonObject Range(double start, double duration) => new()
        {
            ["OTIO_SCHEMA"] = "TimeRange.1",
            ["duration"] = Rt(duration),
            ["start_time"] = Rt(start),
        };

        JsonObject Clip(SessionManifest.TrackInfo t, JsonArray? effects = null)
        {
            var abs = Path.GetFullPath(Path.Combine(sessionFolder, t.File));
            var url = new Uri(abs).AbsoluteUri;
            return new JsonObject
            {
                ["OTIO_SCHEMA"] = "Clip.1",
                ["name"] = t.Name,
                ["source_range"] = Range(originFrames, durationFrames),
                ["effects"] = effects ?? new JsonArray(),
                ["markers"] = new JsonArray(),
                ["enabled"] = true,
                ["metadata"] = new JsonObject
                {
                    ["screen_recorder"] = new JsonObject
                    {
                        ["track_id"] = t.Id,
                        ["role"] = t.Role,
                        ["relative_path"] = t.File.Replace('\\', '/'),
                        ["start_timecode"] = t.StartTimecode,
                    },
                },
                ["media_reference"] = new JsonObject
                {
                    ["OTIO_SCHEMA"] = "ExternalReference.1",
                    ["name"] = Path.GetFileName(t.File),
                    ["target_url"] = url,
                    ["available_range"] = Range(originFrames, durationFrames),
                    ["available_image_bounds"] = null,
                    ["metadata"] = new JsonObject(),
                },
            };
        }

        JsonObject Track(string name, string kind, JsonObject clip) => new()
        {
            ["OTIO_SCHEMA"] = "Track.1",
            ["name"] = name,
            ["kind"] = kind,
            ["source_range"] = null,
            ["effects"] = new JsonArray(),
            ["markers"] = new JsonArray(),
            ["enabled"] = true,
            ["metadata"] = new JsonObject(),
            ["children"] = new JsonArray(clip),
        };

        var children = new JsonArray();
        // Video track order = stacking order (first is bottom): screen, cursor overlay above it, then cameras.
        static int VideoOrder(SessionManifest.TrackInfo t) => t.Role switch { "screen" => 0, "cursor-overlay" => 1, _ => 2 };
        int circles = 0;
        foreach (var t in manifest.Tracks.Where(t => t.Kind == "video" && t.Error is null).OrderBy(VideoOrder))
        {
            if (!IsCircle(manifest, t))
            {
                children.Add(Track(t.Name, "Video", Clip(t)));
                continue;
            }
            var place = CameraPlacement.Circle(manifest.CameraOverlay!, t.Width!.Value, t.Height!.Value, circles++);
            children.Add(Track(t.Name, "Video", Clip(t, ResolveEffects(place))));
        }
        foreach (var t in manifest.Tracks.Where(t => t.Kind == "audio" && t.Error is null))
            children.Add(Track(t.Name, "Audio", Clip(t)));

        var timeline = new JsonObject
        {
            ["OTIO_SCHEMA"] = "Timeline.1",
            ["name"] = string.IsNullOrEmpty(manifest.Project) ? Path.GetFileName(sessionFolder.TrimEnd('/', '\\')) : manifest.Project,
            ["global_start_time"] = Rt(originFrames),
            ["metadata"] = new JsonObject
            {
                ["screen_recorder"] = new JsonObject
                {
                    ["t0_utc"] = manifest.Clock.T0Utc.ToString("O"),
                    ["master_rate"] = manifest.Timecode.MasterRate,
                    ["master_start_timecode"] = manifest.Timecode.MasterStart,
                },
            },
            ["tracks"] = new JsonObject
            {
                ["OTIO_SCHEMA"] = "Stack.1",
                ["name"] = "tracks",
                ["source_range"] = null,
                ["effects"] = new JsonArray(),
                ["markers"] = new JsonArray(),
                ["enabled"] = true,
                ["metadata"] = new JsonObject(),
                ["children"] = children,
            },
        };
        return timeline.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
