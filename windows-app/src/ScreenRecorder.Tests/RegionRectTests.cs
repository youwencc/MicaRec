using ScreenRecorder.Core.Models;
using Xunit;

namespace ScreenRecorder.Tests;

/// <summary>
/// RegionRect.ClampTo：设置文件里记住的区域是物理像素，换分辨率 / 改缩放 / 换显示器之后
/// 可能落到屏幕外。回填前必须先裁进当前屏幕，否则 ffmpeg 会拿到越界尺寸直接报错。
/// </summary>
public class RegionRectTests
{
    private static readonly RegionRect Screen = new(0, 0, 1920, 1080);

    [Fact]
    public void InsideScreen_IsKeptUnchanged()
    {
        var r = new RegionRect(660, 390, 480, 400);

        Assert.Equal(r, r.ClampTo(Screen));
    }

    [Fact]
    public void PartiallyOutside_IsCroppedToScreenEdge()
    {
        // 右下角越界：1800+300 > 1920，1000+300 > 1080
        var r = new RegionRect(1800, 1000, 300, 300).ClampTo(Screen);

        Assert.Equal(new RegionRect(1800, 1000, 120, 80), r);
    }

    [Fact]
    public void NegativeOrigin_IsMovedToZero()
    {
        // 换到更小的屏幕后左上角变负
        var r = new RegionRect(-200, -100, 800, 600).ClampTo(Screen);

        Assert.Equal(new RegionRect(0, 0, 800, 600), r);
    }

    [Fact]
    public void FullyOutside_ReturnsEmpty()
    {
        var r = new RegionRect(3000, 2000, 640, 480).ClampTo(Screen);

        Assert.True(r.IsEmpty);
    }

    [Fact]
    public void SmallRemainder_IsTreatedAsEmpty()
    {
        // 只剩 8px 宽：yuv420 下没有意义，按无效处理让界面提示重新框选
        var r = new RegionRect(1912, 100, 480, 400).ClampTo(Screen, minSize: 16);

        Assert.True(r.IsEmpty);
    }

    [Fact]
    public void OddSize_IsMadeEven()
    {
        var r = new RegionRect(10, 20, 481, 399).ClampTo(Screen);

        Assert.Equal(480, r.Width);
        Assert.Equal(398, r.Height);
        Assert.Equal(10, r.X);
        Assert.Equal(20, r.Y);
    }

    [Fact]
    public void EmptySourceOrScreen_ReturnsEmpty()
    {
        Assert.True(new RegionRect(0, 0, 0, 0).ClampTo(Screen).IsEmpty);
        Assert.True(new RegionRect(10, 10, 400, 300).ClampTo(default).IsEmpty);
    }

    [Fact]
    public void CustomMinSize_AllowsSmallRegion()
    {
        var r = new RegionRect(0, 0, 12, 12).ClampTo(Screen, minSize: 8);

        Assert.Equal(new RegionRect(0, 0, 12, 12), r);
    }
}
