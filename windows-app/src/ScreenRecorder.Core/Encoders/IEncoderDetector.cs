using ScreenRecorder.Core.Models;

namespace ScreenRecorder.Core.Encoders;

public interface IEncoderDetector
{
    /// <summary>
    /// 检测所有编码器。不仅解析 <c>ffmpeg -encoders</c> 列表，
    /// 还会对每个候选实际启动一次短编码测试（驱动不匹配时硬编会在运行时失败）。
    /// </summary>
    Task<EncoderDetectionResult> DetectAsync(CancellationToken cancellationToken = default);
}
