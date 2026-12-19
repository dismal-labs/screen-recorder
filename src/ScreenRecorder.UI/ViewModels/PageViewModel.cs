using CommunityToolkit.Mvvm.ComponentModel;
using ScreenRecorder.Core.Session;

namespace ScreenRecorder.UI.ViewModels;

/// <summary>One settings page. <see cref="Summary"/> is shown in the sidebar so the whole setup is visible at a glance.</summary>
public abstract partial class PageViewModel(string title, string icon) : ObservableObject
{
    public string Title { get; } = title;
    /// <summary>Resource key of the sidebar icon.</summary>
    public string Icon { get; } = icon;
    public abstract string Summary { get; }

    public virtual void Load(RecordingSettings s) { }
    public virtual void Save(RecordingSettings s) { }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName != nameof(Summary)) base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Summary)));
    }

    public override string ToString() => Title; // screen readers
}
