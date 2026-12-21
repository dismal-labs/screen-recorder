using System.Text.RegularExpressions;
using ScreenRecorder.Core.Transcription;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace ScreenRecorder.Recording.Transcription;

/// <summary>OpenAI's Whisper models, run by whisper.cpp.</summary>
public sealed partial class WhisperRecognizer : ISpeechRecognizer
{
    private static readonly object LoadLock = new();
    private readonly WhisperFactory _factory;
    private readonly WhisperProcessor _processor;

    public string Description { get; }

    public WhisperRecognizer(TranscriptionSettings settings)
    {
        var path = settings.ModelPath();
        lock (LoadLock)
        {
            // The native library is loaded once per process, by the first factory.
            if (RuntimeOptions.LoadedLibrary is null)
            {
                RuntimeOptions.RuntimeLibraryOrder = settings.UseGpu ? [RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu] : [RuntimeLibrary.Cpu];
                if (NativeRoot() is { } root) RuntimeOptions.LibraryPath = root;
            }
            _factory = WhisperFactory.FromPath(path, new WhisperFactoryOptions { UseGpu = settings.UseGpu });
        }
        try
        {
            bool english = settings.Model != WhisperModel.CustomId && WhisperModel.ById(settings.Model).EnglishOnly;
            var builder = _factory.CreateBuilder()
                .WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 1, 8)) // leave room for the encoders
                .WithNoContext()                                               // a mistake shouldn't influence what follows
                .WithTokenTimestamps();
            builder = english ? builder.WithLanguage("en")
                : settings.Language is "" or "auto" ? builder.WithLanguage("auto")
                : builder.WithLanguage(settings.Language);
            _processor = builder.Build();
        }
        catch
        {
            _factory.Dispose();
            throw;
        }
        var name = settings.Model == WhisperModel.CustomId ? Path.GetFileName(path) : WhisperModel.ById(settings.Model).Id;
        Description = $"Whisper {name} ({(settings.UseGpu && RuntimeOptions.LoadedLibrary == RuntimeLibrary.Vulkan ? "Vulkan" : "CPU")})";
    }

    /// <summary>
    /// In a single-file build the native libraries are unpacked to a folder that Whisper.net doesn't look in.
    /// Returns a (made-up) file in that folder, the form LibraryPath takes, or null to use the defaults.
    /// </summary>
    private static string? NativeRoot() =>
        (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string)?
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(d => Directory.Exists(Path.Combine(d, "runtimes")))
            .Select(d => Path.Combine(d, "whisper"))
            .FirstOrDefault();

    public async Task<IReadOnlyList<SpokenText>> RecognizeAsync(float[] samples, CancellationToken ct)
    {
        var result = new List<SpokenText>();
        await foreach (var segment in _processor.ProcessAsync(samples, ct).ConfigureAwait(false))
        {
            if (IsNotSpeech(segment.Text)) continue;
            // Times of single tokens are only trusted inside their segment.
            double from = segment.Start.TotalSeconds, to = Math.Max(from, segment.End.TotalSeconds);
            var tokens = segment.Tokens.Where(t => t.Text is { Length: > 0 } s && !(s.StartsWith("[_", StringComparison.Ordinal) && s.EndsWith(']')) && !s.StartsWith("<|", StringComparison.Ordinal)).ToList();
            // A character can be split over tokens, which then hold no valid text of their own.
            if (tokens.Count == 0 || string.Concat(tokens.Select(t => t.Text)).Trim() != segment.Text.Trim())
            {
                result.AddRange(SpreadWords(segment.Text, from, to));
                continue;
            }
            foreach (var t in tokens)
                result.Add(new SpokenText(t.Text!, Math.Clamp(t.Start / 100.0, from, to), Math.Clamp(t.End / 100.0, from, to)));
        }
        return result;
    }

    /// <summary>Descriptions of sounds, such as [BLANK_AUDIO], (music) or ♪.</summary>
    internal static bool IsNotSpeech(string text) => SoundRegex().Replace(text, "").All(c => !char.IsLetterOrDigit(c));

    [GeneratedRegex(@"\[[^\]]*\]|\([^)]*\)|\*[^*]*\*")]
    private static partial Regex SoundRegex();

    /// <summary>Without word times: spreads the words evenly.</summary>
    internal static IEnumerable<SpokenText> SpreadWords(string text, double from, double to)
    {
        text = text.Trim();
        if (text.Length == 0) yield break;
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // Scripts without spaces.
        if (words.Length == 1 && text.Length > 20) words = text.EnumerateRunes().Select(r => r.ToString()).ToArray();
        bool spaced = text.Contains(' ');
        double total = words.Sum(w => w.Length), done = 0;
        foreach (var w in words)
        {
            double start = from + (to - from) * done / total;
            done += w.Length;
            yield return new SpokenText(spaced ? " " + w : w, start, from + (to - from) * done / total);
        }
    }

    public void Dispose()
    {
        _processor.Dispose();
        _factory.Dispose();
    }
}
