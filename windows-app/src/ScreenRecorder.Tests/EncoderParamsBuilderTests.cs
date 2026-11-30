using ScreenRecorder.Core.Encoders;
using ScreenRecorder.Core.Models;
using Xunit;

namespace ScreenRecorder.Tests;

public class EncoderParamsBuilderTests
{
    private static string Build(EncoderType type, VideoCodec codec = VideoCodec.H264,
        QualityPreset quality = QualityPreset.Balanced, int fps = 30,
        EncoderProfile profile = EncoderProfile.Full) =>
        EncoderParamsBuilder.Build(type, codec, quality, fps, profile);

    // ─────────────────────────── H.264 ───────────────────────────

    [Fact]
    public void Nvenc_Balanced_UsesRecommendedPreset()
    {
        var p = Build(EncoderType.NVENC);

        Assert.Contains("-c:v h264_nvenc", p);
        Assert.Contains("-preset p5", p);
        Assert.Contains("-tune hq", p);
        Assert.Contains("-rc vbr", p);
        Assert.Contains("-cq 23", p);
        Assert.Contains("-b:v 0", p);               // 关键：避免默认码率上限
        Assert.Contains("-spatial-aq 1", p);
        Assert.Contains("-temporal-aq 1", p);
        Assert.Contains("-rc-lookahead 16", p);
        Assert.Contains("-bf 3 -b_ref_mode middle", p);
        Assert.Contains("-g 60", p);
    }

    [Fact]
    public void Nvenc_CompatProfile_DropsBRefMode()
    {
        var p = Build(EncoderType.NVENC, profile: EncoderProfile.Compat);

        Assert.DoesNotContain("b_ref_mode", p);
        Assert.DoesNotContain("spatial-aq", p);   // 兼容档同时去掉旧卡可能拒绝的 AQ / lookahead
        Assert.DoesNotContain("rc-lookahead", p);
        Assert.Contains("-bf 2", p);
    }

    /// <summary>Kepler / Maxwell 1（GTX 600/700、750）连 B 帧都没有，必须能降到只剩必需项。</summary>
    [Fact]
    public void Nvenc_MinimalProfile_KeepsOnlyEssentials()
    {
        var p = Build(EncoderType.NVENC, profile: EncoderProfile.Minimal);

        Assert.Contains("-c:v h264_nvenc", p);
        Assert.Contains("-b:v 0", p);
        Assert.Contains("-cq 23", p);
        Assert.DoesNotContain("-bf", p);
        Assert.DoesNotContain("b_ref_mode", p);
        Assert.DoesNotContain("-tune", p);
        Assert.DoesNotContain("aq", p);
        Assert.DoesNotContain("lookahead", p);
        Assert.Contains("-preset p4", p);          // 单遍，老 NVENC 上比 p5 稳
    }

    /// <summary>回归：FFmpeg 7.1+ 只认连字符写法，下划线写法会让 h264_nvenc 直接“Unrecognized option”。</summary>
    [Fact]
    public void Nvenc_NeverUsesUnderscoreAqOptionNames()
    {
        foreach (var codec in Enum.GetValues<VideoCodec>())
        foreach (var profile in Enum.GetValues<EncoderProfile>())
        {
            var p = Build(EncoderType.NVENC, codec, profile: profile);
            Assert.DoesNotContain("_aq", p);
        }
    }

    [Fact]
    public void Qsv_UsesGlobalQualityMediumPresetAndLowPower()
    {
        var p = Build(EncoderType.QSV);

        Assert.Contains("-c:v h264_qsv", p);
        Assert.Contains("-preset medium", p);       // 低占用：不再用 slower + look_ahead
        Assert.Contains("-low_power 1", p);         // VDENC 低功耗引擎，进一步降占用
        Assert.Contains("-global_quality 23", p);
        Assert.DoesNotContain("look_ahead", p);
    }

    [Fact]
    public void Qsv_CompatProfile_DropsLookAheadAndLowPower()
    {
        var p = Build(EncoderType.QSV, profile: EncoderProfile.Compat);
        Assert.DoesNotContain("look_ahead", p);
        Assert.DoesNotContain("low_power", p);      // 旧驱动可能不支持 VDENC
    }

    /// <summary>老核显对 high profile 支持不完整，最低档连 profile 都不指定。</summary>
    [Fact]
    public void Qsv_MinimalProfile_DropsProfileToo()
    {
        var p = Build(EncoderType.QSV, profile: EncoderProfile.Minimal);
        Assert.DoesNotContain("low_power", p);
        Assert.DoesNotContain("-profile:v", p);
        Assert.Contains("-global_quality 23", p);
    }

    /// <summary>老 GCN / APU 上 AMF 的 -quality 与 -profile 都可能触发 Init 失败，需要逐级瘦身。</summary>
    [Fact]
    public void Amf_Profiles_ShrinkStepByStep()
    {
        var full = Build(EncoderType.AMF);
        Assert.Contains("-quality quality", full);
        Assert.Contains("-profile:v high", full);

        var compat = Build(EncoderType.AMF, profile: EncoderProfile.Compat);
        Assert.DoesNotContain("-quality", compat);
        Assert.DoesNotContain("-profile:v", compat);
        Assert.Contains("-usage transcoding", compat);
        Assert.Contains("-rc cqp", compat);

        var minimal = Build(EncoderType.AMF, profile: EncoderProfile.Minimal);
        Assert.DoesNotContain("-usage", minimal);
        Assert.DoesNotContain("-profile:v", minimal);
        Assert.Contains("-qp_i 23 -qp_p 25", minimal);
    }

    // ─────────────────────────── HEVC ───────────────────────────

    /// <summary>
    /// hevc_nvenc 的 profile 只有 main / main10 / rext（已用 `ffmpeg -h encoder=hevc_nvenc` 核对），
    /// 沿用 H.264 的 high 会被判为无效值并直接失败。
    /// </summary>
    [Fact]
    public void HevcNvenc_UsesMainProfileNotHigh()
    {
        var p = Build(EncoderType.NVENC, VideoCodec.Hevc);

        Assert.Contains("-c:v hevc_nvenc", p);
        Assert.Contains("-profile:v main", p);
        Assert.DoesNotContain("-profile:v high", p);
        Assert.Contains("-cq 23", p);
        Assert.Contains("-b:v 0", p);
    }

    [Fact]
    public void Hevc_AllVendors_UseMatchingEncoderNames()
    {
        Assert.Contains("-c:v hevc_qsv", Build(EncoderType.QSV, VideoCodec.Hevc));
        Assert.Contains("-c:v hevc_amf", Build(EncoderType.AMF, VideoCodec.Hevc));
        Assert.Contains("-c:v libx265", Build(EncoderType.Software, VideoCodec.Hevc));
    }

    [Fact]
    public void HevcQsv_UsesMainProfile()
    {
        Assert.Contains("-profile:v main", Build(EncoderType.QSV, VideoCodec.Hevc));
        Assert.Contains("-profile:v main", Build(EncoderType.AMF, VideoCodec.Hevc));
    }

    /// <summary>x265 没有 zerolatency 这个 tune（那是 x264 的），给了会被忽略或报错。</summary>
    [Fact]
    public void HevcSoftware_UsesLibx265WithoutX264Tune()
    {
        var p = Build(EncoderType.Software, VideoCodec.Hevc);

        Assert.Contains("-c:v libx265", p);
        Assert.Contains("-preset veryfast", p);
        Assert.Contains("-crf 23", p);
        Assert.DoesNotContain("zerolatency", p);
    }

    // ─────────────────────────── AV1 ───────────────────────────

    /// <summary>
    /// av1_nvenc **没有 -profile 选项**（`ffmpeg -h encoder=av1_nvenc` 里找不到），
    /// 给它传 -profile:v 会直接 "Unrecognized option"，和当年 AQ 下划线同一个坑。
    /// </summary>
    [Fact]
    public void Av1Nvenc_NeverSetsProfile()
    {
        foreach (var profile in Enum.GetValues<EncoderProfile>())
            Assert.DoesNotContain("-profile:v", Build(EncoderType.NVENC, VideoCodec.Av1, profile: profile));
    }

    [Fact]
    public void Av1_AllVendors_UseMatchingEncoderNames()
    {
        Assert.Contains("-c:v av1_nvenc", Build(EncoderType.NVENC, VideoCodec.Av1));
        Assert.Contains("-c:v av1_qsv", Build(EncoderType.QSV, VideoCodec.Av1));
        Assert.Contains("-c:v av1_amf", Build(EncoderType.AMF, VideoCodec.Av1));
    }

    /// <summary>AV1 的 CPU 软编只有 libaom-av1，实时录屏跑不动，因此退化成 H.264 软编。</summary>
    [Fact]
    public void Av1Software_FallsBackToH264()
    {
        var p = Build(EncoderType.Software, VideoCodec.Av1);
        Assert.Contains("-c:v libx264", p);
        Assert.DoesNotContain("av1", p);
    }

    // ─────────────────────────── 通用 ───────────────────────────

    [Theory]
    [InlineData(QualityPreset.High, 20)]
    [InlineData(QualityPreset.Balanced, 23)]
    [InlineData(QualityPreset.Compact, 26)]
    public void QualityMapping_MatchesAllEncoders(QualityPreset quality, int q)
    {
        Assert.Equal(q, quality.ToQValue());
        Assert.Contains($"-cq {q}", Build(EncoderType.NVENC, VideoCodec.H264, quality));
        Assert.Contains($"-global_quality {q}", Build(EncoderType.QSV, VideoCodec.H264, quality));
        Assert.Contains($"-qp_i {q} -qp_p {q + 2}", Build(EncoderType.AMF, VideoCodec.H264, quality));
        Assert.Contains($"-crf {q}", Build(EncoderType.Software, VideoCodec.H264, quality));
        // 新格式沿用同一套质量档位
        Assert.Contains($"-cq {q}", Build(EncoderType.NVENC, VideoCodec.Hevc, quality));
        Assert.Contains($"-cq {q}", Build(EncoderType.NVENC, VideoCodec.Av1, quality));
    }

    [Fact]
    public void Software_UsesX264VeryFast()
    {
        var p = Build(EncoderType.Software, fps: 60);

        Assert.Contains("-c:v libx264 -preset veryfast -crf 23", p);
        Assert.Contains("-tune zerolatency", p);
        Assert.Contains("-g 120", p);
    }

    [Fact]
    public void Software_IsIdenticalAcrossProfiles()
    {
        var a = Build(EncoderType.Software);
        foreach (var profile in Enum.GetValues<EncoderProfile>())
            Assert.Equal(a, Build(EncoderType.Software, profile: profile));
    }

    /// <summary>所有 厂商 × 格式 × 档位 组合都不能产生空参数（空 token 会让 ArgumentList 多出一个空参数）。</summary>
    [Fact]
    public void BuildArgs_HasNoEmptyTokens()
    {
        foreach (var type in Enum.GetValues<EncoderType>())
        foreach (var codec in Enum.GetValues<VideoCodec>())
        foreach (var profile in Enum.GetValues<EncoderProfile>())
        {
            var args = EncoderParamsBuilder.BuildArgs(type, codec, QualityPreset.Balanced, 30, profile);
            Assert.All(args, a => Assert.False(string.IsNullOrWhiteSpace(a)));
        }
    }

    /// <summary>参数里 -c:v 必须和 EncoderInfo.FfmpegName 一致，否则命令和检测会对不上。</summary>
    [Fact]
    public void EncoderName_MatchesEncoderInfoFfmpegName()
    {
        foreach (var type in Enum.GetValues<EncoderType>())
        foreach (var codec in Enum.GetValues<VideoCodec>())
        {
            var expected = new EncoderInfo(type, true, codec).FfmpegName;
            Assert.Contains($"-c:v {expected}", Build(type, codec));
        }
    }
}
