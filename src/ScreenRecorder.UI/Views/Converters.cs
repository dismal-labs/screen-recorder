using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;
using ScreenRecorder.Recording;

namespace ScreenRecorder.UI.Views;

public static class Converters
{
    /// <summary>Resource key → icon geometry.</summary>
    public static readonly IValueConverter Icon = new FuncValueConverter<string?, Geometry?>(key =>
        key is not null && Application.Current!.TryGetResource(key, null, out var g) ? g as Geometry : null);

    /// <summary>Opacity, so the layout doesn't jump when the text arrives.</summary>
    public static readonly IValueConverter VisibleIfText = new FuncValueConverter<string?, double>(s => string.IsNullOrEmpty(s) ? 0 : 1);

    /// <summary>"45,261 frames, 4 late"</summary>
    public static readonly IValueConverter TrackCount = new FuncValueConverter<TrackStatus?, string>(t => t is null ? "" :
        $"{t.Count:N0} {t.Kind switch { TrackKind.Video => "frames", TrackKind.Audio => "samples", TrackKind.Transcript => "captions", _ => "rows" }}" +
        (t.LateFrames > 0 ? $", {t.LateFrames:N0} late" : "") + (t.Behind >= 30 ? $", {t.Behind:N0} s behind" : ""));

    public static readonly IValueConverter IsPositive = new FuncValueConverter<long, bool>(n => n > 0);
}
