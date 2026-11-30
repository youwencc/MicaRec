namespace ScreenRecorder.Core.Zoom;

/// <summary>录制期间捕获的一次鼠标点击（已换算为视频局部物理像素坐标）。</summary>
public sealed record ZoomEvent(double TimeSec, int X, int Y);

/// <summary>缩放中心点（视频局部物理像素坐标）。</summary>
public sealed record ZoomPoint(double X, double Y);

/// <summary>
/// 时间轴上的一个连续区段 [StartSec, EndSec)：段内 zoom 从 ZoomStart 经 smoothstep 平滑过渡到
/// ZoomEnd，中心从 CenterStart 平滑过渡到 CenterEnd；倍率 1 = 全景。区段首尾相接覆盖整段视频，
/// 渲染端对每段生成一个 trim(+zoompan) 分支后 concat。
/// </summary>
public sealed record ZoomSegment(
    double StartSec, double EndSec,
    double ZoomStart, double ZoomEnd,
    ZoomPoint CenterStart, ZoomPoint CenterEnd)
{
    /// <summary>该段是否涉及放大（zoom 偏离 1）。恒为 1 的段按普通全景段直通，不走 zoompan。</summary>
    public bool IsZoomed => ZoomStart > 1.001 || ZoomEnd > 1.001;
}

/// <summary>自动缩放的行为参数（P1 为固定默认值，P2 起由设置界面提供）。</summary>
public sealed record ZoomParams(double Factor, double TransitionSec, double ReturnDelaySec, double WindowRatio)
{
    /// <summary>P1 固定参数：2.0 倍 · 0.4s 过渡 · 3s 无操作回缩 · 缩放窗口占短边 60%。</summary>
    public static readonly ZoomParams Default = new(2.0, 0.4, 3.0, 0.6);
}
