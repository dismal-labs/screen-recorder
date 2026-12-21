using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Transcription;
using ScreenRecorder.UI.Backend;

namespace ScreenRecorder.UI.ViewModels;

/// <summary>A choice in the model list. <paramref name="Model"/> is null for the user's own file.</summary>
public sealed record ModelOption(WhisperModel? Model)
{
    public string Id => Model?.Id ?? WhisperModel.CustomId;
    public string Name => Model?.Name ?? "Your own model file";
    public string Size => Model?.SizeText ?? "";
    public bool HasSize => Model is not null;
    public override string ToString() => Name;
}

public sealed record LanguageOption(string Code, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Live transcription with a speech model that runs on this computer.</summary>
public sealed partial class TranscriptViewModel(IShell shell, Action<string> log, string? modelDir = null) : PageViewModel("Transcript", "IconTranscript")
{
    private CancellationTokenSource? _download;
    private bool _hasMicrophone, _hasSystemAudio;

    public IReadOnlyList<string> SourceNames { get; } = ["Microphones", "System audio", "Everything recorded"]; // index = TranscriptionSources
    public IReadOnlyList<ModelOption> Models { get; } = [.. WhisperModel.All.Select(m => new ModelOption(m)), new(null)];

    public IReadOnlyList<LanguageOption> Languages { get; } =
    [
        new("auto", "Detect automatically"),
        new("ar", "Arabic"), new("zh", "Chinese"), new("cs", "Czech"), new("da", "Danish"), new("nl", "Dutch"), new("en", "English"),
        new("fi", "Finnish"), new("fr", "French"), new("de", "German"), new("el", "Greek"), new("he", "Hebrew"), new("hi", "Hindi"),
        new("hu", "Hungarian"), new("id", "Indonesian"), new("it", "Italian"), new("ja", "Japanese"), new("ko", "Korean"),
        new("no", "Norwegian"), new("pl", "Polish"), new("pt", "Portuguese"), new("ro", "Romanian"), new("ru", "Russian"),
        new("es", "Spanish"), new("sv", "Swedish"), new("th", "Thai"), new("tr", "Turkish"), new("uk", "Ukrainian"), new("vi", "Vietnamese"),
    ];

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Note))] public partial bool IsEnabled { get; set; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Note))] public partial int Sources { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustom), nameof(IsInstalled), nameof(CanDownload), nameof(CanChooseLanguage), nameof(ModelDescription), nameof(DownloadText))]
    public partial ModelOption? Model { get; set; }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsInstalled))] public partial string? CustomPath { get; set; }
    [ObservableProperty] public partial LanguageOption? Language { get; set; }
    [ObservableProperty] public partial bool UseGpu { get; set; }

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanDownload))] public partial bool IsDownloading { get; set; }
    [ObservableProperty] public partial double Progress { get; set; }
    [ObservableProperty] public partial string DownloadStatus { get; set; } = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasProblem))] public partial string? Problem { get; set; }

    public bool HasProblem => Problem is not null;
    public bool IsCustom => Model is { Model: null };
    public bool IsInstalled => Model?.Model?.IsInstalled(modelDir) ?? File.Exists(CustomPath);
    public bool CanDownload => Model?.Model is not null && !IsInstalled && !IsDownloading;
    public bool CanChooseLanguage => Model?.Model?.EnglishOnly != true;
    public string ModelDescription => Model?.Model?.Description ?? "A whisper.cpp (GGML) model file";
    public string DownloadText => $"Download {Model?.Name} ({Model?.Size})";

    /// <summary>Why there will be no transcript although it's on.</summary>
    public string? Note
    {
        get
        {
            if (!IsEnabled) return null;
            bool any = (TranscriptionSources)Sources switch
            {
                TranscriptionSources.Microphones => _hasMicrophone,
                TranscriptionSources.SystemAudio => _hasSystemAudio,
                _ => _hasMicrophone || _hasSystemAudio,
            };
            return any ? null : "None of these are being recorded. Tick one under Audio.";
        }
    }

    public void SetDevices(bool hasMicrophone, bool hasSystemAudio)
    {
        if ((_hasMicrophone, _hasSystemAudio) == (hasMicrophone, hasSystemAudio)) return;
        (_hasMicrophone, _hasSystemAudio) = (hasMicrophone, hasSystemAudio);
        OnPropertyChanged(nameof(Note));
    }

    public override string Summary => !IsEnabled ? "Off" : Note is not null ? "Nothing to transcribe" : Model?.Name ?? "";
    public override IReadOnlyList<string> Details => !IsEnabled ? ["Not transcribed"]
        : [Note ?? SourceNames[Math.Max(0, Sources)], $"{Model?.Name}{(IsInstalled ? "" : IsCustom ? ", file not found" : ", not downloaded yet")}"];

    [RelayCommand]
    private async Task DownloadAsync()
    {
        if (IsDownloading || Model?.Model is not { } model) return;
        using var cts = _download = new CancellationTokenSource();
        (IsDownloading, Progress, Problem, DownloadStatus) = (true, 0, null, $"Downloading {model.Name}…");
        log($"Downloading speech model {model.Name}: {model.Url}");
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }; // a stalled download times out by itself
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible) ScreenRecorder/" + Core.AppVersion.Version);
            var progress = new Progress<(long Done, long? Total)>(p =>
            {
                if (!IsDownloading) return; // late report
                Progress = p.Done * 100.0 / model.Bytes;
                DownloadStatus = $"Downloading {model.Name}: {p.Done / 1048576.0:F0} of {model.SizeText}";
            });
            var path = await Task.Run(() => model.DownloadAsync(http, modelDir, progress, cts.Token));
            log("Speech model installed: " + path);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { log("Speech model download cancelled."); }
        catch (Exception ex)
        {
            Problem = $"{model.Name} was not downloaded: {ex.Message}";
            log("Speech model download error: " + ex);
        }
        finally
        {
            _download = null;
            IsDownloading = false;
            OnPropertyChanged(nameof(IsInstalled));
            OnPropertyChanged(nameof(CanDownload));
        }
    }

    [RelayCommand]
    public void CancelDownload() => _download?.Cancel();

    [RelayCommand]
    private async Task BrowseAsync()
    {
        if (await shell.PickFileAsync("Choose a whisper.cpp model file (ggml-….bin)") is { } f) CustomPath = f;
    }

    public override void Load(RecordingSettings s)
    {
        var t = s.Transcription;
        IsEnabled = t.Enabled;
        Sources = (int)t.Sources;
        Model = Models.FirstOrDefault(m => m.Id == t.Model) ?? Models.First(m => m.Id == WhisperModel.Default.Id);
        CustomPath = t.CustomModelPath;
        Language = Languages.FirstOrDefault(l => l.Code == t.Language) ?? Languages[0];
        UseGpu = t.UseGpu;
    }

    public override void Save(RecordingSettings s)
    {
        var t = s.Transcription;
        t.Enabled = IsEnabled;
        t.Sources = (TranscriptionSources)Math.Max(0, Sources);
        t.Model = Model?.Id ?? WhisperModel.Default.Id;
        t.CustomModelPath = CustomPath?.Trim() ?? "";
        t.Language = Language?.Code ?? "auto";
        t.UseGpu = UseGpu;
    }
}
