using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ScreenRecorder.UI.ViewModels;

/// <summary>The landing page: what the next recording will contain, anything that would stop it, and links to each page.</summary>
public sealed partial class OverviewViewModel(IReadOnlyList<PageViewModel> pages, Action<PageViewModel> open) : PageViewModel("Overview", "IconOverview")
{
    public IReadOnlyList<PageViewModel> Pages => pages;

    /// <summary>Reasons recording can't start yet.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblems))]
    public partial IReadOnlyList<string> Problems { get; set; } = [];

    [ObservableProperty] public partial int TrackCount { get; set; }

    public bool HasProblems => Problems.Count > 0;
    public override string Summary => HasProblems ? "Needs attention" : TrackCount == 1 ? "1 track" : $"{TrackCount} tracks";
    public override IReadOnlyList<string> Details => [];

    [RelayCommand]
    private void Open(PageViewModel page) => open(page);
}
