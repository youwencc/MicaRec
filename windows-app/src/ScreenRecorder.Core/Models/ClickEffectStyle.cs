namespace ScreenRecorder.Core.Models;

/// <summary>鼠标点击特效样式（覆盖层与设置窗口实时预览共用）。</summary>
public enum ClickEffectStyle
{
    /// <summary>涟漪：中心圆点 + 主扩散环 + 延迟次环，经典水波层次。</summary>
    Ripple,

    /// <summary>光斑：填充圆如墨晕般柔和放大消散。</summary>
    Glow,

    /// <summary>声呐：三重波纹依次向外扩散。</summary>
    Sonar,

    /// <summary>十字准星：四条短臂从中心向外展开，精确指示落点。</summary>
    Cross,

    /// <summary>迸发：粒子从中心向八方飞散。</summary>
    Burst
}
