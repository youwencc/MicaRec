namespace ScreenRecorder.Core.Models;

/// <summary>
/// 视频编码格式。H.264 兼容性最好（默认）；HEVC / AV1 体积更小，但只有较新的显卡
/// 才有对应硬件编码器，且部分播放器/剪辑软件需要额外解码器。
/// </summary>
public enum VideoCodec
{
    /// <summary>H.264 / AVC。所有硬件编码器和 CPU 软编都支持，兼容性最好。</summary>
    H264 = 0,

    /// <summary>H.265 / HEVC。同画质体积约比 H.264 小 30~50%，需要 GTX 900+/RX 400+/Skylake+ 。</summary>
    Hevc = 1,

    /// <summary>
    /// AV1。体积最小，但只有新显卡有硬件编码器（RTX 40/50、RX 7000+、Arc、12 代以上核显）。
    /// CPU 软编只有 libaom-av1，实时录屏跑不动，因此 AV1 不提供软编回退。
    /// </summary>
    Av1 = 2,
}

public static class VideoCodecExtensions
{
    /// <summary>界面显示名。</summary>
    public static string ToDisplayName(this VideoCodec codec) => codec switch
    {
        VideoCodec.Hevc => "HEVC / H.265",
        VideoCodec.Av1 => "AV1",
        _ => "H.264 / AVC"
    };

    /// <summary>状态栏用的短名。</summary>
    public static string ToShortName(this VideoCodec codec) => codec switch
    {
        VideoCodec.Hevc => "HEVC",
        VideoCodec.Av1 => "AV1",
        _ => "H.264"
    };

    /// <summary>该格式是否支持 CPU 软编回退（AV1 的 libaom-av1 太慢，实时录屏不可用）。</summary>
    public static bool SupportsSoftware(this VideoCodec codec) => codec != VideoCodec.Av1;

    /// <summary>MP4 里让 QuickTime / 系统播放器正确识别的 codec tag（MKV 不需要）。</summary>
    public static string? Mp4Tag(this VideoCodec codec) => codec switch
    {
        VideoCodec.Hevc => "hvc1",
        VideoCodec.Av1 => "av01",
        _ => null
    };
}
