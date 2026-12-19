using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using ScreenRecorder.App.Audio;
using ScreenRecorder.App.Capture;
using ScreenRecorder.App.Input;
using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.App.Recording;

/// <summary>What to capture for the screen track, resolved from live handles chosen in the UI.</summary>
public sealed record ScreenTarget(CaptureSourceKind Kind, MonitorTarget? Monitor, WindowTarget? Window, RectI? Region);

/// <summary>
/// Orchestrates one take. Sequence:
/// 1. arm all sources (screen capture, cameras, audio devices) so they are live;
/// 2. choose a session origin T0 slightly in the future (optionally on a whole wall-clock second);
/// 3. derive every track's start timecode from T0, start the encoders and WAV writers;
/// 4. video pacers emit frame N at T0+N/fps, audio is aligned so sample N is at T0+N/rate, the mouse
///    track is timestamped on the same clock;
/// 5. on stop, a single stop instant is shared by all tracks so they end together.
/// </summary>
public sealed class RecordingSession : IDisposable
{
    private readonly RecordingSettings _s;
    private readonly ScreenTarget? _target;
    private readonly string? _ffmpeg; // optional: only the ffmpeg encoder presets use it
    private readonly Action<string> _log;
    private readonly List<VideoTrackRecorder> _video = [];
    private readonly List<(VideoTrackRecorder Rec, CameraSettings Cam)> _cameraTracks = [];
    private readonly List<AudioTrackRecorder> _audio = [];
    private readonly List<string> _warnings = [];
    private MouseRecorder? _mouse;
    private VideoTrackRecorder? _screen;
    private RectI _screenArea;
    private Func<RectI>? _screenAreaProvider;
    private double _originSeconds;
    private bool _started, _stopped, _timerResolutionRaised;

    public SessionClock Clock { get; } = new(StopwatchClock.Instance);
    public string Folder { get; }
    public FrameRate MasterRate { get; }
    public Timecode MasterStart { get; private set; }

    public RecordingSession(RecordingSettings settings, ScreenTarget? target, string? ffmpeg, Action<string> log)
    {
        _s = settings;
        _target = target;
        _ffmpeg = ffmpeg;
        _log = log;
        Folder = Path.Combine(settings.OutputFolder, FileNames.SessionFolderName(DateTime.Now, settings.Project));
        MasterRate = settings.Screen.Enabled ? FrameRate.Parse(settings.Screen.FrameRate)
            : settings.Cameras.Count > 0 ? FrameRate.Parse(settings.Cameras[0].FrameRate)
            : FrameRate.Fps30;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        // 1 ms scheduler resolution so frame pacers and the mouse sampler wake on time (default is ~15.6 ms).
        _timerResolutionRaised = Native.NativeMethods.timeBeginPeriod(1) == 0;
        try
        {
            await Task.Run(() => Arm(ct), ct);
            await WaitForSourcesAsync(ct);
            BeginAtOrigin();
            _started = true;
            var wait = TimeSpan.FromSeconds(Math.Max(0, (double)(Clock.T0 - Clock.Clock.Now) / Clock.Frequency));
            await Task.Delay(wait, ct);
        }
        catch
        {
            Abort();
            throw;
        }
    }

    private void Arm(CancellationToken ct)
    {
        // Screen
        if (_s.Screen.Enabled)
        {
            if (_target is null) throw new InvalidOperationException("No screen capture target selected.");
            if (!WgcFrameSource.IsSupported) throw new PlatformNotSupportedException("Windows.Graphics.Capture is not supported (requires Windows 10 1903+).");
            var rate = FrameRate.Parse(_s.Screen.FrameRate);
            WgcFrameSource src;
            switch (_target.Kind)
            {
                case CaptureSourceKind.Monitor:
                {
                    var m = _target.Monitor ?? throw new InvalidOperationException("No monitor selected.");
                    var item = WinRtInterop.CreateItemForMonitor(m.Handle);
                    var (w, h) = CaptureGeometry.EvenSize(item.Size.Width, item.Size.Height);
                    src = new WgcFrameSource(item, w, h, null, _s.Screen.CaptureCursor, _s.Screen.HideCaptureBorder);
                    _screenArea = m.Bounds with { Width = w, Height = h };
                    _screenAreaProvider = () => _screenArea;
                    break;
                }
                case CaptureSourceKind.Window:
                {
                    var win = _target.Window ?? throw new InvalidOperationException("No window selected.");
                    var item = WinRtInterop.CreateItemForWindow(win.Handle);
                    var (w, h) = CaptureGeometry.EvenSize(item.Size.Width, item.Size.Height);
                    src = new WgcFrameSource(item, w, h, null, _s.Screen.CaptureCursor, _s.Screen.HideCaptureBorder);
                    var initial = CaptureTargets.WindowBounds(win.Handle) ?? new RectI(0, 0, w, h);
                    _screenArea = initial with { Width = w, Height = h };
                    var last = _screenArea;
                    _screenAreaProvider = () =>
                    {
                        if (CaptureTargets.WindowBounds(win.Handle) is { } b) last = b with { Width = w, Height = h };
                        return last;
                    };
                    break;
                }
                default:
                {
                    var region = _target.Region ?? throw new InvalidOperationException("No region selected.");
                    var monitors = CaptureTargets.Monitors();
                    int idx = CaptureGeometry.BestMonitorIndex(region, monitors.Select(m => m.Bounds).ToList());
                    if (idx < 0) throw new InvalidOperationException("The selected region is not on any monitor.");
                    var mon = monitors[idx];
                    var clamped = CaptureGeometry.ClampRegionToMonitor(region, mon.Bounds)!.Value;
                    if (clamped != region)
                        _warnings.Add($"Region {region} was clipped to {clamped} (regions must lie on a single monitor; sizes must be even).");
                    var item = WinRtInterop.CreateItemForMonitor(mon.Handle);
                    var crop = new RectI(clamped.X - mon.Bounds.X, clamped.Y - mon.Bounds.Y, clamped.Width, clamped.Height);
                    src = new WgcFrameSource(item, clamped.Width, clamped.Height, crop, _s.Screen.CaptureCursor, _s.Screen.HideCaptureBorder);
                    _screenArea = clamped;
                    _screenAreaProvider = () => _screenArea;
                    break;
                }
            }
            src.Closed += () => _log("Captured window closed; the screen track will hold its last frame.");
            src.Start();
            var preset = EncoderPreset.ById(_s.Screen.EncoderPreset);
            _screen = new VideoTrackRecorder("screen", src, Clock,
                new RawVideoEncodeJob(src.Width, src.Height, rate, preset, default, default, "Screen",
                    Path.Combine(Folder, $"screen.{preset.Container}"), _s.Screen.ExtraFfmpegArgs),
                _ffmpeg, _log);
            _video.Add(_screen);
            _log($"Screen: {_target.Kind} {src.Width}x{src.Height} @ {rate} fps ({preset.DisplayName})");
        }
        ct.ThrowIfCancellationRequested();

        // Cameras (Media Foundation)
        int ci = 1;
        List<MediaFoundation.CameraDevice>? devices = null;
        foreach (var cam in _s.Cameras)
        {
            var rate = FrameRate.Parse(cam.FrameRate);
            var link = cam.SymbolicLink;
            if (string.IsNullOrEmpty(link))
            {
                // Settings from older versions only know the device name.
                devices ??= MediaFoundation.MfCameras.List();
                link = devices.FirstOrDefault(d => d.Name == cam.DeviceName)?.SymbolicLink
                       ?? throw new InvalidOperationException($"Camera '{cam.DeviceName}' was not found. Refresh the camera list.");
            }
            var src = new MediaFoundation.MfCameraFrameSource(cam.DeviceName, link, cam.Width, cam.Height, rate, cam.ModeKey, _log);
            src.Start();
            var preset = EncoderPreset.ById(cam.EncoderPreset);
            var file = $"camera-{ci}_{FileNames.Sanitize(cam.DeviceName)}.{preset.Container}";
            var rec = new VideoTrackRecorder($"camera-{ci}", src, Clock,
                new RawVideoEncodeJob(cam.Width, cam.Height, rate, preset, default, default, cam.DeviceName,
                    Path.Combine(Folder, file)),
                _ffmpeg, _log);
            _video.Add(rec);
            _cameraTracks.Add((rec, cam));
            _log($"Camera {ci}: {cam.DeviceName} {cam.Width}x{cam.Height} @ {rate} fps");
            ci++;
        }
        ct.ThrowIfCancellationRequested();

        // Built-in encoders: open each Media Foundation encoder once now (this MTA thread-pool thread), so an
        // unsupported size/codec fails Start with a clear message and the real encoders start quickly at T0.
        foreach (var v in _video.Where(v => v.Job.Preset.Backend == EncoderBackend.MediaFoundation))
        {
            var j = v.Job;
            var name = MediaFoundation.MfEncoderSink.Probe(
                new MovOutputJob(j.Width, j.Height, j.Rate, j.StartTimecode, DateTime.UtcNow, j.Title, j.OutputPath), j.Preset, _log);
            _log($"{v.Id}: {name}");
        }
        ct.ThrowIfCancellationRequested();

        // Audio: arm all devices in parallel (each opens on its own MTA thread)
        var alignerOptions = new AudioAlignerOptions { LatencyCompensationSeconds = _s.Audio.LatencyCompensationMs / 1000.0 };
        int ai = 1;
        foreach (var d in _s.Audio.Devices)
        {
            _audio.Add(new AudioTrackRecorder($"audio-{ai++}", d.DeviceId, d.Name, d.Loopback, _s.Audio.KeepAliveLoopback, Clock, alignerOptions, _log));
        }
        Parallel.ForEach(_audio, a => a.Arm(TimeSpan.FromSeconds(5)));
        foreach (var a in _audio.Where(a => a.Error is not null || a.SampleRate == 0).ToList())
        {
            _warnings.Add(a.Error ?? $"Audio device '{a.DeviceName}' did not open.");
            a.Dispose();
            _audio.Remove(a);
        }
        foreach (var a in _audio)
            _log($"Audio: {(a.Loopback ? "system/loopback" : "input")} '{a.DeviceName}' {a.SampleRate} Hz, {a.Channels} ch");
    }

    private async Task WaitForSourcesAsync(CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(10) && _video.Any(v => !v.Source.HasFrame && v.Source.Error is null))
            await Task.Delay(50, ct);
        foreach (var v in _video.Where(v => !v.Source.HasFrame))
        {
            var msg = v.Source.Error ?? $"{v.Id}: no frames yet; the track will be black until the source delivers.";
            _warnings.Add(msg);
            _log(msg);
        }
    }

    private void BeginAtOrigin()
    {
        var (t0Ticks, t0Utc) = SessionClock.PlanOrigin(Clock.Clock, DateTime.UtcNow, Clock.Clock.Now,
            TimeSpan.FromMilliseconds(800), _s.Timecode.AlignStartToWholeSecond && _s.Timecode.Mode == TimecodeMode.TimeOfDay);
        Clock.SetOrigin(t0Ticks, t0Utc);
        var t0Local = t0Utc.ToLocalTime();
        _originSeconds = _s.Timecode.OriginSeconds(t0Local, MasterRate);
        bool df = _s.Timecode.DropFrame;
        MasterStart = Timecode.FromSeconds(_originSeconds, MasterRate, df);
        _log($"Session origin {t0Local:HH:mm:ss.fff}, master timecode {MasterStart} @ {MasterRate} fps");

        // Encoders (re-created with their real start timecodes)
        for (int i = 0; i < _video.Count; i++)
        {
            var v = _video[i];
            var job = v.Job with
            {
                StartTimecode = Timecode.FromSeconds(_originSeconds, v.Rate, df),
                CreationUtc = t0Utc,
                Title = string.IsNullOrEmpty(_s.Project) ? v.Job.Title : $"{_s.Project} – {v.Job.Title}",
            };
            var replacement = new VideoTrackRecorder(v.Id, v.Source, Clock, job, _ffmpeg, _log);
            _video[i] = replacement;
            if (v == _screen) _screen = replacement;
            for (int c = 0; c < _cameraTracks.Count; c++)
                if (_cameraTracks[c].Rec == v) _cameraTracks[c] = (replacement, _cameraTracks[c].Cam);
            replacement.StartEncoder();
        }

        // Audio files
        foreach (var a in _audio)
        {
            var kind = a.Loopback ? "system" : "input";
            var path = Path.Combine(Folder, $"{a.Id}_{kind}_{FileNames.Sanitize(a.DeviceName)}.wav");
            a.Begin(path, _s.Audio.SampleFormat, new BwfMetadata
            {
                Description = $"{(a.Loopback ? "System audio (loopback)" : "Input")}: {a.DeviceName}",
                OriginatorReference = Path.GetFileName(Folder),
                OriginationLocal = t0Local,
                TimeReferenceSamples = (long)Math.Round(_originSeconds * a.SampleRate),
                CodingHistory = $"A=PCM,F={a.SampleRate},W={SampleFormats.BytesPerSample(_s.Audio.SampleFormat) * 8},T=ScreenRecorder WASAPI {(a.Loopback ? "loopback" : "capture")}\r\n",
                Project = _s.Project,
                Scene = Path.GetFileName(Folder),
                TrackName = a.DeviceName,
                TimecodeRate = MasterRate.ToFfmpeg(),
                TimecodeDropFrame = df && MasterRate.SupportsDropFrame,
                Note = $"Session origin {t0Utc:O}",
            });
        }

        // Mouse
        if (_s.Mouse.Enabled && _screen is null)
            _warnings.Add("Mouse track skipped: it is relative to the screen video, which is not being recorded.");
        if (_s.Mouse.Enabled && _screen is not null)
        {
            var writer = new MouseTrackWriter(new StreamWriter(Path.Combine(Folder, "mouse.csv")), Clock, _screen.Rate,
                _screen.Job.StartTimecode, _screenAreaProvider!, _screen.Job.Width, _screen.Job.Height);
            _mouse = new MouseRecorder(Clock, _s.Mouse.SampleRateHz, _s.Mouse.RecordRawMoves);
            _mouse.Start(writer);
            if (_mouse.Error is not null) _warnings.Add(_mouse.Error);
        }

        foreach (var v in _video) v.StartPacer();
    }

    public string StatusLine()
    {
        if (!_started || !Clock.IsStarted) return "Starting…";
        var now = Clock.Clock.Now;
        if (now < Clock.T0) return $"Starting in {(double)(Clock.T0 - now) / Clock.Frequency:0.0} s…";
        var tc = Timecode.FromFrameCount(MasterStart.ToFrameCount(MasterRate.TimecodeBase) +
                                         MasterRate.FrameIndexAt(now - Clock.T0, Clock.Frequency), MasterRate.TimecodeBase, MasterStart.DropFrame);
        var parts = new List<string> { $"● REC {TimeSpan.FromSeconds(Clock.ToSeconds(now)):hh\\:mm\\:ss}  TC {tc}" };
        foreach (var v in _video)
            parts.Add($"{v.Id}: {v.FramesWritten} fr" + (v.LateFrames > 0 ? $" ({v.LateFrames} late)" : "") + (v.Error is null ? "" : " ⚠"));
        if (_audio.Count > 0) parts.Add($"audio: {_audio.Count} track(s)");
        if (_mouse is not null) parts.Add($"mouse: {_mouse.Rows} rows");
        return string.Join("   ", parts);
    }

    public async Task<SessionManifest> StopAsync(IProgress<string>? progress = null)
    {
        if (_stopped) throw new InvalidOperationException("Already stopped.");
        _stopped = true;
        Clock.SetStop(Clock.Clock.Now + Clock.Frequency / 5); // 200 ms ahead so every track sees the same stop
        progress?.Report("Stopping…");

        await Task.Run(() =>
        {
            var videoTasks = _video.Select(v => Task.Run(() => v.Finish(TimeSpan.FromMinutes(30)))).ToArray();
            Parallel.ForEach(_audio, a => a.Finish());
            _mouse?.Stop();
            progress?.Report("Finishing encodes…");
            Task.WaitAll(videoTasks);
            if (_mouse is not null)
            {
                try { MouseTrackFile.SortByTime(Path.Combine(Folder, "mouse.csv")); }
                catch (Exception ex) { _warnings.Add($"Could not sort mouse track: {ex.Message}"); }
            }
            foreach (var v in _video) v.Source.Dispose();
        });

        var manifest = BuildManifest();
        await File.WriteAllTextAsync(Path.Combine(Folder, "session.json"), manifest.ToJson());
        if (_s.WriteOtioTimeline)
            await OtioWriter.WriteAsync(Path.Combine(Folder, "timeline.otio"), manifest, Folder, MasterRate);
        return manifest;
    }

    private SessionManifest BuildManifest()
    {
        var duration = Clock.DurationTicks!.Value;
        double durationSeconds = (double)duration / Clock.Frequency;
        var t0Local = Clock.T0Utc.ToLocalTime();
        var m = new SessionManifest
        {
            ApplicationVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "",
            Project = _s.Project,
            Machine = Environment.MachineName,
            DurationSeconds = durationSeconds,
            CameraOverlay = _s.CameraOverlay,
            Clock =
            {
                Frequency = Clock.Frequency,
                T0Ticks = Clock.T0,
                StopTicks = Clock.StopTicks!.Value,
                T0Utc = Clock.T0Utc,
                T0Local = t0Local.ToString("yyyy-MM-ddTHH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture),
                TimeZone = TimeZoneInfo.Local.Id,
            },
            Timecode =
            {
                Mode = _s.Timecode.Mode.ToString(),
                OriginSeconds = _originSeconds,
                MasterRate = MasterRate.ToFfmpeg(),
                MasterStart = MasterStart.ToString(),
                DropFrame = MasterStart.DropFrame,
            },
        };
        m.Warnings.AddRange(_warnings);

        foreach (var v in _video)
        {
            bool isScreen = v == _screen;
            var cam = _cameraTracks.FirstOrDefault(c => c.Rec == v).Cam;
            var t = new SessionManifest.TrackInfo
            {
                Id = v.Id,
                Kind = "video",
                Role = isScreen ? "screen" : "camera",
                File = Path.GetFileName(v.Job.OutputPath),
                Name = isScreen ? $"Screen ({_target?.Kind})" : cam?.DeviceName ?? v.Id,
                Source = isScreen ? DescribeTarget() : (v.Source as MediaFoundation.MfCameraFrameSource)?.ModeDescription is { } mode ? $"{cam?.DeviceName} ({mode})" : cam?.DeviceName,
                StartTimecode = v.Job.StartTimecode.ToString(),
                DurationSeconds = (double)v.FramesWritten * v.Rate.Denominator / v.Rate.Numerator,
                FrameRate = v.Rate.ToFfmpeg(),
                FrameRateValue = Math.Round(v.Rate.Value, 6),
                Width = v.Job.Width,
                Height = v.Job.Height,
                Frames = v.FramesWritten,
                DuplicatedFrames = v.RepeatedFrames,
                LateFrames = v.LateFrames,
                Encoder = v.Job.Preset.Id,
                EncoderName = v.EncoderDescription,
                Error = v.Error ?? v.Source.Error,
            };
            if (isScreen)
            {
                t.CaptureArea = new SessionManifest.CaptureAreaInfo
                {
                    X = _screenArea.X, Y = _screenArea.Y, Width = _screenArea.Width, Height = _screenArea.Height,
                    DisplayScale = Native.NativeMethods.DisplayScaleAt(_screenArea.X + _screenArea.Width / 2, _screenArea.Y + _screenArea.Height / 2),
                    Note = _target?.Kind == CaptureSourceKind.Window
                        ? "Initial window bounds in virtual-screen pixels; the window may move. mouse.csv video_x/y are relative to the window at each instant."
                        : "Virtual-screen pixels (physical, per-monitor DPI aware).",
                };
            }
            if (v.LateFrames > 0)
                m.Warnings.Add($"{v.Id}: {v.LateFrames} frames were emitted late (encoder or system could not keep up). Timing is preserved but motion may stutter; try a GPU encoder or a lower frame rate.");
            if (t.Error is not null) m.Warnings.Add($"{v.Id}: {t.Error}");
            m.Tracks.Add(t);
        }

        foreach (var a in _audio)
        {
            var st = a.Stats;
            var t = new SessionManifest.TrackInfo
            {
                Id = a.Id,
                Kind = "audio",
                Role = a.Loopback ? "system" : "input",
                File = Path.GetFileName(a.FilePath ?? ""),
                Name = (a.Loopback ? "System: " : "Input: ") + a.DeviceName,
                Source = a.DeviceName,
                StartTimecode = MasterStart.ToString(),
                SampleRate = a.SampleRate,
                Channels = a.Channels,
                SampleFormat = _s.Audio.SampleFormat.ToString(),
                TimeReferenceSamples = (long)Math.Round(_originSeconds * a.SampleRate),
                SampleFrames = st?.FramesWritten,
                DurationSeconds = st is null ? 0 : (double)st.FramesWritten / a.SampleRate,
                Error = a.Error,
                Alignment = st is null ? null : new Dictionary<string, long>
                {
                    ["leadingSilenceFrames"] = st.LeadingSilenceFrames,
                    ["leadingTrimmedFrames"] = st.LeadingTrimmedFrames,
                    ["gapsFilled"] = st.GapsFilled,
                    ["gapFrames"] = st.GapFrames,
                    ["overrunsTrimmed"] = st.OverrunsTrimmed,
                    ["overrunFrames"] = st.OverrunFrames,
                    ["driftFramesInserted"] = st.DriftFramesInserted,
                    ["driftFramesDropped"] = st.DriftFramesDropped,
                    ["tailPaddedFrames"] = st.TailPaddedFrames,
                    ["tailTrimmedFrames"] = st.TailTrimmedFrames,
                    ["discontinuityPackets"] = a.DiscontinuityPackets,
                    ["timestampErrors"] = a.TimestampErrors,
                },
            };
            if (t.Error is not null) m.Warnings.Add($"{a.Id}: {t.Error}");
            m.Tracks.Add(t);
        }

        if (_mouse is not null && _screen is not null)
        {
            m.Tracks.Add(new SessionManifest.TrackInfo
            {
                Id = "mouse",
                Kind = "mouse",
                Role = "pointer",
                File = "mouse.csv",
                Name = "Mouse",
                StartTimecode = _screen.Job.StartTimecode.ToString(),
                DurationSeconds = durationSeconds,
                FrameRate = _screen.Rate.ToFfmpeg(),
                Rows = _mouse.Rows,
                SampleRateHz = _s.Mouse.SampleRateHz,
                Columns = MouseTrackWriter.Header,
                Error = _mouse.Error,
            });
            if (_mouse.Dropped > 0) m.Warnings.Add($"mouse: {_mouse.Dropped} events dropped (queue full).");
        }
        return m;
    }

    private string DescribeTarget() => _target?.Kind switch
    {
        CaptureSourceKind.Monitor => _target.Monitor?.DeviceName ?? "",
        CaptureSourceKind.Window => $"{_target.Window?.Title} ({_target.Window?.ProcessName})",
        CaptureSourceKind.Region => $"Region {_screenArea}",
        _ => "",
    };

    public void Abort()
    {
        if (Clock.IsStarted && Clock.StopTicks is null) Clock.SetStop(Clock.Clock.Now);
        foreach (var v in _video) v.Abort();
        foreach (var a in _audio) a.Dispose();
        _mouse?.Dispose();
        foreach (var v in _video) v.Dispose();
    }

    public void Dispose()
    {
        if (_timerResolutionRaised) { Native.NativeMethods.timeEndPeriod(1); _timerResolutionRaised = false; }
        if (!_stopped) Abort();
        foreach (var a in _audio) a.Dispose();
        _mouse?.Dispose();
        foreach (var v in _video) v.Dispose();
    }
}
