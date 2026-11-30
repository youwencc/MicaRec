using ScreenRecorder.Core.Encoders;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Core.Screen;
using Xunit;

namespace ScreenRecorder.Tests;

public class DetectionTests
{
    private const string EncoderListing = """
        Encoders:
         V..... = Video
         ------
         V....D libx264              libx264 H.264 / AVC / MPEG-4 AVC / MPEG-4 part 10 (codec h264)
         V....D h264_nvenc           NVIDIA NVENC H.264 encoder (codec h264)
         V....D h264_qsv             H.264 / AVC / MPEG-4 AVC / MPEG-4 part 10 (Intel Quick Sync Video acceleration) (codec h264)
         V....D h264_amf             AMD AMF H.264 Encoder (codec h264)
         A....D aac                  AAC (Advanced Audio Coding)
         S..... srt                  SubRip subtitle
        """;

    [Fact]
    public void ParseEncoderList_FindsVideoEncodersOnly()
    {
        var set = EncoderDetector.ParseEncoderList(EncoderListing);

        Assert.Contains("h264_nvenc", set);
        Assert.Contains("h264_qsv", set);
        Assert.Contains("h264_amf", set);
        Assert.Contains("libx264", set);
        Assert.DoesNotContain("aac", set);
        Assert.DoesNotContain("srt", set);
    }

    private static EncoderDetectionResult Result(params (EncoderType t, bool ok)[] items) =>
        new(items.Select(i => new EncoderInfo(i.t, i.ok)).ToList());

    [Fact]
    public void Best_FollowsPriority_NvencQsvAmfSoftware()
    {
        Assert.Equal(EncoderType.NVENC,
            Result((EncoderType.Software, true), (EncoderType.AMF, true), (EncoderType.QSV, true), (EncoderType.NVENC, true)).Best.Type);
        Assert.Equal(EncoderType.QSV,
            Result((EncoderType.NVENC, false), (EncoderType.QSV, true), (EncoderType.AMF, true), (EncoderType.Software, true)).Best.Type);
        Assert.Equal(EncoderType.AMF,
            Result((EncoderType.NVENC, false), (EncoderType.QSV, false), (EncoderType.AMF, true), (EncoderType.Software, true)).Best.Type);
        Assert.Equal(EncoderType.Software,
            Result((EncoderType.NVENC, false), (EncoderType.QSV, false), (EncoderType.AMF, false), (EncoderType.Software, true)).Best.Type);
    }

    [Fact]
    public void MultiGpu_AllowsManualSwitchToQsv()
    {
        var r = Result((EncoderType.NVENC, true), (EncoderType.QSV, true), (EncoderType.AMF, false), (EncoderType.Software, true));

        Assert.True(r.IsMultiGpu);
        Assert.Equal(EncoderType.NVENC, r.Resolve(EncoderPreference.Auto).Type);   // 默认独显
        Assert.Equal(EncoderType.QSV, r.Resolve(EncoderPreference.QSV).Type);      // 手动切到核显
    }

    [Fact]
    public void UnavailablePreference_FallsBackToBest()
    {
        var r = Result((EncoderType.NVENC, true), (EncoderType.AMF, false), (EncoderType.Software, true));
        Assert.Equal(EncoderType.NVENC, r.Resolve(EncoderPreference.AMF).Type);
    }

    [Fact]
    public void NoHardware_IsNotMultiGpu_AndBestIsSoftware()
    {
        var r = Result((EncoderType.NVENC, false), (EncoderType.Software, true));
        Assert.False(r.HasHardware);
        Assert.False(r.IsMultiGpu);
        Assert.False(r.Best.IsHardware);
    }

    [Fact]
    public void ParseVideoDevices_ModernFormat()
    {
        const string stderr = """
            [dshow @ 000001] "Integrated Camera" (video)
            [dshow @ 000001]   Alternative name "@device_pnp_\\?\usb#vid_0c45"
            [dshow @ 000001] "Microphone (Realtek)" (audio)
            [dshow @ 000001]   Alternative name "@device_cm_{33D9A762}"
            """;

        Assert.Equal(new[] { "Integrated Camera" }, CameraEnumerator.ParseVideoDevices(stderr));
    }

    [Fact]
    public void ParseVideoDevices_LegacySectionFormat()
    {
        const string stderr = """
            [dshow @ 0000] DirectShow video devices
            [dshow @ 0000]  "USB Webcam"
            [dshow @ 0000]     Alternative name "@device_pnp_x"
            [dshow @ 0000] DirectShow audio devices
            [dshow @ 0000]  "Line In"
            """;

        Assert.Equal(new[] { "USB Webcam" }, CameraEnumerator.ParseVideoDevices(stderr));
    }

    // 本机 i5-1035G7（Ice Lake / Gen11）实测 av1_qsv 的原始报错：
    // 没有 AV1 硬编单元时，ffmpeg 打开编码器就失败，报错却写的是“参数可能不对”，极易误导。
    private const string Av1OpenFailure =
        "[vost#0:0/av1_qsv @ 000001b0655435c0] Error while opening encoder - maybe incorrect parameters such as bit_rate, rate, width or height.";

    [Fact]
    public void InitFailure_IsRecognized()
    {
        Assert.True(EncoderDetector.IsInitFailure(Av1OpenFailure));
        Assert.False(EncoderDetector.IsInitFailure("Cannot load nvcuda.dll"));
        Assert.False(EncoderDetector.IsInitFailure(null));
    }

    [Fact]
    public void DescribeFailure_Av1OnUnsupportedGpu_ExplainsHardwareRequirement()
    {
        var detail = EncoderDetector.DescribeFailure(EncoderType.QSV, VideoCodec.Av1, Av1OpenFailure);

        Assert.NotNull(detail);
        Assert.Contains("AV1", detail!);
        Assert.Contains("Arc", detail!);
        // 不能再把 ffmpeg 的“参数可能不对”原样丢给用户
        Assert.DoesNotContain("incorrect parameters", detail!);
    }

    [Fact]
    public void DescribeFailure_MissingDriver_StillPointsToDriver()
    {
        var detail = EncoderDetector.DescribeFailure(
            EncoderType.NVENC, VideoCodec.H264, "Cannot load nvcuda.dll");

        Assert.NotNull(detail);
        Assert.Contains("NVIDIA", detail!);
    }

    [Fact]
    public void DescribeFailure_UnknownError_IsPassedThrough()
    {
        const string raw = "Conversion failed!";

        Assert.Equal(raw, EncoderDetector.DescribeFailure(EncoderType.Software, VideoCodec.H264, raw));
    }
}
