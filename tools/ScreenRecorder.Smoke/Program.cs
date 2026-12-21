// Headless check of a platform backend: lists devices, or records a short take through the real
// RecordingSession and verifies the result. Used by CI and for testing without the UI.
using System.Globalization;
using ScreenRecorder.Core.Layout;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Overlay;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Transcription;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Recording;

const string Usage = """
    sr-smoke list
    sr-smoke encode <folder>      (a synthetic clip through every built-in encoder)
    sr-smoke preview [the options of record]   (layouts as PNG files in --out)
    sr-smoke record [--seconds 3] [--fps 30] [--screen monitor|window:<title part>|region:x,y,w,h|none]
                    [--encoder <preset id>] [--cursor] [--system-audio] [--mic] [--camera] [--no-mouse]
                    [--raw-moves] [--overlay] [--transcribe <model id or file>] [--out <folder>]
    """;

void Log(string m) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff}  {m}");

using var backend = PlatformBackend.Create();
Log($"Backend: {backend.Name}");
foreach (var n in backend.Capabilities.Notes) Log("note: " + n);
var ffmpeg = backend.LocateFfmpeg(null);
Log($"ffmpeg: {ffmpeg ?? "not found"}");

if (args is ["list"])
{
    void Section<T>(string title, Func<IReadOnlyList<T>> items)
    {
        Console.WriteLine($"── {title}");
        try { foreach (var i in items()) Console.WriteLine("   " + i); }
        catch (Exception ex) { Console.WriteLine($"   failed: {ex.Message}"); }
    }
    Section("Monitors", backend.Monitors);
    Section("Windows", () => backend.Windows());
    Section("Output devices", () => backend.AudioDevices(true));
    Section("Input devices", () => backend.AudioDevices(false));
    Section("Cameras", backend.Cameras);
    Section("Encoders", () => backend.EncoderPresets.Select(p => $"{p.Id}: {p.DisplayNameFor(ffmpeg is not null)}").ToList());
    return 0;
}
if (args is ["encode", var dir])
{
    Directory.CreateDirectory(dir);
    const int w = 1280, h = 720, frames = 90;
    var rate = FrameRate.Parse("29.97");
    bool ok = true;
    foreach (var preset in backend.EncoderPresets.Where(p => p.Backend != EncoderBackend.Ffmpeg))
    {
        var path = Path.Combine(dir, $"{preset.Id}.mov");
        try
        {
            var job = new MovOutputJob(w, h, rate, Timecode.FromSeconds(3600, rate, dropFrame: false), DateTime.UtcNow, preset.Id, path);
            if (preset.Backend == EncoderBackend.Native) backend.ProbeNativeEncoder(job, preset, Log);
            using var sink = preset.Backend == EncoderBackend.Native ? backend.CreateNativeEncoder(job, preset, Log) : new PngMovFrameSink(job, alpha: false);
            sink.Start();
            // Colour bars (checkable after decoding) with a moving white block.
            var frame = new byte[w * h * 4];
            for (int n = 0; n < frames; n++)
            {
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int bar = x * 4 / w, o = (y * w + x) * 4;
                    bool block = y is >= 600 and < 664 && x >= n * 8 && x < n * 8 + 64;
                    frame[o] = (byte)(block || bar == 2 ? 255 : 0);     // B
                    frame[o + 1] = (byte)(block || bar == 1 ? 255 : 0); // G
                    frame[o + 2] = (byte)(block || bar == 0 ? 255 : 0); // R
                    if (bar == 3 && !block) frame[o] = frame[o + 1] = frame[o + 2] = 128;
                    frame[o + 3] = 255;
                }
                sink.WriteFrame(frame);
            }
            bool done = sink.Complete(TimeSpan.FromSeconds(60)) && sink.Error is null && sink.FramesEncoded == frames;
            ok &= done;
            Log($"{(done ? "OK" : "FAILED")}  {preset.Id}: {sink.Description}, {sink.FramesEncoded} of {frames} frames, {new FileInfo(path).Length} bytes {sink.Error}");
        }
        catch (Exception ex) { ok = false; Log($"FAILED  {preset.Id}: {ex.Message}"); }
    }
    return ok ? 0 : 1;
}
if (args.Length == 0 || args[0] is not ("record" or "preview")) { Console.WriteLine(Usage); return 2; }

var s = new RecordingSettings { OutputFolder = Path.Combine(Path.GetTempPath(), "sr-smoke") };
s.Screen.FrameRate = "30";
s.Screen.EncoderPreset = EncoderPreset.DefaultFor(EncoderPreset.CurrentPlatform, ffmpeg is not null).Id;
double seconds = 3;
string screen = "monitor";
bool overlay = false;
for (int i = 1; i < args.Length; i++)
{
    string Next() => ++i < args.Length ? args[i] : throw new ArgumentException($"{args[i - 1]} needs a value");
    switch (args[i])
    {
        case "--seconds": seconds = double.Parse(Next(), CultureInfo.InvariantCulture); break;
        case "--fps": s.Screen.FrameRate = Next(); break;
        case "--screen": screen = Next(); break;
        case "--encoder": s.Screen.EncoderPreset = Next(); break;
        case "--cursor": s.Screen.CaptureCursor = true; break;
        case "--no-mouse": s.Mouse.Enabled = false; break;
        case "--raw-moves": s.Mouse.RecordRawMoves = true; break;
        case "--overlay": overlay = true; break;
        case "--transcribe":
            var model = Next();
            s.Transcription = new() { Enabled = true, Sources = TranscriptionSources.All, Model = model, CustomModelPath = model };
            if (File.Exists(model)) s.Transcription.Model = WhisperModel.CustomId;
            break;
        case "--out": s.OutputFolder = Path.GetFullPath(Next()); break;
        case "--system-audio": AddAudio(true); break;
        case "--mic": AddAudio(false); break;
        case "--camera":
            var cam = backend.Cameras().FirstOrDefault() ?? throw new InvalidOperationException("There is no camera.");
            s.Cameras.Add(new CameraSettings { DeviceName = cam.Name, SymbolicLink = cam.Id, Width = 640, Height = 480, EncoderPreset = s.Screen.EncoderPreset });
            break;
        default: Console.WriteLine(Usage); return 2;
    }
}

void AddAudio(bool loopback)
{
    var d = backend.AudioDevices(loopback).FirstOrDefault() ?? throw new InvalidOperationException($"There is no audio {(loopback ? "output" : "input")} device.");
    s.Audio.Devices.Add(new AudioDeviceSelection { DeviceId = d.Id, Name = d.Name, Loopback = loopback });
}

ScreenTarget? target = null;
if (screen == "none") s.Screen.Enabled = false;
else if (screen.StartsWith("window:"))
{
    var part = screen[7..];
    var w = backend.Windows().FirstOrDefault(w => backend.Capabilities.SystemPicker || w.Title.Contains(part, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"No window title contains '{part}'.");
    target = new ScreenTarget(CaptureSourceKind.Window, null, w, null);
}
else if (screen.StartsWith("region:"))
{
    var v = screen[7..].Split(',').Select(int.Parse).ToArray();
    target = new ScreenTarget(CaptureSourceKind.Region, null, null, new RectI(v[0], v[1], v[2], v[3]));
}
else target = new ScreenTarget(CaptureSourceKind.Monitor, backend.Monitors()[0], null, null);
if (target is not null) s.Screen.Source = target.Kind;

foreach (var p in s.Validate(ffmpeg is not null)) { Log("invalid: " + p); return 2; }
foreach (var p in backend.CheckPermissions(s)) Log("permission: " + p);

if (args[0] == "preview")
{
    var engine = new LayoutPreviewEngine(backend.CreatePreviewInputs(target, s, ffmpeg, Log), Log) { ViewSize = new(1280, 720), TileSize = new(320, 180) };
    int drawn = 0;
    engine.FrameReady += _ => Interlocked.Increment(ref drawn);
    engine.Start();
    await Task.Delay(TimeSpan.FromSeconds(seconds));
    Log($"{drawn} pictures in {seconds} s: {engine.Status}");
    Directory.CreateDirectory(s.OutputFolder);
    engine.WithFrame(f => PngWriter.WriteBgra(Path.Combine(s.OutputFolder, "view.png"), f.Width, f.Height, f.Pixels));
    for (int i = 0; i < LayoutPreset.All.Count; i++)
        engine.WithTile(i, f => PngWriter.WriteBgra(Path.Combine(s.OutputFolder, $"{LayoutPreset.All[i].Id}.png"), f.Width, f.Height, f.Pixels));
    engine.Stop();
    bool released = await Task.WhenAny(engine.Completion, Task.Delay(10_000)) == engine.Completion;
    Log(released && drawn > 0 ? "OK  devices released" : "FAILED  " + (released ? "nothing was drawn" : "devices were not released"));
    return released && drawn > 0 ? 0 : 1;
}

var failures = new List<string>();
SessionManifest manifest;
string folder;
try
{
    using var session = backend.CreateSession(s, target, ffmpeg, Log);
    folder = session.Folder;
    await session.StartAsync(CancellationToken.None);
    await Task.Delay(TimeSpan.FromSeconds(seconds));
    var st = session.Status();
    Log($"{st.Phase} {st.Elapsed:mm\\:ss\\.f} {st.Timecode}  " + string.Join(", ", st.Tracks.Select(t => $"{t.Id}: {t.CountText}")));
    manifest = await session.StopAsync();
}
catch (Exception ex)
{
    Log("FAILED: " + ex);
    return 1;
}

foreach (var t in manifest.Tracks)
{
    long count = t.Frames ?? t.SampleFrames ?? t.Rows ?? 0;
    long size = new FileInfo(Path.Combine(folder, t.File)).Length;
    Log($"{t.Id}: {t.File} {t.Width}x{t.Height} count={count} duration={t.DurationSeconds:0.000} late={t.LateFrames} repeated={t.DuplicatedFrames} {t.EncoderName} {size} bytes");
    if (t.Alignment is { } a) Log("   " + string.Join(" ", a.Select(kv => $"{kv.Key}={kv.Value}")));
    if (t.Error is not null) failures.Add($"{t.Id}: {t.Error}");
    if (t.Kind != "mouse" && Math.Abs(t.DurationSeconds - manifest.DurationSeconds) > 0.05)
        failures.Add($"{t.Id}: {t.DurationSeconds:0.000} s long, the session {manifest.DurationSeconds:0.000} s");
    if (t.Kind is not ("mouse" or "transcript") && count == 0) failures.Add($"{t.Id}: empty");
}
foreach (var w in manifest.Warnings) Log("warning: " + w);
if (s.Audio.Devices.Count != manifest.Tracks.Count(t => t.Kind == "audio")) failures.Add("an audio track is missing");
if (overlay)
{
    var file = await CursorOverlayExporter.ExportSessionAsync(folder, null, new CursorOverlayOptions(), OverlayCodec.PngBuiltin);
    Log($"overlay: {file}");
}
foreach (var f in failures) Log("FAILED: " + f);
Log($"{(failures.Count == 0 ? "OK" : "FAILED")}  {folder}");
return failures.Count == 0 ? 0 : 1;
