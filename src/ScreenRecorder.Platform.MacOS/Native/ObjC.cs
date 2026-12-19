using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ScreenRecorder.Platform.MacOS.Native;

[StructLayout(LayoutKind.Sequential)] internal struct CGPoint { public double X, Y; }
[StructLayout(LayoutKind.Sequential)] internal struct CGRect { public double X, Y, W, H; }
[StructLayout(LayoutKind.Sequential)]
internal struct CMTime
{
    public long Value; public int Timescale; public uint Flags; public long Epoch;
    public CMTime(long value, int timescale) => (Value, Timescale, Flags, Epoch) = (value, timescale, 1, 0);
    public readonly bool IsValid => (Flags & 1) != 0 && Timescale > 0;
    public readonly double Seconds => (double)Value / Timescale;
    /// <summary>Host-clock time as Stopwatch ticks: both count mach uptime, Stopwatch in nanoseconds.</summary>
    public readonly long Ticks => (long)((Int128)Value * System.Diagnostics.Stopwatch.Frequency / Timescale);
}

/// <summary>
/// The small part of the Objective-C runtime the backend needs. Methods that return structs larger than two
/// registers need a different entry point on Intel, so those values are read through key-value coding instead.
/// </summary>
internal static unsafe partial class ObjC
{
    private const string Lib = "/usr/lib/libobjc.A.dylib";
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial nint objc_getClass(string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial nint objc_getProtocol(string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial nint sel_registerName(string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial nint objc_allocateClassPair(nint super, string name, nuint extra);
    [LibraryImport(Lib)] private static partial void objc_registerClassPair(nint cls);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] private static partial byte class_addMethod(nint cls, nint sel, nint imp, string types);
    [LibraryImport(Lib)] private static partial byte class_addProtocol(nint cls, nint protocol);
    [LibraryImport(Lib)] private static partial nint objc_autoreleasePoolPush();
    [LibraryImport(Lib)] private static partial void objc_autoreleasePoolPop(nint pool);

    private const string Msg = "objc_msgSend";
    [LibraryImport(Lib, EntryPoint = Msg)] private static partial nint send(nint o, nint s);
    [LibraryImport(Lib, EntryPoint = Msg)] private static partial nint send(nint o, nint s, nint a);
    [LibraryImport(Lib, EntryPoint = Msg)] private static partial nint send(nint o, nint s, nint a, nint b);
    [LibraryImport(Lib, EntryPoint = Msg)] private static partial nint send(nint o, nint s, nint a, nint b, nint c);
    [LibraryImport(Lib, EntryPoint = Msg)] private static partial nint send(nint o, nint s, nint a, nint b, nint c, nint d);
    [LibraryImport(Lib, EntryPoint = Msg)] private static partial byte sendBool(nint o, nint s, nint a);
    [LibraryImport(Lib, EntryPoint = Msg)] private static partial byte sendBool(nint o, nint s, nint a, nint b, nint c, nint d);
    [LibraryImport(Lib, EntryPoint = Msg)] private static partial double sendDouble(nint o, nint s);
    [LibraryImport(Lib, EntryPoint = Msg)] private static partial nint sendD(nint o, nint s, double a);
    [LibraryImport(Lib, EntryPoint = Msg)] private static partial void sendRect(nint o, nint s, CGRect a);
    [LibraryImport(Lib, EntryPoint = Msg)] private static partial void sendTime(nint o, nint s, CMTime a);

    private static readonly ConcurrentDictionary<string, nint> Selectors = new();
    private static nint Sel(string name) => Selectors.GetOrAdd(name, static n => sel_registerName(n));

    static ObjC()
    {
        // Classes are only found once their framework is loaded.
        foreach (var f in (string[])["Foundation", "AppKit", "AVFoundation", "ScreenCaptureKit"])
            NativeLibrary.TryLoad($"/System/Library/Frameworks/{f}.framework/{f}", out _);
    }

    public static nint Class(string name) => objc_getClass(name);
    public static nint Send(nint o, string sel) => send(o, Sel(sel));
    public static nint Send(nint o, string sel, nint a) => send(o, Sel(sel), a);
    public static nint Send(nint o, string sel, nint a, nint b) => send(o, Sel(sel), a, b);
    public static nint Send(nint o, string sel, nint a, nint b, nint c) => send(o, Sel(sel), a, b, c);
    public static nint Send(nint o, string sel, nint a, nint b, nint c, nint d) => send(o, Sel(sel), a, b, c, d);
    public static bool SendBool(nint o, string sel, nint a) => sendBool(o, Sel(sel), a) != 0;
    public static bool SendBool(nint o, string sel, nint a, nint b, nint c, nint d) => sendBool(o, Sel(sel), a, b, c, d) != 0;
    public static double SendDouble(nint o, string sel) => sendDouble(o, Sel(sel));
    public static void Send(nint o, string sel, CGRect r) => sendRect(o, Sel(sel), r);
    public static void Send(nint o, string sel, CMTime t) => sendTime(o, Sel(sel), t);

    public static nint New(string cls) => Send(Send(Class(cls), "alloc"), "init");
    public static nint Retain(nint o) => o == 0 ? 0 : Send(o, "retain");
    public static void Release(nint o) { if (o != 0) Send(o, "release"); }

    // ── Foundation values (valid until the surrounding pool is drained unless retained) ──
    public static nint Str(string s)
    {
        fixed (char* p = s) return Send(Send(Send(Class("NSString"), "alloc"), "initWithCharacters:length:", (nint)p, s.Length), "autorelease");
    }
    public static string? ToStr(nint nsString) => nsString == 0 ? null : Marshal.PtrToStringUTF8(Send(nsString, "UTF8String"));
    public static nint Num(long v) => Send(Class("NSNumber"), "numberWithLongLong:", (nint)v);
    public static nint Num(double v) => sendD(Class("NSNumber"), Sel("numberWithDouble:"), v);
    public static nint Bool(bool v) => Send(Class("NSNumber"), "numberWithBool:", v ? 1 : 0);
    public static nint Array(params ReadOnlySpan<nint> items)
    {
        fixed (nint* p = items) return Send(Class("NSArray"), "arrayWithObjects:count:", (nint)p, items.Length);
    }
    public static nint Dict(params ReadOnlySpan<(nint Key, nint Value)> items)
    {
        var d = Send(Class("NSMutableDictionary"), "dictionary");
        foreach (var (k, v) in items) Send(d, "setObject:forKey:", v, k);
        return d;
    }
    public static IEnumerable<nint> Items(nint array)
    {
        if (array == 0) yield break;
        nint n = Send(array, "count");
        for (nint i = 0; i < n; i++) yield return Send(array, "objectAtIndex:", i);
    }
    public static nint Get(nint dict, string key) => dict == 0 ? 0 : Send(dict, "objectForKey:", Str(key));

    /// <summary>A struct property, boxed by KVC into an NSValue and copied out.</summary>
    public static T Struct<T>(nint o, string key) where T : unmanaged
    {
        T v = default;
        var boxed = Send(o, "valueForKey:", Str(key));
        if (boxed != 0) Send(boxed, "getValue:size:", (nint)(&v), sizeof(T));
        return v;
    }

    public static string ErrorText(nint nsError) => nsError == 0 ? "unknown error"
        : $"{ToStr(Send(nsError, "localizedDescription"))} ({ToStr(Send(nsError, "domain"))} {Send(nsError, "code")})";

    /// <summary>Temporary Objective-C objects made inside are freed on Dispose. Must not cross threads or awaits.</summary>
    public readonly ref struct Pool
    {
        private readonly nint _pool;
        public Pool() => _pool = objc_autoreleasePoolPush();
        public void Dispose() => objc_autoreleasePoolPop(_pool);
    }

    // ── blocks ──
    [StructLayout(LayoutKind.Sequential)]
    private struct Block { public nint Isa; public int Flags, Reserved; public nint Invoke; public nint Descriptor; public nint State; }

    private static readonly nint GlobalBlockClass = NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "_NSConcreteGlobalBlock");
    private static readonly nint BlockDescriptor = CreateDescriptor();
    private static nint CreateDescriptor()
    {
        var d = (nuint*)NativeMemory.AllocZeroed((nuint)(2 * sizeof(nuint)));
        d[1] = (nuint)sizeof(Block);
        return (nint)d;
    }

    /// <summary>
    /// Calls something that takes a <c>void (^)(id, NSError*)</c> or (with <paramref name="objects"/> false) <c>void (^)(BOOL)</c> completion handler and waits
    /// for it. Objects passed to the handler are retained for the caller. The block is "global", so the runtime never
    /// copies or frees it; its few bytes are leaked on timeout, as the handler may still run.
    /// </summary>
    public static (nint First, nint Second) Await(Action<nint> call, TimeSpan timeout, string what, bool objects = true)
    {
        var completion = new Completion(objects);
        var state = GCHandle.Alloc(completion);
        var block = (Block*)NativeMemory.AllocZeroed((nuint)sizeof(Block));
        *block = new Block
        {
            Isa = GlobalBlockClass, Flags = 1 << 28 /* BLOCK_IS_GLOBAL */, Descriptor = BlockDescriptor, State = GCHandle.ToIntPtr(state),
            Invoke = (nint)(delegate* unmanaged[Cdecl]<Block*, nint, nint, void>)&OnComplete,
        };
        call((nint)block);
        if (!completion.Done.Wait(timeout)) throw new TimeoutException($"{what} didn't respond.");
        state.Free();
        NativeMemory.Free(block);
        return completion.Result;
    }

    private sealed class Completion(bool objects)
    {
        public readonly bool Objects = objects;
        public readonly ManualResetEventSlim Done = new();
        public (nint, nint) Result;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnComplete(Block* block, nint a, nint b)
    {
        if (GCHandle.FromIntPtr(block->State).Target is not Completion c) return;
        // With a single BOOL argument, b is whatever was in the register.
        c.Result = c.Objects ? (Retain(a), Retain(b)) : (a, 0);
        c.Done.Set();
    }

    /// <summary>As <see cref="Await"/>, for handlers whose only argument is an NSError. Throws if it isn't nil.</summary>
    public static void AwaitError(Action<nint> call, TimeSpan timeout, string what)
    {
        var completion = new ErrorCompletion();
        var state = GCHandle.Alloc(completion);
        var block = (Block*)NativeMemory.AllocZeroed((nuint)sizeof(Block));
        *block = new Block
        {
            Isa = GlobalBlockClass, Flags = 1 << 28, Descriptor = BlockDescriptor, State = GCHandle.ToIntPtr(state),
            Invoke = (nint)(delegate* unmanaged[Cdecl]<Block*, nint, void>)&OnError,
        };
        call((nint)block);
        if (!completion.Done.Wait(timeout)) throw new TimeoutException($"{what} didn't respond.");
        state.Free();
        NativeMemory.Free(block);
        if (completion.Error is not null) throw new InvalidOperationException($"{what} failed: {completion.Error}");
    }

    private sealed class ErrorCompletion
    {
        public readonly ManualResetEventSlim Done = new();
        public string? Error;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnError(Block* block, nint error)
    {
        if (GCHandle.FromIntPtr(block->State).Target is not ErrorCompletion c) return;
        if (error != 0) c.Error = ErrorText(error);
        c.Done.Set();
    }

    // ── one delegate class for all sample-buffer callbacks ──
    /// <summary>Receives the sample buffers and errors of an SCStream or an AVCapture output.</summary>
    public sealed class Receiver : IDisposable
    {
        private static readonly ConcurrentDictionary<nint, Receiver> Live = new();
        private static readonly nint ReceiverClass = Register();
        private readonly Action<nint, nint> _onSample;
        private readonly Action<string>? _onStopped;
        public nint Handle { get; }

        /// <param name="onSample">Sample buffer and SCStream output type (0 screen, 1 audio); on the capture queue.</param>
        public Receiver(Action<nint, nint> onSample, Action<string>? onStopped = null)
        {
            (_onSample, _onStopped) = (onSample, onStopped);
            Handle = Send(Send(ReceiverClass, "alloc"), "init");
            Live[Handle] = this;
        }

        private static nint Register()
        {
            var cls = objc_allocateClassPair(Class("NSObject"), "ScreenRecorderSampleReceiver", 0);
            class_addMethod(cls, Sel("stream:didOutputSampleBuffer:ofType:"), (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void>)&StreamSample, "v@:@^vq");
            class_addMethod(cls, Sel("stream:didStopWithError:"), (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, void>)&StreamStopped, "v@:@@");
            class_addMethod(cls, Sel("captureOutput:didOutputSampleBuffer:fromConnection:"), (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, nint, nint, void>)&CaptureSample, "v@:@^v@");
            foreach (var p in (string[])["SCStreamOutput", "SCStreamDelegate", "AVCaptureVideoDataOutputSampleBufferDelegate"])
                if (objc_getProtocol(p) is not 0 and var protocol) class_addProtocol(cls, protocol);
            objc_registerClassPair(cls);
            return cls;
        }

        private static void Deliver(nint self, nint sample, nint type)
        {
            if (!Live.TryGetValue(self, out var r)) return;
            try { r._onSample(sample, type); }
            catch (Exception ex) { r._onStopped?.Invoke(ex.Message); } // never unwind into Objective-C
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void StreamSample(nint self, nint cmd, nint stream, nint sample, nint type) => Deliver(self, sample, type);
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void CaptureSample(nint self, nint cmd, nint output, nint sample, nint connection) => Deliver(self, sample, 0);
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void StreamStopped(nint self, nint cmd, nint stream, nint error)
        {
            if (!Live.TryGetValue(self, out var r)) return;
            try { r._onStopped?.Invoke(ErrorText(error)); } catch (Exception) { /* nothing above us can handle it */ }
        }

        public void Dispose()
        {
            if (Live.TryRemove(Handle, out _)) Release(Handle);
        }
    }
}
