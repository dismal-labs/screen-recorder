using System.Text.Json;
using System.Text.Json.Nodes;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Core.Session;

/// <summary>
/// Writes an OpenTimelineIO (.otio) timeline with every video and audio track stacked at the same start,
/// using the master timecode as the timeline's global start. DaVinci Resolve, Avid (via adapters),
/// Hiero/Nuke Studio and OTIO tooling can import it directly.
/// </summary>
public static class OtioWriter
{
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

        JsonObject Clip(SessionManifest.TrackInfo t)
        {
            var abs = Path.GetFullPath(Path.Combine(sessionFolder, t.File));
            var url = new Uri(abs).AbsoluteUri;
            return new JsonObject
            {
                ["OTIO_SCHEMA"] = "Clip.1",
                ["name"] = t.Name,
                ["source_range"] = Range(originFrames, durationFrames),
                ["effects"] = new JsonArray(),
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

        JsonObject Track(string name, string kind, SessionManifest.TrackInfo t) => new()
        {
            ["OTIO_SCHEMA"] = "Track.1",
            ["name"] = name,
            ["kind"] = kind,
            ["source_range"] = null,
            ["effects"] = new JsonArray(),
            ["markers"] = new JsonArray(),
            ["enabled"] = true,
            ["metadata"] = new JsonObject(),
            ["children"] = new JsonArray(Clip(t)),
        };

        var children = new JsonArray();
        // Video track order = stacking order (first is bottom): screen, cursor overlay above it, then cameras.
        static int VideoOrder(SessionManifest.TrackInfo t) => t.Role switch { "screen" => 0, "cursor-overlay" => 1, _ => 2 };
        foreach (var t in manifest.Tracks.Where(t => t.Kind == "video" && t.Error is null).OrderBy(VideoOrder))
            children.Add(Track(t.Name, "Video", t));
        foreach (var t in manifest.Tracks.Where(t => t.Kind == "audio" && t.Error is null))
            children.Add(Track(t.Name, "Audio", t));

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
