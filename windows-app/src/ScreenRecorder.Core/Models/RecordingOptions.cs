namespace ScreenRecorder.Core.Models;

public enum CaptureMode
{
    FullScreen,
    Region,
    Window
}

public enum ContainerFormat
{
    Mp4,
    Mkv,
    /// <summary>GIF 动图（palettegen/paletteuse 调色板优化，无音频）。</summary>
    Gif
}

/// <summary>采集方式。ddagrab = GPU 直通（Win10+）；gdigrab = 兼容模式。</summary>
public enum CaptureMethod
{
    DdaGrab,
    GdiGrab
}

/// <summary>摄像头小窗在录制画面中的位置。</summary>
public enum CameraPosition
{
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight
}

public static class ContainerFormatExtensions
{
    public static string ToExtension(this ContainerFormat format) => format switch
    {
        ContainerFormat.Mkv => "mkv",
        ContainerFormat.Gif => "gif",
        _ => "mp4"
    };
}

/// <summary>物理像素矩形。</summary>
public readonly record struct RegionRect(int X, int Y, int Width, int Height)
{
    public bool IsEmpty => Width <= 0 || Height <= 0;

    /// <summary>yuv420 要求宽高为偶数。</summary>
    public RegionRect Normalize() => new(X, Y, Width & ~1, Height & ~1);

    /// <summary>
    /// 把区域裁进显示器范围。用途：设置文件里记住的区域是物理像素，
    /// 换分辨率 / 改缩放 / 换显示器之后可能整体或部分落在屏幕外，
    /// 直接拿去录会得到黑边甚至 ffmpeg 报错，所以回填时必须先裁一刀。
    /// </summary>
    /// <param name="screen">显示器尺寸（宽高，物理像素）。</param>
    /// <param name="minSize">裁剪后短边小于该值就视为无效（返回空区域），让界面提示重新框选。</param>
    public RegionRect ClampTo(RegionRect screen, int minSize = 16)
    {
        if (IsEmpty || screen.Width <= 0 || screen.Height <= 0) return default;

        var x = Math.Clamp(X, 0, Math.Max(0, screen.Width - 1));
        var y = Math.Clamp(Y, 0, Math.Max(0, screen.Height - 1));
        var w = Math.Min(Width, screen.Width - x);
        var h = Math.Min(Height, screen.Height - y);

        // 偶数宽高（yuv420），裁完再判有效
        w &= ~1;
        h &= ~1;
        return w < minSize || h < minSize ? default : new RegionRect(x, y, w, h);
    }

    public override string ToString() => $"{Width}×{Height} @ ({X},{Y})";
}

/// <summary>一次录制的全部参数（由 UI 层填充，Core 层只读）。</summary>
public sealed class RecordingOptions
{
    public CaptureMode CaptureMode { get; set; } = CaptureMode.FullScreen;

    /// <summary>显示器序号（对应 ddagrab 的 output_idx，主显示器为 0）。</summary>
    public int MonitorIndex { get; set; }

    /// <summary>所选显示器在虚拟桌面中的范围（gdigrab 需要）。</summary>
    public RegionRect MonitorBounds { get; set; }

    /// <summary>区域录制范围，相对于所选显示器左上角。</summary>
    public RegionRect Region { get; set; }

    public long WindowHandle { get; set; }

    public bool CaptureSystemAudio { get; set; } = true;
    public bool CaptureMicrophone { get; set; } = true;

    /// <summary>所选麦克风友好名；为空时用系统默认麦克风。</summary>
    public string? MicrophoneDeviceName { get; set; }

    public bool CaptureCamera { get; set; }
    public string? CameraDeviceName { get; set; }

    /// <summary>摄像头小窗的位置（overlay 滤镜坐标）。</summary>
    public CameraPosition CameraPosition { get; set; } = CameraPosition.BottomRight;

    public QualityPreset Quality { get; set; } = QualityPreset.Balanced;
    public int Fps { get; set; } = 30;
    public ContainerFormat Format { get; set; } = ContainerFormat.Mp4;

    /// <summary>GIF 缩放宽度（0 = 保持原始宽度）。</summary>
    public int GifWidth { get; set; }

    /// <summary>单个输出文件大小上限（MB），达到后自动封盘并开新文件继续录制；0 = 不拆分。GIF 格式忽略此项。</summary>
    public int SplitSizeMb { get; set; }

    /// <summary>输出文件名前缀（空 = 默认 "ScreenRec"）；非法文件名字符会被替换为 "_"。</summary>
    public string FilePrefix { get; set; } = "ScreenRec";

    public bool DrawMouse { get; set; } = true;

    /// <summary>
    /// 点击自动放大（跟随式）：录制时记录点击事件，停止后自动生成"放大到点击处"的后期效果。
    /// 仅 MP4/MKV + 全屏/区域 + 不拆分时生效（GIF/窗口/拆分由调用方跳过）。
    /// </summary>
    public bool AutoZoom { get; set; }

    public string SaveDirectory { get; set; } =
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
}
