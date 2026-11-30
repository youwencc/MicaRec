namespace ScreenRecorder.Core.Models;

/// <summary>三档质量：高质量 / 均衡（默认） / 小体积。</summary>
public enum QualityPreset
{
    High,
    Balanced,
    Compact
}

public static class QualityPresetExtensions
{
    /// <summary>
    /// 映射到各编码器的质量参数（NVENC -cq / QSV -global_quality / AMF -qp_i / x264 -crf）。
    /// 规律：数值每 +6，文件体积约减半；每 -6，体积约翻倍。
    /// </summary>
    public static int ToQValue(this QualityPreset quality) => quality switch
    {
        QualityPreset.High => 20,
        QualityPreset.Balanced => 23,
        QualityPreset.Compact => 26,
        _ => 23
    };

    public static string ToDisplayName(this QualityPreset quality) => quality switch
    {
        QualityPreset.High => Localization.Loc.T("quality.high"),
        QualityPreset.Balanced => Localization.Loc.T("quality.balanced"),
        QualityPreset.Compact => Localization.Loc.T("quality.compact"),
        _ => Localization.Loc.T("quality.balanced")
    };
}
