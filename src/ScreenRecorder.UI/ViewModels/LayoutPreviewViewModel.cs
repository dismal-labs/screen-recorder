using System.Drawing;
using CommunityToolkit.Mvvm.ComponentModel;
using ScreenRecorder.Core.Layout;

namespace ScreenRecorder.UI.ViewModels;

/// <summary>One of the live tiles.</summary>
public sealed record LayoutTile(int Number, LayoutPreset Layout, Action<Action<BgraImage>> Read);

/// <summary>A running layout preview. It holds the cameras and microphones until <see cref="Released"/>.</summary>
public sealed partial class LayoutPreviewViewModel : ObservableObject
{
    private readonly LayoutPreviewEngine _engine;
    private readonly Action<Action> _post;
    private int _updatePending, _tilesPending;
    private bool _closed;

    public IReadOnlyList<LayoutTile> Tiles { get; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCameraChoice))]
    public partial IReadOnlyList<string> Cameras { get; private set; }
    public bool HasCameraChoice => Cameras.Count > 1;
    /// <summary>Gives access to the newest large picture.</summary>
    public Action<Action<BgraImage>> Read { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    public partial LayoutTile Selected { get; set; }

    [ObservableProperty] public partial int CameraIndex { get; set; }
    /// <summary>Whether the large picture is flipped left to right, for a prompter's glass.</summary>
    [ObservableProperty] public partial bool Mirrored { get; set; }
    [ObservableProperty] public partial string Status { get; set; }

    public string Title => $"Layout preview – {Selected.Layout.DisplayName}";
    public bool IsClosed => _closed;
    /// <summary>Finishes when every capture device has been released.</summary>
    public Task Released => _engine.Completion;
    /// <summary>In screen pixels. An empty view pauses the drawing, an empty tile only that of the tiles.</summary>
    public Size ViewSize { set => _engine.ViewSize = value; }
    public Size TileSize { set => _engine.TileSize = value; }

    /// <summary>Raised on the UI thread; the argument tells whether the tiles changed too.</summary>
    public event Action<bool>? FrameReady;
    public event Action? Closed;

    /// <summary>Starts opening the sources.</summary>
    public LayoutPreviewViewModel(IPreviewInputs inputs, IReadOnlyList<string> cameras, string? layoutId, Action<string> log, Action<Action> post)
    {
        _post = post;
        _engine = new LayoutPreviewEngine(inputs, log);
        Cameras = cameras;
        Read = _engine.WithFrame;
        Tiles = LayoutPreset.All.Select((l, i) => new LayoutTile(i + 1, l, use => _engine.WithTile(i, use))).ToList();
        Status = _engine.Status;
        Selected = Tiles.First(t => t.Layout == LayoutPreset.ById(layoutId));
        _engine.FrameReady += OnFrame;
        _engine.Start();
    }

    partial void OnSelectedChanged(LayoutTile value) => _engine.Layout = value.Layout;
    partial void OnCameraIndexChanged(int value) => _engine.CameraIndex = value;

    /// <summary>Selects the tile <paramref name="by"/> places further on, going round at the ends.</summary>
    public void Step(int by) => Selected = Tiles[(Selected.Number - 1 + by + Tiles.Count) % Tiles.Count];

    /// <summary>Lets a recording have the devices, which are free when the task finishes. The last pictures stay up.</summary>
    public Task LendDevicesAsync() => _engine.SwitchInputs(null);

    /// <summary>Goes on with other sources, keeping the layout and, if it's still there, the camera.</summary>
    public void Use(IPreviewInputs inputs, IReadOnlyList<string> cameras)
    {
        if (!cameras.SequenceEqual(Cameras))
        {
            var current = Cameras.ElementAtOrDefault(CameraIndex);
            Cameras = cameras;
            CameraIndex = Math.Max(0, cameras.ToList().IndexOf(current ?? ""));
        }
        _engine.SwitchInputs(inputs);
    }

    private void OnFrame(bool tilesChanged) // on the engine thread
    {
        if (tilesChanged) Volatile.Write(ref _tilesPending, 1);
        if (Interlocked.Exchange(ref _updatePending, 1) == 1) return; // the window hasn't drawn the previous one yet
        _post(() =>
        {
            Volatile.Write(ref _updatePending, 0);
            if (_closed) return;
            Status = _engine.Status;
            FrameReady?.Invoke(Interlocked.Exchange(ref _tilesPending, 0) == 1);
        });
    }

    /// <summary>Closes the window and lets go of the devices; see <see cref="Released"/>.</summary>
    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _engine.FrameReady -= OnFrame;
        _engine.Stop();
        Closed?.Invoke();
    }
}
