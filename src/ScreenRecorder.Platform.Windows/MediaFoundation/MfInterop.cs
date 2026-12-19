using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.MediaFoundation;

namespace ScreenRecorder.Platform.Windows.MediaFoundation;

/// <summary>MFStartup/MFShutdown for the process (started lazily on first use, shut down at exit).</summary>
internal static class MfRuntime
{
    private static readonly object Lock = new();
    private static bool _started;
    private static string? _error;

    /// <summary>Starts Media Foundation once. Throws with a helpful message if it isn't available (Windows "N" editions).</summary>
    public static void EnsureStarted()
    {
        lock (Lock)
        {
            if (_started) return;
            if (_error is not null) throw new InvalidOperationException(_error);
            try
            {
                MediaFactory.MFStartup(useLightVersion: false).CheckError();
                _started = true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SharpGenException)
            {
                _error = "Windows Media Foundation is not available (" + ex.Message + "). On Windows N/KN editions install the " +
                         "Media Feature Pack, or download ffmpeg and pick an ffmpeg encoder preset.";
                throw new InvalidOperationException(_error, ex);
            }
        }
    }

    public static void Shutdown()
    {
        lock (Lock)
        {
            if (!_started) return;
            _started = false;
            try { MediaFactory.MFShutdown(); } catch (SharpGenException) { }
        }
    }
}

/// <summary>HRESULTs and constants not exposed (or not exposed as values) by Vortice.</summary>
internal static class MfConst
{
    public const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    public const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    public const int MF_E_NOTACCEPTING = unchecked((int)0xC00D36B5);
    public const int MF_E_NO_EVENTS_AVAILABLE = unchecked((int)0xC00D3E80);
    public const int MF_E_NO_MORE_TYPES = unchecked((int)0xC00D36B9);

    public const int MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x100;
    public const int MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES = 0x200;
    public const uint MF_EVENT_FLAG_NO_WAIT = 1;

    public const uint MFVideoInterlace_Progressive = 2;
    public const uint MFNominalRange_16_235 = 2;
    public const uint MFVideoTransferMatrix_BT709 = 1;
    public const uint MFVideoPrimaries_BT709 = 2;
    public const uint MFVideoTransFunc_709 = 5;

    public const uint eAVEncH264VProfile_High = 100;
    public const uint eAVEncH265VProfile_Main_420_8 = 1;

    public const int FourCC_NV12 = 0x3231564E;

    // ICodecAPI property GUIDs (codecapi.h)
    public static readonly Guid AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    public static readonly Guid AVEncCommonQuality = new("fcbf57a3-7ea5-4b0c-9644-69b40c39c391");
    public static readonly Guid AVEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    public static readonly Guid AVEncCommonQualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442dec9f");
    public static readonly Guid AVEncMPVGOPSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    public static readonly Guid AVEncMPVDefaultBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    public static readonly Guid AVEncH264CABACEnable = new("ee6cad62-d305-4248-a50e-e1b255f7caf8");
    public static readonly Guid AVLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");

    // eAVEncCommonRateControlMode
    public const uint RateControl_CBR = 0, RateControl_PeakConstrainedVBR = 1, RateControl_UnconstrainedVBR = 2, RateControl_Quality = 3;

    public static readonly Guid IID_ICodecAPI = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
}

/// <summary>Native MFT_OUTPUT_DATA_BUFFER (x64: 32 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MftOutputDataBuffer
{
    public uint StreamId;
    public nint Sample;
    public uint Status;
    public nint Events;
}

/// <summary>VARIANT for ICodecAPI::SetValue (VT_UI4 / VT_UI8 / VT_BOOL only).</summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct NativeVariant
{
    [FieldOffset(0)] public ushort Vt;
    [FieldOffset(8)] public uint UInt32;
    [FieldOffset(8)] public ulong UInt64;
    [FieldOffset(8)] public short Bool;

    public static NativeVariant U4(uint v) => new() { Vt = 19, UInt32 = v };
    public static NativeVariant U8(ulong v) => new() { Vt = 21, UInt64 = v };
    public static NativeVariant B(bool v) => new() { Vt = 11, Bool = (short)(v ? -1 : 0) };
}

/// <summary>
/// Raw vtable calls where exact HRESULT handling and reference counting matter (IMFTransform::ProcessInput /
/// ProcessOutput, IMFMediaEventGenerator::GetEvent) or where Vortice has no wrapper (ICodecAPI).
/// </summary>
internal static unsafe class MfRaw
{
    // IMFTransform vtable: IUnknown(0-2) ... ProcessMessage 23, ProcessInput 24, ProcessOutput 25
    public static int ProcessInput(IMFTransform t, IMFSample sample)
    {
        var vtbl = *(nint**)t.NativePointer;
        return ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)vtbl[24])(t.NativePointer, 0, sample.NativePointer, 0);
    }

    public static int ProcessOutput(IMFTransform t, ref MftOutputDataBuffer buffer, out uint status)
    {
        var vtbl = *(nint**)t.NativePointer;
        uint s = 0;
        int hr;
        fixed (MftOutputDataBuffer* b = &buffer)
            hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, MftOutputDataBuffer*, uint*, int>)vtbl[25])(t.NativePointer, 0, 1, b, &s);
        status = s;
        return hr;
    }

    /// <summary>IMFMediaEventGenerator::GetEvent (vtable 3). Returns the HRESULT; the event is owned by the caller.</summary>
    public static int GetEvent(nint generator, uint flags, out IMFMediaEvent? ev)
    {
        var vtbl = *(nint**)generator;
        nint p = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)vtbl[3])(generator, flags, &p);
        ev = hr >= 0 && p != 0 ? new IMFMediaEvent(p) : null;
        return hr;
    }

    /// <summary>ICodecAPI::SetValue (vtable 9). Returns the HRESULT (encoders reject unsupported properties).</summary>
    public static int CodecSetValue(nint codecApi, Guid property, NativeVariant value)
    {
        var vtbl = *(nint**)codecApi;
        return ((delegate* unmanaged[Stdcall]<nint, Guid*, NativeVariant*, int>)vtbl[9])(codecApi, &property, &value);
    }
}
