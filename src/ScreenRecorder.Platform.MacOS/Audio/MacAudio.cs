using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ScreenRecorder.Platform.MacOS.Capture;
using ScreenRecorder.Platform.MacOS.Native;
using ScreenRecorder.Recording;
using static ScreenRecorder.Platform.MacOS.Native.Mac;

namespace ScreenRecorder.Platform.MacOS.Audio;

internal static unsafe class MacAudio
{
    /// <summary>macOS offers the mix of everything playing, not single output devices.</summary>
    public const string SystemAudioId = "system-audio";

    private const uint SystemObject = 1;
    private static uint Cc(string s) => (uint)(s[0] << 24 | s[1] << 16 | s[2] << 8 | s[3]);

    public static List<AudioEndpoint> List(bool loopback)
    {
        if (loopback) return [new AudioEndpoint(SystemAudioId, "System audio", true, true)];
        using var pool = new ObjC.Pool();
        uint def = Get<uint>(SystemObject, "dIn ", "glob") ?? 0;
        return Devices().Where(d => InputChannels(d) > 0)
            .Select(d => new AudioEndpoint(Text(d, "uid ") ?? "", Text(d, "lnam") ?? "Audio input", false, d == def))
            .Where(d => d.Id.Length > 0).OrderByDescending(d => d.IsDefault).ThenBy(d => d.Name).ToList();
    }

    public static (uint Device, int Rate, int Channels)? Find(string uid)
    {
        using var pool = new ObjC.Pool();
        foreach (var d in Devices())
            if (Text(d, "uid ") == uid) return (d, (int)Math.Round(Get<double>(d, "nsrt", "glob") ?? 48000), InputChannels(d));
        return null;
    }

    private static byte[]? Raw(uint obj, string selector, string scope)
    {
        var a = new AudioAddress(Cc(selector), Cc(scope));
        if (AudioObjectGetPropertyDataSize(obj, &a, 0, null, out var size) != 0) return null;
        var data = new byte[size];
        fixed (byte* p = data) return AudioObjectGetPropertyData(obj, &a, 0, null, ref size, p) == 0 ? data : null;
    }

    private static T? Get<T>(uint obj, string selector, string scope) where T : unmanaged =>
        Raw(obj, selector, scope) is { } d && d.Length >= sizeof(T) ? MemoryMarshal.Read<T>(d) : null;

    private static string? Text(uint obj, string selector)
    {
        if (Get<nint>(obj, selector, "glob") is not { } s || s == 0) return null;
        var text = ObjC.ToStr(s);
        CFRelease(s);
        return text;
    }

    private static uint[] Devices() => Raw(SystemObject, "dev#", "glob") is { } d ? MemoryMarshal.Cast<byte, uint>(d).ToArray() : [];

    /// <summary>Sums the channels in the device's input AudioBufferList.</summary>
    private static int InputChannels(uint device)
    {
        if (Raw(device, "slay", "inpt") is not { Length: >= 8 } list) return 0;
        int n = (int)MemoryMarshal.Read<uint>(list), channels = 0;
        for (int i = 0; i < n && 8 + i * 16 + 4 <= list.Length; i++) channels += (int)MemoryMarshal.Read<uint>(list.AsSpan(8 + i * 16));
        return channels;
    }

    /// <summary>An input device through an AudioQueue, whose buffers carry the host time of their first sample.</summary>
    public sealed class Input(AudioRequest request) : IAudioCapture
    {
        private nint _queue;
        private GCHandle _self;
        private AudioPacketHandler? _onPacket;
        private readonly ManualResetEventSlim _first = new();
        private volatile bool _stopping;

        public int SampleRate { get; private set; }
        public int Channels { get; private set; }
        public string? Error { get; private set; }
        public long DiscontinuityPackets => 0;
        public long TimestampErrors { get; private set; }

        public void Start(AudioPacketHandler onPacket, TimeSpan timeout)
        {
            try { Open(onPacket, timeout); }
            catch (Exception ex)
            {
                Error = $"Audio device '{request.Name}' failed: {ex.Message}";
                request.Log(Error);
                Stop();
            }
        }

        private void Open(AudioPacketHandler onPacket, TimeSpan timeout)
        {
            using var pool = new ObjC.Pool();
            var (_, rate, channels) = Find(request.Id) ?? throw new InvalidOperationException("the device is no longer connected");
            if (channels == 0) throw new InvalidOperationException("the device has no input channels");
            (SampleRate, Channels, _onPacket) = (rate, channels, onPacket);
            uint frame = (uint)channels * sizeof(float);
            const uint isFloat = 1, isPacked = 8;
            var format = new AudioFormat { Rate = rate, Format = Cc("lpcm"), Flags = isFloat | isPacked, BytesPerPacket = frame, FramesPerPacket = 1, BytesPerFrame = frame, Channels = (uint)channels, Bits = 32 };
            _self = GCHandle.Alloc(this);
            Check(AudioQueueNewInput(&format, &OnBuffer, GCHandle.ToIntPtr(_self), 0, 0, 0, out _queue), "open");
            nint uid = ObjC.Str(request.Id);
            Check(AudioQueueSetProperty(_queue, Cc("aqcd"), &uid, (uint)sizeof(nint)), "select");
            for (int i = 0; i < 8; i++)
            {
                Check(AudioQueueAllocateBuffer(_queue, (uint)(rate / 50) * frame, out var buffer), "allocate buffers for");
                Check(AudioQueueEnqueueBuffer(_queue, buffer, 0, 0), "queue buffers for");
            }
            Check(AudioQueueStart(_queue, 0), "start");
            if (!_first.Wait(timeout)) throw new TimeoutException("it delivered no audio. Check System Settings → Privacy & Security → Microphone");
        }

        private static void Check(int status, string what)
        {
            if (status != 0) throw new InvalidOperationException($"could not {what} the device (error {status})");
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnBuffer(nint user, nint queue, AudioQueueBuffer* buffer, AudioTimeStamp* time, uint packets, nint descs)
        {
            if (GCHandle.FromIntPtr(user).Target is not Input { _stopping: false } c) return;
            try
            {
                if (buffer->Bytes > 0)
                {
                    const uint hostTimeValid = 2;
                    if ((time->Flags & hostTimeValid) != 0)
                        c._onPacket!(new ReadOnlySpan<float>(buffer->Data, (int)buffer->Bytes / sizeof(float)), HostToTicks(time->HostTime));
                    else c.TimestampErrors++;
                    c._first.Set();
                }
            }
            catch (Exception ex) { c.Error ??= $"Audio device '{c.Name}' failed: {ex.Message}"; }
            AudioQueueEnqueueBuffer(queue, buffer, 0, 0);
        }
        private string Name => request.Name;

        public void Stop()
        {
            if (_queue == 0) return;
            _stopping = true;
            AudioQueueStop(_queue, 1); // synchronous: no callbacks after it
            AudioQueueDispose(_queue, 1);
            _queue = 0;
            if (_self.IsAllocated) _self.Free();
        }

        public void Dispose() => Stop();
    }

    /// <summary>Everything the Mac plays, through ScreenCaptureKit (macOS 13+). Packets carry host time.</summary>
    public sealed class SystemMix(AudioRequest request) : IAudioCapture
    {
        private ScreenStream? _stream;
        private readonly ManualResetEventSlim _first = new();
        private float[] _interleaved = [];

        public int SampleRate => 48000;
        public int Channels => 2;
        public string? Error { get; private set; }
        public long DiscontinuityPackets => 0;
        public long TimestampErrors { get; private set; }

        public void Start(AudioPacketHandler onPacket, TimeSpan timeout)
        {
            using var pool = new ObjC.Pool();
            nint content = 0, filter = 0, config = 0;
            try
            {
                content = ScreenStream.GetShareableContent();
                filter = ScreenStream.DisplayFilter(content, CGMainDisplayID(), excludeOwnWindows: false);
                config = ObjC.New("SCStreamConfiguration");
                ObjC.Send(config, "setCapturesAudio:", 1);
                ObjC.Send(config, "setSampleRate:", SampleRate);
                ObjC.Send(config, "setChannelCount:", Channels);
                ObjC.Send(config, "setWidth:", 2); // video can't be turned off, only made tiny and slow
                ObjC.Send(config, "setHeight:", 2);
                ObjC.Send(config, "setMinimumFrameInterval:", new CMTime(1, 1));
                _stream = new ScreenStream(filter, config, ScreenStream.Audio, s => OnSample(s, onPacket), m => Error ??= "System audio capture stopped: " + m);
                _stream.Start();
                // Nothing may arrive while the Mac is silent; the track is then filled with silence.
                if (!_first.Wait(TimeSpan.FromMilliseconds(Math.Min(1000, timeout.TotalMilliseconds))))
                    request.Log("System audio: nothing is playing yet.");
            }
            catch (Exception ex)
            {
                Error = "System audio failed: " + ex.Message;
                request.Log(Error);
                Stop();
            }
            finally
            {
                ObjC.Release(filter);
                ObjC.Release(config);
                ObjC.Release(content);
            }
        }

        private void OnSample(nint sample, AudioPacketHandler onPacket)
        {
            var pts = CMSampleBufferGetPresentationTimeStamp(sample);
            int frames = (int)CMSampleBufferGetNumSamples(sample);
            if (frames <= 0) return;
            if (!pts.IsValid) { TimestampErrors++; return; }
            const int size = 8 + 16 * 8; // an AudioBufferList with up to 8 buffers
            byte* list = stackalloc byte[size];
            nuint needed;
            if (CMSampleBufferGetAudioBufferListWithRetainedBlockBuffer(sample, &needed, list, size, 0, 0, 0, out var block) != 0) return;
            try
            {
                int buffers = *(int*)list;
                if (_interleaved.Length < frames * 2) _interleaved = new float[frames * 2];
                // One buffer per channel (what ScreenCaptureKit delivers) or a single interleaved one.
                for (int ch = 0; ch < 2; ch++)
                {
                    byte* b = list + 8 + 16 * (buffers > ch ? ch : 0);
                    int step = *(int*)b;
                    if (*(int*)(b + 4) < (long)frames * step * sizeof(float)) return;
                    float* data = *(float**)(b + 8) + (step > 1 ? ch % step : 0);
                    for (int i = 0; i < frames; i++) _interleaved[i * 2 + ch] = data[i * step];
                }
                onPacket(_interleaved.AsSpan(0, frames * 2), pts.Ticks);
                _first.Set();
            }
            finally { if (block != 0) CFRelease(block); }
        }

        public void Stop()
        {
            _stream?.Dispose();
            _stream = null;
        }

        public void Dispose() => Stop();
    }
}
