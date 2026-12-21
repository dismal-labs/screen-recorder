using ScreenRecorder.Core.Tools;

namespace ScreenRecorder.Core.Transcription;

/// <summary>
/// A speech model that runs on this computer. The files are whisper.cpp's own conversions of OpenAI's Whisper (MIT
/// licence), downloaded once from a pinned revision and checked against the SHA-256 listed here.
/// </summary>
public sealed record WhisperModel(string Id, string Name, string Description, string FileName, long Bytes, string Sha256)
{
    public const string CustomId = "custom";
    private const string BaseUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/";

    public static readonly IReadOnlyList<WhisperModel> All =
    [
        new("tiny", "Tiny", "Fastest, for slow computers. Expect mistakes.", "ggml-tiny-q5_1.bin", 32152673, "818710568da3ca15689e31a743197b520007872ff9576237bda97bd1b469c3d7"),
        new("tiny.en", "Tiny, English only", "Fastest, for slow computers. Expect mistakes.", "ggml-tiny.en-q5_1.bin", 32166155, "c77c5766f1cef09b6b7d47f21b546cbddd4157886b3b5d6d4f709e91e66c7c2b"),
        new("base", "Base", "Light, for modest computers.", "ggml-base-q5_1.bin", 59707625, "422f1ae452ade6f30a004d7e5c6a43195e4433bc370bf23fac9cc591f01a8898"),
        new("base.en", "Base, English only", "Light, and better at English than Base.", "ggml-base.en-q5_1.bin", 59721011, "4baf70dd0d7c4247ba2b81fafd9c01005ac77c2f9ef064e00dcf195d0e2fdd2f"),
        new("small", "Small", "Good accuracy at a speed most computers keep up with.", "ggml-small-q5_1.bin", 190085487, "ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb"),
        new("small.en", "Small, English only", "Like Small, and better at English.", "ggml-small.en-q5_1.bin", 190098681, "bfdff4894dcb76bbf647d56263ea2a96645423f1669176f4844a1bf8e478ad30"),
        new("medium", "Medium", "Accurate but slow. Needs a fast processor or a graphics card.", "ggml-medium-q5_0.bin", 539212467, "19fea4b380c3a618ec4723c3eef2eb785ffba0d0538cf43f8f235e7b3b34220f"),
        new("large-v3-turbo", "Large v3 Turbo", "The most accurate. Needs a graphics card to keep up.", "ggml-large-v3-turbo-q5_0.bin", 574041195, "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2"),
    ];

    public static WhisperModel Default => ById("small");
    public static WhisperModel ById(string? id) => All.FirstOrDefault(m => m.Id == id) ?? All.First(m => m.Id == "small");

    public static string DefaultModelDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ScreenRecorder", "models");

    public bool EnglishOnly => Id.EndsWith(".en", StringComparison.Ordinal);
    public string Url => BaseUrl + FileName;
    public string SizeText => $"{Bytes / 1048576.0:F0} MB";
    public string PathIn(string? modelDir = null) => Path.Combine(modelDir ?? DefaultModelDir, FileName);

    /// <summary>The file is only put in place once verified, so a matching size is enough here.</summary>
    public bool IsInstalled(string? modelDir = null) => new FileInfo(PathIn(modelDir)) is { Exists: true } f && f.Length == Bytes;

    public async Task<string> DownloadAsync(HttpClient http, string? modelDir = null, IProgress<(long Done, long? Total)>? progress = null, CancellationToken ct = default)
    {
        var path = PathIn(modelDir);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var part = $"{path}.{Guid.NewGuid():N}.part";
        try
        {
            await VerifiedDownload.ToFileAsync(http, Url, part, Sha256, progress, ct: ct).ConfigureAwait(false);
            File.Move(part, path, overwrite: true);
            return path;
        }
        finally
        {
            try { File.Delete(part); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
