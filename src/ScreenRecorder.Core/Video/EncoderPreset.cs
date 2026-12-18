namespace ScreenRecorder.Core.Video;

/// <summary>
/// An ffmpeg encoder configuration. Args may contain {gop} (keyframe interval in frames).
/// </summary>
public sealed record EncoderPreset(
    string Id,
    string DisplayName,
    string Container,
    IReadOnlyList<string> Args,
    bool Yuv,
    string Notes)
{
    public static readonly IReadOnlyList<EncoderPreset> All =
    [
        new("x264", "H.264 – x264 CPU (CRF 16, edit-friendly 1 s GOP)", "mov",
            ["-c:v", "libx264", "-preset", "veryfast", "-crf", "16", "-g", "{gop}", "-keyint_min", "{gop}", "-bf", "0", "-pix_fmt", "yuv420p"],
            true, "Universal. Good default for most editors."),
        new("nvenc-h264", "H.264 – NVIDIA NVENC", "mov",
            ["-c:v", "h264_nvenc", "-preset", "p5", "-tune", "hq", "-rc", "vbr", "-cq", "18", "-b:v", "0", "-g", "{gop}", "-bf", "0", "-pix_fmt", "yuv420p"],
            true, "GPU encode; lowest CPU load. Requires an NVIDIA GPU."),
        new("nvenc-hevc", "HEVC – NVIDIA NVENC", "mov",
            ["-c:v", "hevc_nvenc", "-preset", "p5", "-tune", "hq", "-rc", "vbr", "-cq", "20", "-b:v", "0", "-g", "{gop}", "-tag:v", "hvc1", "-pix_fmt", "yuv420p"],
            true, "Smaller files than H.264. Requires an NVIDIA GPU."),
        new("qsv-h264", "H.264 – Intel Quick Sync", "mov",
            ["-c:v", "h264_qsv", "-preset", "medium", "-global_quality", "20", "-g", "{gop}", "-bf", "0", "-pix_fmt", "nv12"],
            true, "GPU encode on Intel integrated graphics."),
        new("amf-h264", "H.264 – AMD AMF", "mov",
            ["-c:v", "h264_amf", "-quality", "quality", "-rc", "cqp", "-qp_i", "18", "-qp_p", "18", "-g", "{gop}", "-bf", "0", "-pix_fmt", "yuv420p"],
            true, "GPU encode on AMD graphics."),
        new("prores-hq", "ProRes 422 HQ (intra-frame, large)", "mov",
            ["-c:v", "prores_ks", "-profile:v", "3", "-vendor", "apl0", "-pix_fmt", "yuv422p10le"],
            true, "Every frame is a keyframe: smoothest scrubbing in editors. ~10x the size of H.264."),
        new("prores-4444", "ProRes 4444 (full-colour 4:4:4, best for text/UI)", "mov",
            ["-c:v", "prores_ks", "-profile:v", "4", "-vendor", "apl0", "-qscale:v", "4", "-pix_fmt", "yuv444p10le"],
            true, "No chroma subsampling: coloured text and 1-px UI lines stay crisp. Visually lossless, ~1.5x ProRes HQ size."),
        new("ffv1", "FFV1 lossless RGB (MKV, archival)", "mkv",
            ["-c:v", "ffv1", "-level", "3", "-g", "1", "-slices", "16", "-slicecrc", "1", "-pix_fmt", "bgr0"],
            false, "Mathematically lossless. Timecode stored as a tag, not a tmcd track."),
    ];

    public static EncoderPreset Default => All[0];

    public static EncoderPreset ById(string? id) => All.FirstOrDefault(p => p.Id == id) ?? Default;
}
