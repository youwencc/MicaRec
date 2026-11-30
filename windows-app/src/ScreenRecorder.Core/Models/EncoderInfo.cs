using ScreenRecorder.Core.Localization;

namespace ScreenRecorder.Core.Models;

/// <summary>单个编码器的检测结果（厂商 × 编码格式 × 参数档位）。</summary>
/// <param name="Type">编码器厂商/实现。</param>
/// <param name="Available">是否通过了“实际启动编码”的探测。</param>
/// <param name="Codec">编码格式。同一厂商的不同格式是各自独立探测的。</param>
/// <param name="Profile">
/// 实际编通的参数档位。完整档失败时会自动降档重试（例如 Pascal 及更早的 NVIDIA
/// 不支持 b_ref_mode、超宽分辨率下 QSV 会拒绝 high profile）。
/// </param>
/// <param name="Detail">失败原因或备注。</param>
public sealed record EncoderInfo(
    EncoderType Type,
    bool Available,
    VideoCodec Codec = VideoCodec.H264,
    EncoderProfile Profile = EncoderProfile.Full,
    string? Detail = null)
{
    public bool IsHardware => Type != EncoderType.Software;

    /// <summary>是否用了降级参数（非完整档）。</summary>
    public bool CompatibilityMode => Profile != EncoderProfile.Full;

    /// <summary>比当前档更低的所有档位（供录制启动时逐级兜底）。</summary>
    public IEnumerable<EncoderProfile> LowerProfiles()
    {
        if (Profile < EncoderProfile.Compat) yield return EncoderProfile.Compat;
        if (Profile < EncoderProfile.Minimal) yield return EncoderProfile.Minimal;
    }

    /// <summary>本记录对应的 ffmpeg 编码器名（如 hevc_nvenc、av1_qsv、libx265）。</summary>
    public string FfmpegName => (Type, Codec) switch
    {
        (EncoderType.NVENC, VideoCodec.H264) => "h264_nvenc",
        (EncoderType.NVENC, VideoCodec.Hevc) => "hevc_nvenc",
        (EncoderType.NVENC, VideoCodec.Av1) => "av1_nvenc",

        (EncoderType.QSV, VideoCodec.H264) => "h264_qsv",
        (EncoderType.QSV, VideoCodec.Hevc) => "hevc_qsv",
        (EncoderType.QSV, VideoCodec.Av1) => "av1_qsv",

        (EncoderType.AMF, VideoCodec.H264) => "h264_amf",
        (EncoderType.AMF, VideoCodec.Hevc) => "hevc_amf",
        (EncoderType.AMF, VideoCodec.Av1) => "av1_amf",

        (EncoderType.Software, VideoCodec.Hevc) => "libx265",
        // AV1 没有可用的软编（libaom-av1 实时录屏跑不动），落到 H.264 软编。
        _ => "libx264"
    };

    /// <summary>厂商名，界面与日志用（不含编码格式）。</summary>
    public string DisplayName => Type switch
    {
        EncoderType.NVENC => "NVIDIA NVENC",
        EncoderType.QSV => "Intel QSV",
        EncoderType.AMF => "AMD AMF",
        _ => Loc.T("enc.soft")
    };

    /// <summary>"NVENC / HEVC" 这种短标签，日志用。</summary>
    public string Label => $"{ShortName}/{Codec.ToDisplayName()}";

    public string ShortName => Type switch
    {
        EncoderType.NVENC => "NVENC",
        EncoderType.QSV => "QSV",
        EncoderType.AMF => "AMF",
        _ => Codec == VideoCodec.Hevc ? "x265" : "x264"
    };

    /// <summary>最后兜底：CPU 软编（H.264）。</summary>
    public static EncoderInfo SoftwareFallback { get; } = new(EncoderType.Software, true);

    /// <summary>指定编码格式的 CPU 软编兜底。AV1 无软编，会退化成 H.264。</summary>
    public static EncoderInfo SoftwareFor(VideoCodec codec) =>
        codec.SupportsSoftware() ? new EncoderInfo(EncoderType.Software, true, codec) : SoftwareFallback;
}

/// <summary>启动时检测的汇总结果。</summary>
public sealed class EncoderDetectionResult
{
    private static readonly EncoderType[] Priority =
        { EncoderType.NVENC, EncoderType.QSV, EncoderType.AMF, EncoderType.Software };

    public EncoderDetectionResult(IReadOnlyList<EncoderInfo> encoders, bool ffmpegFound = true)
    {
        Encoders = encoders;
        FfmpegFound = ffmpegFound;
        Best = Pick(Priority, VideoCodec.H264);
    }

    /// <summary>按厂商优先级挑出指定编码格式的可用项，都没有时退回 H.264 软编。</summary>
    private EncoderInfo Pick(IEnumerable<EncoderType> priority, VideoCodec codec)
    {
        var hit = priority
            .Select(t => Encoders.FirstOrDefault(e => e.Type == t && e.Codec == codec && e.Available))
            .FirstOrDefault(e => e is not null);
        if (hit is not null) return hit;

        // 该格式一台机器都编不了：退回 H.264（软编也在优先级里，兜底一定存在）
        if (codec != VideoCodec.H264) return Pick(priority, VideoCodec.H264);

        return Encoders.FirstOrDefault(e => e.Type == EncoderType.Software)
               ?? EncoderInfo.SoftwareFallback;
    }

    public IReadOnlyList<EncoderInfo> Encoders { get; }
    public bool FfmpegFound { get; }

    /// <summary>按“独显优先、核显兜底、软编保底”选出的最优编码器（H.264）。</summary>
    public EncoderInfo Best { get; }

    /// <summary>支持指定编码格式的可用硬件编码器。</summary>
    public IReadOnlyList<EncoderInfo> HardwareFor(VideoCodec codec) =>
        Encoders.Where(e => e.Available && e.IsHardware && e.Codec == codec).ToList();

    /// <summary>H.264 的可用硬件编码器（兼容旧调用）。</summary>
    public IReadOnlyList<EncoderInfo> AvailableHardware => HardwareFor(VideoCodec.H264);

    /// <summary>同时存在两个及以上硬件编码器（如 NVIDIA 独显 + Intel 核显）。</summary>
    public bool IsMultiGpu => AvailableHardware.Count >= 2;

    public bool HasHardware => AvailableHardware.Count > 0;

    /// <summary>指定编码格式是否真的可用（含软编）。</summary>
    public bool Supports(VideoCodec codec)
    {
        if (!codec.SupportsSoftware())
            return Encoders.Any(e => e is { Available: true, IsHardware: true } && e.Codec == codec);

        return Encoders.Any(e => e.Available && e.Codec == codec);
    }

    /// <summary>用户偏好 + 编码格式 → 实际编码器；不可用则回退到自动选择。</summary>
    public EncoderInfo Resolve(EncoderPreference preference, VideoCodec codec = VideoCodec.H264)
    {
        if (preference != EncoderPreference.Auto)
        {
            var wanted = Enum.Parse<EncoderType>(preference.ToString());
            var hit = Encoders.FirstOrDefault(e => e.Type == wanted && e.Codec == codec && e.Available);
            if (hit is not null) return hit;
        }
        return Pick(Priority, codec);
    }
}
