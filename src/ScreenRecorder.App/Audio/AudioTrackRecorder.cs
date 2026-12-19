using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.App.Audio;

/// <summary>
/// Records one audio endpoint (WASAPI shared mode, loopback for output devices) into its own Broadcast WAV.
/// Each packet's first-sample time comes from WASAPI's QPC timestamp, i.e. the same clock as the video
/// pacers, and the <see cref="AudioAligner"/> keeps sample N at exactly T0 + N/sampleRate.
/// </summary>
public sealed class AudioTrackRecorder : IDisposable
{
    private readonly string _deviceId;
    private readonly bool _loopback;
    private readonly bool _keepAlive;
    private readonly SessionClock _clock;
    private readonly AudioAlignerOptions _alignerOptions;
    private readonly Action<string> _log;
    private readonly ManualResetEventSlim _ready = new();
    private Thread? _thread;
    private volatile bool _stop;
    private volatile AudioAligner? _aligner;
    private BwfWavWriter? _writer;

    public string Id { get; }
    public string DeviceName { get; }
    public bool Loopback => _loopback;
    public int SampleRate { get; private set; }
    public int Channels { get; private set; }
    public string? Error { get; private set; }
    public string? FilePath { get; private set; }
    public long DiscontinuityPackets { get; private set; }
    public long TimestampErrors { get; private set; }
    /// <summary>Receives the live signal level from arming on (used by the layout preview). Set before <see cref="Arm"/>.</summary>
    public PeakTap? Level { get; init; }
    public AudioAlignerStats? Stats => _aligner?.Stats;

    public AudioTrackRecorder(string id, string deviceId, string deviceName, bool loopback, bool keepAlive,
        SessionClock clock, AudioAlignerOptions alignerOptions, Action<string> log)
    {
        Id = id;
        _deviceId = deviceId;
        DeviceName = deviceName;
        _loopback = loopback;
        _keepAlive = keepAlive;
        _clock = clock;
        _alignerOptions = alignerOptions;
        _log = log;
    }

    /// <summary>Opens the device and starts capturing (data is discarded until <see cref="Begin"/>).</summary>
    public bool Arm(TimeSpan timeout)
    {
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = $"Audio {Id}" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        _ready.Wait(timeout);
        return Error is null && SampleRate > 0;
    }

    /// <summary>Creates the output file; packets from T0 onward are written.</summary>
    public void Begin(string path, OutputSampleFormat format, BwfMetadata meta)
    {
        FilePath = path;
        _writer = new BwfWavWriter(path, SampleRate, Channels, format, meta);
        _aligner = new AudioAligner(_clock, SampleRate, Channels, _writer, _alignerOptions);
    }

    private void CaptureLoop()
    {
        MMDevice? device = null;
        AudioClient? client = null;
        WasapiOut? keepAlive = null;
        MMDevice? keepAliveDevice = null;
        float[] floats = new float[48000 * 8];
        byte[] bytes = new byte[48000 * 8 * 8];
        try
        {
            using var en = new MMDeviceEnumerator();
            device = en.GetDevice(_deviceId);
            client = device.AudioClient;
            var fmt = client.MixFormat;
            SampleRate = fmt.SampleRate;
            Channels = fmt.Channels;
            bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat ||
                           (fmt is WaveFormatExtensible ext && ext.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
            int bits = fmt.BitsPerSample;
            int blockAlign = fmt.BlockAlign;

            if (_loopback && _keepAlive)
            {
                // WASAPI loopback delivers nothing while the device is idle; a silent stream keeps it clocked.
                try
                {
                    // Separate device object so the render client is independent of the capture client.
                    keepAliveDevice = en.GetDevice(_deviceId);
                    keepAlive = new WasapiOut(keepAliveDevice, AudioClientShareMode.Shared, false, 100);
                    keepAlive.Init(new SilenceProvider(fmt));
                    keepAlive.Play();
                }
                catch (Exception ex) { _log($"[{Id}] keep-alive stream unavailable ({ex.Message}); gaps will be filled with silence."); }
            }

            client.Initialize(AudioClientShareMode.Shared,
                _loopback ? AudioClientStreamFlags.Loopback : AudioClientStreamFlags.None,
                2_000_000 /* 200 ms buffer, 100 ns units */, 0, fmt, Guid.Empty);
            var capture = client.AudioCaptureClient;
            client.Start();
            _ready.Set();

            long qpcScaleNum = Stopwatch.Frequency, qpcScaleDen = 10_000_000;
            while (true)
            {
                // Stop once we have captured past the session stop point (or on abort).
                if (_stop || (_clock.StopTicks is { } stop && Stopwatch.GetTimestamp() > stop + Stopwatch.Frequency / 4))
                    break;
                int packet = capture.GetNextPacketSize();
                if (packet == 0)
                {
                    Thread.Sleep(3);
                    continue;
                }
                while (packet > 0)
                {
                    var ptr = capture.GetBuffer(out int frames, out var flags, out long _, out long qpc100ns);
                    int byteCount = frames * blockAlign;
                    if (bytes.Length < byteCount) bytes = new byte[byteCount * 2];
                    int samples = frames * Channels;
                    if (floats.Length < samples) floats = new float[samples * 2];

                    if ((flags & AudioClientBufferFlags.Silent) != 0)
                        Array.Clear(floats, 0, samples);
                    else
                    {
                        Marshal.Copy(ptr, bytes, 0, byteCount);
                        SampleFormats.ToFloat(bytes.AsSpan(0, byteCount), bits, isFloat, floats);
                    }
                    if ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0) DiscontinuityPackets++;

                    long ticks;
                    if ((flags & AudioClientBufferFlags.TimestampError) == 0 && qpc100ns > 0)
                        ticks = (long)((Int128)qpc100ns * qpcScaleNum / qpcScaleDen);
                    else
                    {
                        TimestampErrors++;
                        ticks = Stopwatch.GetTimestamp() - (long)((double)frames / SampleRate * Stopwatch.Frequency);
                    }
                    capture.ReleaseBuffer(frames);

                    Level?.Push(floats.AsSpan(0, samples));
                    _aligner?.Push(floats.AsSpan(0, samples), ticks);
                    packet = capture.GetNextPacketSize();
                }
            }
            client.Stop();
        }
        catch (Exception ex)
        {
            Error = $"Audio device '{DeviceName}' failed: {ex.Message}";
            _log($"[{Id}] {Error}");
        }
        finally
        {
            _ready.Set();
            try { keepAlive?.Stop(); keepAlive?.Dispose(); } catch (Exception) { }
            keepAliveDevice?.Dispose();
            client?.Dispose();
            device?.Dispose();
        }
    }

    /// <summary>Waits until audio past the stop time was captured, then pads/trims and closes the file.</summary>
    public void Finish()
    {
        _thread?.Join(TimeSpan.FromSeconds(5));
        _stop = true;
        _thread?.Join(TimeSpan.FromSeconds(2));
        _aligner?.Finish();
        _writer?.Dispose();
        _writer = null;
    }

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(2000);
        _writer?.Dispose();
        _ready.Dispose();
    }
}
