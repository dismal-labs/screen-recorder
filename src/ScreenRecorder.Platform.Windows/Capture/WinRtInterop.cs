using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;
using ScreenRecorder.Platform.Windows.Native;

namespace ScreenRecorder.Platform.Windows.Capture;

/// <summary>Raw COM/WinRT interop for Windows.Graphics.Capture and Direct3D surface access.</summary>
internal static unsafe class WinRtInterop
{
    private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    public static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    public static GraphicsCaptureItem CreateItemForWindow(nint hwnd) => CreateItem(hwnd, forMonitor: false);
    public static GraphicsCaptureItem CreateItemForMonitor(nint hmon) => CreateItem(hmon, forMonitor: true);

    private static GraphicsCaptureItem CreateItem(nint handle, bool forMonitor)
    {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(NativeMethods.WindowsCreateString(className, className.Length, out var hstr));
        nint factory = 0;
        try
        {
            Marshal.ThrowExceptionForHR(NativeMethods.RoGetActivationFactory(hstr, IID_IGraphicsCaptureItemInterop, out factory));
            var vtbl = *(nint**)factory;
            // IGraphicsCaptureItemInterop: [3] CreateForWindow, [4] CreateForMonitor
            var fn = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)vtbl[forMonitor ? 4 : 3];
            nint itemPtr;
            var iid = IID_IGraphicsCaptureItem;
            Marshal.ThrowExceptionForHR(fn(factory, handle, &iid, &itemPtr));
            try { return GraphicsCaptureItem.FromAbi(itemPtr); }
            finally { Marshal.Release(itemPtr); }
        }
        finally
        {
            if (factory != 0) Marshal.Release(factory);
            NativeMethods.WindowsDeleteString(hstr);
        }
    }

    /// <summary>Wraps a native IDXGIDevice as a WinRT IDirect3DDevice.</summary>
    public static IDirect3DDevice CreateDirect3DDevice(nint dxgiDevice)
    {
        Marshal.ThrowExceptionForHR(NativeMethods.CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out var inspectable));
        try { return WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(inspectable); }
        finally { Marshal.Release(inspectable); }
    }

    /// <summary>Returns an AddRef'd native ID3D11Texture2D for a WinRT surface.</summary>
    public static nint GetTexturePointer(IDirect3DSurface surface)
    {
        var unknown = WinRT.MarshalInspectable<object>.FromManaged(surface);
        try
        {
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, IID_IDirect3DDxgiInterfaceAccess, out var access));
            try
            {
                var vtbl = *(nint**)access;
                var getInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtbl[3];
                var iid = IID_ID3D11Texture2D;
                nint tex;
                Marshal.ThrowExceptionForHR(getInterface(access, &iid, &tex));
                return tex;
            }
            finally { Marshal.Release(access); }
        }
        finally { Marshal.Release(unknown); }
    }
}
