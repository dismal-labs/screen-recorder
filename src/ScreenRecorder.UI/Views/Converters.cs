using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace ScreenRecorder.UI.Views;

public static class Converters
{
    /// <summary>Resource key → icon geometry.</summary>
    public static readonly IValueConverter Icon = new FuncValueConverter<string?, Geometry?>(key =>
        key is not null && Application.Current!.TryGetResource(key, null, out var g) ? g as Geometry : null);

    /// <summary>Opacity, so the layout doesn't jump when the text arrives.</summary>
    public static readonly IValueConverter VisibleIfText = new FuncValueConverter<string?, double>(s => string.IsNullOrEmpty(s) ? 0 : 1);

    public static readonly IValueConverter IsPositive = new FuncValueConverter<long, bool>(n => n > 0);
}
