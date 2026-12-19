using System.Runtime.InteropServices;

namespace ScreenRecorder.Platform.MacOS.Native;

/// <summary>C functions and constants of the system frameworks.</summary>
internal static unsafe partial class Mac
{
    private const string FW = "/System/Library/Frameworks/";
    private const string CF = FW + "CoreFoundation.framework/CoreFoundation", CG = FW + "CoreGraphics.framework/CoreGraphics",
        CM = FW + "CoreMedia.framework/CoreMedia", CV = FW + "CoreVideo.framework/CoreVideo", VT = FW + "VideoToolbox.framework/VideoToolbox",
        CA = FW + "CoreAudio.framework/CoreAudio", AT = FW + "AudioToolbox.framework/AudioToolbox", HI = FW + "Carbon.framework/Carbon",
        Sys = "/usr/lib/libSystem.B.dylib";

    public const uint Bgra = 0x42475241; // 'BGRA'

    /// <summary>An exported constant object such as kCVPixelBufferWidthKey.</summary>
    private static nint Const(string lib, string name) => *(nint*)NativeLibrary.GetExport(NativeLibrary.Load(lib), name);
    public static nint CvKey(string name) => Const(CV, name);
    public static nint VtKey(string name) => Const(VT, name);
    public static nint CmKey(string name) => Const(CM, name);
    public static nint AvKey(string name) => Const(FW + "AVFoundation.framework/AVFoundation", name);

    // CoreFoundation
    [LibraryImport(CF)] public static partial void CFRelease(nint o);
    [LibraryImport(CF)] public static partial nint CFRetain(nint o);
    [LibraryImport(CF)] public static partial nint CFRunLoopGetCurrent();
    [LibraryImport(CF)] public static partial void CFRunLoopRun();
    [LibraryImport(CF)] public static partial void CFRunLoopStop(nint loop);
    [LibraryImport(CF)] public static partial void CFRunLoopAddSource(nint loop, nint source, nint mode);
    [LibraryImport(CF)] public static partial nint CFMachPortCreateRunLoopSource(nint alloc, nint port, nint order);
    [LibraryImport(CF)] public static partial void CFMachPortInvalidate(nint port);
    public static nint RunLoopCommonModes => Const(CF, "kCFRunLoopCommonModes");

    // dispatch
    [LibraryImport(Sys, StringMarshalling = StringMarshalling.Utf8)] public static partial nint dispatch_queue_create(string label, nint attr);
    [LibraryImport(Sys)] public static partial void dispatch_release(nint queue);
    [LibraryImport(Sys)] private static partial void dispatch_sync_f(nint queue, nint context, delegate* unmanaged[Cdecl]<nint, void> work);
    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])] private static void Nothing(nint _) { }
    /// <summary>Waits until everything already on a serial queue has run.</summary>
    public static void Drain(nint queue) => dispatch_sync_f(queue, 0, &Nothing);
    [StructLayout(LayoutKind.Sequential)] private struct Timebase { public uint Numer, Denom; }
    [LibraryImport(Sys)] private static partial int mach_timebase_info(out Timebase info);
    private static readonly Timebase Mach = GetTimebase();
    private static Timebase GetTimebase() { mach_timebase_info(out var t); return t; }
    /// <summary>mach_absolute_time units to Stopwatch ticks (nanoseconds of the same clock).</summary>
    public static long HostToTicks(ulong host) => (long)((UInt128)host * Mach.Numer / Mach.Denom);

    // displays, windows, events
    [LibraryImport(CG)] public static partial uint CGMainDisplayID();
    [LibraryImport(CG)] private static partial int CGGetActiveDisplayList(uint max, uint* ids, out uint count);
    [LibraryImport(CG)] public static partial CGRect CGDisplayBounds(uint id);
    [LibraryImport(CG)] private static partial nint CGDisplayCopyDisplayMode(uint id);
    [LibraryImport(CG)] private static partial nuint CGDisplayModeGetPixelWidth(nint mode);
    [LibraryImport(CG)] private static partial nuint CGDisplayModeGetWidth(nint mode);
    [LibraryImport(CG)] private static partial void CGDisplayModeRelease(nint mode);
    [LibraryImport(CG)] public static partial nint CGWindowListCopyWindowInfo(uint option, uint relativeTo);
    [LibraryImport(CG)] public static partial byte CGRectMakeWithDictionaryRepresentation(nint dict, out CGRect rect);
    [LibraryImport(CG)] public static partial byte CGPreflightScreenCaptureAccess();
    [LibraryImport(CG)] public static partial byte CGRequestScreenCaptureAccess();
    [LibraryImport(CG)] public static partial byte CGPreflightListenEventAccess();
    [LibraryImport(CG)] public static partial byte CGRequestListenEventAccess();
    [LibraryImport(CG)] private static partial nint CGEventCreate(nint source);
    [LibraryImport(CG)] public static partial CGPoint CGEventGetLocation(nint e);
    [LibraryImport(CG)] public static partial long CGEventGetIntegerValueField(nint e, uint field);
    [LibraryImport(CG)] public static partial double CGEventGetDoubleValueField(nint e, uint field);
    [LibraryImport(CG)] public static partial nint CGEventTapCreate(uint tap, uint place, uint options, ulong mask, delegate* unmanaged[Cdecl]<nint, uint, nint, nint, nint> callback, nint user);
    [LibraryImport(CG)] public static partial void CGEventTapEnable(nint tap, byte enable);
    [LibraryImport(CG)] public static partial byte CGEventSourceButtonState(int state, uint button);

    public static uint[] Displays()
    {
        uint* ids = stackalloc uint[32];
        if (CGGetActiveDisplayList(32, ids, out var n) != 0) return [];
        return new ReadOnlySpan<uint>(ids, (int)n).ToArray();
    }

    /// <summary>Pixels per point: 2 on Retina displays.</summary>
    public static double DisplayScale(uint id)
    {
        var mode = CGDisplayCopyDisplayMode(id);
        if (mode == 0) return 1;
        double scale = (double)CGDisplayModeGetPixelWidth(mode) / Math.Max(1, CGDisplayModeGetWidth(mode));
        CGDisplayModeRelease(mode);
        return scale > 0 ? scale : 1;
    }

    public static bool TryGetMouse(out double x, out double y)
    {
        (x, y) = (0, 0);
        var e = CGEventCreate(0);
        if (e == 0) return false;
        var p = CGEventGetLocation(e);
        CFRelease(e);
        (x, y) = (p.X, p.Y);
        return true;
    }

    // sample buffers
    [LibraryImport(CM)] public static partial CMTime CMSampleBufferGetPresentationTimeStamp(nint sample);
    [LibraryImport(CM)] public static partial nint CMSampleBufferGetImageBuffer(nint sample);
    [LibraryImport(CM)] public static partial nint CMSampleBufferGetDataBuffer(nint sample);
    [LibraryImport(CM)] public static partial nint CMSampleBufferGetFormatDescription(nint sample);
    [LibraryImport(CM)] public static partial nint CMSampleBufferGetSampleAttachmentsArray(nint sample, byte create);
    [LibraryImport(CM)] public static partial nint CMSampleBufferGetNumSamples(nint sample);
    [LibraryImport(CM)] public static partial int CMSampleBufferGetAudioBufferListWithRetainedBlockBuffer(nint sample, nuint* needed, void* list, nuint size, nint a1, nint a2, uint flags, out nint block);
    [LibraryImport(CM)] public static partial nuint CMBlockBufferGetDataLength(nint block);
    [LibraryImport(CM)] public static partial int CMBlockBufferCopyDataBytes(nint block, nuint offset, nuint length, void* destination);
    [LibraryImport(CM)] public static partial nint CMFormatDescriptionGetExtension(nint desc, nint key);
    [LibraryImport(CM)] public static partial uint CMFormatDescriptionGetMediaSubType(nint desc);
    [LibraryImport(CM)] public static partial long CMVideoFormatDescriptionGetDimensions(nint desc); // { int32 width, height }

    // pixel buffers
    [LibraryImport(CV)] public static partial nint CVPixelBufferGetWidth(nint b);
    [LibraryImport(CV)] public static partial nint CVPixelBufferGetHeight(nint b);
    [LibraryImport(CV)] public static partial nint CVPixelBufferGetBytesPerRow(nint b);
    [LibraryImport(CV)] public static partial nint CVPixelBufferGetBaseAddress(nint b);
    [LibraryImport(CV)] public static partial int CVPixelBufferLockBaseAddress(nint b, ulong flags);
    [LibraryImport(CV)] public static partial int CVPixelBufferUnlockBaseAddress(nint b, ulong flags);
    [LibraryImport(CV)] public static partial int CVPixelBufferPoolCreatePixelBuffer(nint alloc, nint pool, out nint buffer);
    [LibraryImport(CV)] public static partial void CVBufferSetAttachment(nint buffer, nint key, nint value, uint mode);

    // VideoToolbox
    [LibraryImport(VT)] public static partial int VTCompressionSessionCreate(nint alloc, int w, int h, uint codec, nint spec, nint sourceAttributes, nint dataAlloc, delegate* unmanaged[Cdecl]<nint, nint, int, uint, nint, void> callback, nint refcon, out nint session);
    [LibraryImport(VT)] public static partial int VTSessionSetProperty(nint session, nint key, nint value);
    [LibraryImport(VT)] public static partial int VTSessionCopyProperty(nint session, nint key, nint alloc, out nint value);
    [LibraryImport(VT)] public static partial int VTCompressionSessionPrepareToEncodeFrames(nint session);
    [LibraryImport(VT)] public static partial nint VTCompressionSessionGetPixelBufferPool(nint session);
    [LibraryImport(VT)] public static partial int VTCompressionSessionEncodeFrame(nint session, nint image, CMTime pts, CMTime duration, nint properties, nint frameRef, nint info);
    [LibraryImport(VT)] public static partial int VTCompressionSessionCompleteFrames(nint session, CMTime until);
    [LibraryImport(VT)] public static partial void VTCompressionSessionInvalidate(nint session);

    // CoreAudio
    [StructLayout(LayoutKind.Sequential)] public struct AudioAddress(uint selector, uint scope) { public uint Selector = selector, Scope = scope, Element = 0; }
    [LibraryImport(CA)] public static partial int AudioObjectGetPropertyDataSize(uint obj, AudioAddress* addr, uint qSize, void* q, out uint size);
    [LibraryImport(CA)] public static partial int AudioObjectGetPropertyData(uint obj, AudioAddress* addr, uint qSize, void* q, ref uint size, void* data);

    // AudioQueue
    [StructLayout(LayoutKind.Sequential)]
    public struct AudioFormat { public double Rate; public uint Format, Flags, BytesPerPacket, FramesPerPacket, BytesPerFrame, Channels, Bits, Reserved; }
    [StructLayout(LayoutKind.Sequential)] public struct AudioQueueBuffer { public uint Capacity; public float* Data; public uint Bytes; }
    [StructLayout(LayoutKind.Explicit, Size = 64)] public struct AudioTimeStamp { [FieldOffset(8)] public ulong HostTime; [FieldOffset(56)] public uint Flags; }
    [LibraryImport(AT)] public static partial int AudioQueueNewInput(AudioFormat* format, delegate* unmanaged[Cdecl]<nint, nint, AudioQueueBuffer*, AudioTimeStamp*, uint, nint, void> callback, nint user, nint loop, nint mode, uint flags, out nint queue);
    [LibraryImport(AT)] public static partial int AudioQueueSetProperty(nint queue, uint id, void* data, uint size);
    [LibraryImport(AT)] public static partial int AudioQueueAllocateBuffer(nint queue, uint bytes, out AudioQueueBuffer* buffer);
    [LibraryImport(AT)] public static partial int AudioQueueEnqueueBuffer(nint queue, AudioQueueBuffer* buffer, uint packets, nint descs);
    [LibraryImport(AT)] public static partial int AudioQueueStart(nint queue, nint at);
    [LibraryImport(AT)] public static partial int AudioQueueStop(nint queue, byte immediate);
    [LibraryImport(AT)] public static partial int AudioQueueDispose(nint queue, byte immediate);

    // Carbon hotkeys
    [StructLayout(LayoutKind.Sequential)] public struct HotKeyId { public uint Signature, Id; }
    [StructLayout(LayoutKind.Sequential)] public struct EventType { public uint Class, Kind; }
    [LibraryImport(HI)] public static partial nint GetApplicationEventTarget();
    [LibraryImport(HI)] public static partial int RegisterEventHotKey(uint key, uint modifiers, HotKeyId id, nint target, uint options, out nint hotkey);
    [LibraryImport(HI)] public static partial int UnregisterEventHotKey(nint hotkey);
    [LibraryImport(HI)] public static partial int InstallEventHandler(nint target, delegate* unmanaged[Cdecl]<nint, nint, nint, int> handler, nuint count, EventType* types, nint user, out nint handlerRef);
    [LibraryImport(HI)] public static partial int RemoveEventHandler(nint handlerRef);
}
