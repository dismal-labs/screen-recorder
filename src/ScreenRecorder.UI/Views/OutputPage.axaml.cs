using Avalonia.Controls;
using ScreenRecorder.UI.ViewModels;

namespace ScreenRecorder.UI.Views;

public sealed partial class OutputPage : UserControl
{
    public OutputPage()
    {
        InitializeComponent();
        FfmpegPath.LostFocus += async (_, _) => { if (DataContext is OutputViewModel vm) await vm.Ffmpeg.DetectIfChangedAsync(); };
    }
}
