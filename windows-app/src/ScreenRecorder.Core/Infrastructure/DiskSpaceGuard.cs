using ScreenRecorder.Core.Models;

namespace ScreenRecorder.Core.Infrastructure;

/// <summary>
/// 录制磁盘空间的粗估与判定。
///
/// 为什么需要它：录制中写满盘时 ffmpeg 会自行退出，mp4/mov 还没 finalize，
/// 用户看到的是“录制意外中断”，文件甚至打不开。开录前拦一次、录制中盯一次水面，
/// 比事后解释便宜得多。
///
/// 估算只看格式 / 画质 / 帧率，故意取偏保守的整数码率，只用于拦“明显装不下”，
/// 不追求精确——宁可偶尔放过边缘情况，也不要误伤正常录制。
/// </summary>
public static class DiskSpaceGuard
{
    /// <summary>录制中低水位：低于此值主动优雅停止（保住已录内容）。</summary>
    public const long LowWaterBytes = 300L * 1024 * 1024;

    /// <summary>开录前至少要求 3 分钟余量，且绝对值不低于 600MB。</summary>
    public const long MinReserveBytes = 600L * 1024 * 1024;

    /// <summary>预检时按多少分钟录像折算余量需求。</summary>
    public const int ReserveMinutes = 3;

    /// <summary>按格式 / 画质 / 帧率粗估每分钟体积（字节）。</summary>
    public static long EstimateBytesPerMinute(ContainerFormat format, QualityPreset quality, int fps)
    {
        // 1080p30 实测参考：高质量硬编 ≈ 10–16 Mbps，均衡 ≈ 6–10，小体积 ≈ 3–5，GIF 更小
        var mbps = format == ContainerFormat.Gif
            ? 2.0
            : quality switch
            {
                QualityPreset.High => 16.0,
                QualityPreset.Compact => 5.0,
                _ => 9.0
            };

        // 高帧率体积近似线性上涨，60 帧以上按 1.8 倍算（不是严格 2 倍：高帧率下每帧信息更少）
        if (fps >= 60) mbps *= 1.8;

        return (long)(mbps * 1024 * 1024 / 8 * 60);
    }

    /// <summary>预检需要的最小剩余空间：3 分钟录像，且不低于 600MB。</summary>
    public static long RequiredBytes(ContainerFormat format, QualityPreset quality, int fps) =>
        Math.Max(MinReserveBytes, EstimateBytesPerMinute(format, quality, fps) * ReserveMinutes);

    /// <summary>剩余空间是否够开录；不足时 <paramref name="required"/> 给出需要的字节数。</summary>
    public static bool HasRoom(long availableBytes, ContainerFormat format, QualityPreset quality, int fps,
        out long required)
    {
        required = RequiredBytes(format, quality, fps);
        return availableBytes >= required;
    }

    /// <summary>录制中是否已到低水位。</summary>
    public static bool IsLow(long availableBytes) => availableBytes <= LowWaterBytes;
}
