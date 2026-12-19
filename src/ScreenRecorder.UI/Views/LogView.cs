using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ScreenRecorder.UI.Views;

/// <summary>The log as selectable text that keeps the newest line in view.</summary>
public sealed class LogView : UserControl
{
    public static readonly StyledProperty<ObservableCollection<string>?> LinesProperty =
        AvaloniaProperty.Register<LogView, ObservableCollection<string>?>(nameof(Lines));

    private readonly TextBox _text = new()
    {
        IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, FontSize = 12,
        BorderThickness = default, Background = Brushes.Transparent, VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Top,
    };

    public ObservableCollection<string>? Lines { get => GetValue(LinesProperty); set => SetValue(LinesProperty, value); }

    public LogView()
    {
        _text.Bind(FontFamilyProperty, this.GetResourceObservable("MonoFont"));
        Avalonia.Automation.AutomationProperties.SetName(_text, "Log");
        Content = _text;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != LinesProperty) return;
        if (change.OldValue is ObservableCollection<string> old) old.CollectionChanged -= OnLinesChanged;
        if (change.NewValue is ObservableCollection<string> now && TopLevel.GetTopLevel(this) is not null) now.CollectionChanged += OnLinesChanged;
        Show();
    }

    // Subscribed only while on screen, so pages that were navigated away from can be collected.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Lines is not null) { Lines.CollectionChanged -= OnLinesChanged; Lines.CollectionChanged += OnLinesChanged; }
        Show();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (Lines is not null) Lines.CollectionChanged -= OnLinesChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_text.SelectionStart == _text.SelectionEnd) Show(); // don't disturb a selection being copied
    }

    private void Show()
    {
        _text.Text = string.Join(Environment.NewLine, Lines ?? []);
        _text.CaretIndex = _text.Text.Length;
    }
}
