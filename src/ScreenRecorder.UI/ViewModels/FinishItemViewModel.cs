using CommunityToolkit.Mvvm.ComponentModel;
using ScreenRecorder.Recording;

namespace ScreenRecorder.UI.ViewModels;

/// <summary>One file being completed after the recording stopped.</summary>
public sealed partial class FinishItemViewModel(string id, string name) : ObservableObject
{
    public string Id { get; } = id;
    public string Name { get; } = name;

    /// <summary>What is happening to it now.</summary>
    [ObservableProperty] public partial string Text { get; set; } = "";
    /// <summary>0 to 100.</summary>
    [ObservableProperty] public partial double Percent { get; set; }
    /// <summary>It's being worked on, but there's no telling how long it takes.</summary>
    [ObservableProperty] public partial bool IsIndeterminate { get; set; }
    [ObservableProperty] public partial bool IsDone { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }

    public void Update(TrackStatus t)
    {
        if (t.Finish is not { } f) return;
        Error = t.Error;
        IsDone = f.Stage == FinishStage.Done;
        IsIndeterminate = f.Stage == FinishStage.Saving;
        Percent = f.Fraction * 100;
        Text = f.Stage switch
        {
            FinishStage.Encoding => $"Encoding, {f.FramesLeft:N0} {(f.FramesLeft == 1 ? "frame" : "frames")} left",
            FinishStage.Transcribing => $"Transcribing, {TimeSpan.FromSeconds(Math.Ceiling(f.SecondsLeft)):h\\:mm\\:ss} of speech left",
            FinishStage.Saving => "Saving",
            _ => t.Error is null ? "Saved" : "Finished with a problem",
        };
    }

    /// <summary>Progress of the cursor video, 0 to 1. After its last frame the file still has to be completed.</summary>
    public void Render(double fraction)
    {
        Percent = fraction * 100;
        IsIndeterminate = fraction >= 1;
        Text = IsIndeterminate ? "Saving" : $"Rendering, {fraction:P0}";
    }
}
