namespace ScreenRecorder.Core.Zoom;

/// <summary>
/// 把点击事件时间线编译成连续的缩放区段序列（纯逻辑，无 IO，可单测）。
///
/// 决策规则：
///  - 全景态点击 → 0.4s 平滑放大到点击处（中心钳制保证缩放窗口不出画）；
///  - 放大态点击在当前缩放窗口外 → 镜头横摇切换（倍率保持，中心平移），回缩计时刷新；
///  - 放大态点击在窗口内 → 忽略（防连点抖动），仅刷新回缩计时；
///  - 放大态超过回缩延迟无事件 → 平滑缩回全景；
///  - 片尾强制回到全景，避免定格在放大态；
///  - 50ms 内的密集点击直接丢弃（双击去抖）。
/// </summary>
public static class ZoomTimelineBuilder
{
    /// <summary>放大区段上限（防止极端连点生成巨型滤镜图）：超出后剩余事件忽略，当前状态保持到片尾。</summary>
    public const int MaxZoomSegments = 64;

    /// <summary>同一时间轴上相邻两次生效点击的最小间隔（双击去抖）。</summary>
    public const double MinClickIntervalSec = 0.05;

    /// <summary>smoothstep 缓动：与 <see cref="ZoomFilterGraphBuilder"/> 内嵌进 ffmpeg 表达式的曲线严格一致。</summary>
    internal static double Ease(double u)
    {
        u = Math.Clamp(u, 0, 1);
        return u * u * (3 - 2 * u);
    }

    public static IReadOnlyList<ZoomSegment> Build(
        IReadOnlyList<ZoomEvent> events, int videoWidth, int videoHeight,
        double durationSec, ZoomParams p)
    {
        var half = Math.Max(1.0, Math.Min(videoWidth, videoHeight) * p.WindowRatio / 2);
        var screenCenter = new ZoomPoint(videoWidth / 2.0, videoHeight / 2.0);
        if (durationSec <= 0) durationSec = events.Count > 0 ? events[^1].TimeSec + 1 : 1;

        // 当前段状态：段内从 (zoomFrom,centerFrom) 平滑过渡到 (zoomTo,centerTo)，过渡长 animDur；
        // animDur == 0 表示恒定段（初始全景段）。段起点后的任意时刻实际状态由 Eval 推进得出。
        var segs = new List<ZoomSegment>();
        double cursor = 0, zoomFrom = 1, zoomTo = 1, animDur = 0;
        ZoomPoint centerFrom = screenCenter, centerTo = screenCenter;
        bool zoomed = false;                 // 当前目标态是否为放大
        double holdDeadline = double.MaxValue;
        double lastAccepted = double.MinValue;

        (double z, ZoomPoint c) Eval(double t)
        {
            if (animDur <= 0 || t >= cursor + animDur) return (zoomTo, centerTo);
            var e = Ease((t - cursor) / animDur);
            return (zoomFrom + (zoomTo - zoomFrom) * e,
                    new ZoomPoint(centerFrom.X + (centerTo.X - centerFrom.X) * e,
                                  centerFrom.Y + (centerTo.Y - centerFrom.Y) * e));
        }

        // 闭合当前段（终点状态 = 推进到 end 的实际值），并把 cursor 移到 end 开新段。
        // 零长段（end == cursor，点击落在同一时刻）不产出，避免空 trim 分支。
        void CloseSeg(double end)
        {
            var (z, c) = Eval(end);
            if (end > cursor + 1e-6)
                segs.Add(new ZoomSegment(cursor, end, zoomFrom, z, centerFrom, c));
            cursor = Math.Max(cursor, end);
            zoomFrom = z;
            centerFrom = c;
        }

        void OpenSeg(double t, double targetZoom, ZoomPoint targetCenter, double dur)
        {
            CloseSeg(t);
            zoomTo = targetZoom;
            centerTo = targetCenter;
            animDur = Math.Max(dur, 1e-3);
        }

        ZoomPoint Clamp(ZoomPoint c) => new(
            Math.Clamp(c.X, half, Math.Max(half, videoWidth - half)),
            Math.Clamp(c.Y, half, Math.Max(half, videoHeight - half)));

        foreach (var e in events)
        {
            if (e.TimeSec >= durationSec || segs.Count >= MaxZoomSegments) break;
            if (e.TimeSec - lastAccepted < MinClickIntervalSec) continue; // 双击去抖
            lastAccepted = e.TimeSec;

            // 回缩截止先于本次点击：插入缩回，再按全景态处理本次点击
            if (zoomed && e.TimeSec > holdDeadline)
            {
                var t0 = holdDeadline;
                var outDur = Math.Min(p.TransitionSec, Math.Max(durationSec - t0, 1e-3));
                OpenSeg(t0, 1.0, screenCenter, outDur);
                zoomed = false;
                holdDeadline = double.MaxValue;
            }

            var (_, cNow) = Eval(e.TimeSec);
            if (!zoomed)
            {
                OpenSeg(e.TimeSec, p.Factor, Clamp(new ZoomPoint(e.X, e.Y)), p.TransitionSec);
                zoomed = true;
                holdDeadline = e.TimeSec + p.ReturnDelaySec;
            }
            else
            {
                var dx = e.X - cNow.X;
                var dy = e.Y - cNow.Y;
                if (dx * dx + dy * dy <= half * half)
                {
                    holdDeadline = e.TimeSec + p.ReturnDelaySec; // 窗口内连点：仅刷新回缩计时
                }
                else
                {
                    // 窗口外：横摇切换，倍率从当前实际值续接（过渡中被打断也不跳变）
                    OpenSeg(e.TimeSec, p.Factor, Clamp(new ZoomPoint(e.X, e.Y)), p.TransitionSec);
                    holdDeadline = e.TimeSec + p.ReturnDelaySec;
                }
            }
        }

        // 最后一个事件之后的回缩截止：无后续事件时也要按时回缩（不能拖到片尾）。
        // 其后不再有事件，回缩过渡段可立即闭合，与后续全景段保持结构分立。
        if (zoomed && holdDeadline < durationSec)
        {
            var outDur = Math.Min(p.TransitionSec, Math.Max(durationSec - holdDeadline, 1e-3));
            OpenSeg(holdDeadline, 1.0, screenCenter, outDur);
            CloseSeg(holdDeadline + outDur);
            zoomed = false;
        }

        // 片尾：放大态强制回缩（剩余不足一个过渡时长时压缩过渡），再闭合末段到 duration
        if (zoomed && durationSec > cursor)
        {
            var t0 = Math.Max(cursor, durationSec - p.TransitionSec);
            OpenSeg(t0, 1.0, screenCenter, Math.Max(durationSec - t0, 1e-3));
        }
        CloseSeg(Math.Max(durationSec, cursor));

        return segs;
    }
}
