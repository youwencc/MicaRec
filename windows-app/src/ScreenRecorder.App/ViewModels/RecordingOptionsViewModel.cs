using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScreenRecorder.App.Services;
using ScreenRecorder.Core.Audio;
using ScreenRecorder.Core.Localization;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Core.Screen;

namespace ScreenRecorder.App.ViewModels;

/// <param name="Display">下拉框显示文本。</param>
/// <param name="Hint">选项后面的简短说明（灰小字），可为空。</param>
/// <remarks>
/// 覆写 ToString：自定义 ComboBox 模板的下拉面板在 Popup 内，未展开前没有生成 ItemContainer，
/// 选中框会直接走 ToString() 渲染，因此必须显示 Display 而不是记录默认格式。
/// Hint 不进 ToString，否则选中框会被说明文字撑长。
/// </remarks>
public sealed record ChoiceItem<T>(T Value, string Display, string? Hint = null)
{
    public override string ToString() => Display;
}

/// <summary>主窗口“录制范围 / 音频 / 质量 / 帧率 / 格式 / 保存位置 / 编码器”这些选项的绑定模型。</summary>
public sealed partial class RecordingOptionsViewModel : ObservableObject
{
    private string? _pendingCamera;
    private string? _pendingMicrophone;
    private string? _pendingScreen;
    /// <summary>启动时待回填的框选区域：必须等 RefreshScreens 选中显示器之后再套用，否则会被“切显示器清空区域”冲掉。</summary>
    private RegionRect? _pendingRegion;

    /// <summary>待回填区域所属的显示器设备名（多屏时先切回那台再套用）。</summary>
    private string? _pendingRegionScreen;

    public RecordingOptionsViewModel()
    {
        Screens.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasMultipleScreens));
            OnPropertyChanged(nameof(ShowScreenPicker));
        };
    }

    // 支持到 240fps 高帧率录制（游戏/高速画面），CPU 与磁盘占用随帧率上升；括号标注适用场景
    public IReadOnlyList<ChoiceItem<int>> FpsChoices { get; private set; } = BuildFpsChoices();

    private static ChoiceItem<int>[] BuildFpsChoices() => new[]
    {
        new ChoiceItem<int>(15, Loc.T("mw.fps.15")),
        new ChoiceItem<int>(24, Loc.T("mw.fps.24")),
        new ChoiceItem<int>(30, Loc.T("mw.fps.30")),
        new ChoiceItem<int>(60, Loc.T("mw.fps.60")),
        new ChoiceItem<int>(90, Loc.T("mw.fps.90")),
        new ChoiceItem<int>(120, Loc.T("mw.fps.120")),
        new ChoiceItem<int>(240, Loc.T("mw.fps.240"))
    };

    // GIF 帧率档位：动图不需要高帧率，高帧率只会让文件暴涨
    // GIF 帧率档位：动图不需要高帧率，高帧率只会让文件暴涨
    public IReadOnlyList<ChoiceItem<int>> GifFpsChoices { get; } = new[]
    {
        new ChoiceItem<int>(10, "10 FPS"),
        new ChoiceItem<int>(12, "12 FPS"),
        new ChoiceItem<int>(15, "15 FPS"),
        new ChoiceItem<int>(20, "20 FPS")
    };

    /// <summary>帧率下拉当前应显示的档位（随格式切换）。</summary>
    public IReadOnlyList<ChoiceItem<int>> ActiveFpsChoices => IsGif ? GifFpsChoices : FpsChoices;

    public IReadOnlyList<ChoiceItem<ContainerFormat>> FormatChoices { get; } = new[]
    {
        new ChoiceItem<ContainerFormat>(ContainerFormat.Mp4, "MP4"),
        new ChoiceItem<ContainerFormat>(ContainerFormat.Mkv, "MKV"),
        new ChoiceItem<ContainerFormat>(ContainerFormat.Gif, "GIF")
    };

    // GIF 缩放宽度（0 = 保持原始宽度），显示名随语言重建
    public IReadOnlyList<ChoiceItem<int>> GifWidthChoices { get; private set; } = BuildGifWidthChoices();

    private static ChoiceItem<int>[] BuildGifWidthChoices() => new[]
    {
        new ChoiceItem<int>(0, Loc.T("mw.gif.width.orig")),
        new ChoiceItem<int>(960, "960 px"),
        new ChoiceItem<int>(640, "640 px"),
        new ChoiceItem<int>(480, "480 px")
    };

    // 按文件大小自动拆分（0 = 不拆分）；MP4/MKV 生效，GIF 忽略
    public IReadOnlyList<ChoiceItem<int>> SplitSizeChoices { get; private set; } = BuildSplitSizeChoices();

    private static ChoiceItem<int>[] BuildSplitSizeChoices() => new[]
    {
        new ChoiceItem<int>(0, Loc.T("mw.split.off")),
        new ChoiceItem<int>(100, "100 MB"),
        new ChoiceItem<int>(200, "200 MB"),
        new ChoiceItem<int>(500, "500 MB"),
        new ChoiceItem<int>(1024, "1 GB"),
        new ChoiceItem<int>(2048, "2 GB"),
        new ChoiceItem<int>(4096, "4 GB")
    };

    // 编码器偏好显示名随语言重建（Localize 时替换列表并通知，SelectedValue 按 Value 保持选中）；
    // 检测完成后每个选项后缀各自的“可用/不可用”（UpdateEncoderStatus 注入）
    public IReadOnlyList<ChoiceItem<EncoderPreference>> EncoderChoices { get; private set; } =
        BuildEncoderChoices(null);

    /// <summary>各编码器可用性（null = 尚未完成检测，选项显示纯名称）。</summary>
    private IReadOnlyDictionary<EncoderPreference, bool>? _encoderAvailability;

    private static ChoiceItem<EncoderPreference>[] BuildEncoderChoices(
        IReadOnlyDictionary<EncoderPreference, bool>? availability)
    {
        // 已检测的编码器在名称后缀自身状态；“自动”无固定状态，由右侧内联状态跟随选中项展示
        string Text(string name, EncoderPreference pref) =>
            availability is not null && availability.TryGetValue(pref, out var ok)
                ? Loc.F("enc.status.fmt", name, Loc.T(ok ? "detect.ok" : "detect.fail"))
                : name;

        return new[]
        {
            new ChoiceItem<EncoderPreference>(EncoderPreference.Auto, Loc.T("encpref.auto"), Loc.T("encpref.auto.hint")),
            new ChoiceItem<EncoderPreference>(EncoderPreference.NVENC, Text("NVIDIA NVENC", EncoderPreference.NVENC), Loc.T("encpref.nvenc.hint")),
            new ChoiceItem<EncoderPreference>(EncoderPreference.QSV, Text("Intel QSV", EncoderPreference.QSV), Loc.T("encpref.qsv.hint")),
            new ChoiceItem<EncoderPreference>(EncoderPreference.AMF, Text("AMD AMF", EncoderPreference.AMF), Loc.T("encpref.amf.hint")),
            new ChoiceItem<EncoderPreference>(EncoderPreference.Software, Text(Loc.T("encpref.soft"), EncoderPreference.Software), Loc.T("encpref.soft.hint"))
        };
    }

    /// <summary>编码器检测完成后更新各选项的可用状态后缀（传 null 清除，恢复纯名称）。</summary>
    public void UpdateEncoderStatus(IReadOnlyDictionary<EncoderPreference, bool>? availability)
    {
        _encoderAvailability = availability;
        EncoderChoices = BuildEncoderChoices(availability);
        OnPropertyChanged(nameof(EncoderChoices));
    }

    // ─────────────────── 视频编码格式（H.264 / HEVC / AV1）───────────────────

    public IReadOnlyList<ChoiceItem<VideoCodec>> CodecChoices { get; private set; } = BuildCodecChoices(null, null);

    /// <summary>各编码格式的可用性（null = 尚未完成检测）。</summary>
    private IReadOnlyDictionary<VideoCodec, bool>? _codecAvailability;

    private static ChoiceItem<VideoCodec>[] BuildCodecChoices(
        IReadOnlyDictionary<VideoCodec, bool>? availability, VideoCodec? unsupported)
    {
        string Text(VideoCodec codec) =>
            availability is not null && availability.TryGetValue(codec, out var ok)
                ? Loc.F("enc.status.fmt", codec.ToDisplayName(), Loc.T(ok ? "detect.ok" : "detect.fail"))
                : codec.ToDisplayName();

        string Hint(VideoCodec codec) =>
            unsupported == codec ? Loc.T("codec.unsupported.hint") : CodecHint(codec);

        return new[]
        {
            new ChoiceItem<VideoCodec>(VideoCodec.H264, Text(VideoCodec.H264), Hint(VideoCodec.H264)),
            new ChoiceItem<VideoCodec>(VideoCodec.Hevc, Text(VideoCodec.Hevc), Hint(VideoCodec.Hevc)),
            new ChoiceItem<VideoCodec>(VideoCodec.Av1, Text(VideoCodec.Av1), Hint(VideoCodec.Av1))
        };
    }

    private static string CodecHint(VideoCodec codec) => codec switch
    {
        VideoCodec.Hevc => Loc.T("codec.hevc.hint"),
        VideoCodec.Av1 => Loc.T("codec.av1.hint"),
        _ => Loc.T("codec.h264.hint")
    };

    /// <summary>
    /// 检测完成后更新编码格式选项：标出哪些格式这台机器编不了（老显卡没有 HEVC/AV1 硬件编码器）。
    /// </summary>
    public void UpdateCodecStatus(IReadOnlyDictionary<VideoCodec, bool>? availability)
    {
        _codecAvailability = availability;
        // 选了不可用格式时把说明换成"本机不支持"，提示用户换回 H.264
        var unsupported = availability is not null && VideoCodec is var c
                          && availability.TryGetValue(c, out var ok) && !ok
            ? c
            : (VideoCodec?)null;

        CodecChoices = BuildCodecChoices(availability, unsupported);
        OnPropertyChanged(nameof(CodecChoices));
    }

    // 摄像头小窗位置（设置窗口选择，录制时由 overlay 滤镜使用）
    public IReadOnlyList<ChoiceItem<CameraPosition>> CameraPositionChoices { get; private set; } =
        BuildCameraPositionChoices();

    private static ChoiceItem<CameraPosition>[] BuildCameraPositionChoices() => new[]
    {
        new ChoiceItem<CameraPosition>(CameraPosition.TopLeft, Loc.T("mw.campos.tl")),
        new ChoiceItem<CameraPosition>(CameraPosition.TopRight, Loc.T("mw.campos.tr")),
        new ChoiceItem<CameraPosition>(CameraPosition.BottomLeft, Loc.T("mw.campos.bl")),
        new ChoiceItem<CameraPosition>(CameraPosition.BottomRight, Loc.T("mw.campos.br"))
    };

    /// <summary>语言切换后重建所有随语言变化的列表与计算文案。</summary>
    public void Localize()
    {
        FpsChoices = BuildFpsChoices();
        OnPropertyChanged(nameof(FpsChoices));
        OnPropertyChanged(nameof(ActiveFpsChoices));
        EncoderChoices = BuildEncoderChoices(_encoderAvailability);
        OnPropertyChanged(nameof(EncoderChoices));
        CameraPositionChoices = BuildCameraPositionChoices();
        OnPropertyChanged(nameof(CameraPositionChoices));
        GifWidthChoices = BuildGifWidthChoices();
        OnPropertyChanged(nameof(GifWidthChoices));
        SplitSizeChoices = BuildSplitSizeChoices();
        OnPropertyChanged(nameof(SplitSizeChoices));
        ClickStyleChoices = BuildClickStyleChoices();
        OnPropertyChanged(nameof(ClickStyleChoices));
        OnPropertyChanged(nameof(RegionText));
        RefreshScreens(); // 显示器显示名（“显示器 1（主）”）随语言重建
    }

    public ObservableCollection<ScreenInfo> Screens { get; } = new();
    public ObservableCollection<WindowInfo> Windows { get; } = new();
    public ObservableCollection<string> Cameras { get; } = new();
    public ObservableCollection<ChoiceItem<string>> Microphones { get; } = new();

    /// <summary>麦克风下拉的“自动”哨兵值：录制时解析为系统默认麦克风。</summary>
    public const string AutoMicrophone = "__auto__";

    /// <summary>由 View 注入：弹出区域选择遮罩，返回相对于该显示器的物理像素范围。</summary>
    public Func<ScreenInfo, RegionRect?>? RegionPicker { get; set; }

    /// <summary>由 View 注入：弹出文件夹选择框。</summary>
    public Func<string, string?>? FolderPicker { get; set; }

    /// <summary>由 View 注入：提示常用区域所属显示器未连接（弹窗等）。</summary>
    public Action<string>? SavedRegionMissingNotifier { get; set; }

    /// <summary>由 View 注入：“存为常用”的命名对话框；参数为预填的自动名称，取消返回 null。</summary>
    public Func<string, string?>? RegionNamePrompt { get; set; }

    /// <summary>常用区域增删后触发（MainViewModel 订阅后持久化）。</summary>
    public event Action? SavedRegionsChanged;

    /// <summary>用户保存的常用录制区域（框选后“存为常用”）。</summary>
    public ObservableCollection<SavedRegion> SavedRegions { get; } = new();

    /// <summary>最后套用/保存的常用区域名称（持久化，下拉框默认显示它）。</summary>
    private string? _lastUsedRegionName;

    [ObservableProperty] private CaptureMode _captureMode = CaptureMode.FullScreen;
    [ObservableProperty] private bool _captureSystemAudio = true;
    [ObservableProperty] private bool _captureMicrophone = true;
    [ObservableProperty] private bool _captureCamera;
    [ObservableProperty] private bool _showCursor = true;
    [ObservableProperty] private bool _clickEffect;
    [ObservableProperty] private bool _autoZoom;

    /// <summary>视频编码格式。默认 H.264；HEVC / AV1 需要较新显卡的硬件编码器。</summary>
    [ObservableProperty] private VideoCodec _videoCodec = VideoCodec.H264;

    partial void OnVideoCodecChanged(VideoCodec value) => UpdateCodecStatus(_codecAvailability);

    // 点击特效外观：样式 / 左右键颜色（HEX）/ 光圈大小（%）/ 深浅（%）
    [ObservableProperty] private ClickEffectStyle _clickStyle = ClickEffectStyle.Ripple;
    [ObservableProperty] private string _clickLeftColor = "#F0B840";
    [ObservableProperty] private string _clickRightColor = "#3E8BFF";
    [ObservableProperty] private double _clickHaloSize = 100;
    [ObservableProperty] private double _clickIntensity = 100;

    // 鼠标点击特效的开关变化事件（View 据此即时显示/隐藏覆盖层）
    public event Action<bool>? ClickEffectChanged;

    partial void OnClickEffectChanged(bool value) => ClickEffectChanged?.Invoke(value);

    /// <summary>特效样式/颜色/大小/深浅任一变化（View 据此同步覆盖层与设置窗口预览）。</summary>
    public event Action? ClickEffectOptionsChanged;

    partial void OnClickStyleChanged(ClickEffectStyle value) => ClickEffectOptionsChanged?.Invoke();
    partial void OnClickLeftColorChanged(string value) => ClickEffectOptionsChanged?.Invoke();
    partial void OnClickRightColorChanged(string value) => ClickEffectOptionsChanged?.Invoke();
    partial void OnClickHaloSizeChanged(double value) => ClickEffectOptionsChanged?.Invoke();
    partial void OnClickIntensityChanged(double value) => ClickEffectOptionsChanged?.Invoke();

    // 点击特效样式下拉（显示名随语言重建）
    public IReadOnlyList<ChoiceItem<ClickEffectStyle>> ClickStyleChoices { get; private set; } =
        BuildClickStyleChoices();

    private static ChoiceItem<ClickEffectStyle>[] BuildClickStyleChoices() => new[]
    {
        new ChoiceItem<ClickEffectStyle>(ClickEffectStyle.Ripple, Loc.T("mw.clickfx.style.ripple")),
        new ChoiceItem<ClickEffectStyle>(ClickEffectStyle.Glow, Loc.T("mw.clickfx.style.glow")),
        new ChoiceItem<ClickEffectStyle>(ClickEffectStyle.Sonar, Loc.T("mw.clickfx.style.sonar")),
        new ChoiceItem<ClickEffectStyle>(ClickEffectStyle.Cross, Loc.T("mw.clickfx.style.cross")),
        new ChoiceItem<ClickEffectStyle>(ClickEffectStyle.Burst, Loc.T("mw.clickfx.style.burst"))
    };

    [ObservableProperty] private QualityPreset _quality = QualityPreset.Balanced;
    [ObservableProperty] private int _fps = 30;
    [ObservableProperty] private ContainerFormat _format = ContainerFormat.Mp4;
    [ObservableProperty] private int _gifWidth;
    [ObservableProperty] private int _splitSizeMb;
    [ObservableProperty] private string _filePrefix = "ScreenRec";
    [ObservableProperty] private string _saveDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
    [ObservableProperty] private EncoderPreference _encoderPreference = EncoderPreference.Auto;

    /// <summary>当前格式是否为 GIF（GIF 无音频、不支持摄像头叠加）。</summary>
    public bool IsGif => Format == ContainerFormat.Gif;

    /// <summary>是否允许文件大小拆分设置（GIF 的调色板两遍转换必须基于完整输入，不支持拆分）。</summary>
    public bool CanSplit => !IsGif;

    /// <summary>音频相关控件是否可用（GIF 无音频轨）。</summary>
    public bool AudioEnabled => !IsGif;

    /// <summary>摄像头相关控件是否可用（GIF 禁止叠加摄像头）。</summary>
    public bool CameraEnabled => !IsGif;

    // 上一次选中的格式（用于判断 GIF ↔ 视频格式的切换方向）
    private ContainerFormat _previousFormat;

    partial void OnFormatChanged(ContainerFormat value)
    {
        OnPropertyChanged(nameof(IsGif));
        OnPropertyChanged(nameof(CanSplit));
        OnPropertyChanged(nameof(AudioEnabled));
        OnPropertyChanged(nameof(CameraEnabled));
        OnPropertyChanged(nameof(ActiveFpsChoices));
        if (value == ContainerFormat.Gif)
        {
            // 切到 GIF：帧率超出动图合理档位时回落到 15fps
            if (GifFpsChoices.All(c => c.Value != Fps)) Fps = 15;
        }
        else if (_previousFormat == ContainerFormat.Gif)
        {
            // 从 GIF 切回视频格式：恢复默认 30fps
            Fps = 30;
        }
        _previousFormat = value;
    }

    [ObservableProperty] private ScreenInfo? _selectedScreen;
    [ObservableProperty] private WindowInfo? _selectedWindow;
    [ObservableProperty] private string? _selectedCamera;
    [ObservableProperty] private string? _selectedMicrophone;
    [ObservableProperty] private CameraPosition _cameraPosition = CameraPosition.BottomRight;
    [ObservableProperty] private RegionRect _region;

    /// <summary>常用区域下拉的临时选中项：选中即套用，随后复位为 null（下次选同一项仍会触发）。</summary>
    [ObservableProperty] private SavedRegion? _pickedSavedRegion;

    public bool IsRegionMode => CaptureMode == CaptureMode.Region;
    public bool IsWindowMode => CaptureMode == CaptureMode.Window;
    public bool HasMultipleScreens => Screens.Count > 1;
    public bool ShowScreenPicker => HasMultipleScreens && !IsWindowMode;
    public string RegionText => Region.IsEmpty ? Loc.T("region.none") : Region.ToString();
    public bool HasRegion => SelectedScreen is not null && !Region.IsEmpty;
    public bool HasSavedRegions => SavedRegions.Count > 0;
    public bool HasPickedSavedRegion => PickedSavedRegion is not null;

    partial void OnCaptureModeChanged(CaptureMode value)
    {
        OnPropertyChanged(nameof(IsRegionMode));
        OnPropertyChanged(nameof(IsWindowMode));
        OnPropertyChanged(nameof(ShowScreenPicker));
        if (value == CaptureMode.Window) RefreshWindows();
    }

    partial void OnRegionChanged(RegionRect value)
    {
        OnPropertyChanged(nameof(RegionText));
        OnPropertyChanged(nameof(HasRegion));
    }

    partial void OnSelectedScreenChanged(ScreenInfo? value)
    {
        Region = default; // 区域是相对显示器的
        OnPropertyChanged(nameof(HasRegion));
    }

    partial void OnPickedSavedRegionChanged(SavedRegion? value)
    {
        if (value is null)
        {
            OnPropertyChanged(nameof(HasPickedSavedRegion)); // 删除后的清空要刷新 ✕ 按钮
            return;
        }

        var screen = Screens.FirstOrDefault(s => s.DeviceName == value.ScreenDeviceName);
        if (screen is null)
        {
            // 显示器不在：复位选择（让用户可以重新选同一项），并提示
            PickedSavedRegion = null;
            SavedRegionMissingNotifier?.Invoke(Loc.F("mw.region.screen.missing", value.Name));
            return;
        }

        // 保持选中（✕ 按钮据此点亮），方便确认当前套用的是哪个常用区域
        _lastUsedRegionName = value.Name;
        SelectedScreen = screen; // 先切显示器（会清空 Region），再套用保存的区域
        Region = value.ToRegionRect().Normalize();
        if (CaptureMode != CaptureMode.Region) CaptureMode = CaptureMode.Region;
        OnPropertyChanged(nameof(HasPickedSavedRegion));
    }

    partial void OnCaptureCameraChanged(bool value)
    {
        if (value && SelectedCamera is null) SelectedCamera = Cameras.FirstOrDefault();
    }

    partial void OnCaptureMicrophoneChanged(bool value)
    {
        if (value && SelectedMicrophone is null) SelectedMicrophone = AutoMicrophone;
    }

    public void Load(AppSettings s)
    {
        CaptureMode = s.CaptureMode;
        Quality = s.Quality;
        Fps = FpsChoices.Any(c => c.Value == s.Fps) ? s.Fps : 30;
        Format = s.Format;
        GifWidth = s.GifWidth;
        SplitSizeMb = SplitSizeChoices.Any(c => c.Value == s.SplitSizeMb) ? s.SplitSizeMb : 0;
        FilePrefix = string.IsNullOrWhiteSpace(s.FilePrefix) ? "ScreenRec" : s.FilePrefix;
        // 兜底：设置文件里残留 GIF + 高帧率的组合时矫正为 15fps
        if (IsGif && GifFpsChoices.All(c => c.Value != Fps)) Fps = 15;
        if (!string.IsNullOrWhiteSpace(s.SaveDirectory)) SaveDirectory = s.SaveDirectory;
        CaptureSystemAudio = s.CaptureSystemAudio;
        CaptureMicrophone = s.CaptureMicrophone;
        CaptureCamera = s.CaptureCamera;
        ShowCursor = s.ShowCursor;
        ClickEffect = s.ClickEffect;
        ClickStyle = s.ClickEffectStyle;
        ClickLeftColor = string.IsNullOrWhiteSpace(s.ClickLeftColor)
            ? "#F0B840"
            : s.ClickLeftColor.Trim();
        ClickRightColor = string.IsNullOrWhiteSpace(s.ClickRightColor)
            ? "#3E8BFF"
            : s.ClickRightColor.Trim();
        ClickHaloSize = s.ClickHaloSize is >= 50 and <= 250 ? s.ClickHaloSize : 100;
        ClickIntensity = s.ClickIntensity is >= 30 and <= 100 ? s.ClickIntensity : 100;
        AutoZoom = s.AutoZoom;
        EncoderPreference = s.EncoderPreference;
        VideoCodec = s.VideoCodec;
        CameraPosition = s.CameraPosition;
        _pendingCamera = s.CameraName;
        _pendingMicrophone = string.IsNullOrWhiteSpace(s.MicrophoneName) ? AutoMicrophone : s.MicrophoneName;
        _pendingScreen = s.ScreenDeviceName;
        _pendingRegion = s.LastRegion?.ToRegionRect();
        _pendingRegionScreen = s.LastRegion?.ScreenDeviceName;
        SavedRegions.Clear();
        foreach (var r in s.SavedRegions) SavedRegions.Add(r);
        OnPropertyChanged(nameof(HasSavedRegions));

        // 下拉框默认显示上次使用的常用区域（只回填显示，不触发自动套用）
        _lastUsedRegionName = s.LastUsedRegionName;
#pragma warning disable MVVMTK0034 // 故意绕过 OnChanged：启动回填只显示、不自动套用
        _pickedSavedRegion = SavedRegions.FirstOrDefault(r => r.Name == _lastUsedRegionName);
#pragma warning restore MVVMTK0034
        OnPropertyChanged(nameof(PickedSavedRegion));
        OnPropertyChanged(nameof(HasPickedSavedRegion));
    }

    public void ApplyTo(AppSettings s)
    {
        s.CaptureMode = CaptureMode;
        s.Quality = Quality;
        s.Fps = Fps;
        s.Format = Format;
        s.GifWidth = GifWidth;
        s.SplitSizeMb = SplitSizeMb;
        s.FilePrefix = string.IsNullOrWhiteSpace(FilePrefix) ? "ScreenRec" : FilePrefix;
        s.SaveDirectory = SaveDirectory;
        s.CaptureSystemAudio = CaptureSystemAudio;
        s.CaptureMicrophone = CaptureMicrophone;
        s.CaptureCamera = CaptureCamera;
        s.ShowCursor = ShowCursor;
        s.ClickEffect = ClickEffect;
        s.ClickEffectStyle = ClickStyle;
        s.ClickLeftColor = ClickLeftColor;
        s.ClickRightColor = ClickRightColor;
        s.ClickHaloSize = ClickHaloSize;
        s.ClickIntensity = ClickIntensity;
        s.AutoZoom = AutoZoom;
        s.EncoderPreference = EncoderPreference;
        s.VideoCodec = VideoCodec;
        s.CameraPosition = CameraPosition;
        s.CameraName = SelectedCamera;
        s.MicrophoneName = SelectedMicrophone is { } mic && mic != AutoMicrophone ? mic : null;
        s.ScreenDeviceName = SelectedScreen?.DeviceName;
        s.SavedRegions = SavedRegions.ToList();
        s.LastUsedRegionName = _lastUsedRegionName;
        // 框选区域必须持久化，否则重启后区域模式又是“未选择区域”，每次都要重新框。
        // 连同所属显示器与当时的屏幕尺寸一起存：换屏/换分辨率后能选回同一台并按新尺寸裁剪。
        s.LastRegion = Region.IsEmpty
            ? null
            : StoredRegion.From(Region.Normalize(), SelectedScreen?.DeviceName, SelectedScreen?.Bounds ?? default);
    }

    public void RefreshScreens()
    {
        var previous = SelectedScreen?.DeviceName ?? _pendingScreen;
        Screens.Clear();
        foreach (var s in ScreenEnumerator.GetScreens()) Screens.Add(s);
        SelectedScreen = Screens.FirstOrDefault(s => s.DeviceName == previous) ?? Screens.FirstOrDefault();
        _pendingScreen = null;

        // 上次框选的区域属于哪台显示器：还在的话优先切回去（多屏用户开机后默认屏可能不是当时那台）
        if (!string.IsNullOrEmpty(_pendingRegionScreen))
        {
            var owner = Screens.FirstOrDefault(s => s.DeviceName == _pendingRegionScreen);
            if (owner is not null) SelectedScreen = owner;
            _pendingRegionScreen = null;
        }

        // 显示器选定后再回填上次框选的区域（切显示器会清空 Region，所以只能放在这一步之后）。
        // 区域存的是物理像素，换分辨率 / 改缩放后可能越界，先裁进当前屏幕再套用。
        if (_pendingRegion is { IsEmpty: false } pending)
        {
            _pendingRegion = null;
            var bounds = SelectedScreen?.Bounds ?? default;
            Region = bounds.IsEmpty ? pending.Normalize() : pending.ClampTo(bounds);
        }
    }

    public async Task RefreshCamerasAsync()
    {
        var names = await CameraEnumerator.GetCamerasAsync();
        Cameras.Clear();
        foreach (var n in names) Cameras.Add(n);
        SelectedCamera = Cameras.Contains(_pendingCamera ?? string.Empty) ? _pendingCamera : Cameras.FirstOrDefault();
    }

    public Task RefreshMicrophonesAsync()
    {
        var names = MicrophoneEnumerator.GetMicrophones();
        Microphones.Clear();
        // 首项固定为“自动（系统默认）”，其后为全部活跃麦克风
        Microphones.Add(new ChoiceItem<string>(AutoMicrophone, Loc.T("mw.audio.mic.auto")));
        foreach (var n in names) Microphones.Add(new ChoiceItem<string>(n, n));
        var pending = _pendingMicrophone ?? AutoMicrophone;
        SelectedMicrophone = Microphones.Any(m => m.Value == pending)
            ? pending
            : Microphones[0].Value;
        _pendingMicrophone = null;
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void RefreshWindows()
    {
        Windows.Clear();
        foreach (var w in WindowEnumerator.GetWindows()) Windows.Add(w);
        SelectedWindow = Windows.FirstOrDefault();
    }

    [RelayCommand]
    private void PickRegion()
    {
        if (SelectedScreen is null || RegionPicker is null) return;
        if (RegionPicker(SelectedScreen) is { } picked) Region = picked;
    }

    /// <summary>把当前框选的区域加入常用列表：弹出命名对话框（预填带比例的自动名称，可自定义）。</summary>
    [RelayCommand]
    private void SaveCurrentRegion()
    {
        if (SelectedScreen is null || Region.IsEmpty) return;

        var region = Region.Normalize();
        var defaultName = DescribeRegion(region); // “16:9 · 1920×1080 @ (100,200)”
        var name = RegionNamePrompt?.Invoke(defaultName);
        if (name is null) return; // 用户取消
        if (string.IsNullOrWhiteSpace(name)) name = defaultName; // 空名回退自动命名

        // 与已有项重名时追加序号，避免下拉里混淆
        if (SavedRegions.Any(r => r.Name == name))
        {
            var i = 2;
            while (SavedRegions.Any(r => r.Name == $"{name} · {i}")) i++;
            name = $"{name} · {i}";
        }

        var saved = SavedRegion.From(name, SelectedScreen.DeviceName, region);
        SavedRegions.Add(saved);
        _lastUsedRegionName = name;
#pragma warning disable MVVMTK0034 // 故意绕过 OnChanged：刚保存的区域就是当前区域，无需再“套用”一遍
        _pickedSavedRegion = saved;
#pragma warning restore MVVMTK0034
        OnPropertyChanged(nameof(PickedSavedRegion));
        OnPropertyChanged(nameof(HasSavedRegions));
        OnPropertyChanged(nameof(HasPickedSavedRegion));
        SavedRegionsChanged?.Invoke();
    }

    /// <summary>自动名称：[比例 · ]宽×高 @ (x,y)。比例先匹配常见档位（±3%，覆盖 2560×1080 等标称 21:9 的面板），否则按 GCD 化简，化简后数字过大（互质的怪尺寸）就不显示比例。</summary>
    private static string DescribeRegion(RegionRect r)
    {
        var ratio = new[] { new[] { 16, 9 }, new[] { 16, 10 }, new[] { 21, 9 }, new[] { 32, 9 },
                            new[] { 4, 3 }, new[] { 5, 4 }, new[] { 3, 2 }, new[] { 1, 1 } }
            .FirstOrDefault(p => Math.Abs((double)r.Width / r.Height - (double)p[0] / p[1])
                                 / ((double)p[0] / p[1]) < 0.03);

        string? ratioText;
        if (ratio is not null)
        {
            ratioText = $"{ratio[0]}:{ratio[1]}";
        }
        else
        {
            var g = Gcd(r.Width, r.Height);
            ratioText = r.Width / g <= 64 && r.Height / g <= 64 ? $"{r.Width / g}:{r.Height / g}" : null;
        }

        return ratioText is null
            ? $"{r.Width}×{r.Height} @ ({r.X},{r.Y})"
            : $"{ratioText} · {r.Width}×{r.Height} @ ({r.X},{r.Y})";
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }

    /// <summary>从常用列表删除指定区域；删除的是当前选中项时同时清空选择。</summary>
    [RelayCommand]
    private void DeleteSavedRegion(SavedRegion? region)
    {
        if (region is null || !SavedRegions.Contains(region)) return;
        if (ReferenceEquals(PickedSavedRegion, region)) PickedSavedRegion = null;
        if (region.Name == _lastUsedRegionName) _lastUsedRegionName = null;
        SavedRegions.Remove(region);
        OnPropertyChanged(nameof(HasSavedRegions));
        OnPropertyChanged(nameof(HasPickedSavedRegion));
        SavedRegionsChanged?.Invoke();
    }

    [RelayCommand]
    private void Browse()
    {
        var picked = FolderPicker?.Invoke(SaveDirectory);
        if (!string.IsNullOrEmpty(picked)) SaveDirectory = picked;
    }

    /// <summary>在资源管理器中打开当前保存目录；不存在时先创建。</summary>
    [RelayCommand]
    private void OpenDirectory()
    {
        if (string.IsNullOrWhiteSpace(SaveDirectory)) return;
        try
        {
            Directory.CreateDirectory(SaveDirectory);
            Process.Start("explorer.exe", $"\"{SaveDirectory}\"");
        }
        catch
        {
            // 目录无法打开时静默忽略（例如路径非法）
        }
    }

    /// <summary>校验并转换为 Core 层使用的录制参数。校验失败抛 <see cref="InvalidOperationException"/>。</summary>
    public RecordingOptions ToRecordingOptions()
    {
        var screen = SelectedScreen ?? throw new InvalidOperationException(Loc.T("err.noscreen"));

        if (CaptureMode == CaptureMode.Region && Region.IsEmpty)
            throw new InvalidOperationException(Loc.T("err.noregion"));
        if (CaptureMode == CaptureMode.Window && SelectedWindow is null)
            throw new InvalidOperationException(Loc.T("err.nowindow"));
        if (string.IsNullOrWhiteSpace(SaveDirectory))
            throw new InvalidOperationException(Loc.T("err.nosavedir"));

        // 写探针：先建目录，再真写一个字节然后删掉。
        // 只读盘、被安全软件锁住、网络盘掉线、路径指向文件而非目录——
        // 这些都必须在这里就暴露成人话，而不是等 ffmpeg 起 3 秒后抛一句英文的“Permission denied”。
        ProbeSaveDirectory(SaveDirectory);

        return new RecordingOptions
        {
            CaptureMode = CaptureMode,
            MonitorIndex = screen.Index,
            MonitorBounds = screen.Bounds,
            Region = Region,
            WindowHandle = SelectedWindow?.Handle ?? 0,
            CaptureSystemAudio = CaptureSystemAudio,
            CaptureMicrophone = CaptureMicrophone,
            MicrophoneDeviceName = SelectedMicrophone is { } mic && mic != AutoMicrophone ? mic : null,
            // GIF 禁止叠加摄像头（命令构造层同样会兜底拦截）
            CaptureCamera = !IsGif && CaptureCamera && !string.IsNullOrEmpty(SelectedCamera),
            CameraDeviceName = SelectedCamera,
            CameraPosition = CameraPosition,
            DrawMouse = ShowCursor,
            AutoZoom = AutoZoom,
            Quality = Quality,
            Fps = Fps,
            Format = Format,
            GifWidth = GifWidth,
            SplitSizeMb = SplitSizeMb,
            FilePrefix = string.IsNullOrWhiteSpace(FilePrefix) ? "ScreenRec" : FilePrefix,
            SaveDirectory = SaveDirectory
        };
    }

    /// <summary>
    /// 保存目录探针：建目录 + 写 1 字节并 flush + 立即删除。
    /// 用 <see cref="FileOptions.DeleteOnClose"/> 保证即使中途崩溃也不留垃圾文件。
    /// </summary>
    private static void ProbeSaveDirectory(string directory)
    {
        try
        {
            var full = Path.GetFullPath(directory);
            Directory.CreateDirectory(full);

            var probe = Path.Combine(full, $".micarec-write-{Guid.NewGuid():N}.tmp");
            using (var fs = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       4096, FileOptions.DeleteOnClose))
            {
                fs.WriteByte(0);
                fs.Flush(true);
            }
        }
        catch (Exception ex)
        {
            // 常见错因换成人话：路径其实是个文件 / 没有写权限，其余保留系统原文
            var reason = ex switch
            {
                UnauthorizedAccessException => Loc.T("err.savedir.denied"),
                _ when File.Exists(directory) => Loc.T("err.savedir.isfile"),
                _ => ex.Message
            };
            throw new InvalidOperationException(Loc.F("err.savedir.failed.fmt", directory, reason));
        }
    }
}
