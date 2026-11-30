using System.Globalization;
using ScreenRecorder.Core.Zoom;
using Xunit;

namespace ScreenRecorder.Tests;

public class ZoomFilterGraphBuilderTests
{
    private static readonly ZoomPoint C = new(960, 540);

    private static ZoomSegment Pan(double s, double e) =>
        new(s, e, 1, 1, C, C);

    private static ZoomSegment ZoomSeg(double s, double e, double zs, double ze) =>
        new(s, e, zs, ze, new ZoomPoint(400, 300), new ZoomPoint(480, 320));

    [Fact]
    public void AllPanSegments_ReturnsNull()
    {
        var graph = ZoomFilterGraphBuilder.BuildFilterGraph(
            new[] { Pan(0, 5), Pan(5, 10) }, 1920, 1080, 30);
        Assert.Null(graph);
    }

    [Fact]
    public void EmptySegments_ReturnsNull()
    {
        Assert.Null(ZoomFilterGraphBuilder.BuildFilterGraph(Array.Empty<ZoomSegment>(), 1920, 1080, 30));
    }

    [Fact]
    public void MixedTimeline_GraphContainsSplitTrimZoompanConcat()
    {
        var graph = ZoomFilterGraphBuilder.BuildFilterGraph(
            new[] { Pan(0, 1), ZoomSeg(1, 1.4, 1, 2), Pan(1.4, 10) }, 1920, 1080, 30)!;

        Assert.Contains("[0:v]split=3", graph);
        Assert.Contains("trim=start=0:end=1", graph);
        Assert.Contains("trim=start=1:end=1.4,setpts=PTS-STARTPTS,scale=iw*4:ih*4", graph);
        // zoom 表达式：K = 30fps × 0.4s = 12，端点 1→2
        Assert.Contains("z='1+(1)*st(0,clip(on/12,0,1))*(3-2*ld(0))*ld(0)'", graph);
        Assert.Contains("s=1920x1080:fps=30", graph);
        // 末段省略 end：直通到片尾，容忍计时与 PTS 的帧级误差
        Assert.Contains("trim=start=1.4,setpts", graph);
        Assert.DoesNotContain("trim=start=1.4,setpts,..:end", graph);
        Assert.EndsWith("concat=n=3:v=1:a=0,format=yuv420p[vout]", graph);
    }

    [Fact]
    public void ZoomOutSegment_UsesDescendingEndpoints()
    {
        var graph = ZoomFilterGraphBuilder.BuildFilterGraph(
            new[] { ZoomSeg(0, 0.4, 2, 1), Pan(0.4, 5) }, 1920, 1080, 30)!;
        Assert.Contains("z='2+(-1)*", graph);
    }

    [Fact]
    public void Numbers_AreCultureInvariant()
    {
        var prev = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE"); // 小数逗号区域
            var graph = ZoomFilterGraphBuilder.BuildFilterGraph(
                new[] { Pan(0, 1), ZoomSeg(1, 1.4, 1, 2), Pan(1.4, 10) }, 1920, 1080, 30)!;
            Assert.Contains("trim=start=1:end=1.4", graph);
            Assert.Contains("clip(on/12,0,1)", graph);
            Assert.Contains("s=1920x1080", graph);
        }
        finally
        {
            CultureInfo.CurrentCulture = prev;
        }
    }

    [Fact]
    public void OddDimensions_AreNormalizedToEven()
    {
        var graph = ZoomFilterGraphBuilder.BuildFilterGraph(
            new[] { ZoomSeg(0, 1, 1, 2), Pan(1, 5) }, 2001, 1001, 30)!;
        Assert.Contains("s=2000x1000", graph);
    }

    [Fact]
    public void UpscaleFactor_ScalesWithResolution()
    {
        Assert.Equal(4, ZoomFilterGraphBuilder.UpscaleFactor(1080));
        Assert.Equal(4, ZoomFilterGraphBuilder.UpscaleFactor(1440));
        Assert.Equal(2, ZoomFilterGraphBuilder.UpscaleFactor(2160));
        Assert.Equal(2, ZoomFilterGraphBuilder.UpscaleFactor(4320));
    }

    [Fact]
    public void BuildArgs_ContainsMapsEncoderParamsAndFaststart()
    {
        var segs = new ZoomSegment[] { Pan(0, 1), ZoomSeg(1, 1.4, 1, 2), Pan(1.4, 10) };
        var encoder = new[] { "-c:v", "libx264", "-crf", "23" };
        var args = ZoomFilterGraphBuilder.BuildArgs(
            segs, "in.mp4", "out.mp4", 1920, 1080, 30, encoder, isMp4: true);

        var list = args.ToList();
        Assert.Contains("-map", list);
        Assert.Contains("[vout]", list);
        Assert.Contains("0:a?", list);   // 有音频则拷贝，无音频自动跳过
        Assert.Contains("-c:a", list);
        Assert.Contains("copy", list);
        Assert.Contains("-movflags", list);
        Assert.Equal("out.mp4", list[^1]);
        // 编码参数原样传递
        foreach (var a in encoder) Assert.Contains(a, list);
    }

    [Fact]
    public void BuildArgs_MkvOutput_OmitsFaststart()
    {
        var segs = new ZoomSegment[] { ZoomSeg(0, 1, 1, 2), Pan(1, 5) };
        var args = ZoomFilterGraphBuilder.BuildArgs(
            segs, "in.mkv", "out.mkv", 1920, 1080, 30, new[] { "-c:v", "libx264" }, isMp4: false);
        Assert.DoesNotContain("-movflags", args);
        Assert.Equal("out.mkv", args[^1]);
    }

    [Fact]
    public void BuildArgs_AllPan_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => ZoomFilterGraphBuilder.BuildArgs(
            new[] { Pan(0, 5) }, "in.mp4", "out.mp4", 1920, 1080, 30, Array.Empty<string>(), true));
    }
}
