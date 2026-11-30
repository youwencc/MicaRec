using System.Text;
using ScreenRecorder.Core.Encoders;
using ScreenRecorder.Core.Models;

namespace ScreenRecorder.Core.Recorders;

/// <summary>一路通过命名管道输入的原始 PCM 音频。</summary>
public sealed record AudioInputSpec(string PipePath, string SampleFormat, int SampleRate, int Channels);

public sealed class FfmpegCommand
{
    public FfmpegCommand(IReadOnlyList<string> args, CaptureMethod method)
    {
        Args = args;
        Method = method;
    }

    public IReadOnlyList<string> Args { get; }
    public CaptureMethod Method { get; }

    /// <summary>用于日志/诊断的可读命令行（可直接粘贴到 cmd 中复现）。</summary>
    public string ToDisplayString() => "ffmpeg " + string.Join(' ', Args.Select(Quote));

    private static string Quote(string arg) =>
        arg.IndexOfAny(new[] { ' ', '"', ';', '[', ']', '(', ')' }) >= 0
            ? "\"" + arg.Replace("\"", "\\\"") + "\""
            : arg;
}

/// <summary>
/// 构造完整的 ffmpeg 命令。
///
/// 采集：
///  - ddagrab（Win10+，GPU 直通）是 lavfi 的**源滤镜**而不是输入设备，所以写在 -filter_complex 里，
///    不是 <c>-f ddagrab -i 0</c>；
///  - 硬编 + ddagrab：NVENC/AMF 直接吃 d3d11 帧；QSV 需要 hwmap 到 qsv 设备；
///  - 软编或需要叠加摄像头：ddagrab → hwdownload → CPU 帧；
///  - 窗口录制 / ddagrab 失败：gdigrab；目标窗口最小化时由 FfmpegRecorder 把窗口
///    临时还原并移到屏幕外保持渲染，gdigrab 即可连续采集（见 WindowRestore）；
///
/// 输出为 MKV 分段（崩溃安全、便于暂停/继续），停止时由 <see cref="FfmpegRecorder"/> 无损封装为目标容器。
/// GIF 格式在此只生成普通的视频分段（无音频、CPU 软编），调色板转换在停止时由录制器完成。
/// 输出端明确设置 pix_fmt（硬编 nv12 / 软编 yuv420p），避免 bgra 被协商成 yuv444 导致 high profile 编码失败。
/// </summary>
public static class FfmpegCommandBuilder
{
    public static FfmpegCommand Build(
        RecordingOptions o,
        EncoderInfo encoder,
        CaptureMethod method,
        IReadOnlyList<AudioInputSpec> audio,
        string outputPath)
    {
        var args = new List<string> { "-hide_banner", "-y", "-loglevel", "info" };
        var hw = encoder.IsHardware;
        var cam = o.CaptureCamera && !string.IsNullOrWhiteSpace(o.CameraDeviceName);
        var useDda = method == CaptureMethod.DdaGrab && o.CaptureMode != CaptureMode.Window;

        // 叠加摄像头时 overlay 滤镜只接受 yuv420p，叠加完再转回编码器偏好的格式。
        var pix = hw ? "nv12" : "yuv420p";
        var sysPix = cam ? "yuv420p" : pix;
        var toSys = $"scale=out_color_matrix=bt709:out_range=tv,format={sysPix}";
        var baseLabel = cam ? "[base]" : "[v]";

        var filters = new List<string>();
        var next = 0; // 下一个 -i 输入的序号

        if (useDda)
        {
            args.AddRange(new[] { "-init_hw_device", "d3d11va" });

            var dda = new StringBuilder(
                $"ddagrab=output_idx={o.MonitorIndex}:framerate={o.Fps}:draw_mouse={(o.DrawMouse ? 1 : 0)}");
            if (o.CaptureMode == CaptureMode.Region)
            {
                var r = o.Region.Normalize();
                dda.Append($":video_size={r.Width}x{r.Height}:offset_x={r.X}:offset_y={r.Y}");
            }

            if (!cam && hw)
            {
                filters.Add(encoder.Type == EncoderType.QSV
                    ? $"{dda},hwmap=derive_device=qsv,format=qsv[v]"
                    : $"{dda}[v]");
            }
            else
            {
                filters.Add($"{dda},hwdownload,format=bgra,{toSys}{baseLabel}");
            }
        }
        else
        {
            args.AddRange(new[]
            {
                "-f", "gdigrab", "-framerate", o.Fps.ToString(), "-draw_mouse", o.DrawMouse ? "1" : "0"
            });

            if (o.CaptureMode == CaptureMode.Window)
            {
                args.AddRange(new[] { "-i", $"hwnd=0x{o.WindowHandle:X}" });
            }
            else
            {
                // gdigrab 的偏移是相对虚拟桌面的，需要加上显示器自身的位置。
                var area = o.CaptureMode == CaptureMode.Region
                    ? new RegionRect(
                        o.MonitorBounds.X + o.Region.X,
                        o.MonitorBounds.Y + o.Region.Y,
                        o.Region.Width,
                        o.Region.Height).Normalize()
                    : o.MonitorBounds.Normalize();

                args.AddRange(new[]
                {
                    "-offset_x", area.X.ToString(), "-offset_y", area.Y.ToString(),
                    "-video_size", $"{area.Width}x{area.Height}", "-i", "desktop"
                });
            }

            next = 1;
            // 窗口大小可能是奇数，裁成偶数以满足 yuv420。
            filters.Add($"[0:v]crop=trunc(iw/2)*2:trunc(ih/2)*2,{toSys}{baseLabel}");
        }

        if (cam)
        {
            var ci = next++;
            args.AddRange(new[] { "-f", "dshow", "-rtbufsize", "256M", "-i", $"video={o.CameraDeviceName}" });
            var tail = pix == "yuv420p" ? "" : $",format={pix}";
            // 摄像头小窗位置：距边缘 24px，坐标随用户设置变化
            var ox = o.CameraPosition is CameraPosition.TopLeft or CameraPosition.BottomLeft ? "24" : "W-w-24";
            var oy = o.CameraPosition is CameraPosition.TopLeft or CameraPosition.TopRight ? "24" : "H-h-24";
            filters.Add($"[{ci}:v]scale=320:-2[cam]");
            filters.Add($"[base][cam]overlay={ox}:{oy}:eof_action=repeat{tail}[v]");
        }

        var tags = new List<string>();
        for (var i = 0; i < audio.Count; i++)
        {
            var a = audio[i];
            var idx = next++;
            // 注意：不要加 -thread_queue_size。FFmpeg 9 起它是 muxer（输出端）选项，
            // 用在输入前会报 "cannot be applied to input url"。管道有 1MB 缓冲，无需该选项。
            args.AddRange(new[]
            {
                "-f", a.SampleFormat, "-ar", a.SampleRate.ToString(), "-ac", a.Channels.ToString(),
                "-i", a.PipePath
            });

            // aresample=async=1:first_pts=0：把启动偏移补成静音，保持与视频同步。
            var tag = audio.Count == 1 ? "a" : $"s{i + 1}";
            filters.Add($"[{idx}:a]aresample=async=1:first_pts=0[{tag}]");
            tags.Add($"[{tag}]");
        }

        var hasAudio = audio.Count > 0;
        if (audio.Count == 2)
        {
            filters.Add($"{string.Concat(tags)}amix=inputs=2:duration=longest:dropout_transition=0,volume=2,alimiter=limit=0.95[a]");
        }

        args.AddRange(new[] { "-filter_complex", string.Join(';', filters) });
        args.AddRange(new[] { "-map", "[v]" });
        if (hasAudio) args.AddRange(new[] { "-map", "[a]" });

        args.AddRange(EncoderParamsBuilder.BuildArgs(encoder.Type, encoder.Codec, o.Quality, o.Fps, encoder.Profile));
        if (hasAudio) args.AddRange(new[] { "-c:a", "aac", "-b:a", "192k" });

        args.AddRange(new[] { "-progress", "pipe:1", "-nostats" });
        args.Add(outputPath);

        return new FfmpegCommand(args, useDda ? CaptureMethod.DdaGrab : CaptureMethod.GdiGrab);
    }
}
