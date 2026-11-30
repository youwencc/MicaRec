using System.Globalization;
using System.Text;
using System.Text.Json;
using ScreenRecorder.Core.Models;
using Serilog;

namespace ScreenRecorder.App.Services;

/// <summary>
/// 自动缩放点击事件记录器：录制期间把每次鼠标点击（时间戳 = 录制有效时长，坐标 = 虚拟桌面
/// 物理像素）逐行追加到旁车文件（JSONL），停止录制后交给 <c>ZoomRenderService</c> 后期渲染。
///
/// 时间轴约定：<see cref="FfmpegRecorder"/> 的 Elapsed 在首帧确认后才起表，且暂停期间停表，
/// 与分段 concat 后的视频 PTS 天然对齐；因此仅在 Recording 状态接受事件（由 MainViewModel
/// 随状态机驱动 <see cref="SetActive"/>）。
/// </summary>
public sealed class ZoomEventRecorder : IDisposable
{
    private readonly MouseHook _hook = new();
    private readonly ILogger _log = Log.ForContext<ZoomEventRecorder>();
    private StreamWriter? _writer;
    private Func<TimeSpan>? _elapsed;
    private volatile bool _active;

    public string? SidecarPath { get; private set; }

    public void Start(RecordingOptions options, Func<TimeSpan> elapsed)
    {
        _elapsed = elapsed;
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        SidecarPath = Path.Combine(options.SaveDirectory, $"autozoom_{stamp}.jsonl");

        // 首行几何元信息：渲染端据此把虚拟桌面坐标换算回视频局部坐标。
        // 区域录制时视频尺寸 = 区域尺寸（区域原点相对显示器，叠加在显示器原点之上）。
        var (w, h, regX, regY) = options.CaptureMode == CaptureMode.Region
            ? (options.Region.Width, options.Region.Height, options.Region.X, options.Region.Y)
            : (options.MonitorBounds.Width, options.MonitorBounds.Height, 0, 0);
        var header = new
        {
            v = 1,
            fps = options.Fps,
            w,
            h,
            mode = options.CaptureMode.ToString(),
            monX = options.MonitorBounds.X,
            monY = options.MonitorBounds.Y,
            regX,
            regY
        };

        _writer = new StreamWriter(SidecarPath, append: false, Encoding.UTF8);
        _writer.WriteLine(JsonSerializer.Serialize(header));
        _writer.Flush();

        _hook.MouseDown += OnMouseDown;
        _hook.Install();
        _log.Information("自动缩放事件记录开始: {Path}", SidecarPath);
    }

    /// <summary>仅录制中接受点击：暂停/起停期间的时间戳不落在视频时间轴上。</summary>
    public void SetActive(bool active) => _active = active;

    private void OnMouseDown(System.Windows.Point p)
    {
        if (!_active || _writer is null) return;
        var elapsed = _elapsed;
        if (elapsed is null) return;
        try
        {
            var t = Math.Round(elapsed().TotalSeconds, 3);
            _writer.WriteLine(JsonSerializer.Serialize(new { t, x = (int)p.X, y = (int)p.Y }));
            _writer.Flush(); // 逐条落盘：录制中途崩溃事件不丢
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "缩放事件写入失败");
        }
    }

    /// <summary>停止记录并卸载钩子；返回旁车文件路径（未启用过返回 null）。</summary>
    public string? Stop()
    {
        _hook.Remove();
        _active = false;
        if (_writer is null) return null;
        try
        {
            _writer.Flush();
            _writer.Dispose();
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "关闭缩放事件文件失败");
        }
        _writer = null;
        return SidecarPath;
    }

    public void Dispose() => Stop();
}
