namespace ScreenRecorder.Core.Video;

/// <summary>Which encoder implementation a preset uses.</summary>
public enum EncoderBackend
{
    /// <summary>Built in: Windows Media Foundation encoder MFT (GPU if available) + the managed MOV muxer.</summary>
    MediaFoundation,
    /// <summary>Built in: managed PNG-in-MOV (lossless), no external tools.</summary>
    PngMov,
    /// <summary>External ffmpeg process (optional download).</summary>
    Ffmpeg,
}

public enum BuiltInCodec { H264, Hevc }

/// <summary>
/// An encoder configuration. Built-in presets need nothing installed; ffmpeg presets need ffmpeg.
/// For ffmpeg, Args may contain {gop} (keyframe interval in frames).
/// </summary>
public sealed record EncoderPreset(
    string Id,
    string DisplayName,
    string Container,
    IReadOnlyList<string> Args,
    bool Yuv,
    string Notes,
    EncoderBackend Backend = EncoderBackend.Ffmpeg,
    BuiltInCodec Codec = BuiltInCodec.H264,
    bool AllowHardware = true,
    // Media Foundation quality-VBR level (0–100) and bits per pixel for the target bitrate.
    int Quality = 0,
    double BitsPerPixel = 0)
{
    public bool RequiresFfmpeg => Backend == EncoderBackend.Ffmpeg;
    public bool IsBuiltIn => !RequiresFfmpeg;

    /// <summary>Display name with a hint when the preset can't be used because ffmpeg is missing.</summary>
    public string DisplayNameFor(bool ffmpegAvailable) =>
        RequiresFfmpeg && !ffmpegAvailable ? DisplayName + "  [needs ffmpeg]" : DisplayName;

    public static readonly IReadOnlyList<EncoderPreset> All =
    [
        // ── built in (no ffmpeg) ──
        new("mf-h264", "H.264 – built-in (GPU if available, high quality)", "mov", [], true,
            "Windows' own H.264 encoder (NVIDIA/Intel/AMD hardware via Media Foundation, else the Microsoft software encoder). 1 s GOP, High profile, no B-frames.",
            EncoderBackend.MediaFoundation, BuiltInCodec.H264, AllowHardware: true, Quality: 85, BitsPerPixel: 0.15),
        new("mf-h264-sw", "H.264 – built-in software (Microsoft encoder)", "mov", [], true,
            "Always uses the Microsoft software encoder. Use if the GPU encoder misbehaves.",
            EncoderBackend.MediaFoundation, BuiltInCodec.H264, AllowHardware: false, Quality: 85, BitsPerPixel: 0.15),
        new("mf-hevc", "HEVC – built-in (GPU encoder required)", "mov", [], true,
            "Smaller files than H.264 at the same quality. Needs a GPU with an HEVC encoder (or the HEVC Video Extensions).",
            EncoderBackend.MediaFoundation, BuiltInCodec.Hevc, AllowHardware: true, Quality: 85, BitsPerPixel: 0.10),
        new("png", "PNG lossless RGB – built-in (large, CPU heavy)", "mov", [], false,
            "Bit-exact lossless, every frame a keyframe. Files are large and it needs several CPU cores at 1080p60.",
            EncoderBackend.PngMov),

        // ── ffmpeg (optional) ──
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

    /// <summary>
    /// Target bitrate for the Media Foundation encoders (used directly by CBR/VBR-only hardware encoders and
    /// as the cap/average for quality mode): bits-per-pixel × pixels × fps, clamped to 4–200 Mbit/s.
    /// </summary>
    public long BitrateFor(int width, int height, double fps)
    {
        double bpp = BitsPerPixel > 0 ? BitsPerPixel : 0.15;
        return (long)Math.Clamp(bpp * width * height * fps, 4_000_000, 200_000_000);
    }
}
