using CommunityToolkit.Mvvm.Input;

namespace ScreenRecorder.UI.ViewModels;

/// <summary>A message shown over the main window. <see cref="SecondaryText"/> is null when there's nothing to decide.</summary>
public sealed partial class DialogViewModel(string title, string message, string primaryText = "OK", string? secondaryText = null)
{
    private readonly TaskCompletionSource<bool> _result = new();

    public string Title { get; } = title;
    public string Message { get; } = message;
    public string PrimaryText { get; } = primaryText;
    public string? SecondaryText { get; } = secondaryText;
    public bool HasSecondary => SecondaryText is not null;
    public Task<bool> Result => _result.Task;

    [RelayCommand] private void Accept() => _result.TrySetResult(true);
    [RelayCommand] private void Cancel() => _result.TrySetResult(false);
}
