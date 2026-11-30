using ScreenRecorder.Core.Zoom;
using Xunit;

namespace ScreenRecorder.Tests;

public class ZoomTimelineBuilderTests
{
    // 1920x1080、默认参数（2.0x / 0.4s 过渡 / 3s 回缩 / 窗口占短边 60%）：
    // 缩放窗口边长 = 1080*0.6 = 648，中心钳制范围 x∈[324,1596]、y∈[324,756]
    private static readonly ZoomParams P = ZoomParams.Default;
    private const int W = 1920, H = 1080;

    private static IReadOnlyList<ZoomSegment> Build(
        ZoomEvent[] events, double duration = 10) =>
        ZoomTimelineBuilder.Build(events, W, H, duration, P);

    private static void AssertContiguous(IReadOnlyList<ZoomSegment> segs, double duration)
    {
        Assert.NotEmpty(segs);
        Assert.Equal(0, segs[0].StartSec, 6);
        for (var i = 1; i < segs.Count; i++)
            Assert.Equal(segs[i - 1].EndSec, segs[i].StartSec, 6); // 区段首尾相接，无重叠无缝隙
        Assert.Equal(duration, segs[^1].EndSec, 6);
        foreach (var s in segs) Assert.True(s.EndSec > s.StartSec, "不允许零长段");
    }

    [Fact]
    public void NoEvents_ReturnsSinglePanSegment()
    {
        var segs = Build(Array.Empty<ZoomEvent>());
        Assert.Single(segs);
        Assert.False(segs[0].IsZoomed);
        AssertContiguous(segs, 10);
    }

    [Fact]
    public void SingleClick_ProducesZoomInHoldZoomOutWithFixedBoundaries()
    {
        var segs = Build(new[] { new ZoomEvent(1, 960, 540) });

        AssertContiguous(segs, 10);
        // ZoomIn 与 Hold 合并为一段（段内 ease 表达式在过渡时长后饱和，渲染等价）：
        // Pan[0,1] → 放大[1,4]（1→2，终点=回缩截止）→ 回缩[4,4.4]（2→1）→ Pan[4.4,10]
        Assert.Equal(4, segs.Count);
        Assert.False(segs[0].IsZoomed);

        var zoomed = segs[1];
        Assert.Equal(1, zoomed.StartSec, 6);
        Assert.Equal(1, zoomed.ZoomStart, 6);
        Assert.Equal(P.Factor, zoomed.ZoomEnd, 6);
        Assert.Equal(1 + P.ReturnDelaySec, zoomed.EndSec, 6); // 回缩截止 = 点击 + 3s

        var zoomOut = segs[2];
        Assert.Equal(1 + P.ReturnDelaySec, zoomOut.StartSec, 6);
        Assert.Equal(P.Factor, zoomOut.ZoomStart, 6);
        Assert.Equal(1, zoomOut.ZoomEnd, 6);
        Assert.Equal(P.TransitionSec, zoomOut.EndSec - zoomOut.StartSec, 6);

        Assert.False(segs[3].IsZoomed);
        Assert.All(segs.Skip(1), s => Assert.Equal(960, s.CenterStart.X, 6));
    }

    [Fact]
    public void ClickOutsideWindow_PansWithoutZoomOut()
    {
        // B(1600,200) 距 A(960,540) 远超窗口半径，且 B 早于回缩截止（t=2 < 4）：横摇切换
        var segs = Build(new[] { new ZoomEvent(1, 960, 540), new ZoomEvent(2, 1600, 200) });

        AssertContiguous(segs, 10);
        // Pan[0,1] → 放大[1,2] → 横摇+Hold[2,5]（终点=回缩截止）→ 回缩[5,5.4] → Pan[5.4,10]
        Assert.Equal(5, segs.Count);
        // 横摇段：倍率保持 2（区别于中心同样在变动的回缩段），中心从 A 到 B（B 越界被钳制到 (1596, 324)）
        var pan = segs.Single(s => s.CenterStart != s.CenterEnd && s.ZoomStart > 1.5 && s.ZoomEnd > 1.5);
        Assert.Equal(P.Factor, pan.ZoomStart, 6);
        Assert.Equal(P.Factor, pan.ZoomEnd, 6);
        Assert.Equal(2, pan.StartSec, 6);
        Assert.Equal(1596, pan.CenterEnd.X, 6);
        Assert.Equal(324, pan.CenterEnd.Y, 6);
        // B 之后重新计时 3s 才回缩
        Assert.Equal(2 + P.ReturnDelaySec, pan.EndSec, 6);
        Assert.Equal(1, segs[^1].ZoomEnd, 6);
    }

    [Fact]
    public void ClickInsideWindow_OnlyExtendsHold()
    {
        // B(1000,600) 距 A(960,540)：√(40²+60²) ≈ 72 < 324（窗口内）→ 忽略，仅刷新回缩计时
        var segs = Build(new[] { new ZoomEvent(1, 960, 540), new ZoomEvent(2, 1000, 600) });

        AssertContiguous(segs, 10);
        Assert.Equal(4, segs.Count); // 与单击相同：无横摇段
        Assert.Equal(2 + P.ReturnDelaySec, segs[1].EndSec, 6); // 放大段延长到 B + 3s
    }

    [Fact]
    public void InterruptedTransition_ContinuesFromPartialZoom()
    {
        // 过渡进行到 25%（1.1/0.4）被打断：段端点按 smoothstep 部分值续接，不跳变
        var segs = Build(new[] { new ZoomEvent(1, 960, 540), new ZoomEvent(1.1, 1600, 200) });

        AssertContiguous(segs, 10);
        var partial = 1 + (P.Factor - 1) * ZoomTimelineBuilder.Ease(0.1 / P.TransitionSec);
        Assert.Equal(partial, segs[1].ZoomEnd, 6);        // 被截断的 ZoomIn 终点 = 当前实际倍率
        Assert.Equal(segs[1].ZoomEnd, segs[2].ZoomStart, 6); // 横摇段无跳变续接
        Assert.Equal(P.Factor, segs[2].ZoomEnd, 6);
    }

    [Fact]
    public void EndOfVideo_ForcesReturnToPan()
    {
        // 点击后回缩截止(11s)晚于视频结束(10s)：片尾强制回缩，末段为回缩段且终点为全景
        var segs = Build(new[] { new ZoomEvent(8, 960, 540) });

        AssertContiguous(segs, 10);
        var zoomOut = segs[^1];
        Assert.Equal(10 - P.TransitionSec, zoomOut.StartSec, 6); // 回缩从片尾-0.4s 开始
        Assert.Equal(P.Factor, zoomOut.ZoomStart, 6);
        Assert.Equal(1, zoomOut.ZoomEnd, 6);
    }

    [Fact]
    public void ClickNearEnd_LeavesNoResidualZoom()
    {
        // 点击(9.9s)后视频 0.1s 就结束：来不及展示放大，结尾倍率必须回到 1
        var segs = Build(new[] { new ZoomEvent(9.9, 960, 540) });
        AssertContiguous(segs, 10);
        Assert.All(segs, s => Assert.True(s.ZoomEnd <= P.Factor + 1e-6));
        Assert.Equal(1, segs[^1].ZoomEnd, 6);
    }

    [Fact]
    public void CenterIsClampedInsideFrame()
    {
        // 点击画面左上角：缩放窗口（边长 = 1080×60% = 648，半径 324）被钳制在画面内
        var segs = Build(new[] { new ZoomEvent(1, 0, 0) });
        var zoomIn = segs[1];
        var half = H * P.WindowRatio / 2;
        Assert.Equal(half, zoomIn.CenterEnd.X, 6);
        Assert.Equal(half, zoomIn.CenterEnd.Y, 6);
    }

    [Fact]
    public void DoubleClickWithinDebounceWindow_IsIgnored()
    {
        // 间隔 30ms 的双击去抖：行为与单击一致
        var segs = Build(new[] { new ZoomEvent(1, 960, 540), new ZoomEvent(1.03, 1600, 200) });
        AssertContiguous(segs, 10);
        Assert.Equal(4, segs.Count);
        Assert.Equal(1 + P.ReturnDelaySec, segs[1].EndSec, 6);
    }

    [Fact]
    public void ExcessiveClicks_AreBoundedBySegmentLimit()
    {
        // 极端连点：64 个窗口外交替点击，区段数有硬上限，不会生成巨型滤镜图
        var events = Enumerable.Range(0, 200)
            .Select(i => new ZoomEvent(1 + i * 0.2, i % 2 == 0 ? 200 : 1600, 540))
            .ToArray();
        var segs = Build(events);
        Assert.True(segs.Count < 2 * ZoomTimelineBuilder.MaxZoomSegments + 4,
            $"区段数过多: {segs.Count}");
        AssertContiguous(segs, 10);
    }
}
