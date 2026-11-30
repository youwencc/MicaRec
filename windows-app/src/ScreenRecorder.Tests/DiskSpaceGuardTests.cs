using ScreenRecorder.Core.Infrastructure;
using ScreenRecorder.Core.Models;
using Xunit;

namespace ScreenRecorder.Tests;

/// <summary>
/// 磁盘余量预检 / 低水位的判定规则回归。
/// 这些数值直接决定"能不能开始录"，改阈值前先看这些断言，避免一不小心把正常录制拦死。
/// </summary>
public class DiskSpaceGuardTests
{
    [Fact]
    public void Estimate_HighQuality_IsLargerThanBalanced_AndBalancedLargerThanCompact()
    {
        var high = DiskSpaceGuard.EstimateBytesPerMinute(ContainerFormat.Mp4, QualityPreset.High, 30);
        var balanced = DiskSpaceGuard.EstimateBytesPerMinute(ContainerFormat.Mp4, QualityPreset.Balanced, 30);
        var compact = DiskSpaceGuard.EstimateBytesPerMinute(ContainerFormat.Mp4, QualityPreset.Compact, 30);

        Assert.True(high > balanced, $"高质量({high}) 应大于均衡({balanced})");
        Assert.True(balanced > compact, $"均衡({balanced}) 应大于小体积({compact})");
    }

    [Fact]
    public void Estimate_60Fps_IsLargerThan30Fps()
    {
        var fps30 = DiskSpaceGuard.EstimateBytesPerMinute(ContainerFormat.Mp4, QualityPreset.Balanced, 30);
        var fps60 = DiskSpaceGuard.EstimateBytesPerMinute(ContainerFormat.Mp4, QualityPreset.Balanced, 60);

        Assert.True(fps60 > fps30);
        // 60 帧按 1.8 倍折算：允许 1.7–1.9 的区间，避免以后改系数时断言过死
        Assert.InRange((double)fps60 / fps30, 1.7, 1.9);
    }

    [Fact]
    public void Estimate_Gif_IsSmallerThanAnyMp4Quality()
    {
        var gif = DiskSpaceGuard.EstimateBytesPerMinute(ContainerFormat.Gif, QualityPreset.High, 30);
        var mp4 = DiskSpaceGuard.EstimateBytesPerMinute(ContainerFormat.Mp4, QualityPreset.Compact, 30);

        Assert.True(gif < mp4);
    }

    [Fact]
    public void Estimate_Balanced1080p30_StaysInPlausibleRange()
    {
        // 9 Mbps → 约 67MB/分钟；给一个宽容区间，防止有人把系数改成数量级错误
        var bytes = DiskSpaceGuard.EstimateBytesPerMinute(ContainerFormat.Mp4, QualityPreset.Balanced, 30);
        Assert.InRange(bytes, 50L * 1024 * 1024, 90L * 1024 * 1024);
    }

    [Fact]
    public void RequiredBytes_IsNeverBelowMinReserve()
    {
        // GIF 体积很小，但预检仍要求 600MB 底线
        var required = DiskSpaceGuard.RequiredBytes(ContainerFormat.Gif, QualityPreset.Compact, 30);
        Assert.Equal(DiskSpaceGuard.MinReserveBytes, required);
    }

    [Fact]
    public void RequiredBytes_CoversThreeMinutesOfHighQuality()
    {
        var perMinute = DiskSpaceGuard.EstimateBytesPerMinute(ContainerFormat.Mp4, QualityPreset.High, 60);
        var required = DiskSpaceGuard.RequiredBytes(ContainerFormat.Mp4, QualityPreset.High, 60);

        Assert.Equal(perMinute * DiskSpaceGuard.ReserveMinutes, required);
    }

    [Theory]
    [InlineData(0L, false)]
    [InlineData(100L * 1024 * 1024, false)]
    [InlineData(599L * 1024 * 1024, false)]
    [InlineData(600L * 1024 * 1024, true)]
    [InlineData(50L * 1024 * 1024 * 1024, true)]
    public void HasRoom_ComparesAgainstRequired(long availableBytes, bool expected)
    {
        var has = DiskSpaceGuard.HasRoom(availableBytes, ContainerFormat.Gif, QualityPreset.Compact, 30, out var required);

        Assert.Equal(expected, has);
        Assert.Equal(DiskSpaceGuard.MinReserveBytes, required);
    }

    [Theory]
    [InlineData(0L, true)]
    [InlineData(299L * 1024 * 1024, true)]
    [InlineData(300L * 1024 * 1024, true)]
    [InlineData(301L * 1024 * 1024, false)]
    [InlineData(10L * 1024 * 1024 * 1024, false)]
    public void IsLow_UsesLowWaterMark(long availableBytes, bool expected)
    {
        Assert.Equal(expected, DiskSpaceGuard.IsLow(availableBytes));
    }

    [Fact]
    public void LowWater_IsLowerThanMinReserve()
    {
        // 低水位必须明显低于预检门槛，否则一开录就会立刻被判定"空间不足"而自动停止
        Assert.True(DiskSpaceGuard.LowWaterBytes < DiskSpaceGuard.MinReserveBytes);
    }
}
