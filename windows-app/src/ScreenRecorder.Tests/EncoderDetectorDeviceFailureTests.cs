using ScreenRecorder.Core.Encoders;
using Xunit;

namespace ScreenRecorder.Tests;

/// <summary>
/// 没有对应显卡时探测不该把三档都跑一遍——设备级错误换任何参数都一样失败。
/// 实测无 NVIDIA 卡的机器上 h264_nvenc 报 "Cannot load nvcuda.dll"（约 450ms 秒退）；
/// 驱动过旧的机器上报 "The minimum required Nvidia driver for nvenc is …"，同样换档无用。
/// </summary>
public class EncoderDetectorDeviceFailureTests
{
    [Theory]
    [InlineData("Cannot load nvcuda.dll")]
    [InlineData("Cannot load amfrt64.dll")]
    [InlineData("DLL amfrt64.dll failed to open")]
    [InlineData("The minimum required Nvidia driver for nvenc is 580.65. Please install a newer driver.")]
    [InlineData("No capable devices found")]
    [InlineData("Error initializing the MFX video core")]
    [InlineData("Device creation failed: -2")]
    [InlineData("Failed to open the D3D11 device")]
    public void DeviceLevelErrors_AreRecognized(string error) =>
        Assert.True(EncoderDetector.IsDeviceLevelFailure(error));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Unrecognized option")]
    [InlineData("Selected ratecontrol mode is unsupported")]
    [InlineData("Error while opening encoder - maybe incorrect parameters")]
    public void ParameterLevelErrors_AreNot(string? error) =>
        Assert.False(EncoderDetector.IsDeviceLevelFailure(error));
}

/// <summary>
/// 设置界面显示的是探测失败原因，取最后一行会拿到毫无信息量的
/// "Nothing was written into output file"，真正原因在前面几行。
/// </summary>
public class EncoderDetectorErrorLineTests
{
    [Fact]
    public void PicksRealCauseInsteadOfLastLine()
    {
        const string stderr = """
            [h264_nvenc @ 000001835ecf1940] Cannot load nvcuda.dll
            [vost#0:0/h264_nvenc @ 000001835ecf0700] [enc:h264_nvenc @ 000001835cf71640] Error while opening encoder
            [vf#0:0 @ 000001835ed781c0] Error sending frames to consumers: Operation not permitted
            [out#0/null @ 000001835ed781c0] Nothing was written into output file, because at least one of its streams received no packets.
            """;

        Assert.Equal("[h264_nvenc @ 000001835ecf1940] Cannot load nvcuda.dll",
            EncoderDetector.PickErrorLine(stderr));
    }

    [Fact]
    public void PicksDriverVersionHintOverLastLine()
    {
        // FFmpeg 9 驱动过旧的报错不含 cannot/failed/error 等关键词，
        // 缺了 "required" 关键词时会 fallback 到废话行
        const string stderr = """
            [h264_nvenc @ 000001835ecf1940] The minimum required Nvidia driver for nvenc is 580.65.
            [vost#0:0/h264_nvenc @ 000001835ecf0700] [enc:h264_nvenc @ 000001835cf71640] Error while opening encoder
            [out#0/null @ 000001835ed781c0] Nothing was written into output file, because at least one of its streams received no packets.
            """;

        Assert.Contains("minimum required", EncoderDetector.PickErrorLine(stderr));
    }

    [Fact]
    public void FallsBackToLastLineWhenNothingInformative()
    {
        Assert.Equal("plain last line", EncoderDetector.PickErrorLine("first\nplain last line"));
        Assert.Null(EncoderDetector.PickErrorLine("   \n  "));
    }
}

/// <summary>
/// 设备级失败原因要翻译成用户能行动的提示（"请安装/升级显卡驱动"），
/// 未匹配的错误原样返回，保留排障信息。
/// </summary>
public class LocalizeDeviceReasonTests
{
    [Theory]
    [InlineData("Cannot load nvcuda.dll", "det.reason.nvcuda")]
    [InlineData("DLL amfrt64.dll failed to open", "det.reason.amfrt")]
    [InlineData("The minimum required Nvidia driver for nvenc is 580.65", "det.reason.nvold")]
    [InlineData("Error initializing the MFX video core", "det.reason.qsv")]
    public void DeviceErrors_AreLocalized(string error, string locKey) =>
        Assert.Equal(ScreenRecorder.Core.Localization.Loc.T(locKey),
            EncoderDetector.LocalizeDeviceReason(error));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Selected ratecontrol mode is unsupported")]
    [InlineData("Error while opening encoder - maybe incorrect parameters")]
    public void UnknownErrors_StayVerbatim(string? error) =>
        Assert.Equal(error, EncoderDetector.LocalizeDeviceReason(error));
}
