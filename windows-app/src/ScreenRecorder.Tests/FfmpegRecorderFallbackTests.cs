using ScreenRecorder.Core.Models;
using ScreenRecorder.Core.Recorders;
using Xunit;

namespace ScreenRecorder.Tests;

/// <summary>
/// 录制启动回退链：硬编起不来时先换另一家可用的硬件编码器，最后才落 CPU 软编。
/// 以前是「NVENC 起不来 → 直接 x264」，核显明明还能硬编却被跳过。
/// </summary>
public class FfmpegRecorderFallbackTests
{
    private static readonly EncoderInfo Nvenc = new(EncoderType.NVENC, true);
    private static readonly EncoderInfo Qsv = new(EncoderType.QSV, true);
    private static readonly EncoderInfo Amf = new(EncoderType.AMF, true);
    private static readonly EncoderInfo Soft = new(EncoderType.Software, true);

    private static RecordingOptions Options(CaptureMode mode = CaptureMode.FullScreen) =>
        new() { CaptureMode = mode };

    [Fact]
    public void WithoutAlternates_KeepsOriginalChain()
    {
        var list = FfmpegRecorder.BuildAttempts(Options(), Nvenc);

        // ddagrab+完整 → ddagrab+兼容 → ddagrab+极简 → gdigrab+硬编 → gdigrab+软编
        Assert.Equal(5, list.Count);
        Assert.Equal(EncoderType.NVENC, list[0].encoder.Type);
        Assert.Equal(EncoderProfile.Compat, list[1].encoder.Profile);
        Assert.Equal(EncoderProfile.Minimal, list[2].encoder.Profile);
        Assert.Equal(CaptureMethod.GdiGrab, list[3].method);
        Assert.Equal(EncoderType.Software, list[4].encoder.Type);
    }

    /// <summary>
    /// 探测已经判定某块卡只吃兼容档后，启动就不该再撞一次注定失败的完整档
    /// （每次失败都要等首帧超时，白白拖慢开始录制）。
    /// </summary>
    [Fact]
    public void DetectedProfile_SkipsHigherProfiles()
    {
        var compatCard = Nvenc with { Profile = EncoderProfile.Compat };
        var list = FfmpegRecorder.BuildAttempts(Options(), compatCard);

        Assert.All(list.Where(a => a.encoder.Type == EncoderType.NVENC),
            a => Assert.NotEqual(EncoderProfile.Full, a.encoder.Profile));
        Assert.Equal(new[] { EncoderProfile.Compat, EncoderProfile.Minimal, EncoderProfile.Compat },
            list.Take(3).Select(a => a.encoder.Profile));
    }

    [Fact]
    public void WithAlternates_OtherVendorsComeBeforeCpu()
    {
        var list = FfmpegRecorder.BuildAttempts(Options(), Nvenc, new[] { Qsv, Amf });

        // 主编码器 3 档 + gdigrab 主档，然后 QSV(ddagrab/gdigrab + 极简档) + AMF(同) + CPU
        Assert.Equal(13, list.Count);
        Assert.All(list.Take(4), a => Assert.Equal(EncoderType.NVENC, a.encoder.Type));
        Assert.Equal(EncoderType.QSV, list[4].encoder.Type);
        Assert.Equal(CaptureMethod.DdaGrab, list[4].method);
        Assert.Equal(CaptureMethod.GdiGrab, list[5].method);
        Assert.Equal(EncoderType.AMF, list[8].encoder.Type);
        Assert.Equal(EncoderType.Software, list[^1].encoder.Type); // CPU 仍在最后
        Assert.Equal(CaptureMethod.GdiGrab, list[^1].method);
    }

    [Fact]
    public void Alternates_SkipSelfUnavailableAndSoftware()
    {
        var list = FfmpegRecorder.BuildAttempts(
            Options(), Nvenc,
            new[] { Nvenc, Qsv with { Available = false }, Soft });

        // 自己、不可用项、软编都不该进入备用链；只剩主编码器自己的 5 步
        Assert.DoesNotContain(list, a => a.encoder.Type is EncoderType.QSV or EncoderType.AMF);
        Assert.Equal(5, list.Count);
    }

    [Fact]
    public void WindowMode_StartsWithGdiGrab()
    {
        var list = FfmpegRecorder.BuildAttempts(Options(CaptureMode.Window), Nvenc, new[] { Qsv });

        // 窗口录制不用 ddagrab，备用硬编也只走 gdigrab
        Assert.All(list, a => Assert.Equal(CaptureMethod.GdiGrab, a.method));
        Assert.Equal(new[] { EncoderType.NVENC, EncoderType.NVENC, EncoderType.NVENC,
                             EncoderType.QSV, EncoderType.QSV, EncoderType.Software },
            list.Select(a => a.encoder.Type));
    }

    [Fact]
    public void SoftwareEncoder_HasNoHardwareFallback()
    {
        var list = FfmpegRecorder.BuildAttempts(Options(), Soft, new[] { Nvenc, Qsv });

        // 用户明确选 CPU / GIF 强制软编：只有 ddagrab → gdigrab 两步，不额外尝试任何硬件
        Assert.Equal(2, list.Count);
        Assert.All(list, a => Assert.Equal(EncoderType.Software, a.encoder.Type));
        Assert.Equal(CaptureMethod.DdaGrab, list[0].method);
        Assert.Equal(CaptureMethod.GdiGrab, list[1].method);
    }
}
