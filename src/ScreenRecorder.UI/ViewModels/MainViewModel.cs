using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using ScreenRecorder.Core.Layout;
using ScreenRecorder.Core.Overlay;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Recording;
using ScreenRecorder.UI.Backend;

namespace ScreenRecorder.UI.ViewModels;

public enum RecorderState { Idle, Starting, Recording, Finishing }

public sealed partial class MainViewModel : ObservableObject
{
    private readonly IPlatformBackend _backend;
    private readonly IShell _shell;
    private readonly string _settingsPath;
    private readonly RecordingSettings _settings;
    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    private IRecordingSession? _session;
    private CancellationTokenSource? _startCts;
    private Task _ready = Task.CompletedTask;
    private readonly Action<Action> _post;
    private bool _overviewQueued;
    private LayoutPreviewViewModel? _preview;
    /// <summary>The preview shows the recording's own pictures, or waits for them.</summary>
    private bool _previewLent;
    private ScreenTarget? _recordedTarget;
    private bool _closing, _closed;
    private bool _recordingScreen, _previewingScreen;

    public OverviewViewModel Overview { get; }
    public ScreenViewModel Screen { get; }
    public CamerasViewModel Cameras { get; }
    public AudioViewModel Audio { get; }
    public TranscriptViewModel Transcript { get; }
    public MouseViewModel Mouse { get; }
    public TimecodeViewModel Timecode { get; }
    public OutputViewModel Output { get; }
    public ActivityViewModel Activity { get; }
    public FfmpegViewModel Ffmpeg { get; }
    public EncoderCatalog Catalog { get; }
    public IReadOnlyList<PageViewModel> Pages { get; }

    [ObservableProperty] public partial PageViewModel Page { get; set; }
    [ObservableProperty] public partial DialogViewModel? Dialog { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle), nameof(IsRecording), nameof(IsBusy), nameof(IsFinishing), nameof(OffersPreview), nameof(RecordButtonText))]
    [NotifyCanExecuteChangedFor(nameof(StartStopCommand), nameof(RenderOverlayCommand), nameof(EncodeRawCommand), nameof(PreviewCommand))]
    public partial RecorderState State { get; set; }

    [ObservableProperty] public partial string StatusText { get; set; } = "Ready";
    [ObservableProperty] public partial string Clock { get; set; } = "00:00:00";
    [ObservableProperty] public partial string TimecodeText { get; set; } = "";
    /// <summary>The newest words of the transcript.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasCaption))] public partial string? Caption { get; set; }
    public bool HasCaption => !string.IsNullOrEmpty(Caption);

    /// <summary>Only the transcript is still being finished, which can take a while and may be cut short.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordButtonText))]
    [NotifyCanExecuteChangedFor(nameof(StartStopCommand))]
    public partial bool CanSkipTranscript { get; set; }

    [ObservableProperty] public partial string LiveHeading { get; set; } = "";
    [ObservableProperty] public partial IReadOnlyList<TrackStatus> Tracks { get; set; } = [];
    /// <summary>One bar per file while <see cref="IsFinishing"/>.</summary>
    public ObservableCollection<FinishItemViewModel> FinishItems { get; } = [];
    /// <summary>The log in the recording view. Opens by itself when a track reports a problem.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LogButtonText))]
    public partial bool IsLogOpen { get; set; }
    public string LogButtonText => IsLogOpen ? "Hide log" : "Show log";
    private readonly HashSet<string> _failedTracks = [];
    private FinishItemViewModel? _cursorItem;
    private bool _skipOffered;
    [ObservableProperty] public partial bool HasHotkey { get; set; }
    [ObservableProperty] public partial string? LastFolder { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RenderOverlayCommand), nameof(EncodeRawCommand))]
    public partial bool IsRenderingOverlay { get; set; }

    /// <summary>Start waits for this, as both want the same devices.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartStopCommand), nameof(PreviewCommand))]
    public partial bool IsOpeningPreview { get; set; }

    public bool IsIdle => State == RecorderState.Idle;
    public bool IsRecording => State == RecorderState.Recording;
    public bool IsBusy => State is RecorderState.Starting or RecorderState.Finishing;
    public bool IsFinishing => State == RecorderState.Finishing;
    public bool OffersPreview => IsIdle || IsRecording;
    public string RecordButtonText => State switch
    {
        RecorderState.Starting => "Cancel",
        RecorderState.Recording => "Stop recording",
        RecorderState.Finishing => CanSkipTranscript ? "Skip the rest of the transcript" : "Finishing…",
        _ => "Start recording",
    };

    public MainViewModel(IPlatformBackend backend, IShell shell, string settingsPath, string logFile, Action<Action> post)
    {
        (_backend, _shell, _settingsPath) = (backend, shell, settingsPath);
        _settings = RecordingSettings.LoadOrDefault(settingsPath);
        Activity = new ActivityViewModel(logFile, post);
        Catalog = new EncoderCatalog(backend.EncoderPresets);
        Ffmpeg = new FfmpegViewModel(backend, shell, Catalog, Log);
        Screen = new ScreenViewModel(backend, shell, Catalog, Log);
        Cameras = new CamerasViewModel(backend, Catalog, Log);
        Audio = new AudioViewModel(backend, Log);
        Transcript = new TranscriptViewModel(shell, Log);
        Mouse = new MouseViewModel(Catalog);
        Timecode = new TimecodeViewModel();
        Output = new OutputViewModel(backend, shell, Ffmpeg);
        IReadOnlyList<PageViewModel> setup = [Screen, Cameras, Audio, Transcript, Mouse, Timecode, Output];
        Overview = new OverviewViewModel(setup, p => Page = p);
        Pages = [Overview, .. setup, Activity];
        Page = Overview;
        _post = post;
        foreach (var p in setup) p.PropertyChanged += (_, _) => QueueOverview();
        Ffmpeg.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(FfmpegViewModel.IsInstalled)) QueueOverview(); };
        Audio.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PageViewModel.Summary)) Transcript.SetDevices(Audio.HasMicrophone, Audio.HasSystemAudio); };
    }

    private void Log(string message) => Activity.Log(message);

    /// <summary>Fills the pages. Called once the window exists, since listing windows needs its handle.</summary>
    public Task InitializeAsync() => _ready = InitializeCoreAsync();

    private async Task InitializeCoreAsync()
    {
        foreach (var p in Pages)
        {
            try { p.Load(_settings); }
            catch (Exception ex) { Log($"{p.Title} could not be set up: {ex}"); }
        }
        Log($"ScreenRecorder {Core.AppVersion.Display} started on {_backend.Name} (log file: {Activity.LogFile}).");
        foreach (var note in _backend.Capabilities.Notes) Log(note);
        await Task.WhenAll(SetUpEncodersAsync(), Screen.RefreshAsync(), Audio.RefreshAsync(), Cameras.RefreshAsync());
        _devicesListed = true;
        QueueOverview();
    }

    // Once per batch of changes, and not before the devices are known: until then everything looks missing.
    private bool _devicesListed;
    private void QueueOverview()
    {
        if (!_devicesListed || _overviewQueued) return;
        _overviewQueued = true;
        _post(() =>
        {
            _overviewQueued = false;
            if (IsIdle) UpdateOverview();
        });
    }

    private void UpdateOverview()
    {
        var s = new RecordingSettings();
        foreach (var p in Pages) p.Save(s);
        Overview.Problems = FindProblems(s, out _);
        Overview.TrackCount = (s.Screen.Enabled ? 1 : 0) + s.Cameras.Count + s.Audio.Devices.Count + (s.Screen.Enabled && s.Mouse.Enabled ? 1 : 0);
    }

    private List<string> FindProblems(RecordingSettings s, out ScreenTarget? target)
    {
        var problems = s.Validate(ffmpegAvailable: Ffmpeg.IsInstalled);
        target = null;
        try { target = Screen.BuildTarget(); }
        catch (InvalidOperationException ex) { problems.Add(ex.Message); }
        if (string.IsNullOrWhiteSpace(s.OutputFolder)) problems.Add("Choose an output folder.");
        return problems;
    }

    private async Task SetUpEncodersAsync()
    {
        await Ffmpeg.DetectAsync();
        if (!Ffmpeg.IsInstalled) MoveOffFfmpegPresets();
    }

    /// <summary>
    /// ffmpeg is optional. If the saved settings use ffmpeg encoders and it isn't installed, switch to a built-in
    /// one instead of failing at Start.
    /// </summary>
    private void MoveOffFfmpegPresets()
    {
        if (Mouse.OverlayCodec?.RequiresFfmpeg == true)
        {
            Log("ffmpeg isn't installed, so the cursor overlay will be written as PNG-in-MOV (built in).");
            Mouse.OverlayCodec = Catalog.Overlay(OverlayCodec.PngBuiltin);
        }
        var fallback = Catalog.BuiltInEncoder;
        if (Screen.Encoder?.RequiresFfmpeg == true)
        {
            Log($"ffmpeg isn't installed, so the screen encoder was switched to '{fallback.Name}'.");
            Screen.Encoder = fallback;
        }
        foreach (var cam in Cameras.Cameras.Where(c => c.Encoder?.RequiresFfmpeg == true)) cam.Encoder = fallback;
        foreach (var cam in _settings.Cameras.Where(c => Catalog.Encoder(c.EncoderPreset).RequiresFfmpeg))
        {
            Log($"ffmpeg isn't installed, so camera '{cam.DeviceName}' now uses '{fallback.Name}'.");
            cam.EncoderPreset = fallback.Preset.Id;
        }
    }

    private void CollectSettings()
    {
        foreach (var p in Pages) p.Save(_settings);
        KeepPreviewChoices();
    }

    // ───────────────────────── dialogs ─────────────────────────

    private async Task<bool> ShowAsync(DialogViewModel dialog)
    {
        await _dialogGate.WaitAsync();
        try
        {
            Dialog = dialog;
            _shell.Activate();
            return await dialog.Result;
        }
        finally
        {
            Dialog = null;
            _dialogGate.Release();
        }
    }

    public void ReportUnexpected(Exception ex)
    {
        Log("UNHANDLED " + ex);
        _ = ShowAsync(new DialogViewModel("Something went wrong", $"{ex.Message}\n\nDetails are in the log file:\n{Activity.LogFile}"));
    }

    // ───────────────────────── layout preview ─────────────────────────

    private bool CanPreview => OffersPreview && !IsOpeningPreview;

    /// <summary>Opens the live layout viewer with the current choices (again: reopens it with the new choices).</summary>
    [RelayCommand(CanExecute = nameof(CanPreview))]
    private async Task PreviewAsync()
    {
        if (_backend.Capabilities.LayoutPreviewUnavailable is { } reason)
        {
            await ShowAsync(new DialogViewModel("Layout preview isn't available", reason));
            return;
        }
        IsOpeningPreview = true;
        try
        {
            if (_session is { } session)
            {
                await ClosePreviewAsync();
                if (_session != session || !IsRecording) return; // stopped meanwhile
                _previewLent = true;
                OpenPreview(session.CreatePreviewInputs());
                return;
            }
            await _ready;
            CollectSettings();
            ScreenTarget? target;
            try { target = Screen.BuildTarget(); }
            catch (InvalidOperationException ex)
            {
                await ShowAsync(new DialogViewModel("Can't preview yet", ex.Message));
                return;
            }
            var missing = await Task.Run(() => _backend.CheckPermissions(_settings));
            if (missing.Count > 0)
            {
                foreach (var m in missing) Log(m);
                if (!await ShowAsync(new DialogViewModel("Permission needed", string.Join("\n\n", missing), "Preview anyway", "Cancel"))) return;
            }
            await ClosePreviewAsync();
            if (_closed) return;
            OpenPreview(_backend.CreatePreviewInputs(target, _settings, Ffmpeg.Path, Log));
            _previewingScreen = ShowsOwnWindow(target);
            UpdateExclusion();
        }
        catch (Exception ex)
        {
            _preview?.Close();
            Log("Preview failed: " + ex);
            await ShowAsync(new DialogViewModel("The preview could not be opened", ex.Message));
        }
        finally { IsOpeningPreview = false; }
    }

    private List<string> CameraNames => _settings.Cameras.Select(c => c.DeviceName).ToList();

    private void OpenPreview(IPreviewInputs inputs)
    {
        _preview = new LayoutPreviewViewModel(inputs, CameraNames, _settings.PreviewLayout, Log, _post) { Mirrored = _settings.PreviewMirrored };
        _ = UpdateExclusionAfterAsync(_preview.Released);
        _shell.ShowPreview(_preview);
    }

    private void KeepPreviewChoices()
    {
        if (_preview is null) return;
        _settings.PreviewLayout = _preview.Selected.Layout.Id;
        _settings.PreviewMirrored = _preview.Mirrored;
    }

    /// <summary>Frees the devices for a recording. An open viewer stays, and gets the recording's pictures later.</summary>
    private Task LendPreviewDevicesAsync()
    {
        if (_preview is not { IsClosed: false } preview) return ClosePreviewAsync();
        _previewLent = true;
        return preview.LendDevicesAsync();
    }

    /// <summary>Lets the viewer open the devices itself again, once the recording has released them.</summary>
    private void ReturnPreviewDevices()
    {
        if (!_previewLent) return;
        _previewLent = false;
        if (_closing || _preview is not { IsClosed: false } preview) return;
        try
        {
            preview.Use(_backend.CreatePreviewInputs(_recordedTarget, _settings, Ffmpeg.Path, Log), CameraNames);
            _previewingScreen = ShowsOwnWindow(_recordedTarget);
            UpdateExclusion();
        }
        catch (Exception ex)
        {
            Log("The preview could not go on: " + ex.Message);
            preview.Close();
        }
    }

    /// <summary>Closes the viewer and waits until its cameras and microphones are free again.</summary>
    private async Task ClosePreviewAsync()
    {
        if (_preview is not { } preview) return;
        KeepPreviewChoices();
        preview.Close();
        await preview.Released; // also covers a viewer the user closed a moment ago
        if (_preview == preview) _preview = null;
    }

    // ───────────────────────── hiding the own window ─────────────────────────

    /// <summary>Capturing a single window never picks up this one.</summary>
    private static bool ShowsOwnWindow(ScreenTarget? target) => target is { Kind: not CaptureSourceKind.Window };

    // A lent preview captures nothing itself: then only the recording counts.
    private void UpdateExclusion() =>
        Output.CapturingScreen = _recordingScreen || (_previewingScreen && !_previewLent && _preview is { Released.IsCompleted: false });

    private async Task UpdateExclusionAfterAsync(Task released)
    {
        try { await released; }
        catch (Exception ex) { Log("Preview ended with an error: " + ex.Message); }
        UpdateExclusion();
    }

    private void SetRecordingScreen(bool value)
    {
        _recordingScreen = value;
        UpdateExclusion();
    }

    // ───────────────────────── recording ─────────────────────────

    /// <summary>The global hotkey: same as the button, and like it ignored while a dialog is open.</summary>
    public void OnHotkey()
    {
        if (Dialog is null && State is RecorderState.Idle or RecorderState.Recording && StartStopCommand.CanExecute(null)) StartStopCommand.Execute(null);
    }

    private bool CanStartStop => (State != RecorderState.Finishing || CanSkipTranscript) && !IsOpeningPreview;

    // Concurrent, since pressing it while a start is still waiting (say, for a system picker) cancels that start.
    [RelayCommand(CanExecute = nameof(CanStartStop), AllowConcurrentExecutions = true)]
    private Task StartStopAsync()
    {
        switch (State)
        {
            case RecorderState.Idle: return StartAsync();
            case RecorderState.Recording: return StopAsync();
            case RecorderState.Finishing:
                CanSkipTranscript = false;
                _session?.SkipTranscript();
                return Task.CompletedTask;
            default:
                _startCts?.Cancel();
                LiveHeading = "Cancelling…";
                return Task.CompletedTask;
        }
    }

    private async Task StartAsync()
    {
        State = RecorderState.Starting;
        Clock = "00:00:00";
        TimecodeText = "";
        Tracks = [];
        IsLogOpen = false;
        _failedTracks.Clear();
        Caption = null;
        LiveHeading = "Getting ready…";
        using var cts = _startCts = new CancellationTokenSource();
        try
        {
            await _ready.WaitAsync(cts.Token); // the hotkey can be pressed while devices are still being listed
            await Ffmpeg.DetectIfChangedAsync();
            CollectSettings();
            var errors = FindProblems(_settings, out var target);
            if (errors.Count > 0)
            {
                State = RecorderState.Idle;
                await ShowAsync(new DialogViewModel("Can't start recording yet", string.Join("\n", errors)));
                return;
            }
            SaveSettings();
            var missing = await Task.Run(() => _backend.CheckPermissions(_settings), cts.Token);
            if (missing.Count > 0)
            {
                foreach (var m in missing) Log(m);
                if (!await ShowAsync(new DialogViewModel("Permission needed", string.Join("\n\n", missing), "Record anyway", "Cancel")))
                {
                    State = RecorderState.Idle;
                    return;
                }
            }

            _recordedTarget = target;
            await LendPreviewDevicesAsync().WaitAsync(cts.Token);
            _session = _backend.CreateSession(_settings, target, Ffmpeg.Path, Log);
            Log($"Starting session in {_session.Folder}");
            SetRecordingScreen(ShowsOwnWindow(target));
            await _session.StartAsync(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            State = RecorderState.Recording;
            if (_previewLent) _preview!.Use(_session.CreatePreviewInputs(), CameraNames);
            UpdateLive();
            Log("Recording.");
        }
        catch (Exception ex)
        {
            _session?.Dispose();
            _session = null;
            SetRecordingScreen(false);
            State = RecorderState.Idle;
            ReturnPreviewDevices();
            if (cts.IsCancellationRequested)
            {
                StatusText = "Recording cancelled";
                Log("Start cancelled.");
                return;
            }
            StatusText = "Recording did not start";
            Log("Start failed: " + ex);
            await ShowAsync(new DialogViewModel("Recording failed to start", ex.Message));
        }
        finally
        {
            _startCts = null;
        }
    }

    private async Task StopAsync()
    {
        if (_session is not { } session || State != RecorderState.Recording) return;
        FinishItems.Clear();
        _cursorItem = null;
        _skipOffered = false;
        LiveHeading = "Finishing…";
        State = RecorderState.Finishing;
        try
        {
            var stopping = session.StopAsync();
            UpdateLive();
            if (WillRenderCursor) FinishItems.Add(_cursorItem = new FinishItemViewModel("cursor", "Cursor video") { Text = "Waiting for the recording" });
            var manifest = await stopping;
            CanSkipTranscript = false;
            UpdateLive();
            session.Dispose(); // rendering the cursor video can take a while
            SetRecordingScreen(false);
            ReturnPreviewDevices();
            Log($"Saved {manifest.Tracks.Count} tracks, {manifest.DurationSeconds:0.00} s, start TC {manifest.Timecode.MasterStart} → {session.Folder}");
            foreach (var t in manifest.Tracks)
                Log($"   {t.Kind,-5} {t.File}  {(t.Frames is { } f ? $"{f} frames" : t.SampleFrames is { } sf ? $"{sf} samples" : t.Rows is { } r ? $"{r} {(t.Kind == "transcript" ? "captions" : "rows")}" : "")}  TC {t.StartTimecode}{(t.Error is null ? "" : "  ERROR: " + t.Error)}");
            foreach (var w in manifest.Warnings) Log("   ⚠ " + w);
            var problems = manifest.Warnings.Count + manifest.Tracks.Count(t => t.Error is not null);
            LastFolder = session.Folder;
            StatusText = $"Saved {Path.GetFileName(session.Folder)}" + (problems > 0 ? $" with {problems} warning{(problems == 1 ? "" : "s")} (see Activity)" : "");

            if (_settings.Mouse.RenderOverlay && manifest.Tracks.Any(t => t.Kind == "mouse") && manifest.Tracks.Any(t => t.Role == "screen" && t.Error is null))
            {
                if (_settings.Screen.CaptureCursor)
                    Log("Cursor is burned into the video, so the cursor video wasn't rendered (it would show a second cursor). Use 'Render for an older recording' on the Mouse page if you want it anyway.");
                else
                {
                    LiveHeading = "Rendering the cursor video…";
                    await RenderAsync(session.Folder);
                }
            }
        }
        catch (Exception ex)
        {
            Log("Stop failed: " + ex);
            StatusText = "The recording may be incomplete (see Activity)";
            CanSkipTranscript = false;
            session.Dispose();
            _session = null;
            SetRecordingScreen(false);
            State = RecorderState.Idle;
            ReturnPreviewDevices();
            await ShowAsync(new DialogViewModel("Error while stopping", ex.Message));
        }
        finally
        {
            if (_session is not null)
            {
                session.Dispose();
                _session = null;
                State = RecorderState.Idle;
            }
        }
    }

    private bool CanRenderOverlay => IsIdle && !IsRenderingOverlay;

    [RelayCommand(CanExecute = nameof(CanRenderOverlay))]
    private async Task RenderOverlayAsync()
    {
        if (await _shell.PickFolderAsync("Choose a recording (the folder with session.json)", Output.Folder) is not { } folder) return;
        CollectSettings();
        await RenderAsync(folder);
    }

    /// <summary>Encodes camera recordings whose raw files were left behind by a crash or a failed encode.</summary>
    [RelayCommand(CanExecute = nameof(CanRenderOverlay))]
    private async Task EncodeRawAsync()
    {
        if (await _shell.PickFolderAsync("Choose a recording with a leftover raw camera file", Output.Folder) is not { } folder) return;
        IsRenderingOverlay = true;
        try
        {
            var takes = Directory.GetFiles(folder, "*" + RawTake.Extension);
            if (takes.Length == 0) { StatusText = "There is no raw camera recording in that folder"; return; }
            var ffmpeg = Ffmpeg.Path;
            foreach (var take in takes)
            {
                var progress = new Progress<double>(p => { if (IsRenderingOverlay) StatusText = $"Encoding camera… {p:P0}"; });
                var r = await Task.Run(() => RawEncoder.Encode(take, job => VideoSinks.Create(job, _backend, ffmpeg, Log), ((IProgress<double>)progress).Report));
                Log($"Camera video written: {r.File} ({r.Frames} frames, {r.Encoder}); raw file deleted");
            }
            LastFolder = folder;
            StatusText = $"Encoded the camera in {Path.GetFileName(folder)}";
        }
        catch (Exception ex)
        {
            Log("Encoding the raw camera recording failed, the raw file is kept: " + ex);
            StatusText = "Encoding failed, the raw file is kept: " + ex.Message;
        }
        finally { IsRenderingOverlay = false; }
    }

    private async Task RenderAsync(string folder)
    {
        var before = StatusText;
        IsRenderingOverlay = true;
        try
        {
            var options = new CursorOverlayOptions { Scale = _settings.Mouse.OverlayScale, ShowClicks = _settings.Mouse.OverlayClicks };
            var progress = new Progress<double>(p =>
            {
                if (!IsRenderingOverlay) return;
                if (IsFinishing) _cursorItem?.Render(p); else if (IsIdle) StatusText = $"Rendering cursor video… {p:P0}";
            });
            var codec = CursorOverlayExporter.EffectiveCodec(_settings.Mouse.OverlayCodec, Ffmpeg.IsInstalled);
            if (codec != _settings.Mouse.OverlayCodec) Log("ffmpeg isn't installed: writing the cursor video as PNG-in-MOV (built in).");
            var ffmpeg = Ffmpeg.Path;
            var file = await Task.Run(() => CursorOverlayExporter.ExportSessionAsync(folder, ffmpeg, options, codec, progress));
            Log($"Cursor video written: {file} (place it on the track above screen.mov)");
            LastFolder = folder;
            StatusText = State == RecorderState.Finishing ? before : $"Saved {Path.GetFileName(file)}";
        }
        catch (Exception ex)
        {
            Log("Cursor video failed: " + ex.Message);
            StatusText = State == RecorderState.Finishing ? before + "; the cursor video failed (see Activity)" : "Cursor video failed: " + ex.Message;
        }
        finally { IsRenderingOverlay = false; }
    }

    /// <summary>Polled by the window while a session is running.</summary>
    public void UpdateLive()
    {
        if (_session is null || IsIdle) return;
        var s = _session.Status();
        Tracks = s.Tracks;
        // Once per track, so that it stays closed if the user closes it.
        foreach (var t in s.Tracks.Where(t => t.Error is not null))
            if (_failedTracks.Add(t.Id)) IsLogOpen = true;
        if (IsFinishing)
        {
            if (_session.IsFinishingTranscript) SetRecordingScreen(false); // the sources are closed by then
            UpdateFinishing(s);
            return;
        }
        LiveHeading = s.Phase switch
        {
            _ when _startCts?.IsCancellationRequested == true => LiveHeading,
            RecordingPhase.Countdown => $"Starting in {s.Countdown:0.0} s…",
            RecordingPhase.Recording => "Recording",
            _ => "Getting ready…",
        };
        if (s.Phase != RecordingPhase.Recording) return;
        Clock = s.Elapsed.TotalHours >= 100 ? s.Elapsed.ToString(@"d\.hh\:mm\:ss") : $"{(int)s.Elapsed.TotalHours:00}:{s.Elapsed:mm\\:ss}";
        TimecodeText = s.Timecode ?? "";
        Caption = s.Caption;
    }

    private bool WillRenderCursor => _settings.Mouse is { Enabled: true, RenderOverlay: true } && _settings.Screen is { Enabled: true, CaptureCursor: false };

    // The items are kept and updated, not replaced, so that the bars can animate.
    private void UpdateFinishing(RecordingStatus s)
    {
        var at = 0;
        foreach (var t in s.Tracks.Where(t => t.Finish is not null))
        {
            if (at == FinishItems.Count || FinishItems[at].Id != t.Id) FinishItems.Insert(at, new FinishItemViewModel(t.Id, t.Kind == TrackKind.Transcript ? $"Transcript: {t.Name}" : t.Name));
            FinishItems[at++].Update(t);
        }
        if (IsRenderingOverlay) return;
        if (_session!.IsFinishingTranscript)
        {
            LiveHeading = "Finishing the transcript…";
            ReturnPreviewDevices(); // already released, and this can take a while
            if (!_skipOffered) CanSkipTranscript = _skipOffered = true; // once: not again after skipping
            return;
        }
        LiveHeading = $"Finishing… {FinishItems.Take(at).Count(i => i.IsDone)} of {at} files done";
    }

    [RelayCommand]
    private void ToggleLog() => IsLogOpen = !IsLogOpen;

    [RelayCommand]
    private void OpenLastFolder()
    {
        if (LastFolder is not null) _backend.OpenFolder(LastFolder);
    }

    // ───────────────────────── closing ─────────────────────────

    private void SaveSettings()
    {
        try { _settings.Save(_settingsPath); }
        catch (Exception ex) { Log("Could not save settings: " + ex.Message); }
    }

    /// <summary>
    /// True if the window may close now. Otherwise the recording is being dealt with, and the window is closed
    /// afterwards if the user agrees.
    /// </summary>
    public bool TryClose()
    {
        if (State == RecorderState.Idle)
        {
            _closed = true;
            Ffmpeg.CancelDownload();
            Transcript.CancelDownload();
            CollectSettings();
            SaveSettings();
            _preview?.Close();
            _preview?.Released.Wait(3000); // so that no camera is left running
            return true;
        }
        if (!_closing) _ = CloseAfterSessionAsync();
        return false;
    }

    private async Task CloseAfterSessionAsync()
    {
        _closing = true;
        try
        {
            if (State == RecorderState.Recording)
            {
                if (!await ShowAsync(new DialogViewModel("Stop recording and close?", "A recording is in progress. It will be stopped and saved before ScreenRecorder closes.", "Stop and close", "Keep recording")))
                    return;
                await StopAsync();
            }
            else _startCts?.Cancel();
            while (State != RecorderState.Idle) await Task.Delay(50);
        }
        finally { _closing = false; }
        _shell.Close();
    }
}
