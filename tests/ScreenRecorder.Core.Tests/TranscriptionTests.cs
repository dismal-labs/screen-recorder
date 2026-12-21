using System.Net;
using System.Security.Cryptography;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Transcription;

namespace ScreenRecorder.Core.Tests;

public class TranscriptionTests
{
    private const int Rate = SpeechResampler.OutputRate;

    private static float[] Tone(double seconds, int rate, double hz, float level = 0.3f, int channels = 1)
    {
        var s = new float[(int)Math.Round(seconds * rate) * channels];
        for (int i = 0; i < s.Length; i++) s[i] = level * (float)Math.Sin(2 * Math.PI * hz * (i / channels) / rate);
        return s;
    }

    [Theory]
    [InlineData(48000, 2)]
    [InlineData(44100, 1)]
    [InlineData(16000, 1)]
    [InlineData(8000, 1)]
    [InlineData(192000, 6)]
    public void ResamplingKeepsTheSignalAndItsPosition(int rate, int channels)
    {
        var input = Tone(1, rate, 440, channels: channels);
        var output = new List<float>();
        var r = new SpeechResampler(rate, channels);
        var random = new Random(1);
        for (int at = 0; at < input.Length;) // packets of any size
        {
            int n = Math.Min(random.Next(1, 700) * channels, input.Length - at);
            r.Push(input.AsSpan(at, n), output);
            at += n;
        }
        Assert.InRange(output.Count, Rate - 60, Rate);
        for (int i = 200; i < output.Count; i++)
            Assert.Equal(0.3 * Math.Sin(2 * Math.PI * 440 * i / Rate), output[i], 0.004);
    }

    [Fact]
    public void ResamplingRemovesWhatWouldAlias()
    {
        var output = new List<float>();
        new SpeechResampler(48000, 1).Push(Tone(1, 48000, 11000), output);
        Assert.True(output.Skip(100).Max(Math.Abs) < 0.003);
    }

    [Theory]
    [InlineData(48000)]
    [InlineData(44100)]
    public void LongSilenceIsSkippedWithoutMovingWhatFollows(int rate)
    {
        long silence = rate * 3600L + 123;
        var (skipping, output) = (new SpeechResampler(rate, 1), new List<float>());
        skipping.Push(Tone(0.5, rate, 300), output);
        long skipped = skipping.PushSilence(silence, output);
        Assert.InRange(skipped, Rate * 3599L, Rate * 3601L);
        int before = output.Count;
        var tone = Tone(0.5, rate, 300);
        skipping.Push(tone, output);
        Assert.Equal(output.Count + skipped, skipping.OutputCount);
        // Each output sample is the tone at that sample's own time.
        double toneStart = rate / 2 + silence;
        for (int i = before + 100; i < output.Count; i++)
        {
            double t = (i + skipped) / (double)Rate - toneStart / rate;
            Assert.Equal(0.3 * Math.Sin(2 * Math.PI * 300 * t), output[i], 0.004);
        }
    }

    private static List<SpeechChunk> Segment(params (double Seconds, float Level)[] parts)
    {
        var chunks = new List<SpeechChunk>();
        var s = new SpeechSegmenter(chunks.Add);
        var random = new Random(1);
        foreach (var (seconds, level) in parts)
        {
            var audio = Enumerable.Range(0, (int)(seconds * Rate)).Select(_ => level * (float)(random.NextDouble() * 2 - 1)).ToArray();
            for (int i = 0; i < audio.Length; i += 333) s.Push(audio.AsSpan(i, Math.Min(333, audio.Length - i)));
        }
        s.Complete();
        return chunks;
    }

    [Fact]
    public void SpeechIsCutAtPausesAndSilenceIsDropped()
    {
        var chunks = Segment((20, 0.001f), (3, 0.3f), (4, 0.001f), (9, 0.3f), (0.6, 0.001f), (2, 0.3f));
        Assert.Equal(3, chunks.Count);
        Assert.InRange(chunks[0].StartSeconds, 19.6, 20.0);
        Assert.InRange(chunks[0].EndSeconds, 23.0, 23.5);
        Assert.InRange(chunks[1].StartSeconds, 26.6, 27.0);
        Assert.InRange(chunks[1].EndSeconds, 36.0, 36.5);
        Assert.InRange(chunks[2].StartSeconds, 36.3, 36.6);
        Assert.InRange(chunks[2].EndSeconds, 38.5, 38.7);
    }

    [Fact]
    public void ClicksAndBackgroundNoiseAreNotSpeech()
    {
        Assert.Empty(Segment((5, 0.001f), (0.05, 0.5f), (5, 0.001f)));
        Assert.Empty(Segment((30, 0.008f))); // a constant fan
        Assert.Empty(Segment((10, 0f)));
    }

    [Fact]
    public void SpeechWithoutPausesIsSplitWithoutLosingAudio()
    {
        var chunks = Segment((70, 0.3f));
        Assert.True(chunks.Count >= 3);
        Assert.All(chunks, c => Assert.True(c.Samples.Length <= 25 * Rate));
        Assert.Equal(0, chunks[0].Start);
        for (int i = 1; i < chunks.Count; i++) // only the rounding to a frame may go missing
            Assert.InRange(chunks[i].Start - (chunks[i - 1].Start + chunks[i - 1].Samples.Length), 0, Rate / 50);
        Assert.InRange(chunks[^1].EndSeconds, 69.9, 70.1);
    }

    [Fact]
    public void SkippedSilenceKeepsThePosition()
    {
        var chunks = new List<SpeechChunk>();
        var s = new SpeechSegmenter(chunks.Add);
        var speech = Tone(2, Rate, 200);
        s.Push(speech);
        s.PushSilence(3600L * Rate + 77);
        s.Push(speech);
        s.Complete();
        Assert.Equal(2, chunks.Count);
        Assert.InRange(chunks[1].StartSeconds, 3601.6, 3602.01);
        Assert.InRange(chunks[1].EndSeconds, 3603.99, 3604.05);
    }

    private static List<SpokenText> Words(string text, double start = 0, double each = 0.3) =>
        text.Split(' ').Select((w, i) => new SpokenText(" " + w, start + i * each, start + (i + 1) * each)).ToList();

    [Fact]
    public void CaptionsAreReadableAndInOrder()
    {
        var words = Words("Welcome back everyone. Today we are going to look at how the recorder keeps every single track in sync, and after that we build a small timeline together from scratch. Ready?");
        var captions = Captions.Build(words, 0, 100);
        Assert.Equal(string.Concat(words.Select(w => w.Text)).Trim(), string.Join(" ", captions.Select(c => c.Text.Replace('\n', ' '))));
        Assert.All(captions, c =>
        {
            Assert.InRange(c.Text.Split('\n').Length, 1, 2);
            Assert.All(c.Text.Split('\n'), l => Assert.InRange(l.Length, 1, 50));
            Assert.InRange(c.End - c.Start, 0.2, 6.5);
        });
        Assert.All(captions.Zip(captions.Skip(1)), p => Assert.True(p.First.End <= p.Second.Start));
        Assert.Equal("Welcome back everyone.", captions[0].Text);
    }

    [Fact]
    public void CaptionsBreakAtPausesJoinWordPiecesAndStayInsideTheAudio()
    {
        var c = Captions.Build([new(" Un", 1, 1.2), new("believ", 1.2, 1.4), new("able", 1.4, 1.6), new(",", 1.6, 1.6), new(" yes", 5, 9)], 1.1, 6);
        Assert.Equal(["Unbelievable,", "yes"], c.Select(x => x.Text));
        Assert.Equal(1.1, c[0].Start);
        Assert.Equal(6, c[1].End);
        Assert.Empty(Captions.Build([], 0, 1));
        var japanese = Captions.Build("今日は録画ソフトの使い方を説明します".Select((ch, i) => new SpokenText(ch.ToString(), i * 0.6, i * 0.6 + 0.6)), 0, 100);
        Assert.True(japanese.Count > 1); // no spaces, still split by duration
    }

    [Fact]
    public void SrtIsCompleteOnDiskAfterEveryCaption()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var srt = new SrtFile(path);
            srt.Add(new Caption(1.5, 3.25, "Hello\nthere"));
            srt.Add(new Caption(3725.0015, 3726, "Ünïcode"));
            using var read = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            Assert.Equal("1\r\n00:00:01,500 --> 00:00:03,250\r\nHello\r\nthere\r\n\r\n2\r\n01:02:05,002 --> 01:02:06,000\r\nÜnïcode\r\n\r\n", read.ReadToEnd());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TimecodedTimesReadLikeTheTimeline()
    {
        var thirty = SrtFile.TimecodeTime(new Timecode(14, 32, 10, 0, false), FrameRate.Fps30);
        Assert.Equal("14:32:20,500", SrtFile.Format(thirty(10.5)));
        // 1001 s at 29.97 are 30000 frames, which read as 1000 s.
        var ntsc = SrtFile.TimecodeTime(new Timecode(14, 32, 0, 0, false), FrameRate.Parse("29.97"));
        Assert.Equal("14:48:40,000", SrtFile.Format(ntsc(1001)));
        // Drop-frame stays within a frame or two of real time.
        var drop = SrtFile.TimecodeTime(new Timecode(1, 0, 0, 0, true), FrameRate.Parse("29.97"));
        Assert.InRange(drop(600) - drop(0), 599.9, 600.1);
    }

    [Fact]
    public void TimecodedTimesKeepRisingPastMidnight()
    {
        var time = SrtFile.TimecodeTime(new Timecode(23, 59, 50, 0, false), FrameRate.Fps30);
        Assert.Equal("24:00:10,000", SrtFile.Format(time(20)));
    }

    [Fact]
    public void SettingsChooseTracksAndAskForAMissingModel()
    {
        var s = new RecordingSettings();
        s.Transcription.Enabled = true;
        s.Transcription.Model = WhisperModel.CustomId;
        s.Transcription.CustomModelPath = "/no/such/model.bin";
        Assert.Empty(s.Validate()); // nothing to listen to
        s.Audio.Devices = [new() { DeviceId = "out", Loopback = true }];
        Assert.Empty(s.Validate()); // only microphones by default
        s.Audio.Devices.Add(new() { DeviceId = "in" });
        Assert.Contains("model file", Assert.Single(s.Validate()));
        s = RecordingSettings.FromJson(s.ToJson());
        s.Transcription.Enabled = false;
        Assert.Empty(s.Validate());
        Assert.Equal("/no/such/model.bin", s.Transcription.ModelPath());
    }

    private sealed class Server(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }

    [Fact]
    public async Task ModelsAreOnlyInstalledWithTheRightChecksum()
    {
        var dir = Directory.CreateTempSubdirectory("sr-model").FullName;
        try
        {
            byte[] body = [1, 2, 3, 4];
            var good = new WhisperModel("x", "X", "", "x.bin", 4, Convert.ToHexStringLower(SHA256.HashData(body)));
            var bad = good with { FileName = "bad.bin", Sha256 = new string('0', 64) };
            using var http = new HttpClient(new Server(body));
            Assert.False(good.IsInstalled(dir));
            await good.DownloadAsync(http, dir);
            Assert.True(good.IsInstalled(dir));
            await Assert.ThrowsAsync<InvalidDataException>(() => bad.DownloadAsync(http, dir));
            Assert.Equal(["x.bin"], Directory.GetFiles(dir).Select(Path.GetFileName));
        }
        finally { Directory.Delete(dir, true); }
        Assert.Equal(WhisperModel.All.Count, WhisperModel.All.Select(m => m.Id).Distinct().Count());
        Assert.All(WhisperModel.All, m => Assert.Equal(64, m.Sha256.Length));
    }
}
