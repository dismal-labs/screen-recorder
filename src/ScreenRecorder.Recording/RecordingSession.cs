using System.Diagnostics;
using System.Globalization;
using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Recording.Transcription;

namespace ScreenRecorder.Recording;

/// <summary>
/// Orchestrates one take. Sequence:
/// 1. arm all sources (screen capture, cameras, audio devices) so they are live;
/// 2. choose a session origin T0 slightly in the future (optionally on a whole wall-clock second);
/// 3. derive every track's start timecode from T0, start the encoders and WAV writers;
/// 4. video pacers emit frame N at T0+N/fps, audio is aligned so sample N is at T0+N/rate, the mouse
///    track is timestamped on the same clock, and speech is transcribed from the aligned audio;
/// 5. on stop, a single stop instant is shared by all tracks so they end together.
/// </summary>
public sealed class RecordingSession : IRecordingSession
{
    private readonly IPlatformBackend _platform;
    private readonly RecordingSettings _s;
    private readonly ScreenTarget? _target;
    private readonly string? _ffmpeg; // optional: only the ffmpeg encoder presets use it
    private readonly Action<string> _log;
    private readonly List<IVideoTrack> _video = [];
    private readonly List<(IVideoTrack Rec, CameraSettings Cam)> _cameraTracks = [];
    private readonly List<AudioTrackRecorder> _audio = [];
    private readonly List<string> _warnings = [];
    private MouseRecorder? _mouse;
    private LiveTranscriber? _transcriber;
    private volatile bool _finishingTranscript;
    private IVideoTrack? _screen;
    private RectI _screenArea;
    private IScreenSource? _screenSource;
    private IDisposable? _timerResolution;
    private double _originSeconds;
    private volatile bool _started, _stopped, _mouseSaved, _disposed;
    // Replaced as a whole once the tracks exist, so Status() can be polled from the UI thread at any time.
    private volatile IReadOnlyList<Func<TrackStatus>> _status = [];

    public SessionClock Clock { get; } = new(StopwatchClock.Instance);
    public string Folder { get; }
    private readonly string _prefix;
    public FrameRate MasterRate { get; }
    public Timecode MasterStart { get; private set; }

    public RecordingSession(IPlatformBackend platform, RecordingSettings settings, ScreenTarget? target, string? ffmpeg, Action<string> log)
    {
        _platform = platform;
        _s = settings;
        _target = target;
        _ffmpeg = ffmpeg;
        _log = log;
        var now = DateTime.Now;
        Folder = Path.Combine(settings.OutputFolder, FileNames.SessionFolderName(now, settings.Project));
        _prefix = FileNames.TakePrefix(now);
        MasterRate = settings.Screen.Enabled ? FrameRate.Parse(settings.Screen.FrameRate)
            : settings.Cameras.Count > 0 ? FrameRate.Parse(settings.Cameras[0].FrameRate)
            : FrameRate.Fps30;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Folder);
        // 1 ms scheduler resolution so frame pacers and the mouse sampler wake on time (default is ~15.6 ms).
        _timerResolution = _platform.RaiseTimerResolution();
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
            var rate = FrameRate.Parse(_s.Screen.FrameRate);
            var src = _platform.OpenScreen(new ScreenCaptureRequest(_target, rate, _s.Screen.CaptureCursor, _s.Screen.HideCaptureBorder,
                _s.ExcludeRecorderWindowFromCapture, _log), ct);
            _screenSource = src;
            _warnings.AddRange(src.Warnings);
            src.Closed += () => _log("Captured window closed; the screen track will hold its last frame.");
            StartSource(src);
            _screenArea = src.CurrentArea();
            var preset = EncoderPreset.ById(_s.Screen.EncoderPreset);
            _screen = new VideoTrackRecorder("screen", src, Clock,
                new RawVideoEncodeJob(src.Width, src.Height, rate, preset, default, default, "Screen",
                    Path.Combine(Folder, $"{_prefix}screen.{preset.Container}"), _s.Screen.ExtraFfmpegArgs),
                _platform, _ffmpeg, _log);
            _video.Add(_screen);
            _log($"Screen: {_target.Kind} {src.Width}x{src.Height} @ {rate} fps ({preset.DisplayName})");
        }
        ct.ThrowIfCancellationRequested();

        // Cameras
        int ci = 1;
        foreach (var cam in _s.Cameras)
        {
            var rate = FrameRate.Parse(cam.FrameRate);
            var request = new CameraRequest(cam.DeviceName, CameraDevice.IdOf(cam, _platform), cam.Width, cam.Height, rate, cam.ModeKey, _ffmpeg, _log);
            var preset = EncoderPreset.ById(cam.EncoderPreset);
            var file = $"{_prefix}camera-{ci}_{FileNames.Sanitize(cam.DeviceName)}.{preset.Container}";
            var job = new RawVideoEncodeJob(cam.Width, cam.Height, rate, preset, default, default, cam.DeviceName, Path.Combine(Folder, file));
            var rec = OpenRaw($"camera-{ci}", request, job);
            if (rec is null)
            {
                var src = _platform.OpenCamera(request);
                StartSource(src);
                rec = new VideoTrackRecorder($"camera-{ci}", src, Clock, job, _platform, _ffmpeg, _log);
            }
            _video.Add(rec);
            _cameraTracks.Add((rec, cam));
            _log($"Camera {ci}: {cam.DeviceName} {cam.Width}x{cam.Height} @ {rate} fps");
            ci++;
        }
        ct.ThrowIfCancellationRequested();

        // Native encoders: open each one once now (on Windows this is an MTA thread-pool thread), so an
        // unsupported size/codec fails Start with a clear message and the real encoders start quickly at T0.
        foreach (var v in _video.Where(v => v.Job.Preset.Backend == EncoderBackend.Native))
        {
            var j = v.Job;
            var name = _platform.ProbeNativeEncoder(
                new MovOutputJob(j.Width, j.Height, j.Rate, j.StartTimecode, DateTime.UtcNow, j.Title, j.OutputPath), j.Preset, _log);
            _log($"{v.Id}: {name}");
        }
        ct.ThrowIfCancellationRequested();

        // Audio: arm all devices in parallel (each opens on its own thread)
        var alignerOptions = new AudioAlignerOptions { LatencyCompensationSeconds = _s.Audio.LatencyCompensationMs / 1000.0 };
        int ai = 1;
        foreach (var d in _s.Audio.Devices)
        {
            _audio.Add(new AudioTrackRecorder($"audio-{ai++}", d.Name, d.Loopback,
                _platform.OpenAudio(new AudioRequest(d.DeviceId, d.Name, d.Loopback, _s.Audio.KeepAliveLoopback, _log)), Clock, alignerOptions));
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

    /// <summary>The camera as a raw track, or null if it should be encoded live.</summary>
    private IVideoTrack? OpenRaw(string id, CameraRequest request, RawVideoEncodeJob job)
    {
        if (!RawVideoFormat.NeededFor(job.Width, job.Height, job.Rate.Value) || _platform.OpenRawCamera(request) is not { } camera) return null;
        var rec = new RawCameraRecorder(id, camera, Clock, job, j => VideoSinks.Create(j, _platform, _ffmpeg, _log), _log);
        try
        {
            if (rec.TryOpen())
            {
                rec.CheckSpace();
                return rec;
            }
        }
        catch
        {
            rec.Dispose();
            throw;
        }
        _log($"[{id}] can't be stored uncompressed ({rec.SourceError}); encoding it live.");
        rec.Dispose();
        return null;
    }

    private async Task WaitForSourcesAsync(CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(10) && _video.Any(v => !v.HasFrame && v.SourceError is null))
            await Task.Delay(50, ct);
        foreach (var v in _video.Where(v => !v.HasFrame))
        {
            var msg = v.SourceError ?? $"{v.Id}: no frames yet; the track will be black until the source delivers.";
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
            var replacement = v.WithJob(job);
            _video[i] = replacement;
            if (v == _screen) _screen = replacement;
            for (int c = 0; c < _cameraTracks.Count; c++)
                if (_cameraTracks[c].Rec == v) _cameraTracks[c] = (replacement, _cameraTracks[c].Cam);
            replacement.Start();
        }

        // Audio files, and what's said in them
        if (_audio.Any(a => _s.Transcription.Includes(a.Loopback)))
            _transcriber = new LiveTranscriber(Folder, _prefix, MasterStart, MasterRate, () => new WhisperRecognizer(_s.Transcription), _log);
        foreach (var a in _audio)
        {
            var kind = a.Loopback ? "system" : "input";
            var path = Path.Combine(Folder, $"{_prefix}{a.Id}_{kind}_{FileNames.Sanitize(a.DeviceName)}.wav");
            a.Begin(path, _s.Audio.SampleFormat, new BwfMetadata
            {
                Description = $"{(a.Loopback ? "System audio (loopback)" : "Input")}: {a.DeviceName}",
                OriginatorReference = Path.GetFileName(Folder),
                OriginationLocal = t0Local,
                TimeReferenceSamples = (long)Math.Round(_originSeconds * a.SampleRate),
                CodingHistory = $"A=PCM,F={a.SampleRate},W={SampleFormats.BytesPerSample(_s.Audio.SampleFormat) * 8},T=ScreenRecorder {_platform.Capabilities.AudioApi} {(a.Loopback ? "loopback" : "capture")}\r\n",
                Project = _s.Project,
                Scene = Path.GetFileName(Folder),
                TrackName = a.DeviceName,
                TimecodeRate = MasterRate.ToFfmpeg(),
                TimecodeDropFrame = df && MasterRate.SupportsDropFrame,
                Note = $"Session origin {t0Utc:O}",
            }, _s.Transcription.Includes(a.Loopback)
                ? file => _transcriber!.Add(a.Id, a.DeviceName, a.Loopback, file, a.SampleRate, a.Channels)
                : null);
        }
        _transcriber?.Start();

        // Mouse
        if (_s.Mouse.Enabled && _screen is null)
            _warnings.Add("Mouse track skipped: it is relative to the screen video, which is not being recorded.");
        if (_s.Mouse.Enabled && _screen is not null)
        {
            var writer = new MouseTrackWriter(new StreamWriter(Path.Combine(Folder, _prefix + "mouse.csv")), Clock, _screen.Rate,
                _screen.Job.StartTimecode, _screenSource!.CurrentArea, _screen.Job.Width, _screen.Job.Height);
            _mouse = new MouseRecorder(Clock, _platform.CreateMouseSource(_screenSource!), _s.Mouse.SampleRateHz, _s.Mouse.RecordRawMoves);
            _mouse.Start(writer);
            if (_mouse.Error is not null) _warnings.Add(_mouse.Error);
            if (_mouse.Warning is not null) _warnings.Add(_mouse.Warning);
        }

        foreach (var v in _video) v.Run();
        _status = BuildStatus();
    }

    public RecordingStatus Status()
    {
        var tracks = _status.Select(t => t()).ToList();
        if (_stopped)
            return new RecordingStatus(RecordingPhase.Stopping, 0, TimeSpan.FromSeconds(Clock.DurationTicks is { } d ? (double)d / Clock.Frequency : 0), null, tracks);
        if (!_started || !Clock.IsStarted) return new RecordingStatus(RecordingPhase.Arming, 0, TimeSpan.Zero, null, tracks);
        var now = Clock.Clock.Now;
        if (now < Clock.T0)
            return new RecordingStatus(RecordingPhase.Countdown, (double)(Clock.T0 - now) / Clock.Frequency, TimeSpan.Zero, null, tracks);
        var tc = Timecode.FromFrameCount(MasterStart.ToFrameCount(MasterRate.TimecodeBase) +
                                         MasterRate.FrameIndexAt(now - Clock.T0, Clock.Frequency), MasterRate.TimecodeBase, MasterStart.DropFrame);
        return new RecordingStatus(RecordingPhase.Recording, 0, TimeSpan.FromSeconds(Clock.ToSeconds(now)), tc.ToString(), tracks) { Caption = _transcriber?.Latest };
    }

    public Core.Layout.IPreviewInputs CreatePreviewInputs() => new SessionPreviewInputs(_screen,
        _cameraTracks.Select(c => (c.Rec, c.Cam.DeviceName)).ToList(), _audio.Where(a => !a.Loopback).ToList());

    private IReadOnlyList<Func<TrackStatus>> BuildStatus()
    {
        var list = new List<Func<TrackStatus>>();
        foreach (var v in _video)
        {
            var name = v == _screen ? "Screen" : _cameraTracks.FirstOrDefault(c => c.Rec == v).Cam?.DeviceName ?? v.Id;
            list.Add(() => new TrackStatus(v.Id, TrackKind.Video, name, v.FramesWritten, v.LateFrames, v.Error ?? v.SourceError ?? v.Stall, Finish: v.FinishStatus));
        }
        foreach (var a in _audio)
            list.Add(() => new TrackStatus(a.Id, TrackKind.Audio, a.DeviceName, a.Stats?.FramesWritten ?? 0, 0, a.Error, Finish: a.FinishStatus));
        if (_mouse is { } m)
            list.Add(() => new TrackStatus("mouse", TrackKind.Mouse, "Mouse", m.Rows, 0, m.Error,
                Finish: !_stopped ? null : _mouseSaved ? FinishStatus.Done : FinishStatus.Saving));
        if (_transcriber is { } tr)
            foreach (var t in tr.Tracks)
                list.Add(() => new TrackStatus(t.Id, TrackKind.Transcript, t.Name, t.Captions, 0, tr.Error, tr.Backlog, _stopped ? tr.FinishStatus : null));
        return list;
    }

    public bool IsFinishingTranscript => _finishingTranscript;
    public void SkipTranscript() => _transcriber?.Cancel();

    public async Task<SessionManifest> StopAsync()
    {
        if (_stopped) throw new InvalidOperationException("Already stopped.");
        _stopped = true;
        Clock.SetStop(Clock.Clock.Now + Clock.Frequency / 5); // 200 ms ahead so every track sees the same stop

        await Task.Run(() =>
        {
            var videoTasks = _video.Select(v => Task.Run(() => v.Finish(TimeSpan.FromMinutes(30)))).ToArray();
            Parallel.ForEach(_audio, a => a.Finish());
            if (_mouse is not null)
            {
                _mouse.Stop();
                try { MouseTrackFile.SortByTime(Path.Combine(Folder, _prefix + "mouse.csv")); }
                catch (Exception ex) { _warnings.Add($"Could not sort mouse track: {ex.Message}"); }
                _mouseSaved = true;
            }
            Task.WaitAll(videoTasks);
            foreach (var v in _video) v.CloseSource();
        });

        var manifest = BuildManifest();
        await File.WriteAllTextAsync(Path.Combine(Folder, "session.json"), manifest.ToJson());
        if (_s.WriteOtioTimeline)
            await OtioWriter.WriteAsync(Path.Combine(Folder, OtioWriter.FileName(manifest)), manifest, Folder, MasterRate);

        // Last, since a slow model may need a while: by now the recording itself is complete on disk.
        if (_transcriber is { } transcriber)
        {
            _finishingTranscript = true;
            try { await transcriber.FinishAsync(); }
            finally { _finishingTranscript = false; }
            AddTranscripts(manifest, transcriber);
            await File.WriteAllTextAsync(Path.Combine(Folder, "session.json"), manifest.ToJson());
        }
        return manifest;
    }

    private void AddTranscripts(SessionManifest m, LiveTranscriber transcriber)
    {
        foreach (var t in transcriber.Tracks)
            m.Tracks.Add(new SessionManifest.TrackInfo
            {
                Id = t.Id,
                Kind = "transcript",
                Role = t.Loopback ? "system" : "input",
                File = t.File,
                TimecodeFile = t.TimecodeFile,
                Name = "Transcript: " + t.Name,
                Source = t.SourceId,
                StartTimecode = MasterStart.ToString(),
                DurationSeconds = m.DurationSeconds,
                Rows = t.Captions,
                EncoderName = transcriber.Description,
                Language = _s.Transcription.Language,
                Error = transcriber.Error,
            });
        if (transcriber.Error is { } error) m.Warnings.Add(error);
    }

    private SessionManifest BuildManifest()
    {
        var duration = Clock.DurationTicks!.Value;
        double durationSeconds = (double)duration / Clock.Frequency;
        var t0Local = Clock.T0Utc.ToLocalTime();
        var m = new SessionManifest
        {
            ApplicationVersion = ScreenRecorder.Core.AppVersion.Display,
            Project = _s.Project,
            FilePrefix = _prefix,
            Machine = Environment.MachineName,
            DurationSeconds = durationSeconds,
            CameraOverlay = _s.CameraOverlay,
            Clock =
            {
                Source = _platform.Capabilities.ClockSource,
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
                Source = isScreen ? DescribeTarget() : v.ModeDescription is { } mode ? $"{cam?.DeviceName} ({mode})" : cam?.DeviceName,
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
                Error = v.Error ?? v.SourceError,
            };
            if (isScreen)
            {
                t.CaptureArea = new SessionManifest.CaptureAreaInfo
                {
                    X = _screenArea.X, Y = _screenArea.Y, Width = _screenArea.Width, Height = _screenArea.Height,
                    DisplayScale = _screenSource!.DisplayScale,
                    Note = _target?.Kind == CaptureSourceKind.Window
                        ? "Initial window bounds in desktop coordinates; the window may move. mouse.csv video_x/y are relative to the window at each instant."
                        : _platform.Capabilities.RegionInPixels
                            ? "Virtual-screen pixels (physical, per-monitor DPI aware)."
                            : "Desktop coordinates in points; multiply by displayScale for pixels.",
                };
            }
            if (v.LongestStall > TimeSpan.Zero)
                m.Warnings.Add(string.Create(CultureInfo.InvariantCulture, $"{v.Id}: the camera stopped delivering pictures for up to {v.LongestStall.TotalSeconds:0.0} s, so the video is frozen there. Check the camera, or use a smaller size."));
            if (v.EncoderRepeats > v.FramesWritten / 10)
                m.Warnings.Add($"{v.Id}: the encoder could not keep up, so the video stutters: {v.EncoderRepeats} of {v.FramesWritten} frames repeat an earlier one. Use a smaller size, a lower frame rate or a faster encoder.");
            else if (v.LateFrames > 0)
                m.Warnings.Add($"{v.Id}: {v.LateFrames} frames were emitted late (encoder or system could not keep up). Timing is preserved but motion may stutter; try a GPU encoder or a lower frame rate.");
            if (v.Warning is not null) m.Warnings.Add($"{v.Id}: {v.Warning}");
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
                File = _prefix + "mouse.csv",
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

    private string DescribeTarget() => _screenSource?.Description ?? "";

    /// <summary>Starts a source that isn't owned by a track yet, so it's released if it fails.</summary>
    private static void StartSource(IFrameSource source)
    {
        try { source.Start(); }
        catch { source.Dispose(); throw; }
    }

    public void Abort()
    {
        if (Clock.IsStarted && Clock.StopTicks is null) Clock.SetStop(Clock.Clock.Now);
        foreach (var v in _video) v.Abort();
        foreach (var a in _audio) a.Dispose();
        _mouse?.Dispose();
        _transcriber?.Dispose();
        foreach (var v in _video) v.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timerResolution?.Dispose();
        if (!_stopped) Abort();
        foreach (var a in _audio) a.Dispose();
        _mouse?.Dispose();
        _transcriber?.Dispose();
        foreach (var v in _video) v.Dispose();
    }
}
