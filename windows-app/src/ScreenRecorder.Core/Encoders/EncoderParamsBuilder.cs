using ScreenRecorder.Core.Models;

namespace ScreenRecorder.Core.Encoders;

/// <summary>
/// 编码参数工厂。以 1080p@30fps 桌面录制为基准，“画质/性能平衡点”预设。
/// 修改此处时请同步 src/lib/encoders.ts（Web 控制台使用同一套规则）。
/// </summary>
/// <remarks>
/// 两个正交维度：
///   厂商（NVENC / QSV / AMF / 软编）× 编码格式（H.264 / HEVC / AV1）
/// 参数档位对应三代硬件，探测时从 <see cref="EncoderProfile.Full"/> 往下降：
///   Full    — Turing+/RDNA+/Gen9+ 核显，带 AQ / lookahead / B 帧参考等新特性
///   Compat  — Pascal、Maxwell 2、Haswell/Broadwell 核显、Polaris：去掉新特性，保留画质选项
///   Minimal — Kepler、老 GCN/APU、老核显：只保留必需项；也是高分辨率下 profile 被拒时的兜底
///
/// 已用 `ffmpeg -h encoder=&lt;name&gt;` 逐项核对，注意以下几处与直觉不同：
///   · hevc_nvenc 的 profile 只有 main / main10 / rext，**没有 high**
///   · av1_nvenc **没有 -profile 选项**，给它会直接报 Unrecognized option
///   · av1_nvenc 的 -cq 上限是 63（H.264 / HEVC 是 51）
///   · libx265 没有 zerolatency 这个 tune（那是 x264 的）
/// </remarks>
public static class EncoderParamsBuilder
{
    /// <param name="codec">编码格式。AV1 没有可用软编，传 Software+Av1 会得到 H.264 软编参数。</param>
    /// <param name="profile">参数档位，见类说明。</param>
    public static string Build(
        EncoderType type, VideoCodec codec, QualityPreset quality, int fps,
        EncoderProfile profile = EncoderProfile.Full)
    {
        var q = quality.ToQValue();
        var gop = $"-g {fps * 2}";

        return (type, codec) switch
        {
            (EncoderType.NVENC, VideoCodec.H264) => Nvenc("h264_nvenc", q, gop, profile, high10: false, allowProfile: true),
            (EncoderType.NVENC, VideoCodec.Hevc) => Nvenc("hevc_nvenc", q, gop, profile, high10: false, allowProfile: true),
            (EncoderType.NVENC, VideoCodec.Av1) => Nvenc("av1_nvenc", q, gop, profile, high10: false, allowProfile: false),

            (EncoderType.QSV, VideoCodec.H264) => Qsv("h264_qsv", q, gop, profile, "high"),
            (EncoderType.QSV, VideoCodec.Hevc) => Qsv("hevc_qsv", q, gop, profile, "main"),
            (EncoderType.QSV, VideoCodec.Av1) => Qsv("av1_qsv", q, gop, profile, null),

            (EncoderType.AMF, VideoCodec.H264) => Amf("h264_amf", q, gop, profile, "high"),
            (EncoderType.AMF, VideoCodec.Hevc) => Amf("hevc_amf", q, gop, profile, "main"),
            (EncoderType.AMF, VideoCodec.Av1) => Amf("av1_amf", q, gop, profile, null),

            // AV1 的 CPU 软编只有 libaom-av1，实时录屏跑不动，这里退化成 H.264 软编。
            (EncoderType.Software, VideoCodec.Hevc) =>
                $"-c:v libx265 -preset veryfast -crf {q} -profile:v main {gop}",
            _ =>
                $"-c:v libx264 -preset veryfast -crf {q} -profile:v high -tune zerolatency {gop}"
        };
    }

    // -b:v 0 是关键：不加会被施加默认码率上限，导致画面模糊。
    // AQ 类选项自 FFmpeg 7.1+ 起统一为连字符（-spatial-aq / -temporal-aq）；
    // 旧的下划线写法在 FFmpeg 9 上会被判为 "Unrecognized option"，
    // 导致 h264_nvenc 在任何机器上（哪怕有 NVIDIA 独显）都直接失败并回退 CPU 软编。
    private static string Nvenc(string name, int q, string gop, EncoderProfile profile,
        bool high10, bool allowProfile)
    {
        // HEVC / AV1 的 profile 体系与 H.264 不同：hevc 没有 high，av1 根本没有该选项
        var prof = !allowProfile ? "" : $"-profile:v {(high10 ? "main10" : name.StartsWith("h264", StringComparison.Ordinal) ? "high" : "main")} ";

        return profile switch
        {
            // 完整档：Turing 及以后（RTX 20/30/40/50）
            EncoderProfile.Full =>
                $"-c:v {name} -preset p5 -tune hq -rc vbr {prof}" +
                $"-cq {q} -b:v 0 " +
                $"-spatial-aq 1 -temporal-aq 1 -rc-lookahead 16 -bf 3 -b_ref_mode middle {gop}",

            // 兼容档：Pascal / Maxwell 2（GTX 900/10 系）不支持 B 帧参考与 AQ + lookahead
            EncoderProfile.Compat =>
                $"-c:v {name} -preset p5 -tune hq -rc vbr {prof}" +
                $"-cq {q} -b:v 0 -bf 2 {gop}",

            // 极简档：Kepler 连 B 帧都没有；preset 降到 p4（单遍）以免老 NVENC 初始化失败
            _ => $"-c:v {name} -preset p4 -rc vbr -cq {q} -b:v 0 {gop}"
        };
    }

    // QSV 用 medium 而非 slower：slower+look_ahead 在核显上 CPU/GPU 占用明显偏高，
    // 画质差距对录屏场景可忽略（全局质量由 global_quality 锁定）。
    // low_power=1 走 VDENC 低功耗编码引擎；Gen9（Skylake）以前的核显不支持，由 Compat 档去掉。
    private static string Qsv(string name, int q, string gop, EncoderProfile profile, string? prof)
    {
        var p = prof is null ? "" : $"-profile:v {prof} ";

        return profile switch
        {
            EncoderProfile.Full => $"-c:v {name} -preset medium -low_power 1 {p}-global_quality {q} {gop}",
            EncoderProfile.Compat => $"-c:v {name} -preset medium {p}-global_quality {q} {gop}",
            // 超宽/老核显下 profile 可能被运行时拒收，最低档干脆不指定
            _ => $"-c:v {name} -preset medium -global_quality {q} {gop}"
        };
    }

    // 老 GCN / APU 上 -quality 与 -profile 都可能触发 Init 失败，
    // 降档顺序为 完整(quality+profile) → 兼容(usage, 无 profile) → 极简(只有 rc cqp)。
    private static string Amf(string name, int q, string gop, EncoderProfile profile, string? prof)
    {
        var p = prof is null ? "" : $"-profile:v {prof} ";

        return profile switch
        {
            EncoderProfile.Full => $"-c:v {name} -quality quality -rc cqp {p}-qp_i {q} -qp_p {q + 2} {gop}",
            EncoderProfile.Compat => $"-c:v {name} -usage transcoding -rc cqp -qp_i {q} -qp_p {q + 2} {gop}",
            _ => $"-c:v {name} -rc cqp -qp_i {q} -qp_p {q + 2} {gop}"
        };
    }

    /// <summary>与 <see cref="Build"/> 相同，但返回已拆分的参数数组（供 ProcessStartInfo.ArgumentList 使用）。</summary>
    public static string[] BuildArgs(
        EncoderType type, VideoCodec codec, QualityPreset quality, int fps,
        EncoderProfile profile = EncoderProfile.Full) =>
        Build(type, codec, quality, fps, profile)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
