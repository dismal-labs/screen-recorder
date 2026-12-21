using System.Diagnostics;
using System.Drawing;
using ScreenRecorder.Core.Audio;

namespace ScreenRecorder.Core.Layout;

/// <summary>
/// Opens the sources and composes them at about 30 fps on its own thread. That thread owns every device;
/// <see cref="Completion"/> finishes once they're all released, so a recording can then open them.
/// Nothing is written to disk. While a recording needs the devices, <see cref="SwitchInputs"/> hands them over and
/// back; the last pictures stay up in between.
/// </summary>
public sealed class LayoutPreviewEngine
{
    private const double FrameSeconds = 1 / 30.0;
    /// <summary>The layout tiles are refreshed every this many frames.</summary>
    private const int TileInterval = 5;
    private const int MaxCanvasWidth = 1920, MaxCanvasHeight = 1200;

    private IPreviewInputs? _inputs; // only used on the engine thread
    private readonly object _switchLock = new();
    private (IPreviewInputs? Inputs, TaskCompletionSource Done)? _switch;
    private readonly Action<string> _log;
    private readonly object _frontLock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly VoiceMeter _voice = new();
    private BgraImage? _front, _back;
    private readonly BgraImage?[] _tiles = new BgraImage?[LayoutPreset.All.Count];
    private volatile LayoutPreset _layout = LayoutPreset.Default;
    private volatile int _cameraIndex;
    private long _viewSize, _tileSize; // width << 32 | height

    public LayoutPreset Layout { get => _layout; set => _layout = value; }
    public int CameraIndex { get => _cameraIndex; set => _cameraIndex = value; }
    public Size ViewSize { set => Volatile.Write(ref _viewSize, Pack(value)); }
    public Size TileSize { set => Volatile.Write(ref _tileSize, Pack(value)); }
    public Task Completion => _completion.Task;
    public string Status { get; private set; } = "Opening sources…";

    /// <summary>Raised on the engine thread after each frame; the argument tells whether the tiles changed too.</summary>
    public event Action<bool>? FrameReady;

    public LayoutPreviewEngine(IPreviewInputs inputs, Action<string> log)
    {
        _inputs = inputs;
        _log = log;
    }

    public void Start()
    {
        // Below normal: a recording that runs at the same time comes first.
        var t = new Thread(Run) { IsBackground = true, Name = "Layout preview", Priority = ThreadPriority.BelowNormal };
        t.Start();
    }

    public void Stop() => _stop.Cancel();

    /// <summary>
    /// Releases every device, which has happened when the task finishes, and goes on with <paramref name="inputs"/>.
    /// With null it only shows the last pictures until the next call.
    /// </summary>
    public Task SwitchInputs(IPreviewInputs? inputs)
    {
        lock (_switchLock)
        {
            var done = _switch?.Done ?? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _switch = (inputs, done);
            return Task.WhenAny(done.Task, Completion); // stopping releases them too
        }
    }

    /// <summary>Gives access to the newest picture. Keep it short: it blocks the engine.</summary>
    public void WithFrame(Action<BgraImage> use)
    {
        lock (_frontLock) if (_front is not null) use(_front);
    }

    public void WithTile(int index, Action<BgraImage> use)
    {
        lock (_frontLock) if (_tiles[index] is { } t) use(t);
    }

    private static long Pack(Size s) => (long)Math.Max(0, s.Width) << 32 | (uint)Math.Max(0, s.Height);
    private static Size Unpack(long v) => new((int)(v >> 32), (int)v);

    private void Run()
    {
        IReadOnlyList<IPreviewMicrophone> mics = [];
        LiveInput? screen = null, camera = null;
        string? problem = null;
        IDisposable? timer = null;
        int? openCamera = null;
        BgraImage? screenImage = null, cameraImage = null; // kept while the inputs are switched

        void Open()
        {
            if (_inputs is null) return;
            timer = _inputs.RaiseTimerResolution();
            try
            {
                if (_inputs.OpenScreen() is { } picture) screen = new LiveInput(picture);
                else screenImage = null;
            }
            catch (Exception ex)
            {
                // Layouts are still useful with a placeholder.
                screenImage = null;
                problem = "Screen: " + ex.Message;
                _log("Preview: screen capture failed: " + ex.Message);
            }
            mics = _inputs.OpenMicrophones();
        }

        void Release()
        {
            foreach (var d in new IDisposable?[] { screen, camera }.Concat(mics))
            {
                try { d?.Dispose(); }
                catch (Exception ex) { _log("Preview: could not release a device: " + ex.Message); }
            }
            timer?.Dispose();
            (screen, camera, mics, timer, problem, openCamera) = (null, null, [], null, null, null);
        }

        try
        {
            Open();
            int frame = 0;
            long last = Stopwatch.GetTimestamp();
            while (!_stop.IsCancellationRequested)
            {
                (IPreviewInputs? Inputs, TaskCompletionSource Done)? change;
                lock (_switchLock) (change, _switch) = (_switch, null);
                if (change is { } c)
                {
                    Release();
                    _inputs = c.Inputs;
                    c.Done.SetResult();
                    Open();
                }
                if (_inputs is not null && _cameraIndex != openCamera)
                {
                    if (openCamera is not null) cameraImage = null; // another camera, not the same one reopened
                    openCamera = _cameraIndex;
                    camera?.Dispose();
                    camera = null;
                    if (openCamera >= 0 && openCamera < _inputs.CameraCount) camera = new LiveInput(_inputs.OpenCamera(openCamera.Value));
                    else cameraImage = null;
                }
                if (screen is not null) screenImage = screen.Latest() ?? (screen.Failed ? null : screenImage);
                if (camera is not null) cameraImage = camera.Latest() ?? (camera.Failed ? null : cameraImage);

                long now = Stopwatch.GetTimestamp();
                var elapsed = Stopwatch.GetElapsedTime(last, now).TotalSeconds;
                last = now;
                _voice.Advance(mics.Count == 0 ? 0 : mics.Max(m => m.TakePeak()), elapsed);

                var view = Unpack(Volatile.Read(ref _viewSize));
                if (view.Width >= 16 && view.Height >= 16) // not minimised
                {
                    bool tiles = frame++ % TileInterval == 0;
                    Compose(view, tiles, screenImage, cameraImage);
                    Status = _inputs is null ? "Waiting for the recording…" : DescribeSources(screen, camera, mics, problem);
                    FrameReady?.Invoke(tiles);
                }

                var rest = FrameSeconds - Stopwatch.GetElapsedTime(now).TotalSeconds;
                _stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(Math.Max(rest, 0.002)));
            }
        }
        catch (Exception ex)
        {
            Status = "Preview stopped: " + ex.Message;
            _log("Preview stopped: " + ex);
            FrameReady?.Invoke(false);
        }
        finally
        {
            Release();
            _completion.SetResult();
        }
    }

    private void Compose(Size view, bool tiles, BgraImage? screen, BgraImage? camera)
    {
        double aspect = screen?.Aspect ?? 16.0 / 9;
        var (w, h) = Fit(new Size(Math.Min(view.Width, MaxCanvasWidth), Math.Min(view.Height, MaxCanvasHeight)), aspect);
        if (_back is null || _back.Width != w || _back.Height != h) _back = new BgraImage(w, h);
        LayoutCompositor.Render(_layout, _back, screen, camera, _voice);

        BgraImage?[]? newTiles = null;
        var tile = Unpack(Volatile.Read(ref _tileSize));
        if (tiles && tile.Width >= 16 && tile.Height >= 16)
        {
            var (tw, th) = Fit(tile, aspect);
            // Shrink each source once; every tile is then drawn from the small copy.
            var smallScreen = Shrink(screen, tw * 2);
            var smallCamera = Shrink(camera, tw * 2);
            newTiles = new BgraImage?[_tiles.Length];
            for (int i = 0; i < newTiles.Length; i++)
                LayoutCompositor.Render(LayoutPreset.All[i], newTiles[i] = new BgraImage(tw, th), smallScreen, smallCamera, _voice);
        }
        lock (_frontLock)
        {
            (_front, _back) = (_back, _front);
            newTiles?.CopyTo(_tiles, 0);
        }
    }

    private static (int Width, int Height) Fit(Size area, double aspect)
    {
        var b = new Box(0, 0, area.Width, area.Height).Contain(aspect);
        return (Math.Max(1, (int)Math.Round(b.Width)), Math.Max(1, (int)Math.Round(b.Height)));
    }

    private static BgraImage? Shrink(BgraImage? src, int width)
    {
        if (src is null || src.Width <= width) return src;
        var small = new BgraImage(width, Math.Max(1, (int)Math.Round(width / src.Aspect)));
        LayoutCompositor.DrawScaled(small, src, new Box(0, 0, small.Width, small.Height), 0);
        return small;
    }

    private string DescribeSources(LiveInput? screen, LiveInput? camera, IReadOnlyList<IPreviewMicrophone> mics, string? problem)
    {
        var mic = mics.Count == 0 ? "Microphone: none ticked"
            : mics.FirstOrDefault(m => m.Error is not null)?.Error
              ?? (mics.Count == 1 ? mics[0].Name : $"{mics.Count} microphones");
        return string.Join("   •   ",
            problem ?? screen?.Describe() ?? "Screen: not recorded",
            camera?.Describe() ?? "Camera: none ticked",
            mic);
    }

    /// <summary>A frame source with a buffer for its newest picture. Opens in the background.</summary>
    private sealed class LiveInput : IDisposable
    {
        private readonly IPreviewPicture _source;
        private readonly Task _opening;
        private readonly CancellationTokenSource _cancel = new();
        private BgraImage? _image; // the size is only known once the source is open
        private bool _hasImage;

        public LiveInput(IPreviewPicture source)
        {
            _source = source;
            _opening = Task.Run(() => source.Start(_cancel.Token));
        }

        public BgraImage? Latest()
        {
            if (!_opening.IsCompletedSuccessfully) return null;
            _image ??= new BgraImage(_source.Width, _source.Height);
            if (_source.TryCopyLatest(_image.Pixels)) _hasImage = true;
            return _hasImage ? _image : null;
        }

        private string? Error => _source.Error ?? _opening.Exception?.GetBaseException().Message;
        /// <summary>There won't be a picture.</summary>
        public bool Failed => !_hasImage && Error is not null;

        public string Describe()
        {
            if (Error is { } error) return error;
            return _hasImage ? $"{_source.Name} {_source.Width}x{_source.Height}" : $"{_source.Name}: opening…";
        }

        public void Dispose()
        {
            // Start() must have returned before the source can be released.
            _cancel.Cancel();
            try { _opening.Wait(); } catch (AggregateException) { }
            _source.Dispose();
        }
    }
}
