using CommunityToolkit.Mvvm.ComponentModel;
using ScreenRecorder.Core.Overlay;
using ScreenRecorder.Core.Video;

namespace ScreenRecorder.UI.ViewModels;

/// <summary>A choice that may need ffmpeg. Availability changes in place, so the selection survives installing ffmpeg.</summary>
public partial class CodecOption(string name, string notes, bool requiresFfmpeg) : ObservableObject
{
    public string Name { get; } = name;
    /// <summary>Without the remark in parentheses.</summary>
    public string ShortName { get; } = name.Split(" (")[0];
    public string Notes { get; } = notes;
    public bool RequiresFfmpeg { get; } = requiresFfmpeg;
    [ObservableProperty] public partial bool NeedsFfmpeg { get; set; } = requiresFfmpeg;
    public override string ToString() => Name; // screen readers
}

public sealed class EncoderOption(EncoderPreset preset) : CodecOption(preset.DisplayName, preset.Notes, preset.RequiresFfmpeg)
{
    public EncoderPreset Preset { get; } = preset;
}

public sealed class OverlayCodecOption(OverlayCodec codec, string name, string notes, bool requiresFfmpeg) : CodecOption(name, notes, requiresFfmpeg)
{
    public OverlayCodec Codec { get; } = codec;
}

/// <summary>The encoder and overlay codec lists, shared by every page.</summary>
public sealed class EncoderCatalog
{
    public IReadOnlyList<EncoderOption> Encoders { get; }
    public IReadOnlyList<OverlayCodecOption> OverlayCodecs { get; } =
    [
        new(OverlayCodec.PngBuiltin, "PNG in MOV – built-in", "Lossless with alpha, no ffmpeg needed.", false),
        new(OverlayCodec.FusionComp, "Fusion composition (Resolve)", "Not a video: an editable shape with keyframes. Add it with the Fusion Cursor script in Resolve.", false),
        new(OverlayCodec.ProRes4444, "ProRes 4444", "Alpha channel, native in Resolve, Premiere and Final Cut.", true),
        new(OverlayCodec.QtAnimation, "QuickTime Animation", "Lossless with alpha, larger files.", true),
        new(OverlayCodec.PngMov, "PNG in MOV – ffmpeg", "Lossless with alpha, written by ffmpeg.", true),
    ];

    public EncoderCatalog(IReadOnlyList<EncoderPreset> presets) => Encoders = presets.Select(p => new EncoderOption(p)).ToList();

    public EncoderOption Encoder(string? id) => Find(id) ?? Find(EncoderPreset.Default.Id) ?? Encoders[0];
    private EncoderOption? Find(string? id) => Encoders.FirstOrDefault(e => e.Preset.Id == id);
    /// <summary>The default when ffmpeg isn't installed (the list starts with the best one for this OS).</summary>
    public EncoderOption BuiltInEncoder => Encoders.First(e => !e.RequiresFfmpeg);
    public OverlayCodecOption Overlay(OverlayCodec codec) => OverlayCodecs.First(c => c.Codec == codec);

    public void SetFfmpegAvailable(bool available)
    {
        foreach (var o in Encoders.Cast<CodecOption>().Concat(OverlayCodecs)) o.NeedsFfmpeg = o.RequiresFfmpeg && !available;
    }
}

public static class FrameRates
{
    public static IReadOnlyList<string> Common { get; } =
        ["10", "15", "23.976", "24", "25", "29.97", "30", "48", "50", "59.94", "60", "90", "120", "144"];
}
