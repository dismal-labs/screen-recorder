using CommunityToolkit.Mvvm.ComponentModel;
using ScreenRecorder.Core.Session;

namespace ScreenRecorder.UI.ViewModels;

public sealed partial class MouseViewModel(EncoderCatalog catalog) : PageViewModel("Mouse", "IconMouse")
{
    public EncoderCatalog Catalog => catalog;

    [ObservableProperty] public partial bool IsEnabled { get; set; }
    [ObservableProperty] public partial int SampleRateHz { get; set; }
    [ObservableProperty] public partial bool RecordRawMoves { get; set; }
    [ObservableProperty] public partial bool RenderOverlay { get; set; }
    [ObservableProperty] public partial double OverlayScale { get; set; }
    [ObservableProperty] public partial bool OverlayClicks { get; set; }
    [ObservableProperty] public partial OverlayCodecOption? OverlayCodec { get; set; } = catalog.OverlayCodecs[0];

    public override string Summary => !IsEnabled ? "Off" : RenderOverlay ? "Track and cursor video" : "Track only";

    public override void Load(RecordingSettings s)
    {
        var m = s.Mouse;
        IsEnabled = m.Enabled;
        SampleRateHz = m.SampleRateHz;
        RecordRawMoves = m.RecordRawMoves;
        RenderOverlay = m.RenderOverlay;
        OverlayScale = m.OverlayScale;
        OverlayClicks = m.OverlayClicks;
        OverlayCodec = catalog.Overlay(m.OverlayCodec);
    }

    public override void Save(RecordingSettings s)
    {
        var m = s.Mouse;
        m.Enabled = IsEnabled;
        m.SampleRateHz = SampleRateHz;
        m.RecordRawMoves = RecordRawMoves;
        m.RenderOverlay = RenderOverlay;
        m.OverlayScale = OverlayScale;
        m.OverlayClicks = OverlayClicks;
        m.OverlayCodec = (OverlayCodec ?? catalog.OverlayCodecs[0]).Codec;
    }
}
