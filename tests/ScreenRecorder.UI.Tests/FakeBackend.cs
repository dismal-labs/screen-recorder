using ScreenRecorder.Core.Layout;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Recording;

namespace ScreenRecorder.UI.Tests;

internal sealed class FakeBackend : IPlatformBackend
{
    public string Name => "Test";
    public PlatformCapabilities Capabilities { get; set; } = new() { CaptureBorderOption = true, KeepAliveLoopbackOption = true };
    public IReadOnlyList<EncoderPreset> EncoderPresets { get; set; } = EncoderPreset.Available;
    public string? Ffmpeg { get; set; }
    public List<string> Permissions { get; } = [];
    public FakeSession Session { get; } = new();
    public Action? Hotkey { get; private set; }
    public RecordingSettings? Started { get; private set; }
    public ScreenTarget? Target { get; private set; }
    public string? OpenedFolder { get; private set; }
    public bool? Excluded { get; private set; }

    public string? LocateFfmpeg(string? configured) => Ffmpeg;
    public Task<string> FfmpegVersionAsync(string ffmpeg) => Task.FromResult("7.1");

    public IReadOnlyList<MonitorTarget> Monitors() =>
    [
        new(1, @"\\.\DISPLAY1", new RectI(0, 0, 3840, 2160), true, 1.5),
        new(2, @"\\.\DISPLAY2", new RectI(3840, 0, 1920, 1080), false),
    ];
    public List<WindowTarget> OpenWindows { get; } =
        [new(10, "Avalonia Docs – Getting started", "msedge", true), new(11, "recorder – Visual Studio Code", "Code", false)];
    public IReadOnlyList<WindowTarget> Windows(nint exclude = 0) => OpenWindows.ToList();
    public bool WindowExists(WindowTarget window) => OpenWindows.Contains(window);
    public IReadOnlyList<AudioEndpoint> AudioDevices(bool loopback) => loopback
        ? [new("out1", "Speakers (Realtek Audio)", true, true), new("out2", "Headphones (USB DAC)", true, false)]
        : [new("in1", "Microphone (Shure MV7)", false, true), new("in2", "Line In (Realtek Audio)", false, false)];
    public List<CameraDevice> CameraList { get; } = [new("Logitech BRIO", "cam1"), new("Elgato Cam Link 4K", "cam2")];
    public IReadOnlyList<CameraDevice> Cameras() => CameraList.ToList();
    public IReadOnlyList<CameraMode> CameraModes(string deviceId) => [new("MJPG", 1920, 1080, 60, 1), new("NV12", 1280, 720, 30, 1)];

    public IDisposable? RegisterRecordHotkey(nint window, Action pressed) { Hotkey = pressed; return new MemoryStream(); }
    public void SetExcludedFromCapture(nint window, bool excluded) => Excluded = excluded;
    public IReadOnlyList<string> CheckPermissions(RecordingSettings settings) => Permissions;
    public void OpenFolder(string path) => OpenedFolder = path;
    public IRecordingSession CreateSession(RecordingSettings settings, ScreenTarget? target, string? ffmpeg, Action<string> log)
    {
        if (Preview is { Released: false }) throw new InvalidOperationException("The preview still holds the devices.");
        (Started, Target) = (settings, target);
        Session.Cameras = settings.Cameras.Count;
        Session.HoldsDevices = true;
        return Session;
    }

    public FakePreviewInputs? Preview { get; private set; }
    public IPreviewInputs CreatePreviewInputs(ScreenTarget? target, RecordingSettings settings, string? ffmpeg, Action<string> log)
    {
        if (Preview is { Released: false }) throw new InvalidOperationException("The previous preview still holds the devices.");
        if (Session.HoldsDevices) throw new InvalidOperationException("The recording still holds the devices.");
        return Preview = new FakePreviewInputs(settings.Cameras.Count);
    }

    public IScreenSource OpenScreen(ScreenCaptureRequest request, CancellationToken ct) => throw new NotSupportedException();
    public ICameraSource OpenCamera(CameraRequest request) => throw new NotSupportedException();
    public IAudioCapture OpenAudio(AudioRequest request) => throw new NotSupportedException();
    public IMouseSource CreateMouseSource(IScreenSource screen) => throw new NotSupportedException();
    public IVideoFrameSink CreateNativeEncoder(MovOutputJob job, EncoderPreset preset, Action<string> log) => throw new NotSupportedException();
    public string ProbeNativeEncoder(MovOutputJob job, EncoderPreset preset, Action<string> log) => throw new NotSupportedException();
    public IDisposable? RaiseTimerResolution() => null;
    public void Dispose() { }
}

internal sealed class FakeSession : IRecordingSession
{
    public string Folder => Path.Combine(Path.GetTempPath(), "2026-12-19_14-05-12 Demo");
    /// <summary>When set, StartAsync waits for it, like a system picker dialog would.</summary>
    public TaskCompletionSource? StartGate { get; set; }
    public Exception? StartError { get; set; }
    public Exception? StopError { get; set; }
    public int Stops { get; private set; }
    public bool Disposed { get; private set; }
    public RecordingPhase Phase { get; set; } = RecordingPhase.Recording;

    public async Task StartAsync(CancellationToken ct)
    {
        if (StartGate is not null) await StartGate.Task.WaitAsync(ct);
        if (StartError is not null) throw StartError;
    }

    /// <summary>When set, StopAsync waits for it, like for an encoder that is behind.</summary>
    public TaskCompletionSource? StopGate { get; set; }
    /// <summary>What each track reports once stopping.</summary>
    public Dictionary<string, FinishStatus> Finish { get; } = [];
    public Dictionary<string, string> Errors { get; } = [];
    /// <summary>When set, stopping waits for the transcript until it's skipped.</summary>
    public TaskCompletionSource? TranscriptGate { get; set; }
    public bool IsFinishingTranscript { get; private set; }
    public void SkipTranscript() => TranscriptGate!.SetResult();

    public async Task<SessionManifest> StopAsync()
    {
        Stops++;
        if (StopGate is not null) await StopGate.Task;
        if (TranscriptGate is not null)
        {
            IsFinishingTranscript = true;
            HoldsDevices = false;
            await TranscriptGate.Task;
            IsFinishingTranscript = false;
        }
        return await (StopError is not null ? Task.FromException<SessionManifest>(StopError)
            : Task.FromResult(new SessionManifest { DurationSeconds = 754, Tracks = [new() { Id = "screen", Kind = "video", Role = "screen", File = "screen.mov" }] }));
    }

    public RecordingStatus Status() => new(Phase, 1.2, new TimeSpan(0, 12, 34), "14:17:46:21", new TrackStatus[]
    {
        new("screen", TrackKind.Video, "DISPLAY1 3840x2160", 45261, 0, null),
        new("camera-1", TrackKind.Video, "Logitech BRIO", 22630, 4, null),
        new("audio-1", TrackKind.Audio, "Speakers (Realtek Audio)", 36208800, 0, null),
        new("audio-2", TrackKind.Audio, "Microphone (Shure MV7)", 36208800, 0, null),
        new("mouse", TrackKind.Mouse, "mouse.csv", 91204, 0, null),
    }.Concat(TranscriptGate is null ? [] : [new("transcript-audio-2", TrackKind.Transcript, "Microphone (Shure MV7)", 212, 0, null)])
        .Select(t => t with { Error = Errors.GetValueOrDefault(t.Id), Finish = Stops > 0 ? Finish.GetValueOrDefault(t.Id, FinishStatus.Done) : null }).ToList()) { Caption = Caption };
    public string? Caption { get; set; }

    public int Cameras { get; set; }
    public bool HoldsDevices { get; set; }
    public FakePreviewInputs? Preview { get; private set; }
    public IPreviewInputs CreatePreviewInputs() => Preview = new FakePreviewInputs(Cameras);

    public void Dispose() => (Disposed, HoldsDevices) = (true, false);
}

/// <summary>A desktop with a window on it, plain cameras and a speaking voice.</summary>
internal sealed class FakePreviewInputs(int cameras) : IPreviewInputs
{
    private int _open;
    public bool Released => Volatile.Read(ref _open) == 0;
    public int OpenedCamera { get; private set; } = -1;
    public int CameraCount => cameras;

    public IPreviewPicture OpenScreen() => new Picture(this, "Screen", 960, 540, (x, y) =>
        y < 24 ? new Rgb(40, 44, 54) : x is > 140 and < 820 && y is > 80 and < 460 ? (y < 110 ? new Rgb(210, 214, 222) : new Rgb(246, 247, 249)) : new Rgb(64, 96, 140));
    public IPreviewPicture OpenCamera(int index)
    {
        OpenedCamera = index;
        return new Picture(this, $"Camera {index + 1}", 640, 360, (x, y) =>
            Math.Pow(x - 320, 2) + Math.Pow(y - 150, 2) < 5600 || Math.Pow((x - 320) / 1.4, 2) + Math.Pow(y - 370, 2) < 17000 ? new Rgb(226, 178, 140) : index == 0 ? new Rgb(92, 78, 120) : new Rgb(70, 110, 90));
    }
    public IReadOnlyList<IPreviewMicrophone> OpenMicrophones() => [new Microphone(this)];
    public IDisposable? RaiseTimerResolution() => null;

    private class Device : IDisposable
    {
        private readonly FakePreviewInputs _owner;
        protected Device(FakePreviewInputs owner) => Interlocked.Increment(ref (_owner = owner)._open);
        public string? Error => null;
        public void Dispose()
        {
            Thread.Sleep(30); // releasing a real camera takes a while
            Interlocked.Decrement(ref _owner._open);
        }
    }

    private sealed class Picture : Device, IPreviewPicture
    {
        private readonly BgraImage _image;
        public string Name { get; }
        public int Width => _image.Width;
        public int Height => _image.Height;

        public Picture(FakePreviewInputs owner, string name, int width, int height, Func<int, int, Rgb> pixel) : base(owner)
        {
            (Name, _image) = (name, new BgraImage(width, height));
            for (var i = 0; i < width * height; i++)
            {
                var c = pixel(i % width, i / width);
                (_image.Pixels[i * 4], _image.Pixels[i * 4 + 1], _image.Pixels[i * 4 + 2]) = (c.B, c.G, c.R);
            }
        }

        public void Start(CancellationToken ct) { }
        public bool TryCopyLatest(Span<byte> destination) { _image.Pixels.CopyTo(destination); return true; }
    }

    private sealed class Microphone(FakePreviewInputs owner) : Device(owner), IPreviewMicrophone
    {
        private int _n;
        public string Name => "Microphone (Shure MV7)";
        public float TakePeak() => 0.08f + 0.25f * (float)Math.Abs(Math.Sin(_n++ * 0.35));
    }
}
