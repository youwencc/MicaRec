using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScreenRecorder.App.Services;
using ScreenRecorder.Core.Encoders;
using ScreenRecorder.Core.Infrastructure;
using ScreenRecorder.Core.Localization;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Core.Recorders;
using ScreenRecorder.Core.Zoom;
using Serilog;

namespace ScreenRecorder.App.ViewModels;

/// <summary>
/// 主窗口视图模型：编码器检测、状态机（空闲 / 录制 / 暂停）、计时、GPU 指示。
/// 徽标状态（底色 / 描边统一为中性半透明白，状态色只体现在圆点上）：
///   空闲-已检测 → “NVIDIA NVENC 已就绪”（绿点） · 空闲-多 GPU → “…（点击切换）”（绿点）
///   无硬编 → “CPU 软编模式”（绿点，软编同样能正常出片） · 录制中 → “NVENC | cq 23 | 00:12:34”（红点）
///   暂停 → “已暂停”（蓝点，主按钮变“▶ 继续”） · 异常 → 红点 + tooltip 说明原因
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    // 配色与 App.xaml 深海军蓝主题令牌一致（success/warn/red/accent/muted）
    private static readonly Brush Green = Freeze("#2FD972");
    private static readonly Brush Red = Freeze("#FF3B4E");
    private static readonly Brush Blue = Freeze("#3E8BFF");
    private static readonly Brush Gray = Freeze("#5C6C88");

    // 标题栏编码徽标：底色/描边用中性的半透明白（见 App.xaml ChipButton），
    // 状态色只用于圆点——避免在一个深蓝界面上再叠一块彩色底，造成“色块打架”。

    // 主录制按钮（开始/停止）：扁平柔和红，避免渐变带来的凸起感；继续 = 蓝
    private static readonly Brush RecordGradient = Freeze("#DD4653");

    private readonly ILogger _log = Log.ForContext<MainViewModel>();
    private readonly IEncoderDetector _detector = new EncoderDetector();
    private readonly FfmpegRecorder _recorder = new();
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly AppSettings _settings;

    // 录制中的磁盘低水位监控：每 5 秒查一次保存盘，低于低水位主动优雅停止
    private readonly DispatcherTimer _diskTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private bool _diskStopRequested;
    private string _diskWatchPath = string.Empty;

    // “复制日志”按钮的反馈：点了之后 2.5 秒显示“已复制”，随后恢复按钮文字
    private readonly DispatcherTimer _copyLogTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };

    // 点击自动放大：录制期间记录点击时间线，停止后渲染（见 TryStartZoomRecorder / TryRenderZoomAsync）
    private ZoomEventRecorder? _zoomRecorder;

    private EncoderDetectionResult? _detection;
    // 探测进行中的任务引用：启动初期点录制时等待它完成，而不是空转后拿着 null 硬冲
    private Task<EncoderDetectionResult>? _detectionTask;
    private bool _previewBusy;
    // 编码胶囊诊断提示的上次内容：避免每次刷新状态都重复写日志
    private string? _lastGpuTipLogged;

    // 预览源图宽度：按 150% 缩放的 2K 屏预览框物理像素宽取值，避免小图拉伸发糊
    private const int PreviewSourceWidth = 1280;

    /// <summary>
    /// 预览框高度：按所选屏幕的宽高比适配预览列宽度（窗口 1080 − 左右边距 28 − 左栏 336 − 列间距 14 = 702），
    /// 预览源图等比缩放后恰好铺满，无黑边且接近 1:1 显示。
    /// </summary>
    public double PreviewHeight
    {
        get
        {
            var b = Options.SelectedScreen?.Bounds;
            return b is { Width: > 0 }
                ? Math.Round(702.0 * b.Value.Height / b.Value.Width)
                : 440;
        }
    }

    public MainViewModel()
    {
        _settings = SettingsStore.Load();
        Options = new RecordingOptionsViewModel();
        Options.Load(_settings);
        MinimizeOnRecord = _settings.MinimizeOnRecord;
        CloseToTray = _settings.CloseToTray;
        HotkeysEnabled = _settings.HotkeysEnabled;
        HotkeyStart = _settings.HotkeyStart;
        HotkeyPause = _settings.HotkeyPause;
        HotkeyStop = _settings.HotkeyStop;
        Language = _settings.Language;

        // 语言切换：重算所有动态文案 + 重建下拉选项
        Loc.Instance.LanguageChanged += () => Ui(OnLanguageRefreshed);

        _tick.Tick += (_, _) => OnTick();
        _previewTimer.Tick += (_, _) => _ = RefreshPreviewAsync();
        _diskTimer.Tick += (_, _) => CheckDiskWhileRecording();
        _copyLogTimer.Tick += (_, _) =>
        {
            _copyLogTimer.Stop();
            CopyLogText = Loc.T("mw.copylog");
        };

        _recorder.StateChanged += (_, s) =>
        {
            // 暂停期间的时间戳不落在视频时间轴上，点击不记录
            _zoomRecorder?.SetActive(s == RecorderState.Recording);
            Ui(() => State = s);
        };
        _recorder.StatsUpdated += (_, st) => Ui(() =>
            StatsText = $"{st.Fps:0.#} fps · {st.BitrateKbps:0} kbps · {FormatBytes(st.SizeBytes)}");
        _recorder.Faulted += (_, msg) => Ui(() => _ = OnFaultedAsync(msg));

        Options.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(RecordingOptionsViewModel.EncoderPreference):
                    if (_detection is not null) RefreshEncoderStatus(); // 右侧内联状态跟随所选编码器类型
                    goto case nameof(RecordingOptionsViewModel.Quality);
                case nameof(RecordingOptionsViewModel.VideoCodec):
                    // 换编码格式会改变"哪些编码器可用"（老显卡可能没有 HEVC/AV1）
                    if (_detection is not null) BuildDetectionTexts();
                    goto case nameof(RecordingOptionsViewModel.Quality);
                case nameof(RecordingOptionsViewModel.Quality):
                    RefreshStatus();
                    OnPropertyChanged(nameof(QualitySummary));
                    break;
                case nameof(RecordingOptionsViewModel.Fps):
                    OnPropertyChanged(nameof(FpsSummary));
                    break;
                case nameof(RecordingOptionsViewModel.Format): // 切 GIF 会强制关音频
                    OnPropertyChanged(nameof(FormatSummary));
                    OnPropertyChanged(nameof(AudioSummary));
                    break;
                case nameof(RecordingOptionsViewModel.CaptureMode):
                    OnPropertyChanged(nameof(RegionSummary));
                    break;
                case nameof(RecordingOptionsViewModel.CaptureSystemAudio):
                case nameof(RecordingOptionsViewModel.CaptureMicrophone):
                case nameof(RecordingOptionsViewModel.SelectedMicrophone):
                    OnPropertyChanged(nameof(AudioSummary));
                    break;
                case nameof(RecordingOptionsViewModel.SelectedScreen):
                    OnPropertyChanged(nameof(RegionSummary)); // 多屏时 HUD 显示"屏幕 N"
                    goto case nameof(RecordingOptionsViewModel.SelectedWindow);
                case nameof(RecordingOptionsViewModel.SelectedWindow):
                    OnPropertyChanged(nameof(PreviewHeight));
                    _ = RefreshPreviewAsync();
                    break;
            }
            // 所有设置改动即时自动保存（不再需要手动“保存”按钮）
            SaveSettings();
        };

        // 常用区域的增删不经过 PropertyChanged，单独订阅后同样即时保存
        Options.SavedRegionsChanged += SaveSettings;

        RefreshStatus();
    }

    public RecordingOptionsViewModel Options { get; }

    /// <summary>设置窗口「系统日志」分区的数据源（默认收起，展开后可查看 / 复制 / 导出）。</summary>
    public SystemLogViewModel SystemLog { get; } = new();

    public event Action? RecordingStarted;
    public event Action<RecordingResult>? RecordingFinished;

    // ───────────────────────────── 绑定属性 ─────────────────────────────

    [ObservableProperty] private RecorderState _state = RecorderState.Idle;
    [ObservableProperty] private string _elapsedText = "00:00:00";
    [ObservableProperty] private string _gpuStatusText = Loc.T("gpu.detecting");
    [ObservableProperty] private Brush _gpuStatusBrush = Gray;

    /// <summary>
    /// 标题栏编码胶囊的悬停说明。默认“点击前往编码器设置”，当检测到某家显卡确实存在、
    /// 但它的硬件编码器一个都不可用时，追加一行原因——否则用户只看到“CPU 软编模式”，
    /// 完全不知道自己的独显为什么没被用上。
    /// </summary>
    [ObservableProperty] private string _gpuToolTip = Loc.T("mw.gpu.tip");
    [ObservableProperty] private string _encoderSummary = string.Empty;
    [ObservableProperty] private string _encoderStatusText = Loc.T("detect.checking");
    [ObservableProperty] private Brush _encoderStatusBrush = Gray;

    [ObservableProperty] private string _statsText = string.Empty;
    [ObservableProperty] private string _errorMessage = string.Empty;

    /// <summary>错误提示条右侧“复制日志”按钮的文字（点击后短暂变成“已复制”）。</summary>
    [ObservableProperty] private string _copyLogText = Loc.T("mw.copylog");
    [ObservableProperty] private string _lastResultText = string.Empty;
    [ObservableProperty] private BitmapSource? _previewImage;
    [ObservableProperty] private bool _isDetecting;

    /// <summary>ffmpeg 不可用（未找到 / 无法启动），录制功能不可用；主窗口据此提示用户放置 ffmpeg.exe。</summary>
    [ObservableProperty] private bool _ffmpegMissing;

    /// <summary>标题栏显示的版本号（v1.26）。</summary>
    public string VersionText => App.VersionText;
    [ObservableProperty] private bool _minimizeOnRecord;
    [ObservableProperty] private bool _closeToTray;

    // 全局快捷键（"Ctrl+Alt+1" 形式；null = 未设置）。默认预设见 AppSettings。
    [ObservableProperty] private bool _hotkeysEnabled = true;
    [ObservableProperty] private string? _hotkeyStart = "Ctrl+Alt+1";
    [ObservableProperty] private string? _hotkeyPause = "Ctrl+Alt+2";
    [ObservableProperty] private string? _hotkeyStop = "Ctrl+Alt+3";

    // 界面语言（zh-CN / en-US），设置窗口下拉切换，切换即生效并保存
    [ObservableProperty] private string _language = Loc.ZhCn;

    public IReadOnlyList<ChoiceItem<string>> LanguageChoices { get; } = new[]
    {
        new ChoiceItem<string>(Loc.ZhCn, "简体中文"),
        new ChoiceItem<string>(Loc.EnUs, "English")
    };

    partial void OnLanguageChanged(string value)
    {
        Loc.Instance.SetLanguage(value);
        SaveSettings();
    }

    /// <summary>语言切换后的动态文案重算（静态文本由 Loc 索引器绑定自动刷新）。</summary>
    private void OnLanguageRefreshed()
    {
        if (_detection is not null) RefreshEncoderStatus(); // 状态词随新语言刷新（选项后缀由下方 Options.Localize 重建）
        RefreshStatus();
        OnPropertyChanged(nameof(PrimaryText));
        OnPropertyChanged(nameof(SecondaryText));
        OnPropertyChanged(nameof(StateBadgeText));
        OnPropertyChanged(nameof(QualitySummary));
        OnPropertyChanged(nameof(FpsSummary));
        OnPropertyChanged(nameof(RegionSummary));
        OnPropertyChanged(nameof(FormatSummary));
        OnPropertyChanged(nameof(AudioSummary));
        if (_copyLogTimer.IsEnabled) CopyLogText = Loc.T("mw.copylog.done");
        else CopyLogText = Loc.T("mw.copylog");
        NotifyTrayMenuChanged();
        Options.Localize();
    }

    /// <summary>快捷键设置变化（设置窗口关闭 / 恢复默认），由 View 重新注册。</summary>
    public event Action? HotkeysChanged;

    private string? _lastFilePath;

    /// <summary>主窗口隐藏/最小化时由 View 置为 false，停止缩略图刷新。</summary>
    public bool PreviewEnabled { get; set; } = true;

    public bool IsIdle => State == RecorderState.Idle;
    public bool IsRecording => State == RecorderState.Recording;
    public bool IsPaused => State == RecorderState.Paused;
    public bool IsActive => IsRecording || IsPaused;
    public bool IsBusy => State is RecorderState.Starting or RecorderState.Stopping;
    public bool CanEditOptions => IsIdle;
    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);
    public bool HasResult => !string.IsNullOrEmpty(LastResultText);

    // RecordButton 模板自带白色圆点，文字不再带 ●
    public string PrimaryText => State switch
    {
        RecorderState.Idle => Loc.T("btn.start"),
        RecorderState.Recording => Loc.T("btn.stop"),
        RecorderState.Paused => Loc.T("btn.resume"),
        RecorderState.Starting => Loc.T("btn.starting"),
        _ => Loc.T("btn.saving")
    };

    public Brush PrimaryBrush => State switch
    {
        // 开始 / 停止 = 红色渐变（参考稿主按钮，与 REC 语义一致）；继续 = 蓝（软编警告由标题栏 GPU 胶囊提示）
        RecorderState.Recording => RecordGradient,
        RecorderState.Idle => RecordGradient,
        RecorderState.Paused => Blue,
        _ => Gray
    };

    public string SecondaryText => IsRecording ? Loc.T("btn.pause") : Loc.T("btn.stop.sec");

    /// <summary>状态徽章文字（预览遮罩用）：录制中 / 已暂停 / 准备就绪。</summary>
    public string StateBadgeText => IsRecording ? Loc.T("state.rec")
        : IsPaused ? Loc.T("state.paused")
        : Loc.T("mw.ready");

    /// <summary>状态徽章前景/圆点色：录制=红、暂停=蓝、空闲=绿。</summary>
    public Brush StateBadgeBrush => IsRecording ? Red : IsPaused ? Blue : Green;

    // ───────────────────────── 预览 HUD（右上角参数提示，全部取自实时配置） ─────────────────────────

    /// <summary>当前画质模式（高质量/均衡/小体积），随画质设置变化。</summary>
    public string QualitySummary => Options.Quality.ToDisplayName();

    /// <summary>当前目标帧率（GIF 模式回落低帧率档），随帧率设置变化。</summary>
    public string FpsSummary => Loc.F("mw.hud.fps.short", Options.Fps);

    /// <summary>当前录制区域：全屏（多屏时带序号）/ 区域 / 窗口，随录制范围设置变化。</summary>
    public string RegionSummary => Options.CaptureMode switch
    {
        CaptureMode.Region => Loc.T("mw.hud.region.rect"),
        CaptureMode.Window => Loc.T("mw.hud.region.win"),
        _ => Options.Screens.Count > 1
            ? Loc.F("mw.hud.region.screen.fmt", (Options.SelectedScreen?.Index ?? 0) + 1)
            : Loc.T("mw.hud.region.full")
    };

    /// <summary>当前保存格式（MP4 / MKV / GIF，专有名词不做本地化）。</summary>
    public string FormatSummary => Options.Format switch
    {
        ContainerFormat.Mp4 => "MP4",
        ContainerFormat.Mkv => "MKV",
        _ => "GIF"
    };

    /// <summary>音频来源：关闭 / 系统声音 / 麦克风（选“自动”显示“自动”，否则简短设备名）/ 两者同开。</summary>
    public string AudioSummary
    {
        get
        {
            if (!Options.AudioEnabled || (!Options.CaptureSystemAudio && !Options.CaptureMicrophone))
                return Loc.T("mw.hud.audio.off");
            if (Options.CaptureSystemAudio)
                return Loc.F("mw.hud.audio.fmt",
                    Loc.T(Options.CaptureMicrophone ? "mw.hud.audio.sysmic" : "mw.hud.audio.system"));
            string name = Loc.T("mw.hud.mic.auto");
            if (Options.SelectedMicrophone is not null)
            {
                var display = Options.Microphones.FirstOrDefault(m => m.Value == Options.SelectedMicrophone)?.Display;
                if (!string.IsNullOrEmpty(display)) name = ShortenAudioName(display);
            }
            return Loc.F("mw.hud.audio.fmt", name);
        }
    }

    /// <summary>设备名常为“麦克风 (Realtek(R) Audio)”式长串：优先取括号内主体，仍超长则截断，避免撑破 HUD。</summary>
    private static string ShortenAudioName(string display)
    {
        var s = display.Trim();
        var open = s.IndexOf('(');
        if (open >= 0)
        {
            var close = s.LastIndexOf(')');
            if (close > open) s = s[(open + 1)..close].Trim();
        }
        return s.Length > 18 ? s[..17] + "…" : s;
    }

    // 托盘右键菜单文案（随录制状态变化，不写死）
    public string TrayToggleText => IsIdle ? Loc.T("btn.start") : Loc.T("tray.stop.now");
    public bool TrayToggleEnabled => !IsBusy;
    public string TrayPauseText => IsRecording ? Loc.T("tray.pause.now") : Loc.T("tray.resume.now");
    public bool TrayPauseVisible => IsRecording || IsPaused;

    private void NotifyTrayMenuChanged()
    {
        OnPropertyChanged(nameof(TrayToggleText));
        OnPropertyChanged(nameof(TrayToggleEnabled));
        OnPropertyChanged(nameof(TrayPauseText));
        OnPropertyChanged(nameof(TrayPauseVisible));
    }

    partial void OnStateChanged(RecorderState value)
    {
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(IsRecording));
        OnPropertyChanged(nameof(IsPaused));
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanEditOptions));
        OnPropertyChanged(nameof(PrimaryText));
        OnPropertyChanged(nameof(PrimaryBrush));
        OnPropertyChanged(nameof(SecondaryText));
        OnPropertyChanged(nameof(StateBadgeText));
        OnPropertyChanged(nameof(StateBadgeBrush));
        NotifyTrayMenuChanged();
        if (value == RecorderState.Idle) StatsText = string.Empty;
        RefreshStatus();
    }

    partial void OnErrorMessageChanged(string value) => OnPropertyChanged(nameof(HasError));
    partial void OnLastResultTextChanged(string value) => OnPropertyChanged(nameof(HasResult));

    // ───────────────────────────── 初始化与检测 ─────────────────────────────

    public async Task InitializeAsync()
    {
        Options.RefreshScreens();
        _ = Options.RefreshCamerasAsync();
        _ = Options.RefreshMicrophonesAsync();
        _previewTimer.Start();
        _ = RefreshPreviewAsync();
        await DetectInternalAsync();
    }

    [RelayCommand]
    private Task Detect() => DetectInternalAsync();

    private async Task DetectInternalAsync()
    {
        if (IsActive || IsDetecting) return;

        IsDetecting = true;
        _detection = null;
        Options.UpdateEncoderStatus(null); // 清除各选项的状态后缀，检测完成后重建
        RefreshEncoderStatus();
        RefreshStatus();
        try
        {
            _detectionTask = _detector.DetectAsync();
            _detection = await _detectionTask.ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "编码器检测失败");
            _detection = new EncoderDetectionResult(new[] { EncoderInfo.SoftwareFallback });
        }
        finally
        {
            IsDetecting = false;
        }

        BuildDetectionTexts();
        OnPropertyChanged(nameof(PrimaryBrush));
        RefreshStatus();
    }

    /// <summary>编码器检测完成后：每个编码器选项后缀各自的可用状态，右侧内联状态跟随当前选中项。</summary>
    private void BuildDetectionTexts()
    {
        var d = _detection!;
        Options.UpdateEncoderStatus(new Dictionary<EncoderPreference, bool>
        {
            [EncoderPreference.NVENC] = Available(d, EncoderType.NVENC),
            [EncoderPreference.QSV] = Available(d, EncoderType.QSV),
            [EncoderPreference.AMF] = Available(d, EncoderType.AMF),
            [EncoderPreference.Software] = Available(d, EncoderType.Software)
        });

        // 各编码格式（H.264 / HEVC / AV1）在这台机器上是否编得了
        Options.UpdateCodecStatus(new Dictionary<VideoCodec, bool>
        {
            [VideoCodec.H264] = d.FfmpegFound && d.Supports(VideoCodec.H264),
            [VideoCodec.Hevc] = d.FfmpegFound && d.Supports(VideoCodec.Hevc),
            [VideoCodec.Av1] = d.FfmpegFound && d.Supports(VideoCodec.Av1)
        });

        RefreshEncoderStatus();
    }

    /// <summary>指定类型编码器是否真正可用（ffmpeg 缺失时一律不可用）。按当前所选编码格式判断。</summary>
    private bool Available(EncoderDetectionResult d, EncoderType type) =>
        d.FfmpegFound && d.Encoders.Any(e => e.Type == type && e.Available && e.Codec == Options.VideoCodec);

    /// <summary>设置页右侧内联状态：随所选编码器类型（“自动”时为最优可用编码器）显示 可用/不可用。</summary>
    private void RefreshEncoderStatus()
    {
        var d = _detection;
        if (d is null)
        {
            EncoderStatusText = Loc.T("detect.checking");
            EncoderStatusBrush = Gray;
            return;
        }

        var ok = Options.EncoderPreference == EncoderPreference.Auto
            ? d.FfmpegFound && d.Best.Available
            : Available(d, Enum.Parse<EncoderType>(Options.EncoderPreference.ToString()));
        EncoderStatusText = Loc.T(ok ? "detect.ok" : "detect.fail");
        EncoderStatusBrush = ok ? Green : Red;
    }

    // ───────────────────────────── 录制控制 ─────────────────────────────

    [RelayCommand]
    private async Task Primary()
    {
        if (IsBusy) return;
        switch (State)
        {
            case RecorderState.Idle: await StartRecordingAsync(); break;
            case RecorderState.Recording: await StopRecordingAsync(); break;
            case RecorderState.Paused: await ResumeRecordingAsync(); break;
        }
    }

    [RelayCommand]
    private async Task Secondary()
    {
        if (IsBusy) return;
        if (IsRecording) await PauseRecordingAsync();
        else if (IsPaused) await StopRecordingAsync();
    }

    private async Task StartRecordingAsync()
    {
        ErrorMessage = string.Empty;
        LastResultText = string.Empty;

        // 启动初期探测尚未完成时（冷启动扫描 105MB ffmpeg 要十几秒），
        // DetectInternalAsync 会因 IsDetecting 直接返回、_detection 仍是 null——
        // 这里必须等待正在进行的探测，否则 _detection! 解引用就是 NullReferenceException。
        if (_detection is null)
        {
            var pending = _detectionTask;
            if (pending is not null)
            {
                try { await pending.ConfigureAwait(true); }
                catch (Exception ex) { _log.Warning(ex, "等待编码器探测完成失败"); }
            }
            else
            {
                await DetectInternalAsync();
            }
        }
        var detection = _detection;
        if (detection is null)
        {
            // 探测失败且降级结果也没建成（不可达的兜底），给提示而不是崩溃
            ErrorMessage = Loc.T("err.noeff");
            return;
        }

        if (!detection.FfmpegFound)
        {
            ErrorMessage = Loc.T("err.noffmpeg");
            return;
        }

        RecordingOptions options;
        try
        {
            options = Options.ToRecordingOptions();
        }
        catch (InvalidOperationException ex)
        {
            ErrorMessage = ex.Message;
            return;
        }

        // 磁盘余量预检：装不下就别开录——录到一半写满盘，ffmpeg 直接退出，
        // 用户看到的是“录制意外中断”，文件还可能没有索引（mov/mp4 未 finalize）。
        if (!TryEnsureDiskSpace(options, out var diskError))
        {
            ErrorMessage = diskError;
            return;
        }

        // 用户选的编码格式；GIF 固定用 H.264（录制器内部强制软编，格式无关）
        var codec = Options.Format == ContainerFormat.Gif ? VideoCodec.H264 : Options.VideoCodec;
        var encoder = detection.Resolve(Options.EncoderPreference, codec);

        // 该格式一台机器都编不了时，退回 H.264 而不是直接报错（Resolve 已降级，这里只做提示）
        if (encoder.Codec != codec)
        {
            _log.Warning("本机不支持 {Codec}，已改用 {Actual}", codec, encoder.Codec);
        }

        // GIF 固定走 CPU 软编（录制器内部会强制切换），不依赖用户偏好的硬件编码器是否可用。
        if (!encoder.Available && Options.Format != ContainerFormat.Gif)
        {
            ErrorMessage = Loc.T("err.noeff");
            return;
        }

        // 备用硬件编码器：主硬编在录制期起不来时按此顺序换另一家的硬编，最后才落 CPU 软编。
        // 必须保持同一编码格式，否则 AV1 会悄悄退化成 H.264。GIF 本来就强制软编，不需要备用项。
        var alternates = Options.Format == ContainerFormat.Gif
            ? new List<EncoderInfo>()
            : detection.Encoders
                .Where(e => e.Available && e.IsHardware && e.Type != encoder.Type && e.Codec == encoder.Codec)
                .ToList();

        SaveSettings();

        try
        {
            await _recorder.StartAsync(options, encoder, alternates);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "启动录制失败");
            ErrorMessage = ex.Message;
            return;
        }

        _tick.Start();
        _diskWatchPath = options.SaveDirectory;
        _diskStopRequested = false;
        _diskTimer.Start();
        // GIF 强制走软编（调色板链不支持硬编），这不算回退降级，不提示。
        if (Options.Format != ContainerFormat.Gif &&
            _recorder.ActiveEncoder is { } active && active.Type != encoder.Type)
        {
            ErrorMessage = Loc.F("err.fallback.fmt", encoder.DisplayName, active.DisplayName);
        }
        TryStartZoomRecorder(options);
        RecordingStarted?.Invoke();
    }

    /// <summary>开启点击自动放大（P1 支持范围：MP4/MKV + 全屏/区域 + 不拆分；其余静默跳过）。</summary>
    private void TryStartZoomRecorder(RecordingOptions options)
    {
        if (!options.AutoZoom
            || options.Format == ContainerFormat.Gif
            || options.CaptureMode == CaptureMode.Window
            || options.SplitSizeMb > 0)
            return;

        try
        {
            var recorder = new ZoomEventRecorder();
            recorder.Start(options, () => _recorder.Elapsed);
            recorder.SetActive(_recorder.State == RecorderState.Recording);
            _zoomRecorder = recorder;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "自动缩放事件记录器启动失败，本次录制不生成缩放效果");
            _zoomRecorder?.Dispose();
            _zoomRecorder = null;
        }
    }

    private async Task PauseRecordingAsync()
    {
        try { await _recorder.PauseAsync(); }
        catch (Exception ex) { _log.Error(ex, "暂停失败"); ErrorMessage = ex.Message; }
    }

    private async Task ResumeRecordingAsync()
    {
        try { await _recorder.ResumeAsync(); }
        catch (Exception ex) { _log.Error(ex, "继续录制失败"); ErrorMessage = ex.Message; }
    }

    private async Task StopRecordingAsync()
    {
        try
        {
            var result = await _recorder.StopAsync();
            var zoomSidecar = StopZoomRecorder();
            result = await TryRenderZoomAsync(result, zoomSidecar);
            _lastFilePath = result.FilePaths[^1];
            var name = result.FilePaths.Count > 1
                ? Loc.F("result.files.fmt", Path.GetFileName(result.FilePaths[0]), result.FilePaths.Count)
                : Path.GetFileName(result.FilePath);
            LastResultText = Loc.F("result.saved.fmt",
                name, FormatDuration(result.Duration), FormatBytes(result.SizeBytes));
            RecordingFinished?.Invoke(result);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "停止录制失败");
            ErrorMessage = ex.Message;
        }
        finally
        {
            _tick.Stop();
            _diskTimer.Stop();
            ElapsedText = "00:00:00";
        }
    }

    /// <summary>
    /// 录制前的磁盘余量预检。码率是粗估（见 <see cref="DiskSpaceGuard"/>），只用来拦“明显装不下”的情况：
    /// 宁可放过边缘场景（录制中还有低水位监控兜底），也不要误伤正常录制。
    /// </summary>
    private bool TryEnsureDiskSpace(RecordingOptions options, out string error)
    {
        error = string.Empty;
        try
        {
            var drive = DriveOf(options.SaveDirectory);
            if (drive is null || !drive.IsReady) return true; // 盘符判断不出来时不拦，交给写探针

            var free = drive.AvailableFreeSpace;
            if (DiskSpaceGuard.HasRoom(free, options.Format, options.Quality, options.Fps, out var need)) return true;

            error = Loc.F("err.disk.pre.fmt", drive.Name, FormatBytes(free), FormatBytes(need));
            _log.Warning("磁盘余量不足，拒绝开始录制：{Drive} 剩余 {Free}，需要 {Need}", drive.Name, free, need);
            return false;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "磁盘余量预检失败，跳过");
            return true;
        }
    }

    /// <summary>取目录所在的盘；不支持盘符路径（UNC / 相对路径异常）时返回 null。</summary>
    private static DriveInfo? DriveOf(string directory)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(directory));
        return string.IsNullOrEmpty(root) ? null : new DriveInfo(root);
    }

    /// <summary>录制中每 5 秒查一次保存盘：低于低水位主动优雅停止，先把已录内容封好。</summary>
    private void CheckDiskWhileRecording()
    {
        if (State is not (RecorderState.Recording or RecorderState.Paused)) return;
        if (_diskStopRequested || string.IsNullOrEmpty(_diskWatchPath)) return;

        long free;
        string name;
        try
        {
            var drive = DriveOf(_diskWatchPath);
            if (drive is null || !drive.IsReady) return;
            free = drive.AvailableFreeSpace;
            name = drive.Name;
        }
        catch
        {
            return; // 网络盘瞬时掉线等，不在这里报错，交给录制器自身的错误处理
        }

        if (!DiskSpaceGuard.IsLow(free)) return;

        _diskStopRequested = true;
        _log.Warning("保存盘 {Drive} 仅剩 {Free}，主动停止录制以保住已录内容", name, FormatBytes(free));
        _ = StopForLowDiskAsync(name, free);
    }

    private async Task StopForLowDiskAsync(string drive, long free)
    {
        try
        {
            await StopRecordingAsync();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "磁盘不足时自动停止失败");
        }
        finally
        {
            _diskStopRequested = false;
            // 放在停止之后赋值：界面同时显示绿色“已保存”与红色“为什么停”，用户不用猜文件还在不在
            ErrorMessage = Loc.F("err.disk.low.fmt", drive, FormatBytes(free));
        }
    }

    private string? StopZoomRecorder()
    {
        var recorder = _zoomRecorder;
        _zoomRecorder = null;
        if (recorder is null) return null;
        try
        {
            return recorder.Stop();
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "关闭自动缩放事件记录器失败");
            return null;
        }
    }

    /// <summary>
    /// 停止后生成自动缩放效果（原地替换成片，文件名不变）；失败保留原始录像并提示，
    /// 不影响正常保存流程。渲染期间 UI 显示处理中文案。
    /// </summary>
    private async Task<RecordingResult> TryRenderZoomAsync(RecordingResult result, string? sidecarPath)
    {
        // P1 仅处理单文件输出（拆分录制在启动时就不会开记录器，此处再兜底）
        if (sidecarPath is null || result.FilePaths.Count != 1 || !File.Exists(sidecarPath))
            return result;

        LastResultText = Loc.T("mw.autozoom.rendering");
        var req = new ZoomRenderRequest(
            result.FilePath, sidecarPath, FfmpegLocator.Locate(),
            result.Encoder, Options.Quality, Options.Fps, result.Duration.TotalSeconds);
        var outcome = await Task.Run(() => new ZoomRenderService().RenderAsync(req));
        if (outcome == ZoomRenderOutcome.Failed)
        {
            _log.Warning("自动缩放渲染失败，已保留原始录像: {Path}", result.FilePath);
            ErrorMessage = Loc.T("mw.autozoom.failed");
        }
        return result;
    }

    private async Task OnFaultedAsync(string message)
    {
        var kind = ClassifyFault(message);
        ErrorMessage = kind is null
            ? Loc.T("err.faulted") + message
            : Loc.F("err.faulted.kind.fmt", kind, message);
        if (_recorder.State is RecorderState.Recording or RecorderState.Paused) await StopRecordingAsync();
    }

    /// <summary>
    /// 把 ffmpeg / 系统抛出的英文原文归类成一句人话前缀。
    /// 目的不是精确诊断，而是让用户在红色提示条里第一眼看到"是磁盘、权限、驱动还是设备"。
    /// </summary>
    private static string? ClassifyFault(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        var m = message.ToLowerInvariant();

        if (m.Contains("no space") || m.Contains("disk full") || m.Contains("空间不足") || m.Contains("磁盘已满"))
            return Loc.T("err.kind.disk");
        if (m.Contains("permission") || m.Contains("access is denied") || m.Contains("拒绝访问") ||
            m.Contains("unauthorized"))
            return Loc.T("err.kind.permission");
        if (m.Contains("nvcuda") || m.Contains("nvenc") || m.Contains("amfrt") ||
            m.Contains("amf") || m.Contains("qsv") || m.Contains("driver") || m.Contains("驱动"))
            return Loc.T("err.kind.driver");
        if (m.Contains("device") || m.Contains("audio") || m.Contains("camera") || m.Contains("microphone") ||
            m.Contains("麦克风") || m.Contains("摄像头") || m.Contains("设备"))
            return Loc.T("err.kind.device");

        return null;
    }

    /// <summary>把系统日志（含环境信息头部）复制到剪贴板——出错时一键取证。</summary>
    [RelayCommand]
    private void CopyLog()
    {
        try
        {
            Clipboard.SetText(SystemLog.BuildText());
            CopyLogText = Loc.T("mw.copylog.done");
            _copyLogTimer.Stop();
            _copyLogTimer.Start();
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "复制日志失败");
            CopyLogText = Loc.T("mw.copylog.failed");
        }
    }

    /// <summary>退出程序前调用：若正在录制，先完整保存。</summary>
    public async Task StopIfRecordingAsync()
    {
        if (IsActive) await StopRecordingAsync();
    }

    [RelayCommand]
    private void OpenLastFolder()
    {
        if (string.IsNullOrEmpty(_lastFilePath) || !File.Exists(_lastFilePath)) return;
        Process.Start("explorer.exe", $"/select,\"{_lastFilePath}\"");
    }

    /// <summary>把当前配置写入磁盘（设置改动 / 设置窗口关闭时自动调用）。</summary>
    public void SaveSettings()
    {
        WriteTo(_settings);
        SettingsStore.Save(_settings);
        HotkeysChanged?.Invoke();
    }

    /// <summary>快照当前全部设置（设置窗口打开时调用，供“取消”一键回滚）。</summary>
    public AppSettings CaptureSettings()
    {
        var s = new AppSettings();
        WriteTo(s);
        return s;
    }

    /// <summary>
    /// 回滚到快照并落盘（设置窗口“取消”）：丢弃本次打开设置窗口以来的全部改动，
    /// 主界面（含预览 HUD、托盘文案、热键）随属性通知同步还原。
    /// </summary>
    public void RestoreSettings(AppSettings snapshot)
    {
        Options.Load(snapshot);
        MinimizeOnRecord = snapshot.MinimizeOnRecord;
        CloseToTray = snapshot.CloseToTray;
        HotkeysEnabled = snapshot.HotkeysEnabled;
        HotkeyStart = snapshot.HotkeyStart;
        HotkeyPause = snapshot.HotkeyPause;
        HotkeyStop = snapshot.HotkeyStop;
        Language = snapshot.Language; // 与当前不同时会触发 SetLanguage + 动态文案重算
        SaveSettings();               // 回滚值落盘，热键同步重注册
    }

    private void WriteTo(AppSettings s)
    {
        Options.ApplyTo(s);
        s.MinimizeOnRecord = MinimizeOnRecord;
        s.CloseToTray = CloseToTray;
        s.HotkeysEnabled = HotkeysEnabled;
        s.HotkeyStart = HotkeyStart;
        s.HotkeyPause = HotkeyPause;
        s.HotkeyStop = HotkeyStop;
        s.Language = Language;
    }

    /// <summary>恢复默认快捷键预设：开始 Ctrl+Alt+1 · 暂停/继续 Ctrl+Alt+2 · 停止 Ctrl+Alt+3。</summary>
    [RelayCommand]
    private void ResetHotkeys()
    {
        HotkeysEnabled = true;
        HotkeyStart = "Ctrl+Alt+1";
        HotkeyPause = "Ctrl+Alt+2";
        HotkeyStop = "Ctrl+Alt+3";
        SaveSettings();
    }

    // ───────────────────────────── 计时 / 状态文字 / 预览 ─────────────────────────────

    private void OnTick()
    {
        ElapsedText = FormatDuration(_recorder.Elapsed);
        if (State == RecorderState.Recording) RefreshStatus();
    }

    private void RefreshStatus()
    {
        if (_detection is null)
        {
            SetGpu(Loc.T("gpu.detecting"), Gray);
            EncoderSummary = string.Empty;
            return;
        }

        FfmpegMissing = !_detection.FfmpegFound;

        if (!_detection.FfmpegFound)
        {
            SetGpu(Loc.T("gpu.noffmpeg"), Red);
            EncoderSummary = Loc.T("gpu.noffmpeg.hint");
            return;
        }

        var active = State is RecorderState.Recording or RecorderState.Paused or RecorderState.Stopping
            ? _recorder.ActiveEncoder
            : null;
        var codec = Options.Format == ContainerFormat.Gif ? VideoCodec.H264 : Options.VideoCodec;
        var enc = active ?? _detection.Resolve(Options.EncoderPreference, codec);
        GpuToolTip = BuildGpuToolTip();

        var label = enc.Type switch
        {
            EncoderType.NVENC => "cq",
            EncoderType.QSV => "gq",
            EncoderType.AMF => "qp",
            _ => "crf"
        };
        var q = Options.Quality.ToQValue();

        EncoderSummary = enc.Available
            ? Loc.F("enc.summary.fmt", enc.DisplayName, label, q)
            : Loc.T("gpu.noeff");

        switch (State)
        {
            case RecorderState.Recording:
                // GIF 用 gif 编解码器（无 CQ/CRF 概念），状态栏显示帧率而不是画质参数
                SetGpu(Options.Format == ContainerFormat.Gif
                    ? $"GIF | {Options.Fps} fps | {ElapsedText}"
                    : $"{enc.ShortName} {enc.Codec.ToShortName()} | {label} {q} | {ElapsedText}", Red);
                break;
            case RecorderState.Paused:
                SetGpu(Loc.T("gpu.paused"), Blue);
                break;
            default:
                if (!enc.Available)
                    SetGpu(Loc.T("gpu.noeff"), Red);
                else if (enc.IsHardware)
                    SetGpu(_detection.IsMultiGpu
                            ? Loc.F("gpu.switch.fmt", enc.DisplayName)
                            : Loc.F("gpu.ready.fmt", enc.DisplayName),
                        Green);
                else
                    // 软编同样能正常出片：徽标保持一致就绪的绿色，别用琥珀色把“能用”渲染成“出问题”
                    SetGpu(Loc.T("gpu.soft"), Green);
                break;
        }
    }

    private void SetGpu(string text, Brush strong)
    {
        GpuStatusText = text;
        GpuStatusBrush = strong; // 只驱动徽标圆点（底色/描边在 ChipButton 里保持中性）
    }

    /// <summary>
    /// 适配器存在性 × 编码器探测结果交叉校验。这是“有独显却一直 CPU 软编”最常见的解释缺口：
    /// 注册表里明明有 Radeon/NVIDIA 适配器，但该厂商的硬件编码器探测全灭，界面只显示
    /// “CPU 软编模式”。这里把厂商 + 失败原因补进 tooltip，用户一眼能分清是驱动问题、
    /// 还是这台卡本来就不支持所选格式。
    /// </summary>
    private string BuildGpuToolTip()
    {
        var tips = new List<string> { Loc.T("mw.gpu.tip") };
        var vendors = MachineInfo.GpuVendors();

        foreach (var (vendor, type) in VendorEncoderPairs)
        {
            if (!vendors.Contains(vendor)) continue;

            var probes = _detection!.Encoders.Where(e => e.Type == type).ToList();
            // 该厂商编码器有任何一个可用，就与我们无关，不用打扰用户
            if (probes.Count == 0 || probes.Any(p => p.Available)) continue;

            var detail = probes.Select(p => p.Detail).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d));
            tips.Add(Loc.F("gpu.tip.vendor.fmt", VendorName(vendor), ProbeLabel(type), detail ?? "-"));
        }

        // 用户选了 AV1 但本机没有 AV1 硬编：直接说明硬件门槛，避免以为“AV1 坏了”
        if (Options.VideoCodec == VideoCodec.Av1 && !_detection!.Supports(VideoCodec.Av1))
            tips.Add(Loc.T("det.reason.av1"));

        var text = string.Join("\n", tips);
        // 打上 EnvInfo 标记才会进日志文件（文件层只收 Error 及以上 + EnvInfo）。
        // 这条是“有独显却一直软编”现场的关键凭据：适配器型号在环境头、编码器结论在探测行，
        // 缺的正是“两者对不上”这句结论。
        if (tips.Count > 1 && text != _lastGpuTipLogged)
        {
            _lastGpuTipLogged = text;
            _log.ForContext("EnvInfo", true).Information("编码胶囊提示：{Tip}", text.Replace("\n", " / "));
        }
        return text;
    }

    private static readonly (GpuVendor Vendor, EncoderType Type)[] VendorEncoderPairs =
    {
        (GpuVendor.Nvidia, EncoderType.NVENC),
        (GpuVendor.Amd, EncoderType.AMF),
        (GpuVendor.Intel, EncoderType.QSV)
    };

    private static string VendorName(GpuVendor v) => v switch
    {
        GpuVendor.Nvidia => "NVIDIA",
        GpuVendor.Amd => "AMD",
        GpuVendor.Intel => "Intel",
        _ => "GPU"
    };

    private static string ProbeLabel(EncoderType t) => t switch
    {
        EncoderType.NVENC => "NVENC",
        EncoderType.AMF => "AMF",
        EncoderType.QSV => "QSV",
        _ => "CPU"
    };

    private async Task RefreshPreviewAsync()
    {
        if (_previewBusy || !PreviewEnabled || !IsIdle) return;

        _previewBusy = true;
        try
        {
            // 指定窗口模式预览所选窗口内容，其余模式预览所选屏幕
            BitmapSource? image;
            if (Options.CaptureMode == CaptureMode.Window)
            {
                var handle = Options.SelectedWindow?.Handle ?? 0;
                image = await Task.Run(() => ThumbnailService.CaptureWindow(handle, PreviewSourceWidth));
            }
            else
            {
                var screen = Options.SelectedScreen;
                if (screen is null) return;
                image = await Task.Run(() => ThumbnailService.Capture(screen.Bounds, PreviewSourceWidth));
            }

            if (image is not null && IsIdle) PreviewImage = image;
        }
        finally
        {
            _previewBusy = false;
        }
    }

    // ───────────────────────────── 辅助 ─────────────────────────────

    private static void Ui(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        if (dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    private static Brush Freeze(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }


    private static string FormatDuration(TimeSpan t) =>
        $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.0} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.00} GB"
    };

    public void Dispose()
    {
        _zoomRecorder?.Dispose();
        _zoomRecorder = null;
        _tick.Stop();
        _previewTimer.Stop();
        SaveSettings();
    }
}
