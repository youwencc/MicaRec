using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ScreenRecorder.Core.Models;
using Serilog;

namespace ScreenRecorder.App.Services;

/// <summary>
/// 用户保存的常用录制区域。区域坐标相对 <see cref="ScreenDeviceName"/> 显示器左上角（物理像素），
/// 与录制时的 <see cref="RegionRect"/> 语义一致；显示器热插拔后按设备名重新匹配。
/// </summary>
public sealed class SavedRegion
{
    public string Name { get; set; } = string.Empty;
    public string? ScreenDeviceName { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    public RegionRect ToRegionRect() => new(X, Y, Width, Height);

    public static SavedRegion From(string name, string? screenDeviceName, RegionRect region) => new()
    {
        Name = name,
        ScreenDeviceName = screenDeviceName,
        X = region.X,
        Y = region.Y,
        Width = region.Width,
        Height = region.Height
    };
}

/// <summary>
/// 上一次框选的区域（未存为“常用”也记住，下次启动直接复用）。
/// 坐标语义同 <see cref="SavedRegion"/>：相对所属显示器左上角的物理像素。
/// </summary>
public sealed class StoredRegion
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }

    /// <summary>框选时所属显示器的设备名（换屏后按名字优先匹配回去）。</summary>
    public string? ScreenDeviceName { get; set; }

    /// <summary>框选时该显示器的像素宽高：分辨率变了就能判断“这条区域可能已经越界”。</summary>
    public int ScreenWidth { get; set; }
    public int ScreenHeight { get; set; }

    public RegionRect ToRegionRect() => new(X, Y, Width, Height);

    public static StoredRegion From(RegionRect r, string? screenDeviceName = null, RegionRect screenBounds = default) => new()
    {
        X = r.X,
        Y = r.Y,
        Width = r.Width,
        Height = r.Height,
        ScreenDeviceName = screenDeviceName,
        ScreenWidth = screenBounds.Width,
        ScreenHeight = screenBounds.Height
    };
}

/// <summary>持久化到 %AppData%\ScreenRecorder\settings.json 的用户设置。</summary>
public sealed class AppSettings
{
    public CaptureMode CaptureMode { get; set; } = CaptureMode.FullScreen;
    public QualityPreset Quality { get; set; } = QualityPreset.Balanced;
    public int Fps { get; set; } = 30;
    public ContainerFormat Format { get; set; } = ContainerFormat.Mp4;

    /// <summary>GIF 缩放宽度（0 = 保持原始宽度）。</summary>
    public int GifWidth { get; set; }

    public string? SaveDirectory { get; set; }
    public bool CaptureSystemAudio { get; set; } = true;
    public bool CaptureMicrophone { get; set; } = true;
    public bool CaptureCamera { get; set; }

    /// <summary>单个输出文件大小上限（MB），达到后自动拆分出新文件；0 = 不拆分。</summary>
    public int SplitSizeMb { get; set; }

    /// <summary>输出文件名前缀（空 = "ScreenRec"）。</summary>
    public string FilePrefix { get; set; } = "ScreenRec";
    public EncoderPreference EncoderPreference { get; set; } = EncoderPreference.Auto;

    /// <summary>视频编码格式（H.264 / HEVC / AV1）。默认 H.264，兼容性最好。</summary>
    public VideoCodec VideoCodec { get; set; } = VideoCodec.H264;

    public string? CameraName { get; set; }
    public CameraPosition CameraPosition { get; set; } = CameraPosition.BottomRight;
    public string? MicrophoneName { get; set; }
    public string? ScreenDeviceName { get; set; }

    // 常用录制区域（主界面区域模式下“存为常用”的列表）
    public List<SavedRegion> SavedRegions { get; set; } = new();

    /// <summary>最后套用/保存的常用区域名称（下拉框默认显示它；按名称匹配，重名已自动加序号保证唯一）。</summary>
    public string? LastUsedRegionName { get; set; }

    /// <summary>上一次框选的区域：不存“常用”也要能复用，否则每次启动区域都丢、必须重新框选。</summary>
    public StoredRegion? LastRegion { get; set; }

    // 鼠标：是否录入指针 / 点击特效（覆盖层点击动效）/ 点击自动放大（停止后后期渲染）
    public bool ShowCursor { get; set; } = true;
    public bool ClickEffect { get; set; }
    public bool AutoZoom { get; set; }

    // 点击特效外观（老配置缺省即原版琥珀/蓝涟漪，向后兼容）
    public ClickEffectStyle ClickEffectStyle { get; set; } = ClickEffectStyle.Ripple;

    /// <summary>左键颜色（"#RRGGBB"）。</summary>
    public string ClickLeftColor { get; set; } = "#F0B840";

    /// <summary>右键颜色（"#RRGGBB"）。</summary>
    public string ClickRightColor { get; set; } = "#3E8BFF";

    /// <summary>光圈大小（基础光圈的百分比，50–250）。</summary>
    public double ClickHaloSize { get; set; } = 100;

    /// <summary>特效深浅（百分比，30–100，越高越醒目）。</summary>
    public double ClickIntensity { get; set; } = 100;

    public bool MinimizeOnRecord { get; set; }
    public bool CloseToTray { get; set; }

    // 界面语言：zh-CN（默认）/ en-US
    public string Language { get; set; } = ScreenRecorder.Core.Localization.Loc.ZhCn;

    // 全局快捷键（null = 未设置）。默认预设：开始 Ctrl+Alt+1 · 暂停/继续 Ctrl+Alt+2 · 停止 Ctrl+Alt+3
    public bool HotkeysEnabled { get; set; } = true;
    public string? HotkeyStart { get; set; } = "Ctrl+Alt+1";
    public string? HotkeyPause { get; set; } = "Ctrl+Alt+2";
    public string? HotkeyStop { get; set; } = "Ctrl+Alt+3";
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ScreenRecorder", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AppSettings();

            var json = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(json)) return new AppSettings();

            return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        }
        catch (Exception ex)
        {
            // 损坏的文件不能直接覆盖丢掉：先改名留档，用户/我们可以找回旧配置
            Log.Warning(ex, "读取设置失败，已备份损坏文件并使用默认值");
            BackupCorrupt();
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        var temp = FilePath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var json = JsonSerializer.Serialize(settings, JsonOptions);

            // 原子写：先写 .tmp，再用 File.Replace 整体替换。
            // 直接 File.WriteAllText 若恰好在写到一半时断电 / 被结束进程，会留下半个 JSON，
            // 下次启动后台就读不出来、全部设置回默认——用户体感是“我的设置全丢了”。
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            if (File.Exists(FilePath)) File.Replace(temp, FilePath, null);
            else File.Move(temp, FilePath);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "保存设置失败");
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 删不掉就算了 */ }
        }
    }

    /// <summary>把损坏的设置文件改名留档（settings.corrupt-yyyyMMdd-HHmmss.json）。</summary>
    private static void BackupCorrupt()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var dir = Path.GetDirectoryName(FilePath)!;
            var backup = Path.Combine(dir, $"settings.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Move(FilePath, backup, overwrite: true);
            Log.Information("损坏的设置文件已备份为 {Path}", backup);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "备份损坏的设置文件失败");
        }
    }
}
