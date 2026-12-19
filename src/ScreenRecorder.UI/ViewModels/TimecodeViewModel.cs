using CommunityToolkit.Mvvm.ComponentModel;
using ScreenRecorder.Core.Session;
using ScreenRecorder.Core.Timing;

namespace ScreenRecorder.UI.ViewModels;

public sealed partial class TimecodeViewModel() : PageViewModel("Timecode", "IconClock")
{
    public IReadOnlyList<string> Modes { get; } = ["Time of day", "Zero (00:00:00:00)", "Custom start"]; // index = TimecodeMode

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustom), nameof(IsTimeOfDay))]
    public partial int Mode { get; set; }

    [ObservableProperty] public partial string? CustomStart { get; set; }
    [ObservableProperty] public partial bool DropFrame { get; set; }
    [ObservableProperty] public partial bool AlignToSecond { get; set; }

    public bool IsCustom => Mode == (int)TimecodeMode.Custom;
    public bool IsTimeOfDay => Mode == (int)TimecodeMode.TimeOfDay;

    public override string Summary => IsCustom ? $"From {CustomStart}" : IsTimeOfDay ? "Time of day" : "From zero";

    public override IReadOnlyList<string> Details =>
    [
        (IsCustom ? $"Starts at {CustomStart}" : IsTimeOfDay ? AlignToSecond ? "Time of day, starting on a whole second" : "Time of day" : "Starts at 00:00:00:00")
            + (DropFrame ? ", drop-frame" : ""),
    ];

    public override void Load(RecordingSettings s)
    {
        Mode = (int)s.Timecode.Mode;
        CustomStart = s.Timecode.CustomStart;
        DropFrame = s.Timecode.DropFrame;
        AlignToSecond = s.Timecode.AlignStartToWholeSecond;
    }

    public override void Save(RecordingSettings s)
    {
        s.Timecode.Mode = (TimecodeMode)Math.Max(0, Mode);
        s.Timecode.CustomStart = CustomStart?.Trim() ?? "";
        s.Timecode.DropFrame = DropFrame;
        s.Timecode.AlignStartToWholeSecond = AlignToSecond;
    }
}
