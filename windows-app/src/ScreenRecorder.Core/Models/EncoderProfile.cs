namespace ScreenRecorder.Core.Models;

/// <summary>
/// 编码参数档位。同一编码器在不同年代硬件上能接受的参数差别很大，
/// 探测时从高到低依次尝试，取第一个真正编通了的档位。
/// </summary>
public enum EncoderProfile
{
    /// <summary>完整参数：较新硬件 + 较新驱动才支持（NVENC AQ/lookahead/B 帧参考、QSV low_power）。</summary>
    Full = 0,

    /// <summary>兼容参数：去掉新硬件特性，保留大部分画质选项（Pascal / Maxwell 2、Haswell 核显、Polaris）。</summary>
    Compat = 1,

    /// <summary>
    /// 极简参数：只保留硬件编码必需项。给 Kepler、老 GCN/APU、Ivy Bridge 核显，
    /// 以及超宽/4K 下 profile 被编码器拒绝的场景兜底。
    /// </summary>
    Minimal = 2,
}
