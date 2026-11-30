using ScreenRecorder.Core.Models;
using ScreenRecorder.Core.Recorders;
using Xunit;

namespace ScreenRecorder.Tests;

public class FfmpegCommandBuilderTests
{
    private static RecordingOptions Options(Action<RecordingOptions>? tweak = null)
    {
        var o = new RecordingOptions
        {
            CaptureMode = CaptureMode.FullScreen,
            MonitorIndex = 0,
            MonitorBounds = new RegionRect(0, 0, 1920, 1080),
            CaptureSystemAudio = false,
            CaptureMicrophone = false,
            Fps = 30,
            Quality = QualityPreset.Balanced
        };
        tweak?.Invoke(o);
        return o;
    }

    private static string FilterOf(FfmpegCommand c)
    {
        var i = c.Args.ToList().IndexOf("-filter_complex");
        Assert.True(i >= 0, "缺少 -filter_complex");
        return c.Args[i + 1];
    }

    private static readonly AudioInputSpec Sys = new(@"\\.\pipe\sys", "f32le", 48000, 2);
    private static readonly AudioInputSpec Mic = new(@"\\.\pipe\mic", "f32le", 48000, 1);

    [Fact]
    public void Nvenc_Ddagrab_IsZeroCopy()
    {
        var cmd = FfmpegCommandBuilder.Build(Options(), new EncoderInfo(EncoderType.NVENC, true),
            CaptureMethod.DdaGrab, Array.Empty<AudioInputSpec>(), "out.mkv");

        Assert.Equal(CaptureMethod.DdaGrab, cmd.Method);
        Assert.Equal("ddagrab=output_idx=0:framerate=30:draw_mouse=1[v]", FilterOf(cmd));
        Assert.Contains("-init_hw_device", cmd.Args);
        Assert.DoesNotContain("hwdownload", FilterOf(cmd));
        Assert.Equal("out.mkv", cmd.Args[^1]);
    }

    [Fact]
    public void Ddagrab_IsALavfiFilterNotAnInputDevice()
    {
        var cmd = FfmpegCommandBuilder.Build(Options(), new EncoderInfo(EncoderType.NVENC, true),
            CaptureMethod.DdaGrab, Array.Empty<AudioInputSpec>(), "out.mkv");

        Assert.DoesNotContain("ddagrab", cmd.Args.Where(a => a != FilterOf(cmd)));
    }

    [Fact]
    public void Qsv_Ddagrab_MapsToQsvDevice()
    {
        var cmd = FfmpegCommandBuilder.Build(Options(), new EncoderInfo(EncoderType.QSV, true),
            CaptureMethod.DdaGrab, Array.Empty<AudioInputSpec>(), "out.mkv");

        Assert.Contains("hwmap=derive_device=qsv,format=qsv[v]", FilterOf(cmd));
    }

    [Fact]
    public void Software_Ddagrab_DownloadsFramesToSystemMemory()
    {
        var cmd = FfmpegCommandBuilder.Build(Options(), EncoderInfo.SoftwareFallback,
            CaptureMethod.DdaGrab, Array.Empty<AudioInputSpec>(), "out.mkv");

        var f = FilterOf(cmd);
        Assert.Contains("hwdownload,format=bgra", f);
        Assert.Contains("format=yuv420p[v]", f); // 明确 4:2:0，避免 high profile + yuv444 失败
    }

    [Fact]
    public void Region_AddsCropOptionsToDdagrab_AndKeepsEvenSize()
    {
        var cmd = FfmpegCommandBuilder.Build(
            Options(o => { o.CaptureMode = CaptureMode.Region; o.Region = new RegionRect(100, 200, 801, 601); }),
            new EncoderInfo(EncoderType.NVENC, true), CaptureMethod.DdaGrab, Array.Empty<AudioInputSpec>(), "out.mkv");

        Assert.Contains(":video_size=800x600:offset_x=100:offset_y=200", FilterOf(cmd));
    }

    [Fact]
    public void Region_Gdigrab_OffsetsAreRelativeToVirtualDesktop()
    {
        var cmd = FfmpegCommandBuilder.Build(
            Options(o =>
            {
                o.CaptureMode = CaptureMode.Region;
                o.MonitorBounds = new RegionRect(1920, 0, 1920, 1080);
                o.Region = new RegionRect(100, 50, 640, 360);
            }),
            new EncoderInfo(EncoderType.NVENC, true), CaptureMethod.GdiGrab, Array.Empty<AudioInputSpec>(), "out.mkv");

        var a = cmd.Args.ToList();
        Assert.Equal("2020", a[a.IndexOf("-offset_x") + 1]);
        Assert.Equal("50", a[a.IndexOf("-offset_y") + 1]);
        Assert.Equal("640x360", a[a.IndexOf("-video_size") + 1]);
    }

    [Fact]
    public void WindowMode_AlwaysUsesGdigrabWithHwnd()
    {
        var cmd = FfmpegCommandBuilder.Build(
            Options(o => { o.CaptureMode = CaptureMode.Window; o.WindowHandle = 0x1A2B; }),
            new EncoderInfo(EncoderType.NVENC, true), CaptureMethod.DdaGrab, Array.Empty<AudioInputSpec>(), "out.mkv");

        Assert.Equal(CaptureMethod.GdiGrab, cmd.Method);
        Assert.Contains("gdigrab", cmd.Args);
        Assert.Contains("hwnd=0x1A2B", cmd.Args);
        Assert.Contains("crop=trunc(iw/2)*2:trunc(ih/2)*2", FilterOf(cmd));
    }

    [Fact]
    public void TwoAudioSources_AreMixedThroughPipes()
    {
        var cmd = FfmpegCommandBuilder.Build(Options(), new EncoderInfo(EncoderType.NVENC, true),
            CaptureMethod.DdaGrab, new[] { Sys, Mic }, "out.mkv");

        var f = FilterOf(cmd);
        Assert.Contains(@"\\.\pipe\sys", cmd.Args);
        Assert.Contains(@"\\.\pipe\mic", cmd.Args);
        Assert.Contains("[0:a]aresample=async=1:first_pts=0[s1]", f);   // ddagrab 没有视频输入，音频从 0 开始编号
        Assert.Contains("[1:a]aresample=async=1:first_pts=0[s2]", f);
        Assert.Contains("[s1][s2]amix=inputs=2", f);
        Assert.Contains("-c:a", cmd.Args);
    }

    [Fact]
    public void Gdigrab_ShiftsAudioInputIndexes()
    {
        var cmd = FfmpegCommandBuilder.Build(Options(), new EncoderInfo(EncoderType.NVENC, true),
            CaptureMethod.GdiGrab, new[] { Sys }, "out.mkv");

        Assert.Contains("[1:a]aresample=async=1:first_pts=0[a]", FilterOf(cmd));
    }

    [Fact]
    public void Camera_IsOverlaidOnCpuFrames()
    {
        var cmd = FfmpegCommandBuilder.Build(
            Options(o => { o.CaptureCamera = true; o.CameraDeviceName = "Integrated Camera"; }),
            new EncoderInfo(EncoderType.NVENC, true), CaptureMethod.DdaGrab, new[] { Sys }, "out.mkv");

        var f = FilterOf(cmd);
        Assert.Contains("video=Integrated Camera", cmd.Args);
        Assert.Contains("hwdownload", f);
        Assert.Contains("[base][cam]overlay=", f);
        Assert.Contains("format=nv12[v]", f);          // 叠加后转回硬编偏好的 nv12
        Assert.Contains("[1:a]", f);                   // 摄像头占用输入 0，音频是输入 1
    }

    [Theory]
    [InlineData(EncoderProfile.Compat)]
    [InlineData(EncoderProfile.Minimal)]
    public void Profile_IsPassedToEncoderArgs(EncoderProfile profile)
    {
        var cmd = FfmpegCommandBuilder.Build(Options(), new EncoderInfo(EncoderType.NVENC, true, VideoCodec.H264, profile),
            CaptureMethod.DdaGrab, Array.Empty<AudioInputSpec>(), "out.mkv");

        Assert.DoesNotContain("-b_ref_mode", cmd.Args);
        Assert.DoesNotContain("spatial-aq", cmd.Args);
    }

    /// <summary>编码格式必须一路传到 ffmpeg 的 -c:v，否则界面选了 HEVC 实际还是 H.264。</summary>
    [Theory]
    [InlineData(VideoCodec.H264, "h264_nvenc")]
    [InlineData(VideoCodec.Hevc, "hevc_nvenc")]
    [InlineData(VideoCodec.Av1, "av1_nvenc")]
    public void Codec_IsPassedToEncoderArgs(VideoCodec codec, string expected)
    {
        var cmd = FfmpegCommandBuilder.Build(Options(), new EncoderInfo(EncoderType.NVENC, true, codec),
            CaptureMethod.DdaGrab, Array.Empty<AudioInputSpec>(), "out.mkv");

        Assert.Contains("-c:v", cmd.Args);
        Assert.Contains(expected, cmd.Args);
    }

    /// <summary>AV1 的 codec tag 只在最终封装 MP4 时加，分段（MKV）不该带。</summary>
    [Fact]
    public void SegmentCommand_DoesNotSetMp4Tag()
    {
        var cmd = FfmpegCommandBuilder.Build(Options(), new EncoderInfo(EncoderType.NVENC, true, VideoCodec.Hevc),
            CaptureMethod.DdaGrab, Array.Empty<AudioInputSpec>(), "seg001.mkv");

        Assert.DoesNotContain("-tag:v", cmd.Args);
    }

    [Fact]
    public void DisplayString_QuotesFilterGraph()
    {
        var cmd = FfmpegCommandBuilder.Build(Options(), new EncoderInfo(EncoderType.NVENC, true),
            CaptureMethod.DdaGrab, Array.Empty<AudioInputSpec>(), "C:\\My Videos\\out.mkv");

        Assert.StartsWith("ffmpeg ", cmd.ToDisplayString());
        Assert.Contains("\"C:\\My Videos\\out.mkv\"", cmd.ToDisplayString());
    }
}
