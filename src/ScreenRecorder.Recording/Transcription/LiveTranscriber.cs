using System.Threading.Channels;
using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Timing;
using ScreenRecorder.Core.Transcription;

namespace ScreenRecorder.Recording.Transcription;

/// <summary>
/// Writes the transcript of one take while it's recorded: per audio track, "transcript_&lt;id&gt;.srt" with times from
/// zero and "…_timecode.srt" with the timeline's timecode, plus one readable transcript.txt. All tracks share one
/// recognizer, which works through a queue on its own thread, so a slow model delays the text but never the recording.
/// </summary>
public sealed class LiveTranscriber : IDisposable
{
    public const string TextFileName = "transcript.txt";

    public sealed class Track
    {
        internal TranscribedSink Sink { get; init; } = null!;
        internal SrtFile FromZero { get; init; } = null!;
        internal SrtFile Timecoded { get; init; } = null!;
        internal double LastEnd;
        public required string Id { get; init; }
        public required string SourceId { get; init; }
        public required string Name { get; init; }
        public required bool Loopback { get; init; }
        public required string File { get; init; }
        public required string TimecodeFile { get; init; }
        public int Captions { get; internal set; }
    }

    private readonly string _folder, _prefix;
    private readonly Func<ISpeechRecognizer> _open;
    private readonly Action<string> _log;
    private readonly FrameRate _rate;
    private readonly Timecode _start;
    private readonly Channel<(Track Track, SpeechChunk Chunk)> _queue = Channel.CreateUnbounded<(Track, SpeechChunk)>(new() { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Track> _tracks = [];
    private readonly List<(double Start, string Name, string Text)> _script = [];
    private readonly object _lock = new();
    private Task _worker = Task.CompletedTask;
    private long _queuedSamples;
    private volatile string? _error, _latest, _description;
    private bool _finished;
    private double _backlogAtStop;
    private volatile bool _saved;

    public IReadOnlyList<Track> Tracks => _tracks;
    /// <summary>Why the transcript is missing or incomplete.</summary>
    public string? Error => _error;
    /// <summary>The newest caption.</summary>
    public string? Latest => _latest;
    public string? Description => _description;
    /// <summary>Seconds of speech still to be transcribed.</summary>
    public double Backlog => (double)Interlocked.Read(ref _queuedSamples) / SpeechResampler.OutputRate;

    /// <summary>What is left after the recording stopped. All tracks share it, like the queue.</summary>
    public FinishStatus FinishStatus => _saved ? FinishStatus.Done : FinishStatus.Transcribing(Volatile.Read(ref _backlogAtStop), Backlog);

    public LiveTranscriber(string folder, string prefix, Timecode start, FrameRate rate, Func<ISpeechRecognizer> open, Action<string> log) =>
        (_folder, _prefix, _start, _rate, _open, _log) = (folder, prefix, start, rate, open, log);

    /// <summary>Adds an audio track. Returns the sink to write its audio to, which passes everything on to <paramref name="file"/>.</summary>
    public IAudioSink Add(string id, string name, bool loopback, IAudioSink file, int sampleRate, int channels)
    {
        Track? track = null;
        var sink = new TranscribedSink(file, sampleRate, channels, chunk =>
        {
            if (_error is not null || !_queue.Writer.TryWrite((track!, chunk))) return;
            Interlocked.Add(ref _queuedSamples, chunk.Samples.Length);
        }, ex => Fail($"Transcribing '{name}' failed: {ex.Message}"));
        string srt = $"{_prefix}transcript_{id}.srt", timecoded = $"{_prefix}transcript_{id}_timecode.srt";
        track = new Track
        {
            Id = $"transcript-{id}", SourceId = id, Name = name, Loopback = loopback, Sink = sink, File = srt, TimecodeFile = timecoded,
            FromZero = new SrtFile(Path.Combine(_folder, srt)),
            Timecoded = new SrtFile(Path.Combine(_folder, timecoded), SrtFile.TimecodeTime(_start, _rate)),
        };
        _tracks.Add(track);
        return sink;
    }

    /// <summary>Loads the model in the background; speech is queued meanwhile.</summary>
    public void Start() => _worker = Task.Factory.StartNew(Work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void Work()
    {
        try
        {
            using var recognizer = _open();
            _description = recognizer.Description;
            _log($"Transcript: {recognizer.Description}");
            while (_queue.Reader.WaitToReadAsync(_cts.Token).AsTask().GetAwaiter().GetResult())
            {
                while (_queue.Reader.TryRead(out var item))
                {
                    _cts.Token.ThrowIfCancellationRequested();
                    var words = recognizer.RecognizeAsync(item.Chunk.Samples, _cts.Token).GetAwaiter().GetResult();
                    Write(item.Track, item.Chunk, words);
                    Interlocked.Add(ref _queuedSamples, -item.Chunk.Samples.Length);
                }
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            _error ??= "The transcript is incomplete: it was stopped before all speech was transcribed.";
        }
        catch (Exception ex) { Fail("The transcript failed: " + ex.Message); }
    }

    private void Write(Track track, SpeechChunk chunk, IReadOnlyList<SpokenText> words)
    {
        var captions = Captions.Build(words.Select(w => w with { Start = w.Start + chunk.StartSeconds, End = w.End + chunk.StartSeconds }),
            Math.Max(track.LastEnd, chunk.StartSeconds), chunk.EndSeconds);
        foreach (var c in captions)
        {
            track.FromZero.Add(c);
            track.Timecoded.Add(c);
            track.LastEnd = c.End;
            track.Captions++;
            var text = c.Text.ReplaceLineEndings(" ");
            lock (_lock) _script.Add((c.Start, track.Name, text));
            _latest = text;
        }
    }

    private void Fail(string message)
    {
        if (_error is not null) return;
        _error = message;
        Interlocked.Exchange(ref _queuedSamples, 0);
        _log(message);
    }

    /// <summary>Waits until all speech is transcribed. The audio tracks must be finished.</summary>
    public async Task FinishAsync()
    {
        if (_finished) return;
        _finished = true;
        foreach (var t in _tracks) t.Sink.Complete();
        _queue.Writer.TryComplete();
        Volatile.Write(ref _backlogAtStop, Backlog);
        await _worker.ConfigureAwait(false);
        CloseFiles();
        try { await File.WriteAllTextAsync(Path.Combine(_folder, _prefix + TextFileName), Script()).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Fail("Writing the transcript failed: " + ex.Message); }
        _saved = true;
    }

    /// <summary>The whole script in order: a line per stretch of speech, with its timecode (and speaker, if there are several tracks).</summary>
    private string Script()
    {
        var text = new System.Text.StringBuilder();
        string? speaker = null;
        double paragraph = 0;
        foreach (var (start, name, line) in _script.OrderBy(l => l.Start))
        {
            if (text.Length == 0 || name != speaker || start - paragraph > 30)
            {
                if (text.Length > 0) text.AppendLine().AppendLine();
                var frame = _start.ToFrameCount(_rate.TimecodeBase) + (long)Math.Round(start * _rate.Numerator / _rate.Denominator);
                text.Append($"[{Timecode.FromFrameCount(frame, _rate.TimecodeBase, _start.DropFrame)}] {(_tracks.Count > 1 ? name + ": " : "")}{line}");
                (speaker, paragraph) = (name, start);
            }
            else text.Append(' ').Append(line);
        }
        return text.Length == 0 ? "" : text.AppendLine().ToString();
    }

    /// <summary>Gives up on speech that isn't transcribed yet. What's written stays.</summary>
    public void Cancel()
    {
        _cts.Cancel();
        _queue.Writer.TryComplete();
    }

    private void CloseFiles()
    {
        foreach (var t in _tracks)
        {
            t.FromZero.Dispose();
            t.Timecoded.Dispose();
        }
    }

    public void Dispose()
    {
        Cancel();
        // The recognizer can't be freed while it's working. It stops within moments.
        if (_worker.Wait(TimeSpan.FromSeconds(10))) CloseFiles();
    }
}
