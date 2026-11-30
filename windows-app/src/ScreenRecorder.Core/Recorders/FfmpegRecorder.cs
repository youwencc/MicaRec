using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Infrastructure;
using ScreenRecorder.Core.Localization;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Core.Screen;
using Serilog;

namespace ScreenRecorder.Core.Recorders;

/// <summary>
/// ffmpeg 外挂进程录制器。
///
/// 流程：创建音频命名管道 → 启动 ffmpeg → 等待首帧 → 计时；
/// 暂停 = 优雅结束当前分段（向 stdin 写 "q"），继续 = 开新分段；
/// 停止 = 结束分段后用 concat demuxer 无损封装成最终文件（-c copy，几乎瞬间完成）；
/// GIF 格式 = 分段为无音频视频，停止时经 palettegen/paletteuse 两遍调色板转换（需要几秒）。
///
/// 启动回退链（任一成功即止）：
///   ddagrab + 硬编 → ddagrab + 硬编(兼容参数) → gdigrab + 硬编
///   → 其它厂商硬编（ddagrab → gdigrab，按 alternateEncoders 顺序）→ gdigrab + 软编
/// 注：换厂商这一段是给"主硬编在录制期突然起不来"兜底的——例如 NVIDIA 独显不可用时，
/// 与其直接掉 CPU，不如先试试已检测为可用的 Intel 核显 / AMD。
/// </summary>
public sealed class FfmpegRecorder : IRecorder
{
    private readonly string _ffmpegPath;
    private readonly ILogger _log = Log.ForContext<FfmpegRecorder>();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<string> _segments = new();
    private readonly Stopwatch _clock = new();

    private TimeSpan _accumulated;
    private long _completedBytes;
    private long _completedFrames;
    private Segment? _current;
    private RecordingOptions? _options;
    private EncoderInfo? _encoder;
    private CaptureMethod _method;
    private string _workDir = string.Empty;
    private string _finalPath = string.Empty;
    private RecorderState _state;

    // 按文件大小自动拆分：一组临时段 → remux 成一个输出文件；达到阈值就封盘当前文件并开新文件
    private string _baseStamp = string.Empty;
    private int _fileIndex;
    private long _splitThresholdBytes;   // 0 = 不拆分
    private readonly List<string> _finishedFiles = new();
    private CancellationTokenSource? _splitWatchCts;
    private Task? _splitWatchTask;

    // 窗口录制：目标最小化时临时移到屏幕外保持渲染，gdigrab 连续采集（仅视频格式，GIF 不做后台采集）
    private WindowRestore.Rect _savedRect;
    private bool _movedOffScreen;
    private CancellationTokenSource? _windowWatchCts;
    private Task? _windowWatchTask;

    public FfmpegRecorder(string? ffmpegPath = null)
    {
        _ffmpegPath = ffmpegPath ?? FfmpegLocator.Locate();
    }

    public event EventHandler<RecorderState>? StateChanged;
    public event EventHandler<RecorderStats>? StatsUpdated;
    public event EventHandler<string>? Faulted;

    public RecorderState State => _state;
    public TimeSpan Elapsed => _accumulated + (_clock.IsRunning ? _clock.Elapsed : TimeSpan.Zero);
    public EncoderInfo? ActiveEncoder => _encoder;
    public CaptureMethod? ActiveMethod => _state == RecorderState.Idle ? null : _method;

    // ───────────────────────────── 开始 ─────────────────────────────

    public async Task StartAsync(
        RecordingOptions options,
        EncoderInfo encoder,
        IReadOnlyList<EncoderInfo>? alternateEncoders = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state != RecorderState.Idle)
                throw new InvalidOperationException(Loc.T("rec.busy"));

            SetState(RecorderState.Starting);
            try
            {
                _options = options;
                // GIF：palettegen/paletteuse 滤镜链只支持 CPU 帧，强制软编并跳过硬件回退尝试。
                if (options.Format == ContainerFormat.Gif) encoder = EncoderInfo.SoftwareFallback;
                Directory.CreateDirectory(options.SaveDirectory);

                // 窗口录制 + 视频格式：目标已是最小化时先移到屏幕外（保持渲染），
                // 否则 gdigrab 起手就只有黑帧甚至直接失败。
                if (options.CaptureMode == CaptureMode.Window
                    && options.Format != ContainerFormat.Gif
                    && WindowRestore.IsMinimized((IntPtr)options.WindowHandle)
                    && WindowRestore.MoveOffScreen((IntPtr)options.WindowHandle, out _savedRect))
                {
                    _movedOffScreen = true;
                    _log.Information("目标窗口已最小化，已临时移至屏幕外继续采集");
                }

                _windowWatchCts?.Cancel();

                _baseStamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                _workDir = Path.Combine(options.SaveDirectory, ".sr_tmp_" + _baseStamp);
                Directory.CreateDirectory(_workDir);
                _finalPath = BuildOutputPath(1);

                _segments.Clear();
                _finishedFiles.Clear();
                _fileIndex = 1;
                _accumulated = TimeSpan.Zero;
                _completedBytes = 0;
                _completedFrames = 0;
                // GIF 的调色板两遍转换必须基于完整输入，不支持拆分；阈值 ≤ 0 也不拆。
                _splitThresholdBytes = options.Format == ContainerFormat.Gif || options.SplitSizeMb <= 0
                    ? 0
                    : options.SplitSizeMb * 1024L * 1024;

                Exception? last = null;
                foreach (var (method, enc) in BuildAttempts(options, encoder, alternateEncoders))
                {
                    try
                    {
                        _current = await LaunchSegmentAsync(method, enc, cancellationToken).ConfigureAwait(false);
                        _method = method;
                        _encoder = enc;
                        last = null;
                        // 记下最终生效的组合：回退到哪一步，排查"为什么没用上独显"就看这一行
                        _log.Information("录制已启动：{Method} + {Encoder}（兼容参数={Compat}）",
                            method, enc.FfmpegName, enc.CompatibilityMode);
                        break;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        last = ex;
                        _log.Warning(ex, "启动失败 [{Method} + {Encoder}]，尝试下一个回退方案", method, enc.FfmpegName);
                    }
                }

                if (_current is null)
                {
                    throw new InvalidOperationException(Loc.T("rec.cannotstart") + last?.Message, last);
                }

                _clock.Restart();
                SetState(RecorderState.Recording);

                // 达到大小阈值时自动封盘当前文件、开新文件继续录制
                if (_splitThresholdBytes > 0)
                {
                    _splitWatchCts = new CancellationTokenSource();
                    _splitWatchTask = SplitWatchAsync(_splitWatchCts.Token);
                }

                // 视频窗口录制：监视目标窗口，最小化时移到屏幕外保持采集
                if (options.CaptureMode == CaptureMode.Window && options.Format != ContainerFormat.Gif)
                    StartWindowWatch();
            }
            catch
            {
                CleanupWorkDir();
                SetState(RecorderState.Idle);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static List<(CaptureMethod method, EncoderInfo encoder)> BuildAttempts(
        RecordingOptions options, EncoderInfo encoder, IReadOnlyList<EncoderInfo>? alternateEncoders = null)
    {
        var primary = options.CaptureMode == CaptureMode.Window ? CaptureMethod.GdiGrab : CaptureMethod.DdaGrab;

        var list = new List<(CaptureMethod, EncoderInfo)> { (primary, encoder) };

        // 探测已经记下了这块卡编通的档位，这里只补更低的档位：
        // 探测用 1280×720，实际录制可能是 4K / 超宽，分辨率一上去某些参数会被硬件拒掉。
        // 例如 5120×1440 下 QSV 会拒收 high profile，此时必须再降一档才能硬编。
        if (encoder.IsHardware)
        {
            foreach (var lower in encoder.LowerProfiles())
                list.Add((primary, encoder with { Profile = lower }));
        }

        if (primary == CaptureMethod.DdaGrab)
            list.Add((CaptureMethod.GdiGrab, encoder));

        // 跨厂商兜底：主硬编在录制期起不来时，先换另一家检测为可用的硬件编码器，
        // 而不是直接掉 CPU 软编（例如 NVIDIA 不可用时，核显 QSV 往往还能硬编）。
        if (encoder.IsHardware && alternateEncoders is not null)
        {
            foreach (var alt in alternateEncoders)
            {
                // 换厂商但要保持同一编码格式：AV1 起不来时换别家的 AV1，
                // 而不是悄悄退化成 H.264（那样用户预期的体积收益就没了）。
                if (!alt.Available || !alt.IsHardware || alt.Type == encoder.Type) continue;
                if (alt.Codec != encoder.Codec) continue;
                if (primary == CaptureMethod.DdaGrab) list.Add((primary, alt));
                list.Add((CaptureMethod.GdiGrab, alt));

                // 换到别家硬件时，若它探测到的档位仍起不来，直接压到极简档再试一次：
                // 到这一步目标是"保住硬编"，画质让位于可用性。
                if (alt.Profile != EncoderProfile.Minimal)
                {
                    var minimal = alt with { Profile = EncoderProfile.Minimal };
                    if (primary == CaptureMethod.DdaGrab) list.Add((primary, minimal));
                    list.Add((CaptureMethod.GdiGrab, minimal));
                }
            }
        }

        // 硬编全失败 → CPU 软编，尽量保持用户选的格式（AV1 没有软编，会退化成 H.264）
        if (encoder.IsHardware)
            list.Add((CaptureMethod.GdiGrab, EncoderInfo.SoftwareFor(encoder.Codec)));

        return list;
    }

    // ───────────────────────────── 暂停 / 继续 ─────────────────────────────

    public async Task PauseAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_state != RecorderState.Recording || _current is null)
            {
                _log.Information("暂停忽略：状态 {State}，当前段 {HasSegment}", _state, _current is not null);
                return;
            }

            _accumulated += _clock.Elapsed;
            _clock.Reset();

            var seg = _current;
            _current = null;
            await StopSegmentAsync(seg).ConfigureAwait(false);
            _log.Information("已暂停（累计 {Elapsed}，段 {Path} 已封盘）", _accumulated, seg.Path);
            SetState(RecorderState.Paused);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ResumeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_state != RecorderState.Paused || _encoder is null)
            {
                _log.Information("继续忽略：状态 {State}", _state);
                return;
            }

            _current = await LaunchSegmentAsync(_method, _encoder, CancellationToken.None).ConfigureAwait(false);
            _clock.Restart();
            _log.Information("已继续，新段 {Path}", _current.Path);
            SetState(RecorderState.Recording);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ───────────────────── 目标窗口监视（仅视频格式的窗口录制） ─────────────────────

    private void StartWindowWatch()
    {
        _windowWatchCts = new CancellationTokenSource();
        _windowWatchTask = WatchTargetWindowAsync(_windowWatchCts.Token);
    }

    /// <summary>
    /// 录制期间监视目标窗口：
    ///  - 用户最小化窗口 → 无焦点还原并移到屏幕外，gdigrab 连续采集不中断（录到的就是原画面）；
    ///  - 用户主动激活屏幕外的窗口（点击任务栏等）→ 移回原位正常使用，再最小化会再次移出；
    ///  - 窗口关闭 → 自动暂停，由用户决定停止或重开窗口后继续。
    /// </summary>
    private async Task WatchTargetWindowAsync(CancellationToken ct)
    {
        var hwnd = (IntPtr)_options!.WindowHandle;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);

                if (!WindowRestore.IsAlive(hwnd))
                {
                    if (_state == RecorderState.Recording && _current is not null)
                    {
                        _log.Information("目标窗口已关闭，自动暂停录制");
                        await PauseAsync().ConfigureAwait(false);
                    }
                    continue;
                }

                if (WindowRestore.IsMinimized(hwnd))
                {
                    if (!_movedOffScreen && _state == RecorderState.Recording
                        && WindowRestore.MoveOffScreen(hwnd, out _savedRect))
                    {
                        _movedOffScreen = true;
                        _log.Information("目标窗口已最小化，已临时移至屏幕外继续采集");
                    }
                }
                else if (_movedOffScreen && WindowRestore.IsForeground(hwnd))
                {
                    WindowRestore.MoveToRect(hwnd, _savedRect);
                    _movedOffScreen = false;
                    _log.Information("目标窗口被用户激活，已移回屏幕内");
                }
            }
        }
        catch (OperationCanceledException) { /* 正常停止 */ }
        catch (Exception ex)
        {
            _log.Warning(ex, "窗口监视线程异常退出");
        }
    }

    /// <summary>停止/退出时若目标窗口仍被移在屏幕外，放回原位。</summary>
    private void RestoreWindowIfNeeded()
    {
        if (!_movedOffScreen) return;
        _movedOffScreen = false;
        try
        {
            if (WindowRestore.MoveToRect((IntPtr)(_options?.WindowHandle ?? 0), _savedRect))
                _log.Information("已把目标窗口移回屏幕内原位");
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "移回目标窗口失败");
        }
    }

    // ───────────────────── 按大小自动拆分（多文件输出） ─────────────────────

    /// <summary>
    /// 录制中每秒轮询当前段大小（ffmpeg -progress 已回传 total_size），达到阈值就封盘当前输出文件、
    /// 开新文件继续。拆分动作与暂停/继续/停止共用 <see cref="_gate"/>，状态不对时直接让出。
    /// </summary>
    private async Task SplitWatchAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                if (_state != RecorderState.Recording || _current is null) continue;

                var size = _current.TotalSize;
                if (size <= 0 || size < _splitThresholdBytes) continue;

                try
                {
                    await SplitToNewFileAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // 拆分失败不应毁掉整次录制：停止后续拆分，让用户正常停止保存已有内容。
                    _log.Error(ex, "自动拆分失败，本次录制后续不再拆分");
                    _splitThresholdBytes = 0;
                }
            }
        }
        catch (OperationCanceledException) { /* 正常停止 */ }
        catch (Exception ex)
        {
            _log.Warning(ex, "拆分监视线程异常退出");
        }
    }

    /// <summary>
    /// 封盘当前输出文件：停当前段 → concat remux 成 <see cref="_finalPath"/> → 生成下一个文件路径 → 开新段。
    /// 持锁期间完成，避免与暂停/停止交错出半封盘状态。
    /// </summary>
    private async Task SplitToNewFileAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_state != RecorderState.Recording || _current is null) return;

            _log.Information("当前段大小 {SizeMB:F1} MB 达到阈值 {ThresholdMB:F0} MB，封盘 {Path}",
                _current.TotalSize / 1024.0 / 1024.0,
                _splitThresholdBytes / 1024.0 / 1024.0,
                _finalPath);

            var seg = _current;
            _current = null;
            await StopSegmentAsync(seg).ConfigureAwait(false);

            var valid = _segments.Where(s => File.Exists(s) && new FileInfo(s).Length > 0).ToList();
            if (valid.Count > 0)
            {
                await RemuxAsync(valid, _finalPath, _options!.Format).ConfigureAwait(false);
                _finishedFiles.Add(_finalPath);
            }
            _segments.Clear();

            _fileIndex++;
            _finalPath = BuildOutputPath(_fileIndex);

            _current = await LaunchSegmentAsync(_method, _encoder!, CancellationToken.None).ConfigureAwait(false);
            _log.Information("已开始新文件录制: {Path}", _finalPath);
        }
        finally
        {
            _gate.Release();
        }
    }

    // ───────────────────────────── 停止 ─────────────────────────────

    public async Task<RecordingResult> StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_state is RecorderState.Idle or RecorderState.Stopping)
                throw new InvalidOperationException(Loc.T("rec.notactive"));

            SetState(RecorderState.Stopping);
            _splitWatchCts?.Cancel();
            _windowWatchCts?.Cancel();
            RestoreWindowIfNeeded();

            if (_clock.IsRunning)
            {
                _accumulated += _clock.Elapsed;
                _clock.Reset();
            }

            if (_current is not null)
            {
                var seg = _current;
                _current = null;
                await StopSegmentAsync(seg).ConfigureAwait(false);
            }

            var valid = _segments.Where(s => File.Exists(s) && new FileInfo(s).Length > 0).ToList();
            if (valid.Count == 0)
            {
                // 没有新段数据：可能一上来就被停止，或最后一次拆分刚封盘。
                // 若已有已封盘文件，直接返回它们，不报错。
                if (_finishedFiles.Count > 0)
                {
                    CleanupWorkDir();
                    var keptSize = _finishedFiles.Sum(f => new FileInfo(f).Length);
                    var kept = _finishedFiles.ToList();
                    SetState(RecorderState.Idle);
                    return new RecordingResult(kept, _accumulated, keptSize, _encoder!, _method);
                }
                CleanupWorkDir();
                SetState(RecorderState.Idle);
                throw new InvalidOperationException(Loc.T("rec.nodata"));
            }

            try
            {
                await RemuxAsync(valid, _finalPath, _options!.Format).ConfigureAwait(false);
                _finishedFiles.Add(_finalPath);
            }
            catch
            {
                // 封装失败时保留分段文件，避免丢失录制内容。
                SetState(RecorderState.Idle);
                throw;
            }

            CleanupWorkDir();
            var finalSize = _finishedFiles.Sum(f => new FileInfo(f).Length);
            var result = new RecordingResult(_finishedFiles.ToList(), _accumulated, finalSize, _encoder!, _method);
            SetState(RecorderState.Idle);
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RemuxAsync(IReadOnlyList<string> segments, string finalPath, ContainerFormat format)
    {
        if (segments.Count == 1 && format == ContainerFormat.Mkv)
        {
            File.Move(segments[0], finalPath);
            return;
        }

        // GIF：palettegen 需要整段输入才能生成全局调色板，无法边录边转，
        // 因此录制阶段先产出普通视频分段，停止时在这里做两遍调色板转换。
        if (format == ContainerFormat.Gif)
        {
            await ConvertToGifAsync(segments, finalPath).ConfigureAwait(false);
            return;
        }

        var listPath = Path.Combine(_workDir, "segments.txt");
        var sb = new StringBuilder();
        foreach (var s in segments)
        {
            sb.Append("file '")
              .Append(s.Replace('\\', '/').Replace("'", "'\\''"))
              .AppendLine("'");
        }
        await File.WriteAllTextAsync(listPath, sb.ToString(), new UTF8Encoding(false)).ConfigureAwait(false);

        var args = new List<string>
        {
            "-hide_banner", "-y", "-loglevel", "error", "-nostdin",
            "-f", "concat", "-safe", "0", "-i", listPath, "-c", "copy"
        };
        if (format == ContainerFormat.Mp4)
        {
            args.AddRange(new[] { "-movflags", "+faststart" });

            // MP4 里 HEVC/AV1 必须写对 codec tag，否则 QuickTime / 系统播放器认不出画面。
            // MKV 不需要，所以只在封装成 MP4 时加。
            var tag = (_encoder?.Codec ?? VideoCodec.H264).Mp4Tag();
            if (tag is not null) args.AddRange(new[] { "-tag:v", tag });
        }
        args.Add(finalPath);

        var r = await RunFinalFfmpegAsync(args).ConfigureAwait(false);
        if (r.ExitCode != 0 || !File.Exists(finalPath))
        {
            throw new InvalidOperationException(
                Loc.F("rec.remuxfail.fmt", _workDir, r.StdErr.Trim()));
        }
    }

    /// <summary>
    /// 收尾阶段（封装 / GIF 转换）启动 ffmpeg。
    /// 录制进程刚退出（如编码器内存不足崩溃）时系统提交配额尚未释放，页面文件紧张的机器上
    /// 立即启动新 ffmpeg 会报「页面文件太小」/「内存不足」（Win32Exception 1455）——
    /// 这里递增延迟重试，尽量保住已录内容；全部失败时抛出带分段保留路径的异常，
    /// 用户可稍后手动封装，而不是只看到一句系统错误。
    /// </summary>
    private async Task<ProcessResult> RunFinalFfmpegAsync(IReadOnlyList<string> args)
    {
        TimeSpan[] delays = [TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];
        Exception? last = null;
        for (var i = 0; i < delays.Length; i++)
        {
            if (delays[i] > TimeSpan.Zero)
            {
                _log.Warning("启动收尾 ffmpeg 失败（第 {Attempt}/{Total} 次），{Delay}s 后重试: {Message}",
                    i, delays.Length, delays[i].TotalSeconds, last?.Message);
                await Task.Delay(delays[i]).ConfigureAwait(false);
            }
            try
            {
                return await ProcessRunner.RunAsync(_ffmpegPath, args, TimeSpan.FromMinutes(10)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
            {
                last = ex;
            }
        }
        throw new InvalidOperationException(
            Loc.F("rec.remuxfail.fmt", _workDir, last?.Message ?? "unknown"), last);
    }

    /// <summary>
    /// 把视频分段转换成 GIF：多段先无损合并 →（可选）缩放 → palettegen/paletteuse 两遍调色板。
    /// </summary>
    private async Task ConvertToGifAsync(IReadOnlyList<string> segments, string finalPath)
    {
        var input = segments[0];
        if (segments.Count > 1)
        {
            input = Path.Combine(_workDir, "merged.mkv");
            var listPath = Path.Combine(_workDir, "segments.txt");
            var sb = new StringBuilder();
            foreach (var s in segments)
            {
                sb.Append("file '")
                  .Append(s.Replace('\\', '/').Replace("'", "'\\''"))
                  .AppendLine("'");
            }
            await File.WriteAllTextAsync(listPath, sb.ToString(), new UTF8Encoding(false)).ConfigureAwait(false);

            var merge = await RunFinalFfmpegAsync(new List<string>
            {
                "-hide_banner", "-y", "-loglevel", "error", "-nostdin",
                "-f", "concat", "-safe", "0", "-i", listPath, "-c", "copy", input
            }).ConfigureAwait(false);
            if (merge.ExitCode != 0 || !File.Exists(input))
            {
                throw new InvalidOperationException(
                    Loc.F("rec.remuxfail.fmt", _workDir, merge.StdErr.Trim()));
            }
        }

        var o = _options!;
        var pre = $"fps={o.Fps}";
        // 只缩小不放大：源比目标窄时保持原始宽度
        if (o.GifWidth > 0) pre += $",scale='min(iw,{o.GifWidth})':-2:flags=lanczos";
        var graph = $"{pre},split[s0][s1];" +
                    $"[s0]palettegen=stats_mode=diff[p];" +
                    $"[s1][p]paletteuse=dither=bayer:bayer_scale=5:diff_mode=rectangle[vout]";

        _log.Information("开始 GIF 转换: {Input} → {Output}", input, finalPath);
        var r = await RunFinalFfmpegAsync(new List<string>
        {
            "-hide_banner", "-y", "-loglevel", "error", "-nostdin",
            "-i", input, "-filter_complex", graph, "-map", "[vout]", finalPath
        }).ConfigureAwait(false);
        if (r.ExitCode != 0 || !File.Exists(finalPath))
        {
            throw new InvalidOperationException(
                Loc.F("rec.remuxfail.fmt", _workDir, r.StdErr.Trim()));
        }
        _log.Information("GIF 转换完成: {Output} ({Size} bytes)", finalPath, new FileInfo(finalPath).Length);
    }

    // ───────────────────────────── 分段进程 ─────────────────────────────

    private sealed class Segment
    {
        public required Process Process { get; init; }
        public required List<AudioPipeWriter> Audio { get; init; }
        public required string Path { get; init; }

        public TaskCompletionSource FirstFrame { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int> Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> LogTail { get; } = new();

        public volatile bool Started;
        public volatile bool StopRequested;

        public long Frames;
        public double Fps;
        public long TotalSize;
        public double BitrateKbps;
        public double Speed;

        public string Tail() => string.Join(Environment.NewLine, LogTail);
    }

    private async Task<Segment> LaunchSegmentAsync(CaptureMethod method, EncoderInfo encoder, CancellationToken ct)
    {
        var o = _options!;
        var writers = new List<AudioPipeWriter>();
        Segment? seg = null;

        try
        {
            // GIF 无音频轨，不创建音频管道（分段本身是普通 MKV 视频，停止时再转 GIF）。
            var isGif = o.Format == ContainerFormat.Gif;
            if (!isGif)
            {
                if (o.CaptureSystemAudio) TryAddWriter(writers, AudioSourceKind.SystemLoopback, "sys");
                if (o.CaptureMicrophone) TryAddWriter(writers, AudioSourceKind.Microphone, "mic", o.MicrophoneDeviceName);
            }

            var segPath = Path.Combine(_workDir, $"seg{_segments.Count + 1:000}.mkv");

            var cmd = FfmpegCommandBuilder.Build(
                o, encoder, method, writers.Select(w => w.ToInputSpec()).ToList(), segPath);
            _log.Information("启动 ffmpeg: {Command}", cmd.ToDisplayString());

            var psi = new ProcessStartInfo(_ffmpegPath)
            {
                RedirectStandardInput = true,   // 留给 "q"
                RedirectStandardOutput = true,  // -progress pipe:1
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var a in cmd.Args) psi.ArgumentList.Add(a);

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            seg = new Segment { Process = proc, Audio = writers, Path = segPath };
            var captured = seg;

            proc.OutputDataReceived += (_, e) => OnProgressLine(captured, e.Data);
            proc.ErrorDataReceived += (sender, e) =>
            {
                if (e.Data is null) return;
                captured.LogTail.Enqueue(e.Data);
                while (captured.LogTail.Count > 40) captured.LogTail.TryDequeue(out _);
            };
            proc.Exited += (_, _) =>
            {
                int code;
                try { code = proc.ExitCode; } catch { code = -1; }
                captured.Exited.TrySetResult(code);
                if (captured.Started && !captured.StopRequested) OnUnexpectedExit(captured);
            };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            // 等首帧（有 frame= 进度）。ffmpeg 提前退出或 10 秒无画面都视为启动失败。
            var winner = await Task.WhenAny(
                seg.FirstFrame.Task, seg.Exited.Task, Task.Delay(TimeSpan.FromSeconds(10), ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            if (winner != seg.FirstFrame.Task)
            {
                if (winner == seg.Exited.Task)
                {
                    await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); // 等日志读完
                    throw new InvalidOperationException(
                        Loc.F("rec.exitfast.fmt", seg.Exited.Task.Result) + LastLines(seg.Tail(), 6));
                }
                throw new TimeoutException(Loc.T("rec.novideo") + LastLines(seg.Tail(), 6));
            }

            seg.Started = true;
            LogEncoderHints(seg, method, encoder); // 启动成功但参数被编码器悄悄忽略时留下线索
            _segments.Add(segPath);
            return seg;
        }
        catch
        {
            if (seg is not null)
            {
                // 失败时也要留线索：超宽/4K 超出老显卡硬编上限时 ffmpeg 是秒退的，
                // 只有这里能看出"不是参数写错，而是分辨率超了"。
                LogEncoderHints(seg, method, encoder);
                seg.StopRequested = true;
                try { if (!seg.Process.HasExited) seg.Process.Kill(entireProcessTree: true); } catch { }
            }
            foreach (var w in writers) await w.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// ffmpeg 常见的一种"假成功"：进程正常出画面，但硬件编码器不支持我们给的某个参数
    /// （实测 5120×1440 超宽下 QSV 会报 profile / 码率控制 / low_power 不支持）。
    /// 这类提示只出现在 stderr 里，不捞出来的话界面显示"硬编正常"而画质控制其实已失效。
    /// 顺带识别分辨率超限——老显卡的硬件编码器普遍有 4096 上限，超宽屏最容易踩到。
    /// </summary>
    private void LogEncoderHints(Segment seg, CaptureMethod method, EncoderInfo enc)
    {
        var lines = seg.Tail().Split('\n')
            .Where(l => l.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                     || l.Contains("not supported", StringComparison.OrdinalIgnoreCase)
                     || l.Contains("too large", StringComparison.OrdinalIgnoreCase)
                     || l.Contains("too big", StringComparison.OrdinalIgnoreCase)
                     || l.Contains("exceed", StringComparison.OrdinalIgnoreCase)
                     || l.Contains("out of range", StringComparison.OrdinalIgnoreCase))
            .Select(l => l.Trim())
            .Distinct()
            .Take(6)
            .ToList();

        if (lines.Count == 0) return;

        _log.Warning("[{Method} + {Encoder}] 编码器忽略了部分参数（画质/码率控制可能未生效）：{Lines}",
            method, enc.FfmpegName, string.Join(" | ", lines));

        var size = _options is null ? "" : EffectiveSize();
        var res = lines.FirstOrDefault(l =>
            l.Contains("resolution", StringComparison.OrdinalIgnoreCase)
         || l.Contains("too large", StringComparison.OrdinalIgnoreCase)
         || l.Contains("exceed", StringComparison.OrdinalIgnoreCase));

        if (res is not null && size.Length > 0)
        {
            _log.Warning("[{Encoder}] 当前录制尺寸 {Size} 可能超出该硬件编码器上限（老显卡多为 4096）：{Line}。" +
                         "可缩小录制区域，或在设置里改用 CPU 软编。", enc.FfmpegName, size, res);
        }
    }

    /// <summary>实际送进编码器的画面尺寸（区域录制取区域，否则取整屏）。</summary>
    private string EffectiveSize()
    {
        var o = _options!;
        var r = o.CaptureMode == CaptureMode.Region ? o.Region : o.MonitorBounds;
        return r.IsEmpty ? o.MonitorBounds.ToString() : r.Normalize().ToString();
    }

    private void TryAddWriter(List<AudioPipeWriter> writers, AudioSourceKind kind, string tag, string? deviceName = null)
    {
        try
        {
            var w = new AudioPipeWriter(kind, tag, deviceName);
            _log.Information("音频源 {Kind}: {Device} ({Format})", kind, w.DeviceName, w.Format);
            writers.Add(w);
        }
        catch (Exception ex)
        {
            // 没有麦克风/播放设备时不阻止录制，只记录警告。
            _log.Warning(ex, "无法初始化音频源 {Kind}，已跳过", kind);
        }
    }

    private async Task StopSegmentAsync(Segment seg)
    {
        seg.StopRequested = true;
        try
        {
            if (!seg.Process.HasExited)
            {
                // 优雅停止：写 "q"，ffmpeg 会写完索引再退出。
                await seg.Process.StandardInput.WriteLineAsync("q").ConfigureAwait(false);
                await seg.Process.StandardInput.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (IOException) { /* 进程已退出 */ }
        catch (InvalidOperationException) { }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await seg.Process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _log.Warning("ffmpeg 未在 15 秒内退出，强制结束");
            try { seg.Process.Kill(entireProcessTree: true); } catch { }
            await seg.Process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }

        foreach (var w in seg.Audio) await w.DisposeAsync().ConfigureAwait(false);

        _completedFrames += seg.Frames;
        if (File.Exists(seg.Path)) _completedBytes += new FileInfo(seg.Path).Length;
        seg.Process.Dispose();
    }

    private void OnProgressLine(Segment seg, string? line)
    {
        if (line is null) return;
        var i = line.IndexOf('=');
        if (i <= 0) return;

        var key = line[..i].Trim();
        var val = line[(i + 1)..].Trim();

        switch (key)
        {
            case "frame": long.TryParse(val, out seg.Frames); break;
            case "fps": double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out seg.Fps); break;
            case "total_size": long.TryParse(val, out seg.TotalSize); break;
            case "bitrate":
                double.TryParse(val.Replace("kbits/s", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out seg.BitrateKbps);
                break;
            case "speed":
                double.TryParse(val.TrimEnd('x'), NumberStyles.Float, CultureInfo.InvariantCulture, out seg.Speed);
                break;
            case "progress":
                if (seg.Frames > 0) seg.FirstFrame.TrySetResult();
                StatsUpdated?.Invoke(this, new RecorderStats(
                    _completedFrames + seg.Frames, seg.Fps, _completedBytes + seg.TotalSize, seg.BitrateKbps, seg.Speed));
                break;
        }
    }

    private void OnUnexpectedExit(Segment seg)
    {
        _log.Error("ffmpeg 录制中意外退出: {Tail}", seg.Tail());
        Faulted?.Invoke(this, LastLines(seg.Tail(), 6));
    }

    // ───────────────────────────── 辅助 ─────────────────────────────

    private void SetState(RecorderState state)
    {
        _state = state;
        StateChanged?.Invoke(this, state);
    }

    private void CleanupWorkDir()
    {
        try
        {
            if (!string.IsNullOrEmpty(_workDir) && Directory.Exists(_workDir))
                Directory.Delete(_workDir, recursive: true);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "清理临时目录失败: {Dir}", _workDir);
        }
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{name}_{i}{ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    /// <summary>按用户前缀生成输出文件路径；第 1 个文件不带序号，拆分后从 _2 开始。</summary>
    private string BuildOutputPath(int fileIndex)
    {
        var o = _options!;
        var prefix = SanitizePrefix(o.FilePrefix);
        var name = fileIndex <= 1
            ? $"{prefix}_{_baseStamp}"
            : $"{prefix}_{_baseStamp}_{fileIndex}";
        return UniquePath(Path.Combine(o.SaveDirectory, name + "." + o.Format.ToExtension()));
    }

    /// <summary>清洗用户前缀：空/纯非法字符回退 "ScreenRec"；其余非法文件名字符替换为 "_"。</summary>
    private static string SanitizePrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix)) return "ScreenRec";
        var invalid = Path.GetInvalidFileNameChars();
        var chars = prefix.Trim().Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        var result = new string(chars.ToArray()).Trim('_');
        return string.IsNullOrEmpty(result) ? "ScreenRec" : result;
    }

    private static string LastLines(string text, int count) =>
        string.Join(" | ", text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(count));

    public async ValueTask DisposeAsync()
    {
        _splitWatchCts?.Cancel();
        _windowWatchCts?.Cancel();
        if (_state is RecorderState.Recording or RecorderState.Paused)
        {
            try { await StopAsync().ConfigureAwait(false); } catch { /* 退出时尽力而为 */ }
        }
        else
        {
            RestoreWindowIfNeeded(); // 兜底：确保目标窗口不会留在屏幕外
        }
        _gate.Dispose();
    }
}
