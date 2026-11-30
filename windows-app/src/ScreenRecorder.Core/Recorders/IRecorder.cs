using ScreenRecorder.Core.Models;

namespace ScreenRecorder.Core.Recorders;

public enum RecorderState
{
    Idle,
    Starting,
    Recording,
    Paused,
    Stopping
}

/// <summary>来自 ffmpeg <c>-progress</c> 的实时统计（已累加所有分段）。</summary>
public sealed record RecorderStats(long Frames, double Fps, long SizeBytes, double BitrateKbps, double Speed);

public sealed record RecordingResult(
    IReadOnlyList<string> FilePaths,
    TimeSpan Duration,
    long SizeBytes,
    EncoderInfo Encoder,
    CaptureMethod Method)
{
    /// <summary>第一个输出文件路径（兼容单文件场景的调用方）。</summary>
    public string FilePath => FilePaths[0];
}

public interface IRecorder : IAsyncDisposable
{
    RecorderState State { get; }

    /// <summary>已录制时长（不含暂停时间）。</summary>
    TimeSpan Elapsed { get; }

    /// <summary>实际生效的编码器（发生回退时可能与请求的不同）。</summary>
    EncoderInfo? ActiveEncoder { get; }

    CaptureMethod? ActiveMethod { get; }

    event EventHandler<RecorderState>? StateChanged;
    event EventHandler<RecorderStats>? StatsUpdated;

    /// <summary>录制过程中 ffmpeg 意外退出。参数为 ffmpeg 日志尾部。</summary>
    event EventHandler<string>? Faulted;

    /// <param name="alternateEncoders">
    /// 启动时检测到的其它可用硬件编码器。主编码器在录制期起不来时，按此顺序先换另一家的硬编，
    /// 都不行才落到 CPU 软编（避免"NVIDIA 起不来就直接掉 CPU，明明核显还能硬编"）。
    /// </param>
    Task StartAsync(
        RecordingOptions options,
        EncoderInfo encoder,
        IReadOnlyList<EncoderInfo>? alternateEncoders = null,
        CancellationToken cancellationToken = default);
    Task PauseAsync();
    Task ResumeAsync();
    Task<RecordingResult> StopAsync();
}
