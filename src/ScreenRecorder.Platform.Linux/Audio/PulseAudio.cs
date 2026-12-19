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
    private const string Pulse = "libpulse.so.0";
    private const int SampleFloat32Le = 5, ContextReady = 4, ContextFailed = 5, ContextTerminated = 6;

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

    [LibraryImport(Pulse, StringMarshalling = StringMarshalling.Utf8)] private static partial nint pa_stream_new(nint c, string name, SampleSpec* ss, nint map);
    [LibraryImport(Pulse, StringMarshalling = StringMarshalling.Utf8)] private static partial int pa_stream_connect_record(nint s, string dev, BufferAttr* attr, int flags);
    [LibraryImport(Pulse)] private static partial int pa_stream_get_state(nint s);
    [LibraryImport(Pulse)] private static partial nuint pa_stream_readable_size(nint s);
    [LibraryImport(Pulse)] private static partial int pa_stream_peek(nint s, out float* data, out nuint bytes);
    [LibraryImport(Pulse)] private static partial int pa_stream_drop(nint s);
    [LibraryImport(Pulse)] private static partial int pa_stream_get_latency(nint s, out ulong usec, out int negative);
    [LibraryImport(Pulse)] private static partial int pa_stream_disconnect(nint s);
    [LibraryImport(Pulse)] private static partial void pa_stream_unref(nint s);
    [LibraryImport(Pulse)] private static partial int pa_mainloop_prepare(nint m, int timeoutUs);
    [LibraryImport(Pulse)] private static partial int pa_mainloop_poll(nint m);
    [LibraryImport(Pulse)] private static partial int pa_mainloop_dispatch(nint m);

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

    /// <summary>A connection to the sound server, driven by whichever thread calls <see cref="Pump"/>.</summary>
    private sealed class Connection : IDisposable
    {
        private readonly nint _loop = pa_mainloop_new();
        public nint Context { get; }

        public Connection()
        {
            Context = pa_context_new(pa_mainloop_get_api(_loop), "ScreenRecorder");
            int state = 0;
            if (pa_context_connect(Context, 0, 0, 0) >= 0)
                PumpUntil(() => (state = pa_context_get_state(Context)) is ContextReady or ContextFailed or ContextTerminated);
            if (state == ContextReady) return;
            var error = LastError();
            Dispose();
            throw new InvalidOperationException("Could not connect to PulseAudio/PipeWire: " + error);
        }

        public string LastError() => ErrorText(pa_context_errno(Context));

        /// <summary>Handles what arrives within the timeout. False once the connection is gone.</summary>
        public bool Pump(int timeoutMs) =>
            pa_mainloop_prepare(_loop, timeoutMs * 1000) >= 0 && pa_mainloop_poll(_loop) >= 0 && pa_mainloop_dispatch(_loop) >= 0;

        public void PumpUntil(Func<bool> done)
        {
            var sw = Stopwatch.StartNew();
            while (!done())
            {
                if (sw.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException("The sound server didn't answer.");
                if (!Pump(50)) throw new InvalidOperationException("The connection to the sound server was lost.");
            }
        }

        public void Dispose()
        {
            pa_context_disconnect(Context);
            pa_context_unref(Context);
            pa_mainloop_free(_loop);
        }
    }

    private static Listing Query()
    {
        using var c = new Connection();
        return Query(c);
    }

    private static Listing Query(Connection c)
    {
        var listing = new Listing();
        var handle = GCHandle.Alloc(listing);
        try
        {
            nint a = pa_context_get_source_info_list(c.Context, &OnSource, GCHandle.ToIntPtr(handle));
            nint b = pa_context_get_server_info(c.Context, &OnServer, GCHandle.ToIntPtr(handle));
            c.PumpUntil(() => pa_operation_get_state(a) != 0 && pa_operation_get_state(b) != 0);
            pa_operation_unref(a);
            pa_operation_unref(b);
            return listing;
        }
        finally { handle.Free(); }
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

    /// <summary>Says when latency readings (about one per 10 ms) have stayed within a few milliseconds for half a second.</summary>
    internal sealed class LatencySettler
    {
        private const int Window = 50;
        private const double ToleranceMs = 8;
        private readonly Queue<double> _recent = new();

        public bool Add(double latencyMs)
        {
            _recent.Enqueue(latencyMs);
            if (_recent.Count > Window) _recent.Dequeue();
            return _recent.Count == Window && _recent.Max() - _recent.Min() <= ToleranceMs;
        }
    }

    /// <summary>
    /// One recording stream. Packet times are "now minus the stream's measured latency". For system audio that can
    /// be negative: the monitor gets samples before they leave the speakers, and what counts is when they're heard.
    /// </summary>
    internal sealed class Capture(AudioRequest request) : IAudioCapture
    {
        private readonly ManualResetEventSlim _ready = new();
        private Thread? _thread;
        private volatile bool _stop;

        public int SampleRate { get; private set; }
        public int Channels { get; private set; }
        public string? Error { get; private set; }
        public long DiscontinuityPackets { get; private set; }
        public long TimestampErrors { get; private set; }

        public void Start(AudioPacketHandler onPacket, TimeSpan timeout)
        {
            _thread = new Thread(() => Run(onPacket)) { IsBackground = true, Name = $"Audio {request.Name}", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
            if (!_ready.Wait(timeout)) Error ??= $"Audio device '{request.Name}' did not open in time.";
        }

        private void Run(AudioPacketHandler onPacket)
        {
            Connection? c = null;
            nint stream = 0;
            try
            {
                c = new Connection();
                var source = Query(c).Sources.FirstOrDefault(s => s.Name == request.Id)
                             ?? throw new InvalidOperationException("the device is no longer connected");
                var spec = new SampleSpec { Format = SampleFloat32Le, Rate = source.Rate, Channels = (byte)source.Channels };
                int frameBytes = source.Channels * sizeof(float);
                var attr = new BufferAttr
                {
                    MaxLength = uint.MaxValue, TLength = uint.MaxValue, PreBuf = uint.MaxValue, MinReq = uint.MaxValue,
                    FragSize = source.Rate / 100 * (uint)frameBytes, // 10 ms
                };
                stream = pa_stream_new(c.Context, "Recording", &spec, 0);
                const int interpolateTiming = 0x2, autoTimingUpdate = 0x8, dontMove = 0x200, adjustLatency = 0x2000;
                if (stream == 0 || pa_stream_connect_record(stream, request.Id, &attr, interpolateTiming | autoTimingUpdate | dontMove | adjustLatency) < 0)
                    throw new InvalidOperationException(c.LastError());
                const int streamReady = 2, streamFailed = 3, streamTerminated = 4;
                int state = 0;
                c.PumpUntil(() => (state = pa_stream_get_state(stream)) >= streamReady);
                if (state != streamReady) throw new InvalidOperationException(c.LastError());
                SampleRate = (int)source.Rate;
                Channels = source.Channels;

                // PulseAudio refines its latency estimate for up to a few seconds after a stream opens, and packet
                // times follow it. Recording may only start once it has settled, or the track would be shifted.
                var settle = new LatencySettler();
                var opened = Stopwatch.StartNew();
                double lastLatency = 0;
                var silence = new float[source.Rate / 10 * source.Channels];
                while (!_stop)
                {
                    if (!c.Pump(20)) throw new InvalidOperationException("the connection to the sound server was lost");
                    if (pa_stream_get_state(stream) is streamFailed or streamTerminated)
                        throw new InvalidOperationException("the device was disconnected");
                    if (opened.Elapsed > TimeSpan.FromSeconds(4)) _ready.Set();
                    while (!_stop && pa_stream_readable_size(stream) is var ready && ready > 0 && ready != nuint.MaxValue)
                    {
                        if (pa_stream_peek(stream, out var data, out var bytes) < 0) throw new InvalidOperationException(c.LastError());
                        if (bytes == 0) break;
                        // Until it's dropped, this fragment's first sample is the stream's read position, so its latency is that sample's age.
                        if (pa_stream_get_latency(stream, out var usec, out var negative) == 0)
                        {
                            lastLatency = (negative != 0 ? -1e-6 : 1e-6) * usec;
                            if (!_ready.IsSet && settle.Add(lastLatency * 1000)) _ready.Set();
                        }
                        else TimestampErrors++;
                        long first = Stopwatch.GetTimestamp() - (long)(lastLatency * Stopwatch.Frequency);
                        int samples = (int)(bytes / sizeof(float));
                        if (data is not null) onPacket(new ReadOnlySpan<float>(data, samples), first);
                        else
                        {
                            DiscontinuityPackets++; // a hole; the aligner fills it when the next packet arrives
                            if (samples <= silence.Length) onPacket(silence.AsSpan(0, samples), first);
                        }
                        pa_stream_drop(stream);
                    }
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
                if (stream != 0) { pa_stream_disconnect(stream); pa_stream_unref(stream); }
                c?.Dispose();
            }
        }

        public void Stop()
        {
            _stop = true;
            _thread?.Join(1000);
        }

        public void Dispose() => Stop();
    }
}
