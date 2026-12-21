using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.Recording;

/// <summary>
/// Records one audio device into its own Broadcast WAV. Packets carry the master-clock time of their first
/// sample, and the <see cref="AudioAligner"/> keeps sample N at exactly T0 + N/sampleRate.
/// </summary>
public sealed class AudioTrackRecorder : IDisposable
{
    private readonly IAudioCapture _capture;
    private readonly SessionClock _clock;
    private readonly AudioAlignerOptions _alignerOptions;
    private volatile AudioAligner? _aligner;
    private BwfWavWriter? _writer;
    private string? _writeError;
    private bool _disposed;
    private volatile bool _finished;
    private volatile PeakTap? _meter;

    public string Id { get; }
    public string DeviceName { get; }
    public bool Loopback { get; }
    public int SampleRate => _capture.SampleRate;
    public int Channels => _capture.Channels;
    public string? Error => _capture.Error ?? _writeError;
    public string? FilePath { get; private set; }
    public long DiscontinuityPackets => _capture.DiscontinuityPackets;
    public long TimestampErrors => _capture.TimestampErrors;
    public FinishStatus? FinishStatus => _clock.StopTicks is null ? null : _finished ? FinishStatus.Done : FinishStatus.Saving;
    /// <summary>Gets the level of everything captured, for a preview that's open during the recording.</summary>
    public PeakTap? Meter { set => _meter = value; }
    public AudioAlignerStats? Stats => _aligner?.Stats;

    public AudioTrackRecorder(string id, string deviceName, bool loopback, IAudioCapture capture, SessionClock clock, AudioAlignerOptions alignerOptions)
    {
        Id = id;
        DeviceName = deviceName;
        Loopback = loopback;
        _capture = capture;
        _clock = clock;
        _alignerOptions = alignerOptions;
    }

    /// <summary>Opens the device and starts capturing (data is discarded until <see cref="Begin"/>).</summary>
    public bool Arm(TimeSpan timeout)
    {
        _capture.Start(OnPacket, timeout);
        return Error is null && SampleRate > 0;
    }

    /// <summary>Creates the output file; packets from T0 onward are written.</summary>
    /// <param name="tap">Optionally wraps the file, to also use the aligned audio elsewhere.</param>
    public void Begin(string path, OutputSampleFormat format, BwfMetadata meta, Func<IAudioSink, IAudioSink>? tap = null)
    {
        FilePath = path;
        _writer = new BwfWavWriter(path, SampleRate, Channels, format, meta);
        _aligner = new AudioAligner(_clock, SampleRate, Channels, tap?.Invoke(_writer) ?? _writer, _alignerOptions);
    }

    private void OnPacket(ReadOnlySpan<float> interleaved, long firstFrameTicks)
    {
        _meter?.Push(interleaved);
        if (_writeError is not null) return;
        try { _aligner?.Push(interleaved, firstFrameTicks); }
        catch (Exception ex) { _writeError = $"Writing the audio of '{DeviceName}' failed: {ex.Message}"; }
    }

    /// <summary>Waits until audio past the stop time was captured, then pads/trims and closes the file.</summary>
    public void Finish()
    {
        if (_clock.StopTicks is { } stop)
        {
            // Packets arrive after the audio was played; a quarter second covers the capture latency.
            var remaining = (double)(stop + _clock.Frequency / 4 - _clock.Clock.Now) / _clock.Frequency;
            if (remaining > 0) Thread.Sleep(TimeSpan.FromSeconds(Math.Min(remaining, 5)));
        }
        _capture.Stop();
        try
        {
            _aligner?.Finish();
            _writer?.Dispose();
        }
        catch (Exception ex) { _writeError ??= $"Finishing the audio of '{DeviceName}' failed: {ex.Message}"; }
        _writer = null;
        _finished = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _capture.Stop();
        _capture.Dispose();
        try { _writer?.Dispose(); } catch (IOException) { }
    }
}
