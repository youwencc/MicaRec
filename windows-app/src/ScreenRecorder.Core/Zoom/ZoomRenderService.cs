using System.Text.Json;
using ScreenRecorder.Core.Encoders;
using ScreenRecorder.Core.Infrastructure;
using ScreenRecorder.Core.Models;
using Serilog;

namespace ScreenRecorder.Core.Zoom;

public enum ZoomRenderOutcome
{
    /// <summary>已生成缩放效果并原地替换成片。</summary>
    Rendered,

    /// <summary>事件里没有可放大的内容，原片即成片。</summary>
    NothingToZoom,

    /// <summary>渲染失败，原片保留（副作用：临时文件已清理）。</summary>
    Failed
}

public sealed record ZoomRenderRequest(
    string VideoPath,
    string SidecarPath,
    string FfmpegPath,
    EncoderInfo Encoder,
    QualityPreset Quality,
    int Fps,

    /// <summary>有效录制时长（录制计时，与视频 PTS 有帧级误差；末段直通片尾，误差不丢帧）。</summary>
    double DurationSec);

/// <summary>
/// 自动缩放后期渲染：解析事件旁车文件 → 编译时间线 → 一条 ffmpeg 命令重排取景 →
/// 原子替换成片。任何失败都保留原片，调用方据返回值决定提示文案。
/// </summary>
public sealed class ZoomRenderService
{
    private readonly ILogger _log = Log.ForContext<ZoomRenderService>();

    public async Task<ZoomRenderOutcome> RenderAsync(ZoomRenderRequest req, CancellationToken ct = default)
    {
        try
        {
            var parsed = ParseSidecar(req.SidecarPath);
            if (parsed is null) return ZoomRenderOutcome.Failed;
            var (header, events) = parsed.Value;

            var segments = ZoomTimelineBuilder.Build(
                events, header.W, header.H, req.DurationSec, ZoomParams.Default);
            if (segments.All(s => !s.IsZoomed))
            {
                TryDelete(req.SidecarPath);
                _log.Information("自动缩放：无有效点击事件，跳过渲染");
                return ZoomRenderOutcome.NothingToZoom;
            }

            var ext = Path.GetExtension(req.VideoPath);
            var tmp = Path.Combine(
                Path.GetDirectoryName(req.VideoPath) ?? ".",
                Path.GetFileNameWithoutExtension(req.VideoPath) + ".zoomtmp" + ext);
            TryDelete(tmp);

            var isMp4 = ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase);
            var encoderArgs = EncoderParamsBuilder.BuildArgs(
                req.Encoder.Type, req.Encoder.Codec, req.Quality, req.Fps, req.Encoder.Profile);
            var args = ZoomFilterGraphBuilder.BuildArgs(
                segments, req.VideoPath, tmp, header.W, header.H, req.Fps, encoderArgs, isMp4);

            _log.Information("自动缩放渲染开始: {ZoomSegs}/{TotalSegs} 段, {Events} 个事件",
                segments.Count(s => s.IsZoomed), segments.Count, events.Count);
            var r = await ProcessRunner.RunAsync(req.FfmpegPath, args, TimeSpan.FromMinutes(10), ct)
                .ConfigureAwait(false);
            if (r.ExitCode != 0 || !File.Exists(tmp) || new FileInfo(tmp).Length == 0)
            {
                _log.Warning("自动缩放渲染失败（exit {Code}）: {Tail}", r.ExitCode, Tail(r.StdErr));
                TryDelete(tmp);
                return ZoomRenderOutcome.Failed;
            }

            // 原子替换成片；File.Replace 不可用时（权限等）退化为覆盖
            try
            {
                File.Replace(tmp, req.VideoPath, null);
            }
            catch (IOException)
            {
                File.Move(tmp, req.VideoPath, overwrite: true);
            }
            TryDelete(req.SidecarPath);
            _log.Information("自动缩放渲染完成: {Path}", req.VideoPath);
            return ZoomRenderOutcome.Rendered;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "自动缩放渲染异常，保留原始录像");
            return ZoomRenderOutcome.Failed;
        }
    }

    private sealed record SidecarHeader(int W, int H, int MonX, int MonY, int RegX, int RegY);

    /// <summary>
    /// 解析旁车文件：首行几何元信息，其余每行一个点击。虚拟桌面坐标换算为视频局部坐标，
    /// 落在画面外的点击丢弃（区域录制时点在外面不触发放大）。
    /// </summary>
    private static (SidecarHeader, List<ZoomEvent>)? ParseSidecar(string path)
    {
        SidecarHeader? header = null;
        var events = new List<ZoomEvent>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            if (header is null)
            {
                header = new SidecarHeader(
                    doc.RootElement.GetProperty("w").GetInt32(),
                    doc.RootElement.GetProperty("h").GetInt32(),
                    doc.RootElement.GetProperty("monX").GetInt32(),
                    doc.RootElement.GetProperty("monY").GetInt32(),
                    doc.RootElement.GetProperty("regX").GetInt32(),
                    doc.RootElement.GetProperty("regY").GetInt32());
                continue;
            }

            var t = doc.RootElement.GetProperty("t").GetDouble();
            var x = doc.RootElement.GetProperty("x").GetInt32() - header.MonX - header.RegX;
            var y = doc.RootElement.GetProperty("y").GetInt32() - header.MonY - header.RegY;
            if (x >= 0 && y >= 0 && x < header.W && y < header.H)
                events.Add(new ZoomEvent(t, x, y));
        }
        return header is null ? null : (header, events);
    }

    private static string Tail(string text)
    {
        text = text.Trim();
        return text.Length <= 300 ? text : "…" + text[^300..];
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* 清理失败不阻塞主流程 */ }
    }
}
