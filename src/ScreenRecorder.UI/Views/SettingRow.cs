using Avalonia;
using Avalonia.Controls;

namespace ScreenRecorder.UI.Views;

/// <summary>A setting: name and explanation on the left, its control on the right.</summary>
public sealed class SettingRow : ContentControl
{
    public static readonly StyledProperty<string?> HeaderProperty = AvaloniaProperty.Register<SettingRow, string?>(nameof(Header));
    public static readonly StyledProperty<string?> DescriptionProperty = AvaloniaProperty.Register<SettingRow, string?>(nameof(Description));

    public string? Header { get => GetValue(HeaderProperty); set => SetValue(HeaderProperty, value); }
    public string? Description { get => GetValue(DescriptionProperty); set => SetValue(DescriptionProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // Screen readers announce the row's name for its control.
        if ((change.Property == ContentProperty || change.Property == HeaderProperty) && Content is Control c
            && string.IsNullOrEmpty(Avalonia.Automation.AutomationProperties.GetName(c)))
            Avalonia.Automation.AutomationProperties.SetName(c, Header);
    }
}
