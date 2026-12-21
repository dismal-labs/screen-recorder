using System.Diagnostics;
using System.Text.RegularExpressions;
using ScreenRecorder.Core.Mouse;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Transcription;
using ScreenRecorder.Core.Video;
using ScreenRecorder.Recording;
using ScreenRecorder.Recording.Transcription;

namespace ScreenRecorder.Platform.Tests;

public class TranscriptionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sr-transcript-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class NullFile : ScreenRecorder.Core.Audio.IAudioSink
    {
        public long FramesWritten { get; private set; }
        public void Write(ReadOnlySpan<float> interleaved) => FramesWritten += interleaved.Length;
        public void WriteSilence(long frames) => FramesWritten += frames;
        public void TruncateTo(long frames) => FramesWritten = frames;
    }

    private sealed class FakeRecognizer(Func<float[], CancellationToken, IReadOnlyList<SpokenText>> recognize) : ISpeechRecognizer
    {
        public bool Disposed { get; private set; }
        public string Description => "Fake";
        public Task<IReadOnlyList<SpokenText>> RecognizeAsync(float[] samples, CancellationToken ct) => Task.FromResult(recognize(samples, ct));
        public void Dispose() => Disposed = true;
    }

    private static float[] Speech(double seconds, int rate = 16000) =>
        Enumerable.Range(0, (int)(seconds * rate)).Select(i => 0.3f * MathF.Sin(i * 0.1f)).ToArray();

    private LiveTranscriber Create(ISpeechRecognizer r) =>
        new(_dir, "", new Timecode(10, 0, 0, 0, false), FrameRate.Fps30, () => r, _ => { });

    private string Read(string file) => File.ReadAllText(Path.Combine(_dir, file));

    [Fact]
    public async Task WritesTheScriptOfSeveralTracksInOrder()
    {
        var recognizer = new FakeRecognizer((s, _) => [new($" About {s.Length / 16000} seconds.", 0.3, 1.5)]);
        using var t = Create(recognizer);
        var (a, b) = (t.Add("audio-1", "Host", false, new NullFile(), 16000, 1), t.Add("audio-2", "Guest", false, new NullFile(), 16000, 1));
        t.Start();
        b.WriteSilence(16000 * 100);
        b.Write(Speech(3));
        a.Write(Speech(5));
        await t.FinishAsync();
        Assert.Null(t.Error);
        Assert.Equal(0, t.Backlog);
        Assert.True(recognizer.Disposed);
        Assert.Equal("1\r\n00:00:00,300 --> 00:00:01,500\r\nAbout 5 seconds.\r\n\r\n", Read("transcript_audio-1.srt"));
        Assert.StartsWith("1\r\n00:01:40,2", Read("transcript_audio-2.srt"));
        Assert.StartsWith("1\r\n10:01:40,", Read("transcript_audio-2_timecode.srt"));
        Assert.Matches(@"^\[10:00:00:09\] Host: About 5 seconds\.\s+\[10:01:40:\d\d\] Guest: About 3 seconds\.\s*$", Read("transcript.txt"));
    }

    [Fact]
    public async Task AFailingModelNeverDisturbsTheRecording()
    {
        var file = new NullFile();
        using var t = Create(new FakeRecognizer((_, _) => throw new InvalidOperationException("Out of memory.")));
        var sink = t.Add("audio-1", "Mic", false, file, 16000, 1);
        t.Start();
        for (int i = 0; i < 5; i++) { sink.Write(Speech(2)); sink.WriteSilence(32000); }
        await t.FinishAsync();
        Assert.Equal(16000 * 20, file.FramesWritten);
        Assert.Contains("Out of memory.", t.Error);
        Assert.Equal(0, t.Tracks[0].Captions);
    }

    [Fact]
    public async Task ASlowModelCanBeSkippedKeepingWhatIsWritten()
    {
        int calls = 0;
        using var t = Create(new FakeRecognizer((_, ct) =>
        {
            if (++calls > 1) { ct.WaitHandle.WaitOne(); ct.ThrowIfCancellationRequested(); }
            return [new(" First.", 0, 1)];
        }));
        var sink = t.Add("audio-1", "Mic", false, new NullFile(), 16000, 1);
        t.Start();
        for (int i = 0; i < 3; i++) { sink.Write(Speech(2)); sink.WriteSilence(32000); }
        var finish = t.FinishAsync();
        await Task.Delay(200);
        Assert.False(finish.IsCompleted);
        Assert.True(t.Backlog > 3);
        Assert.Equal(FinishStage.Transcribing, t.FinishStatus.Stage);
        t.Cancel();
        await finish.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("First.", Read("transcript_audio-1.srt"));
        Assert.Contains("incomplete", t.Error);
        Assert.Equal(FinishStatus.Done, t.FinishStatus);
    }

    [Fact]
    public void SoundDescriptionsAreNotSpeech()
    {
        Assert.All(new[] { " [BLANK_AUDIO]", "(music)", " *coughs*", " ♪", " ..." }, s => Assert.True(WhisperRecognizer.IsNotSpeech(s)));
        Assert.False(WhisperRecognizer.IsNotSpeech(" Press [Enter] now."));
        var words = WhisperRecognizer.SpreadWords(" one two three", 1, 2).ToList();
        Assert.Equal([" one", " two", " three"], words.Select(w => w.Text));
        Assert.Equal(2, words[^1].End, 6);
    }

    // ── the whole session ──

    private sealed class FakeCapture(float[] audio, int rate) : IAudioCapture
    {
        private readonly CancellationTokenSource _stop = new();
        private Thread? _thread;
        public int SampleRate => rate;
        public int Channels => 1;
        public string? Error => null;
        public long DiscontinuityPackets => 0;
        public long TimestampErrors => 0;

        /// <summary>Plays <paramref name="audio"/> in real time from the moment recording starts, then silence.</summary>
        public Func<long> Origin { get; set; } = () => 0;

        public void Start(AudioPacketHandler onPacket, TimeSpan timeout)
        {
            _thread = new Thread(() =>
            {
                int packet = rate / 100;
                long next = Stopwatch.GetTimestamp();
                while (!_stop.IsCancellationRequested)
                {
                    long origin = Origin();
                    var data = new float[packet];
                    if (origin > 0)
                    {
                        long at = (long)((double)(next - origin) * rate / Stopwatch.Frequency);
                        for (int i = 0; i < packet; i++) if (at + i >= 0 && at + i < audio.Length) data[i] = audio[at + i];
                    }
                    onPacket(data, next);
                    next += Stopwatch.Frequency / 100;
                    var wait = next - Stopwatch.GetTimestamp();
                    if (wait > 0) Thread.Sleep(TimeSpan.FromSeconds((double)wait / Stopwatch.Frequency));
                }
            });
            _thread.Start();
        }

        public void Stop() { _stop.Cancel(); _thread?.Join(); }
        public void Dispose() { }
    }

    private sealed class Backend(IAudioCapture capture) : IPlatformBackend
    {
        public string Name => "Test";
        public PlatformCapabilities Capabilities { get; } = new();
        public IAudioCapture OpenAudio(AudioRequest request) => capture;
        public IDisposable? RaiseTimerResolution() => null;
        public void Dispose() { }
        public IReadOnlyList<MonitorTarget> Monitors() => [];
        public IReadOnlyList<WindowTarget> Windows(nint exclude = 0) => [];
        public bool WindowExists(WindowTarget window) => false;
        public IReadOnlyList<AudioEndpoint> AudioDevices(bool loopback) => [];
        public IReadOnlyList<CameraDevice> Cameras() => [];
        public IReadOnlyList<CameraMode> CameraModes(string deviceId) => [];
        public IDisposable? RegisterRecordHotkey(nint window, Action pressed) => null;
        public void SetExcludedFromCapture(nint window, bool excluded) { }
        public IReadOnlyList<string> CheckPermissions(RecordingSettings settings) => [];
        public void OpenFolder(string path) { }
        public IScreenSource OpenScreen(ScreenCaptureRequest request, CancellationToken ct) => throw new NotSupportedException();
        public ICameraSource OpenCamera(CameraRequest request) => throw new NotSupportedException();
        public IMouseSource CreateMouseSource(IScreenSource screen) => throw new NotSupportedException();
        public IVideoFrameSink CreateNativeEncoder(MovOutputJob job, EncoderPreset preset, Action<string> log) => throw new NotSupportedException();
        public string ProbeNativeEncoder(MovOutputJob job, EncoderPreset preset, Action<string> log) => throw new NotSupportedException();
    }

    private async Task<(SessionManifest Manifest, string Folder, string? Caption)> Record(float[] audio, int rate, string model, double seconds)
    {
        var s = new RecordingSettings { OutputFolder = _dir };
        s.Screen.Enabled = s.Mouse.Enabled = false;
        s.Audio.Devices = [new() { DeviceId = "mic", Name = "Mic" }];
        s.Transcription = new TranscriptionSettings { Enabled = true, Model = WhisperModel.CustomId, CustomModelPath = model, Language = "en" };
        var capture = new FakeCapture(audio, rate);
        using var backend = new Backend(capture);
        using var session = new RecordingSession(backend, s, null, null, _ => { });
        capture.Origin = () => session.Clock.IsStarted ? session.Clock.T0 : 0;
        await session.StartAsync(CancellationToken.None);
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        var status = session.Status();
        Assert.Contains(status.Tracks, t => t.Kind == TrackKind.Transcript);
        var manifest = await session.StopAsync();
        Assert.Equal(Path.GetFileName(session.Folder).Replace("-", "") + "_", manifest.FilePrefix);
        Assert.All(Directory.GetFiles(session.Folder), f => Assert.True(Path.GetFileName(f) == "session.json" || Path.GetFileName(f).StartsWith(manifest.FilePrefix), f));
        Assert.All(manifest.Tracks, t => Assert.StartsWith(manifest.FilePrefix, t.File));
        Assert.All(manifest.Tracks, t => Assert.True(File.Exists(Path.Combine(session.Folder, t.File))));
        return (manifest, session.Folder, status.Caption);
    }

    [Fact]
    public async Task ABrokenModelFileLeavesAWarningAndACompleteRecording()
    {
        var bad = Path.Combine(_dir, "bad.bin");
        File.WriteAllText(bad, "not a model");
        var (m, folder, _) = await Record(Speech(1, 48000), 48000, bad, 1);
        Assert.Null(m.Tracks.Single(t => t.Kind == "audio").Error);
        Assert.True(new FileInfo(Path.Combine(folder, m.Tracks.Single(t => t.Kind == "audio").File)).Length > 48000 * 3);
        Assert.NotNull(m.Tracks.Single(t => t.Kind == "transcript").Error);
        Assert.Contains(m.Warnings, w => w.StartsWith("The transcript failed"));
    }

    /// <summary>
    /// Set SCREENRECORDER_WHISPER_MODEL to an (English) model and SCREENRECORDER_WHISPER_WAV to whisper.cpp's
    /// samples/jfk.wav to run the real thing.
    /// </summary>
    [Fact]
    public async Task RealSpeechIsTranscribedWhileRecording()
    {
        var model = Environment.GetEnvironmentVariable("SCREENRECORDER_WHISPER_MODEL");
        var wav = Environment.GetEnvironmentVariable("SCREENRECORDER_WHISPER_WAV");
        if (string.IsNullOrEmpty(model) || string.IsNullOrEmpty(wav)) return;
        var bytes = File.ReadAllBytes(wav);
        int data = bytes.AsSpan().IndexOf("data"u8) + 8;
        var speech = Enumerable.Range(0, (bytes.Length - data) / 2).Select(i => BitConverter.ToInt16(bytes, data + i * 2) / 32768f).ToArray();
        // Nothing for 2 s, then the speech.
        var (m, folder, caption) = await Record([.. new float[32000], .. speech], 16000, model, 14.5);
        Assert.Empty(m.Warnings);
        Assert.NotNull(caption); // it was there before recording stopped
        var track = m.Tracks.Single(t => t.Kind == "transcript");
        var srt = File.ReadAllText(Path.Combine(folder, track.File));
        var text = Regex.Replace(string.Join(" ", srt.Split("\r\n").Where(l => l.Any(char.IsLetter))).ToLowerInvariant(), "[^a-z ]", "");
        Assert.Contains("ask not what your country can do for you", text);
        Assert.Contains("ask what you can do for your country", text);
        var first = TimeSpan.ParseExact(Regex.Match(srt, @"\d\d:\d\d:\d\d,\d{3}").Value, @"hh\:mm\:ss\,fff", null).TotalSeconds;
        Assert.InRange(first, 1.7, 2.8); // speech begins about 0.3 s into the sample
        Assert.Contains("country", File.ReadAllText(Directory.GetFiles(folder, "*_transcript.txt").Single()));
        if (Environment.GetEnvironmentVariable("SCREENRECORDER_KEEP") is { Length: > 0 } keep)
            foreach (var f in Directory.GetFiles(folder)) File.Copy(f, Path.Combine(keep, Path.GetFileName(f)), true);
    }
}
