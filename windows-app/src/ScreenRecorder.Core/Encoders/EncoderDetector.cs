using System.Text.RegularExpressions;
using ScreenRecorder.Core.Infrastructure;
using ScreenRecorder.Core.Localization;
using ScreenRecorder.Core.Models;
using Serilog;

namespace ScreenRecorder.Core.Encoders;

/// <summary>
/// 启动时检测编码器。厂商优先级：NVENC → QSV → AMF → 软编；
/// 每个厂商再按 H.264 → HEVC → AV1 探测（AV1 无 CPU 软编，只有新显卡才有）。
/// </summary>
/// <remarks>
/// 检测方式：先看 ffmpeg 是否编译进来，再实际跑一次 10 帧测试编码；
/// 失败则按 完整 → 兼容 → 极简 逐级降档重试，覆盖老显卡（Kepler / 老 GCN / 老核显）。
/// 所有组合并行执行，靠设备级短路（没这块卡时 ffmpeg 会秒退）控制总耗时。
/// </remarks>
public sealed partial class EncoderDetector : IEncoderDetector
{
    /// <summary>
    /// 待探测的 厂商 × 编码格式 组合。AV1 没有可用软编，故不含 (Software, Av1)。
    /// 顺序即探测优先级：先探三家硬件编码器的 H.264（决定“这次能不能硬编”），
    /// 再补 HEVC / AV1，软编放最后（软编必定可用，最后探可尽早拿到硬件结论）。
    /// </summary>
    private static readonly (EncoderType Type, VideoCodec Codec)[] Candidates =
    {
        (EncoderType.NVENC, VideoCodec.H264),
        (EncoderType.QSV, VideoCodec.H264),
        (EncoderType.AMF, VideoCodec.H264),
        (EncoderType.NVENC, VideoCodec.Hevc),
        (EncoderType.QSV, VideoCodec.Hevc),
        (EncoderType.AMF, VideoCodec.Hevc),
        (EncoderType.NVENC, VideoCodec.Av1),
        (EncoderType.QSV, VideoCodec.Av1),
        (EncoderType.AMF, VideoCodec.Av1),
        (EncoderType.Software, VideoCodec.H264),
        (EncoderType.Software, VideoCodec.Hevc)
    };

    /// <summary>
    /// 同时运行的探测进程上限。11 个组合原本一次性全并起来，等于同时拉起 11 个
    /// 87MB 的 ffmpeg.exe：机械盘冷读 + 杀软实时扫描下很容易超过 20s 超时，
    /// 结果是“有独显的机器被判成没有硬件编码器 → 静默回退 CPU 软编”。
    /// 限到 3 个，既不会把磁盘/CPU 打满，总耗时也不比全并发慢多少。
    /// </summary>
    private const int MaxParallelProbes = 3;

    // 20s：gyan 静态构建 ffmpeg.exe 约 105MB，冷启动时杀软实时扫描 + 首次 CUDA/AMF
    // 初始化可能吃掉 10s 以上；12s 会把"慢"误判成"探测超时→不可用"，导致有卡机器
    // 被误回退到 CPU 软编。设备级失败（没卡/没驱动）ffmpeg 秒退且被短路，不受此影响。
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(20);

    private readonly string _ffmpegPath;
    private readonly ILogger _log = Log.ForContext<EncoderDetector>();

    public EncoderDetector(string? ffmpegPath = null)
    {
        _ffmpegPath = ffmpegPath ?? FfmpegLocator.Locate();
    }

    /// <summary>同步便捷方法：只返回最优编码器类型（不要在 UI 线程直接调用）。</summary>
    public static EncoderType DetectBest(string? ffmpegPath = null) =>
        Task.Run(() => new EncoderDetector(ffmpegPath).DetectAsync())
            .GetAwaiter().GetResult().Best.Type;

    public async Task<EncoderDetectionResult> DetectAsync(CancellationToken cancellationToken = default)
    {
        _log.Information("开始编码器探测，ffmpeg: {Path}", _ffmpegPath);

        HashSet<string> compiled;
        try
        {
            var list = await ProcessRunner.RunAsync(
                _ffmpegPath,
                new[] { "-hide_banner", "-nostdin", "-encoders" },
                TimeSpan.FromSeconds(20),
                cancellationToken).ConfigureAwait(false);
            compiled = ParseEncoderList(list.StdOut);
        }
        // ffmpeg 起不来（缺失 / 损坏 / 被安全软件拦截）都视为“不可用”，
        // 由上层提示用户把 ffmpeg.exe 放到程序根目录。
        catch (Exception ex)
        {
            _log.Error(ex, "无法执行 ffmpeg: {Path}", _ffmpegPath);
            return new EncoderDetectionResult(
                Candidates.Select(c => new EncoderInfo(c.Type, false, c.Codec, EncoderProfile.Full, Loc.T("det.noffmpeg"))).ToList(),
                ffmpegFound: false);
        }

        // 各组合互不影响，限并发执行以缩短启动时间（见 MaxParallelProbes 注释）
        using var gate = new SemaphoreSlim(MaxParallelProbes);
        var probes = await Task.WhenAll(Candidates.Select(async c =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await ProbeAsync(c.Type, c.Codec, compiled, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);

        foreach (var p in probes)
        {
            _log.Information("编码器探测 {Encoder}: available={Available} profile={Profile} {Detail}",
                p.FfmpegName, p.Available, p.Profile, p.Detail);
        }

        // 结论单独落盘一行：用户反馈“有独显却用 CPU 软编”时，只发日志文件就能定位是
        // ffmpeg 缺编码器、驱动太旧、还是探测超时，不用再问一遍机器配置。
        Log.ForContext("EnvInfo", true).Information("编码器结论：{Summary}", BuildSummary(probes));

        return new EncoderDetectionResult(probes);
    }

    /// <summary>把探测结果压成一行，如 "NVENC/H264=可用(兼容档) QSV/H264=不可用(未编译) ..."。</summary>
    private static string BuildSummary(IEnumerable<EncoderInfo> probes) =>
        string.Join(" ", probes.Select(p =>
        {
            var state = p.Available
                ? (p.CompatibilityMode ? "可用·" + p.Profile : "可用")
                : "不可用";
            return $"{p.Label}={state}({p.Detail ?? "-"})";
        }));

    private async Task<EncoderInfo> ProbeAsync(
        EncoderType type, VideoCodec codec, HashSet<string> compiled, CancellationToken ct)
    {
        var probe = new EncoderInfo(type, false, codec);
        if (!compiled.Contains(probe.FfmpegName))
        {
            var reason = type == EncoderType.Software ? Loc.T("det.nox264") : Loc.T("det.nofilter");
            return probe with { Detail = reason };
        }

        // 硬件编码器按 完整 → 兼容 → 极简 依次探测，取第一个真正编通的档位。
        // 只试一档的话，Kepler / 老 GCN / 老核显会被直接判成"不可用"而掉到 CPU 软编。
        var ladder = type == EncoderType.Software
            ? new[] { EncoderProfile.Full }
            : new[] { EncoderProfile.Full, EncoderProfile.Compat, EncoderProfile.Minimal };

        string? lastError = null;
        foreach (var profile in ladder)
        {
            var r = await TryEncodeAsync(type, codec, profile, ct).ConfigureAwait(false);
            if (r.ok)
            {
                return probe with
                {
                    Available = true,
                    Profile = profile,
                    Detail = profile == EncoderProfile.Full ? null : Loc.F("det.profile.fmt", ProfileName(profile))
                };
            }
            lastError = r.error;

            // 设备级错误（根本没这块卡 / 驱动加载不了 / 驱动过旧）时降档毫无意义，
            // 免得没有 NVIDIA/AMD 卡的机器白跑两轮探测。
            if (IsDeviceLevelFailure(r.error)) break;
        }

        if (lastError is not null)
            _log.Information("编码器探测 {Encoder} 失败: {Error}", probe.FfmpegName, lastError);
        return probe with { Detail = DescribeFailure(type, codec, lastError) };
    }

    /// <summary>
    /// 把失败原因翻成用户能行动的话，分三类：
    /// ① 设备级（没这块卡 / 没驱动 / 驱动过旧）→ 提示装驱动；
    /// ② 硬件不支持该格式——最典型的是 AV1：Gen11 及更老的 Intel 核显、Pascal 及更老的 N 卡
    ///    打开 av1_qsv / av1_nvenc 时直接报 "Error while opening encoder"，实测 exit -1313558101，
    ///    这跟码控参数无关（H.264/HEVC 用同一套参数都正常），换参数只会白试；
    /// ③ 其余原样保留 ffmpeg 报错，便于排障。
    /// </summary>
    internal static string? DescribeFailure(EncoderType type, VideoCodec codec, string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return error;

        if (IsInitFailure(error))
        {
            if (codec == VideoCodec.Av1) return Loc.T("det.reason.av1");
            if (type != EncoderType.Software) return Loc.T("det.reason.nohwfmt");
        }
        return LocalizeDeviceReason(error);
    }

    /// <summary>硬件编码器"打开编码器失败"的典型报错：参数协商失败或硬件根本不支持该格式。</summary>
    internal static bool IsInitFailure(string? error) =>
        error is not null
        && (error.Contains("Error while opening encoder", StringComparison.OrdinalIgnoreCase)
         || error.Contains("Could not open encoder", StringComparison.OrdinalIgnoreCase)
         || error.Contains("InitializeEncoder failed", StringComparison.OrdinalIgnoreCase));

    private static string ProfileName(EncoderProfile profile) => profile switch
    {
        EncoderProfile.Compat => Loc.T("det.profile.compat"),
        EncoderProfile.Minimal => Loc.T("det.profile.minimal"),
        _ => Loc.T("det.profile.full")
    };

    /// <summary>
    /// 从 ffmpeg 的 stderr 里挑出真正说明失败原因的一行。
    /// 直接取最后一行会拿到毫无信息量的 "Nothing was written into output file"，
    /// 而真正的原因（如 "Cannot load nvcuda.dll"）往往在前面几行。
    /// </summary>
    internal static string? PickErrorLine(string stderr)
    {
        var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return null;

        var informative = lines.FirstOrDefault(l =>
            l.Contains("cannot", StringComparison.OrdinalIgnoreCase)
         || l.Contains("failed", StringComparison.OrdinalIgnoreCase)
         || l.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
         || l.Contains("unable", StringComparison.OrdinalIgnoreCase)
         || l.Contains("required", StringComparison.OrdinalIgnoreCase)   // "The minimum required Nvidia driver for nvenc is …"
         || l.Contains("no device", StringComparison.OrdinalIgnoreCase)
         || l.Contains("no capable", StringComparison.OrdinalIgnoreCase)
         || l.Contains("not supported", StringComparison.OrdinalIgnoreCase)
         || (l.Contains("error", StringComparison.OrdinalIgnoreCase)
             && !l.Contains("nothing was written", StringComparison.OrdinalIgnoreCase)));

        return informative ?? lines[^1];
    }

    /// <summary>
    /// 判断失败是否属于"这台机器根本没有这个编码器"——这类错误换任何参数档位都一样失败。
    /// 实测无 NVIDIA 卡时 h264_nvenc 报 "Cannot load nvcuda.dll"，无 AMD 时 h264_amf 报
    /// "DLL amfrt64.dll failed to open"；驱动过旧时报 "The minimum required Nvidia driver…"。
    /// </summary>
    internal static bool IsDeviceLevelFailure(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return false;

        return error.Contains("cannot load", StringComparison.OrdinalIgnoreCase)
            || error.Contains("cannot open", StringComparison.OrdinalIgnoreCase)
            || error.Contains("failed to open", StringComparison.OrdinalIgnoreCase)
            || error.Contains("failed to create", StringComparison.OrdinalIgnoreCase)
            || error.Contains("minimum required", StringComparison.OrdinalIgnoreCase)
            || error.Contains("no capable devices", StringComparison.OrdinalIgnoreCase)
            || error.Contains("no supported devices", StringComparison.OrdinalIgnoreCase)
            || error.Contains("no such device", StringComparison.OrdinalIgnoreCase)
            || error.Contains("no hardware", StringComparison.OrdinalIgnoreCase)
            || error.Contains("mfx video core", StringComparison.OrdinalIgnoreCase)
            || error.Contains("device creation failed", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 把设备级失败原因翻译成用户能行动的提示：普通用户看不懂 "Cannot load nvcuda.dll"，
    /// 但看得懂"请安装/升级显卡驱动"。未匹配的原文原样返回，保留排障信息。
    /// </summary>
    internal static string? LocalizeDeviceReason(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return error;

        if (error.Contains("nvcuda.dll", StringComparison.OrdinalIgnoreCase))
            return Loc.T("det.reason.nvcuda");
        if (error.Contains("amfrt64.dll", StringComparison.OrdinalIgnoreCase))
            return Loc.T("det.reason.amfrt");
        if (error.Contains("minimum required", StringComparison.OrdinalIgnoreCase))
            return Loc.T("det.reason.nvold");
        if (error.Contains("mfx", StringComparison.OrdinalIgnoreCase)
         || error.Contains("libvpl", StringComparison.OrdinalIgnoreCase))
            return Loc.T("det.reason.qsv");
        return error;
    }

    private async Task<(bool ok, string? error)> TryEncodeAsync(
        EncoderType type, VideoCodec codec, EncoderProfile profile, CancellationToken ct)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-loglevel", "error",
            "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=30",
            "-frames:v", "10",
            "-vf", "format=nv12"
        };
        args.AddRange(EncoderParamsBuilder.BuildArgs(type, codec, QualityPreset.Balanced, 30, profile));
        args.AddRange(new[] { "-f", "null", "-" });

        try
        {
            var r = await ProcessRunner.RunAsync(_ffmpegPath, args, ProbeTimeout, ct).ConfigureAwait(false);
            if (r.TimedOut) return (false, Loc.T("det.timeout"));
            if (r.ExitCode == 0) return (true, null);

            return (false, PickErrorLine(r.StdErr) ?? Loc.F("det.exitcode.fmt", r.ExitCode));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// 解析 <c>ffmpeg -encoders</c> 输出，返回视频编码器名称集合。
    /// 行格式示例：<c> V....D h264_nvenc           NVIDIA NVENC H.264 encoder</c>
    /// </summary>
    public static HashSet<string> ParseEncoderList(string output)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in output.Split('\n'))
        {
            var m = EncoderLine().Match(line);
            if (m.Success) set.Add(m.Groups["name"].Value);
        }
        return set;
    }

    [GeneratedRegex(@"^\s*V[\.\w]{5}\s+(?<name>\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex EncoderLine();
}
