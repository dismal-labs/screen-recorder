using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using ScreenRecorder.Core.Audio;
using ScreenRecorder.Recording;

namespace ScreenRecorder.Platform.Windows.Audio;

/// <summary>
/// Captures one audio endpoint (WASAPI shared mode, loopback for output devices). Each packet's first-sample
/// time comes from WASAPI's QPC timestamp, i.e. the same clock as the video pacers.
/// </summary>
public sealed class WasapiAudioCapture(AudioRequest request) : IAudioCapture
{
    private readonly ManualResetEventSlim _ready = new();
    private AudioPacketHandler? _onPacket;
    private Thread? _thread;
    private volatile bool _stop;

    public int SampleRate { get; private set; }
    public int Channels { get; private set; }
    public string? Error { get; private set; }
    public long DiscontinuityPackets { get; private set; }
    public long TimestampErrors { get; private set; }

    public void Start(AudioPacketHandler onPacket, TimeSpan timeout)
    {
        _onPacket = onPacket;
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = $"Audio {request.Name}" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        if (!_ready.Wait(timeout)) Error ??= $"Audio device '{request.Name}' did not open in time.";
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
            device = en.GetDevice(request.Id);
            client = device.AudioClient;
            var fmt = client.MixFormat;
            SampleRate = fmt.SampleRate;
            Channels = fmt.Channels;
            bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat ||
                           (fmt is WaveFormatExtensible ext && ext.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
            int bits = fmt.BitsPerSample;
            int blockAlign = fmt.BlockAlign;

            if (request.Loopback && request.KeepAlive)
            {
                // WASAPI loopback delivers nothing while the device is idle; a silent stream keeps it clocked.
                try
                {
                    // Separate device object so the render client is independent of the capture client.
                    keepAliveDevice = en.GetDevice(request.Id);
                    keepAlive = new WasapiOut(keepAliveDevice, AudioClientShareMode.Shared, false, 100);
                    keepAlive.Init(new SilenceProvider(fmt));
                    keepAlive.Play();
                }
                catch (Exception ex) { request.Log($"[{request.Name}] keep-alive stream unavailable ({ex.Message}); gaps will be filled with silence."); }
            }

            client.Initialize(AudioClientShareMode.Shared,
                request.Loopback ? AudioClientStreamFlags.Loopback : AudioClientStreamFlags.None,
                2_000_000 /* 200 ms buffer, 100 ns units */, 0, fmt, Guid.Empty);
            var capture = client.AudioCaptureClient;
            client.Start();
            _ready.Set();

            long qpcScaleNum = Stopwatch.Frequency, qpcScaleDen = 10_000_000;
            while (!_stop)
            {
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

                    _onPacket!(floats.AsSpan(0, samples), ticks);
                    packet = capture.GetNextPacketSize();
                }
            }
            client.Stop();
        }
        catch (Exception ex)
        {
            Error = $"Audio device '{request.Name}' failed: {ex.Message}";
            request.Log(Error);
        }
        finally
        {
            try { _ready.Set(); } catch (ObjectDisposedException) { }
            try { keepAlive?.Stop(); keepAlive?.Dispose(); } catch (Exception) { }
            keepAliveDevice?.Dispose();
            client?.Dispose();
            device?.Dispose();
        }
    }

    public void Stop()
    {
        _stop = true;
        _thread?.Join(2000);
    }

    public void Dispose()
    {
        Stop();
        _ready.Dispose();
    }
}
