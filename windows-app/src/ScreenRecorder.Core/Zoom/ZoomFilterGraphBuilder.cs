using System.Globalization;
using System.Text;

namespace ScreenRecorder.Core.Zoom;

/// <summary>
/// 把缩放时间线编译成单遍 ffmpeg filter_complex：split → trim → (上采样 + zoompan) → concat。
///
/// zoompan 抗抖动：zoompan 对 x/y/zoom 做整数化，慢速变焦会抖；先把画面整数倍上采样
/// （分辨率越高倍率越低，控制 CPU 开销），zoompan 内再缩回原尺寸，抖动幅度同步缩小。
///
/// 过渡曲线：段内时间 tt = on/fps（on 为输出帧号，d=1 时逐帧递增），u = clip(tt/L, 0, 1)，
/// e = u·u·(3−2·u)（smoothstep，与 <see cref="ZoomTimelineBuilder.Ease"/> 严格一致）。
/// 表达式用 st(0,…)/ld(0) 把 clip 只算一次，控制多区段时 filter_complex 的长度。
/// </summary>
public static class ZoomFilterGraphBuilder
{
    /// <summary>zoompan 前的上采样倍率：≤1440p 用 4 倍，更高分辨率用 2 倍（4 倍的滤镜开销过大）。</summary>
    public static int UpscaleFactor(int videoHeight) => videoHeight <= 1440 ? 4 : 2;

    /// <summary>
    /// 构建滤镜图；无放大区段时返回 null（调用方跳过渲染，直用原片）。
    /// 末段省略 trim 的 end：录制计时与视频 PTS 存在帧级误差，直通到片尾可保证不丢尾帧。
    /// </summary>
    public static string? BuildFilterGraph(
        IReadOnlyList<ZoomSegment> segments, int width, int height, int fps)
    {
        if (segments.Count == 0 || segments.All(s => !s.IsZoomed)) return null;

        // 编码器要求偶数尺寸；奇数时缩进 1px（zoompan 缩放采样吸收，肉眼不可辨）
        width &= ~1;
        height &= ~1;

        var sb = new StringBuilder();
        sb.Append("[0:v]split=").Append(segments.Count);
        for (var i = 0; i < segments.Count; i++) sb.Append("[s").Append(i).Append(']');
        sb.Append(';');

        var labels = new string[segments.Count];
        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            sb.Append("[s").Append(i).Append("]trim=start=").Append(Fmt(seg.StartSec));
            if (i < segments.Count - 1) sb.Append(":end=").Append(Fmt(seg.EndSec));
            sb.Append(",setpts=PTS-STARTPTS");

            if (seg.IsZoomed)
            {
                var up = UpscaleFactor(height);
                // 中心点换算成 0..1 归一化坐标再进表达式（表达式侧乘 iw/ih 还原为像素）
                var nx0 = seg.CenterStart.X / (double)width;
                var nx1 = seg.CenterEnd.X / (double)width;
                var ny0 = seg.CenterStart.Y / (double)height;
                var ny1 = seg.CenterEnd.Y / (double)height;
                sb.Append(",scale=iw*").Append(up).Append(":ih*").Append(up)
                  .Append(",zoompan=z='").Append(ZoomExpr(seg, fps))
                  .Append("':x='").Append(CenterExpr(seg, fps, nx0, nx1, "iw"))
                  .Append("':y='").Append(CenterExpr(seg, fps, ny0, ny1, "ih"))
                  .Append("':d=1:s=").Append(width).Append('x').Append(height)
                  .Append(":fps=").Append(fps);
            }

            sb.Append("[p").Append(i).Append("];");
            labels[i] = $"[p{i}]";
        }

        sb.Append(string.Concat(labels)).Append("concat=n=").Append(segments.Count)
          .Append(":v=1:a=0,format=yuv420p[vout]");
        return sb.ToString();
    }

    /// <summary>构建完整渲染命令（视频按时间线重编码，音频直拷——时长不变）。</summary>
    public static IReadOnlyList<string> BuildArgs(
        IReadOnlyList<ZoomSegment> segments, string inputPath, string outputPath,
        int width, int height, int fps, IEnumerable<string> encoderArgs, bool isMp4)
    {
        var graph = BuildFilterGraph(segments, width, height, fps)
            ?? throw new InvalidOperationException("没有放大区段，无需渲染");

        var args = new List<string>
        {
            "-hide_banner", "-y", "-loglevel", "error", "-nostdin",
            "-i", inputPath,
            "-filter_complex", graph,
            "-map", "[vout]", "-map", "0:a?", "-c:a", "copy"
        };
        args.AddRange(encoderArgs);
        if (isMp4) args.AddRange(new[] { "-movflags", "+faststart" });
        args.AddRange(new[] { "-progress", "pipe:1", "-nostats", outputPath });
        return args;
    }

    /// <summary>倍率表达式：zFrom + (zTo−zFrom)·ease(on/K)，K = fps·段长。</summary>
    private static string ZoomExpr(ZoomSegment seg, int fps) =>
        $"{Fmt(seg.ZoomStart)}+({Fmt(seg.ZoomEnd - seg.ZoomStart)})*{EaseExpr(PeriodK(seg, fps))}";

    /// <summary>
    /// 中心坐标表达式：(cFrom + (cTo−cFrom)·ease(on/K))·iw − iw/(2·zoom)。
    /// c 为归一化中心（0..1），K 与倍率表达式共用同一时间基准；zoom 是 zoompan 本帧求得的
    /// 倍率，越界由 zoompan 自行钳制。
    /// </summary>
    private static string CenterExpr(ZoomSegment seg, int fps, double from, double to, string dim) =>
        $"({Fmt(from)}+({Fmt(to - from)})*{EaseExpr(PeriodK(seg, fps))})*{dim}-{dim}/(2*zoom)";

    /// <summary>段长换算成帧数形式的过渡周期 K（on/K 即段内归一化时间，InvariantCulture 格式化）。</summary>
    private static string PeriodK(ZoomSegment seg, int fps) =>
        Fmt(fps * Math.Max(seg.EndSec - seg.StartSec, 1e-3));

    /// <summary>u = clip(on/K, 0, 1) → e = u·u·(3−2·u)，clip 只求一次（st/ld）。</summary>
    private static string EaseExpr(string k) =>
        $"st(0,clip(on/{k},0,1))*(3-2*ld(0))*ld(0)";

    private static string Fmt(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);
}
