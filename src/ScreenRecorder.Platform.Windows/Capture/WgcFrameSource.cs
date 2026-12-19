using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Foundation.Metadata;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using ScreenRecorder.Recording;
using RectI = ScreenRecorder.Core.Mouse.RectI;

namespace ScreenRecorder.Platform.Windows.Capture;

/// <summary>
/// Windows.Graphics.Capture source for a monitor, a window (e.g. a browser) or a region of a monitor.
/// Frames are copied on the GPU into a fixed-size texture as they arrive; the CPU readback happens only
/// when the frame pacer asks for a frame, so arrival rate (e.g. 144 Hz) is decoupled from output rate.
/// </summary>
public sealed class WgcFrameSource : IScreenSource
{
    private readonly GraphicsCaptureItem _item;
    private readonly RectI? _crop; // relative to the item's content (region capture)
    private readonly bool _captureCursor;
    private readonly bool _hideBorder;
    private readonly object _gpuLock = new();

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDirect3DDevice? _winrtDevice;
    private ID3D11Texture2D? _latest;
    private ID3D11Texture2D? _staging;
    private Direct3D11CaptureFramePool? _pool;
    private GraphicsCaptureSession? _session;
    private SizeInt32 _poolSize;
    private int _validWidth, _validHeight;
    private long _frameCounter, _lastReadCounter = -1;
    private volatile bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public bool HasFrame => Interlocked.Read(ref _frameCounter) > 0;
    public string? Error { get; private set; }
    public long FramesArrived => Interlocked.Read(ref _frameCounter);
    public event Action? Closed;

    /// <summary>Returns the captured area; sizes equal the frame size because everything is in physical pixels.</summary>
    public required Func<RectI> AreaProvider { private get; init; }
    public RectI CurrentArea() => AreaProvider();
    public required double DisplayScale { get; init; }
    public required string Description { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public WgcFrameSource(GraphicsCaptureItem item, int outputWidth, int outputHeight, RectI? crop, bool captureCursor, bool hideBorder)
    {
        _item = item;
        Width = outputWidth;
        Height = outputHeight;
        _crop = crop;
        _captureCursor = captureCursor;
        _hideBorder = hideBorder;
    }

    public static bool IsSupported => GraphicsCaptureSession.IsSupported();

    public void Start()
    {
        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0],
            out _device, out _context).CheckError();

        using (var dxgi = _device!.QueryInterface<IDXGIDevice>())
            _winrtDevice = WinRtInterop.CreateDirect3DDevice(dxgi.NativePointer);

        _latest = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)Width, Height = (uint)Height, MipLevels = 1, ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default, BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.None,
        });
        _staging = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)Width, Height = (uint)Height, MipLevels = 1, ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging, BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.Read,
        });

        _poolSize = _item.Size;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _poolSize);
        _pool.FrameArrived += OnFrameArrived;
        _item.Closed += (_, _) => { Error ??= "The captured window was closed."; Closed?.Invoke(); };

        _session = _pool.CreateCaptureSession(_item);
        try { _session.IsCursorCaptureEnabled = _captureCursor; } catch (Exception) { /* < Win10 2004 */ }
        if (_hideBorder && ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
        {
            try
            {
                _ = GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless).AsTask().Wait(2000);
                _session.IsBorderRequired = false;
            }
            catch (Exception) { /* border stays: harmless */ }
        }
        _session.StartCapture();
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (_disposed) return;
        try
        {
            using var frame = sender.TryGetNextFrame();
            if (frame is null) return;
            var content = frame.ContentSize;

            nint texPtr = WinRtInterop.GetTexturePointer(frame.Surface);
            using (var src = new ID3D11Texture2D(texPtr))
            {
                int sx = 0, sy = 0, w, h;
                if (_crop is { } c)
                {
                    sx = Math.Clamp(c.X, 0, content.Width);
                    sy = Math.Clamp(c.Y, 0, content.Height);
                    w = Math.Min(c.Width, content.Width - sx);
                    h = Math.Min(c.Height, content.Height - sy);
                }
                else
                {
                    w = content.Width;
                    h = content.Height;
                }
                // Never read outside the pool surface, never write outside the output texture.
                w = Math.Min(Math.Min(w, Width), _poolSize.Width - sx);
                h = Math.Min(Math.Min(h, Height), _poolSize.Height - sy);

                if (w > 0 && h > 0)
                {
                    lock (_gpuLock)
                    {
                        if (_disposed) return;
                        _context!.CopySubresourceRegion(_latest!, 0, 0, 0, 0, src, 0, new Box(sx, sy, 0, sx + w, sy + h, 1));
                        _validWidth = w;
                        _validHeight = h;
                    }
                    Interlocked.Increment(ref _frameCounter);
                }
            }

            // Window resized: recreate the pool so we keep receiving full-size frames.
            if (content.Width != _poolSize.Width || content.Height != _poolSize.Height)
            {
                _poolSize = content;
                sender.Recreate(_winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, content);
            }
        }
        catch (Exception ex)
        {
            Error ??= "Capture error: " + ex.Message;
        }
    }

    public unsafe bool TryCopyLatest(Span<byte> destination, out bool isNew)
    {
        isNew = false;
        long counter = Interlocked.Read(ref _frameCounter);
        if (counter == 0 || _disposed) return false;
        int rowBytes = Width * 4;
        lock (_gpuLock)
        {
            if (_disposed) return false;
            _context!.CopyResource(_staging!, _latest!);
            var map = _context.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                int validBytes = _validWidth * 4;
                for (int y = 0; y < Height; y++)
                {
                    var dstRow = destination.Slice(y * rowBytes, rowBytes);
                    if (y < _validHeight)
                    {
                        new ReadOnlySpan<byte>((byte*)map.DataPointer + (long)y * map.RowPitch, validBytes).CopyTo(dstRow);
                        if (validBytes < rowBytes) dstRow[validBytes..].Clear();
                    }
                    else dstRow.Clear();
                }
            }
            finally { _context.Unmap(_staging!, 0); }
        }
        isNew = counter != _lastReadCounter;
        _lastReadCounter = counter;
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _session?.Dispose(); } catch (Exception) { }
        try { _pool?.Dispose(); } catch (Exception) { }
        lock (_gpuLock)
        {
            _staging?.Dispose();
            _latest?.Dispose();
            _context?.Dispose();
            _device?.Dispose();
        }
        (_winrtDevice as IDisposable)?.Dispose();
    }
}
