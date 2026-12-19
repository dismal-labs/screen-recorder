using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ScreenRecorder.Recording;

namespace ScreenRecorder.Platform.Linux.Audio;

/// <summary>
/// Audio through libpulse, which both PulseAudio and PipeWire (pipewire-pulse) serve. System audio is the
/// "monitor" source of an output device.
/// </summary>
internal static unsafe partial class PulseAudio
{
    private const string Pulse = "libpulse.so.0", Simple = "libpulse-simple.so.0";
    private const int SampleFloat32Le = 5, StreamRecord = 2, ContextReady = 4, ContextFailed = 5, ContextTerminated = 6;

    [StructLayout(LayoutKind.Sequential)]
    private struct SampleSpec { public int Format; public uint Rate; public byte Channels; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferAttr { public uint MaxLength, TLength, PreBuf, MinReq, FragSize; }

    /// <summary>Start of pa_source_info.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SourceInfo
    {
        public nint Name;
        public uint Index;
        public nint Description;
        public SampleSpec Spec;
        public byte MapChannels;
        public fixed int Map[32];
        public uint OwnerModule;
        public byte VolumeChannels;
        public fixed uint Volume[32];
        public int Mute;
        public uint MonitorOfSink;
        public nint MonitorOfSinkName;
    }

    [LibraryImport(Pulse)] private static partial nint pa_mainloop_new();
    [LibraryImport(Pulse)] private static partial void pa_mainloop_free(nint m);
    [LibraryImport(Pulse)] private static partial nint pa_mainloop_get_api(nint m);
    [LibraryImport(Pulse)] private static partial int pa_mainloop_iterate(nint m, int block, out int retval);
    [LibraryImport(Pulse, StringMarshalling = StringMarshalling.Utf8)] private static partial nint pa_context_new(nint api, string name);
    [LibraryImport(Pulse)] private static partial int pa_context_connect(nint c, nint server, int flags, nint spawnApi);
    [LibraryImport(Pulse)] private static partial int pa_context_get_state(nint c);
    [LibraryImport(Pulse)] private static partial int pa_context_errno(nint c);
    [LibraryImport(Pulse)] private static partial void pa_context_disconnect(nint c);
    [LibraryImport(Pulse)] private static partial void pa_context_unref(nint c);
    [LibraryImport(Pulse)] private static partial nint pa_context_get_source_info_list(nint c, delegate* unmanaged[Cdecl]<nint, SourceInfo*, int, nint, void> cb, nint user);
    [LibraryImport(Pulse)] private static partial nint pa_context_get_server_info(nint c, delegate* unmanaged[Cdecl]<nint, nint*, nint, void> cb, nint user);
    [LibraryImport(Pulse)] private static partial int pa_operation_get_state(nint op);
    [LibraryImport(Pulse)] private static partial void pa_operation_unref(nint op);
    [LibraryImport(Pulse)] private static partial nint pa_strerror(int error);

    [LibraryImport(Simple, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint pa_simple_new(string? server, string name, int dir, string? dev, string streamName, SampleSpec* ss, nint map, BufferAttr* attr, out int error);
    [LibraryImport(Simple)] private static partial int pa_simple_read(nint s, void* data, nuint bytes, out int error);
    [LibraryImport(Simple)] private static partial ulong pa_simple_get_latency(nint s, out int error);
    [LibraryImport(Simple)] private static partial void pa_simple_free(nint s);

    private static string ErrorText(int e) => Marshal.PtrToStringUTF8(pa_strerror(e)) ?? $"error {e}";

    internal sealed record Source(string Name, string Description, uint Rate, int Channels, string? MonitorOf);

    private sealed class Listing
    {
        public readonly List<Source> Sources = [];
        public string? DefaultSink, DefaultSource;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnSource(nint ctx, SourceInfo* i, int eol, nint user)
    {
        if (eol != 0 || i is null) return;
        ((Listing)GCHandle.FromIntPtr(user).Target!).Sources.Add(new Source(Marshal.PtrToStringUTF8(i->Name) ?? "", Marshal.PtrToStringUTF8(i->Description) ?? "",
            i->Spec.Rate, i->Spec.Channels, i->MonitorOfSink == uint.MaxValue ? null : Marshal.PtrToStringUTF8(i->MonitorOfSinkName) ?? ""));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnServer(nint ctx, nint* info, nint user)
    {
        if (info is null) return;
        // pa_server_info: user, host, version, name (4 pointers), sample_spec (12 bytes + padding), default sink, default source
        var l = (Listing)GCHandle.FromIntPtr(user).Target!;
        l.DefaultSink = Marshal.PtrToStringUTF8(info[6]);
        l.DefaultSource = Marshal.PtrToStringUTF8(info[7]);
    }

    private static Listing Query()
    {
        var listing = new Listing();
        var handle = GCHandle.Alloc(listing);
        nint loop = pa_mainloop_new(), ctx = 0;
        var deadline = Stopwatch.StartNew();
        void Pump(Func<bool> done)
        {
            while (!done())
            {
                if (deadline.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("The sound server didn't answer.");
                if (pa_mainloop_iterate(loop, 0, out _) == 0) Thread.Sleep(2);
            }
        }
        try
        {
            ctx = pa_context_new(pa_mainloop_get_api(loop), "ScreenRecorder");
            int rc = pa_context_connect(ctx, 0, 0, 0);
            int state = 0;
            if (rc >= 0) Pump(() => (state = pa_context_get_state(ctx)) is ContextReady or ContextFailed or ContextTerminated);
            if (rc < 0 || state != ContextReady)
                throw new InvalidOperationException("Could not connect to PulseAudio/PipeWire: " + ErrorText(pa_context_errno(ctx)));
            nint a = pa_context_get_source_info_list(ctx, &OnSource, GCHandle.ToIntPtr(handle));
            nint b = pa_context_get_server_info(ctx, &OnServer, GCHandle.ToIntPtr(handle));
            Pump(() => pa_operation_get_state(a) != 0 && pa_operation_get_state(b) != 0);
            pa_operation_unref(a);
            pa_operation_unref(b);
            return listing;
        }
        finally
        {
            if (ctx != 0) { pa_context_disconnect(ctx); pa_context_unref(ctx); }
            pa_mainloop_free(loop);
            handle.Free();
        }
    }

    public static List<AudioEndpoint> List(bool loopback)
    {
        var l = Query();
        return l.Sources.Where(s => s.MonitorOf is not null == loopback)
            .Select(s => new AudioEndpoint(s.Name, Friendly(s), loopback, loopback ? s.MonitorOf == l.DefaultSink : s.Name == l.DefaultSource))
            .OrderByDescending(x => x.IsDefault).ThenBy(x => x.Name).ToList();
    }

    private static string Friendly(Source s)
    {
        const string prefix = "Monitor of ";
        var d = s.Description.Length > 0 ? s.Description : s.Name;
        return d.StartsWith(prefix, StringComparison.Ordinal) ? d[prefix.Length..] : d;
    }

    /// <summary>One recording stream. Packet times are "now minus the stream's measured latency".</summary>
    internal sealed class Capture(AudioRequest request) : IAudioCapture
    {
        private readonly ManualResetEventSlim _ready = new();
        private Thread? _thread;
        private volatile bool _stop;

        public int SampleRate { get; private set; }
        public int Channels { get; private set; }
        public string? Error { get; private set; }
        public long DiscontinuityPackets => 0;
        public long TimestampErrors { get; private set; }

        public void Start(AudioPacketHandler onPacket, TimeSpan timeout)
        {
            _thread = new Thread(() => Run(onPacket)) { IsBackground = true, Name = $"Audio {request.Name}", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
            if (!_ready.Wait(timeout)) Error ??= $"Audio device '{request.Name}' did not open in time.";
        }

        private void Run(AudioPacketHandler onPacket)
        {
            nint stream = 0;
            try
            {
                var source = Query().Sources.FirstOrDefault(s => s.Name == request.Id)
                             ?? throw new InvalidOperationException("the device is no longer connected");
                var spec = new SampleSpec { Format = SampleFloat32Le, Rate = source.Rate, Channels = (byte)source.Channels };
                int frames = (int)source.Rate / 100; // 10 ms
                uint packetBytes = (uint)(frames * source.Channels * sizeof(float));
                var attr = new BufferAttr { MaxLength = uint.MaxValue, TLength = uint.MaxValue, PreBuf = uint.MaxValue, MinReq = uint.MaxValue, FragSize = packetBytes };
                stream = pa_simple_new(null, "ScreenRecorder", StreamRecord, request.Id, "Recording", &spec, 0, &attr, out int err);
                if (stream == 0) throw new InvalidOperationException(ErrorText(err));
                SampleRate = (int)source.Rate;
                Channels = source.Channels;
                _ready.Set();

                var buffer = new float[frames * source.Channels];
                while (!_stop)
                {
                    fixed (float* p = buffer)
                        if (pa_simple_read(stream, p, packetBytes, out err) < 0) throw new InvalidOperationException(ErrorText(err));
                    // The latency is the age of the last sample just read.
                    ulong latencyUs = pa_simple_get_latency(stream, out err);
                    long now = Stopwatch.GetTimestamp();
                    if (latencyUs == ulong.MaxValue || latencyUs > 5_000_000) { TimestampErrors++; latencyUs = 0; }
                    double age = latencyUs / 1e6 + (double)frames / SampleRate;
                    if (!_stop) onPacket(buffer, now - (long)(age * Stopwatch.Frequency));
                }
            }
            catch (Exception ex)
            {
                Error = $"Audio device '{request.Name}' failed: {ex.Message}";
                request.Log(Error);
            }
            finally
            {
                _ready.Set();
                if (stream != 0) pa_simple_free(stream);
            }
        }

        // The stream delivers a packet every 10 ms (silence included), so the thread notices within that.
        public void Stop()
        {
            _stop = true;
            _thread?.Join(1000);
        }

        public void Dispose() => Stop();
    }
}
