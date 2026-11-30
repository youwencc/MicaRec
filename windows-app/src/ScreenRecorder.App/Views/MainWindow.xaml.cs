using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Navigation;
using System.Windows.Threading;
using Hardcodet.Wpf.TaskbarNotification;
using Microsoft.Win32;
using ScreenRecorder.App.Controls;
using ScreenRecorder.App.Services;
using ScreenRecorder.App.ViewModels;
using ScreenRecorder.Core.Infrastructure;
using ScreenRecorder.Core.Localization;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Core.Recorders;
using ScreenRecorder.Core.Screen;

namespace ScreenRecorder.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm = new();
    private readonly HotkeyManager _hotkeys = new();
    private readonly ClickEffectOverlay _clickOverlay = new();
    private readonly RecordingBorderOverlay _borderOverlay = new();
    private static readonly Serilog.ILogger Log = Serilog.Log.ForContext<MainWindow>();
    private bool _exiting;
    private bool _ffmpegWarned;
    private string? _lastFile;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        TrayMenu.DataContext = _vm; // ContextMenu 不在可视树内，不会继承窗口的 DataContext

        // App.OnStartup 已应用保存的语言；本窗口创建于其后，直接取当前语言
        Language = XmlLanguage.GetLanguage(Loc.Instance.CurrentLanguage);

        Icon = IconFactory.ToImageSource(IconFactory.CreateBrand());

        // 无边框窗口：圆角与投影交给 DWM（Win11）；最大化时仍按工作区夹紧尺寸
        SourceInitialized += (_, _) => WindowEffects.ApplyRoundedCorners(this);
        StateChanged += (_, _) =>
        {
            var maximized = WindowState == WindowState.Maximized;
            // 最大化时解除工作区夹紧（MaxHeight 会卡住最大化尺寸），还原后恢复
            MaxHeight = maximized ? double.PositiveInfinity : SystemParameters.WorkArea.Height;
        };

        // \u9884\u89C8\u533A\u9AD8\u5EA6\u7531 MainViewModel.PreviewHeight \u6309\u6240\u9009\u5C4F\u5E55\u5BBD\u9AD8\u6BD4\u7ED9\u51FA\uFF0C\u65E0\u9700\u624B\u52A8\u8BA1\u7B97
        Tray.Icon = IconFactory.Create(IconFactory.Idle);

        _vm.Options.RegionPicker = PickRegion;
        _vm.Options.FolderPicker = PickFolder;
        _vm.Options.RegionNamePrompt = defaultName =>
        {
            // \u4E3B\u754C\u9762\u6781\u7B80\u540E\u201C\u5B58\u4E3A\u5E38\u7528\u201D\u4ECE\u8BBE\u7F6E\u7A97\u53E3\u53D1\u8D77\uFF1A\u547D\u540D\u6846\u6302\u5230\u5F53\u524D\u6D3B\u52A8\u7A97\u53E3\u4E0A
            var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? this;
            var dialog = new RegionNameWindow(defaultName) { Owner = owner };
            return dialog.ShowDialog() == true ? dialog.RegionName : null;
        };
        _vm.Options.SavedRegionMissingNotifier = msg =>
            MessageBox.Show(msg, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        _vm.RecordingStarted += OnRecordingStarted;
        _vm.RecordingFinished += OnRecordingFinished;
        _vm.PropertyChanged += OnViewModelPropertyChanged;
        _vm.HotkeysChanged += ApplyHotkeys;
        _vm.Options.ClickEffectChanged += enabled =>
        {
            if (enabled && _vm.IsActive) _clickOverlay.Show();
            else if (!enabled) _clickOverlay.Hide();
        };
        _vm.Options.ClickEffectOptionsChanged += ApplyClickEffectConfig;

        Loaded += async (_, _) =>
        {
            // 高度自适应内容（SizeToContent=Height）；小屏/高缩放下按工作区夹紧，超出部分滚动兜底
            MaxHeight = SystemParameters.WorkArea.Height;
            await _vm.InitializeAsync();
            ApplyClickEffectConfig(); // 属性与默认值一致时不会触发变化事件，加载后显式同步一次
            WarnIfFfmpegMissing();    // 缺 ffmpeg 时直接告诉用户该放到哪个目录
        };
        StateChanged += (_, _) => UpdatePreviewFlag();
        IsVisibleChanged += (_, _) => UpdatePreviewFlag();
    }

    // ───────────────────────────── ffmpeg 缺失提醒 ─────────────────────────────

    /// <summary>
    /// 检测到 ffmpeg 不可用，明确告诉用户把 ffmpeg.exe 放到哪个目录（并可一键打开该目录）。
    /// 每次进程只提示一次；之后仍保持标题栏的红色“未找到 ffmpeg.exe”状态与提示文案。
    /// </summary>
    private void WarnIfFfmpegMissing()
    {
        if (!_vm.FfmpegMissing || _ffmpegWarned) return;
        _ffmpegWarned = true;

        var dir = FfmpegLocator.AppDirectory;
        var answer = MessageBox.Show(
            this,
            Loc.F("err.noffmpeg.body.fmt", dir, FfmpegLocator.FfmpegSubdirectory),
            Loc.T("err.noffmpeg.title"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (answer != MessageBoxResult.Yes) return;

        try
        {
            Directory.CreateDirectory(dir);
            Process.Start("explorer.exe", $"\"{dir}\"");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "打开程序目录失败: {Dir}", dir);
        }
    }

    // ───────────────────────────── 最大化限定到工作区 ─────────────────────────────

    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;

    /// <summary>无边框窗口默认最大化会外扩到屏幕外：改按显示器工作区尺寸最大化。</summary>
    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmGetMinMaxInfo) return IntPtr.Zero;

        var info = new MONITORINFO();
        info.cbSize = (uint)Marshal.SizeOf<MONITORINFO>();
        GetMonitorInfo(MonitorFromWindow(hwnd, MonitorDefaultToNearest), ref info);

        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        mmi.ptMaxPosition = new POINT { x = 0, y = 0 };
        mmi.ptMaxSize = new POINT
        {
            x = info.rcWork.right - info.rcWork.left,
            y = info.rcWork.bottom - info.rcWork.top
        };
        Marshal.StructureToPtr(mmi, lParam, true);
        handled = true;
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);

    // ───────────────────────────── 全局快捷键 ─────────────────────────────

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hotkeys.Attach(this); // 必须在窗口句柄创建后挂钩
        _hotkeys.Pressed += OnHotkeyPressed;
        ApplyHotkeys();

        // 挂钩 WndProc：把最大化尺寸限定到显示器工作区，避免无边框窗口最大化时越界
        ((HwndSource)PresentationSource.FromVisual(this)!).AddHook(WndProc);

        // 低分辨率屏幕：窗口高度不超过工作区（预留任务栏空间），保证一屏放得下
        var work = SystemParameters.WorkArea;
        if (Height > work.Height - 24)
            Height = Math.Max(480, work.Height - 24);
    }

    /// <summary>按当前设置重新注册全部热键；被占用的组合用气泡提示。</summary>
    private void ApplyHotkeys()
    {
        var failures = _hotkeys.Apply(new HotkeyConfig
        {
            Enabled = _vm.HotkeysEnabled,
            Start = _vm.HotkeyStart,
            Pause = _vm.HotkeyPause,
            Stop = _vm.HotkeyStop
        });
        if (failures.Count > 0)
            Tray.ShowBalloonTip(Loc.T("balloon.hk.title"),
                Loc.F("balloon.hk.fmt", string.Join("、", failures)), BalloonIcon.Warning);
    }

    // ───────────────────────────── GPU 胶囊 → 编码器设置 ─────────────────────────────

    /// <summary>点击标题栏 GPU 胶囊：打开设置窗口，展开高级设置并高亮定位到编码器设置行。</summary>
    private void OnGpuChipClick(object sender, RoutedEventArgs e) => OpenSettings(locateEncoder: true);

    private async void OnHotkeyPressed(HotkeyAction action)
    {
        Log.Information("全局热键触发: {Action}，当前状态: {State}", action, _vm.State);
        switch (action)
        {
            case HotkeyAction.Start:
                if (!_vm.IsIdle) return;
                await _vm.PrimaryCommand.ExecuteAsync(null);
                if (_vm.HasError) ShowMainWindow(); // 启动失败时把窗口带出来看错误
                break;

            case HotkeyAction.PauseResume:
                if (_vm.IsRecording) await _vm.SecondaryCommand.ExecuteAsync(null);       // 暂停
                else if (_vm.IsPaused) await _vm.PrimaryCommand.ExecuteAsync(null);       // 继续
                break;

            case HotkeyAction.Stop:
                if (_vm.IsRecording) await _vm.PrimaryCommand.ExecuteAsync(null);         // 停止并保存
                else if (_vm.IsPaused) await _vm.SecondaryCommand.ExecuteAsync(null);     // 暂停中也能停止
                break;
        }
    }

    // ───────────────────────────── 选择器 ─────────────────────────────

    private RegionRect? PickRegion(ScreenInfo screen)
    {
        // 选区时先隐藏本应用全部可见窗口（主界面极简后，框选从设置窗口发起），避免被挡住或框进画面。
        var visible = Application.Current.Windows.OfType<Window>().Where(w => w.IsVisible).ToList();
        foreach (var w in visible) w.Hide();
        try
        {
            return RegionSelectorWindow.Pick(screen);
        }
        finally
        {
            foreach (var w in visible) w.Show();
            // 从设置窗口发起时焦点回到设置窗口，否则激活主窗口
            var settings = visible.OfType<SettingsWindow>().FirstOrDefault();
            if (settings is not null) settings.Activate();
            else Activate();
        }
    }

    private string? PickFolder(string current)
    {
        var dialog = new OpenFolderDialog { Title = Loc.T("dialog.folder"), Multiselect = false };
        if (Directory.Exists(current)) dialog.InitialDirectory = current;
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    /// <summary>左下角作者链接 → B 站主页。</summary>
    private void OnNavigateAuthor(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    // ───────────────────────────── 点击特效配置 ─────────────────────────────

    /// <summary>把设置里的点击特效配置同步到覆盖层（样式/颜色/大小/深浅，改动即时生效，无需等保存）。</summary>
    private void ApplyClickEffectConfig()
    {
        var o = _vm.Options;
        _clickOverlay.Configure(
            o.ClickStyle,
            ClickEffectRenderer.FromHex(o.ClickLeftColor, ClickEffectRenderer.DefaultLeft),
            ClickEffectRenderer.FromHex(o.ClickRightColor, ClickEffectRenderer.DefaultRight),
            o.ClickHaloSize / 100.0,
            o.ClickIntensity / 100.0);
    }

    // ───────────────────────────── 录制事件 / 托盘 ─────────────────────────────

    private async void OnRecordingStarted()
    {
        if (_vm.Options.ClickEffect) _clickOverlay.Show();
        // 区域录制：沿选区外侧显示红线安全框（位于录制矩形之外，不会被录进视频）
        var screen = _vm.Options.SelectedScreen;
        if (_vm.Options.CaptureMode == CaptureMode.Region && screen is not null && !_vm.Options.Region.IsEmpty)
            _borderOverlay.Show(_vm.Options.Region, screen.Bounds);
        // GIF 通常用于录制当前屏幕上的短演示，收起主窗口反而妨碍操作，故不自动隐藏
        if (!_vm.MinimizeOnRecord || _vm.Options.IsGif) return;
        await Task.Delay(900); // 让用户看到“已开始”，再收起到托盘
        if (_vm.IsActive) Hide();
    }

    private void OnRecordingFinished(RecordingResult result)
    {
        _lastFile = result.FilePaths[^1];
        _clickOverlay.Hide();
        _borderOverlay.Hide();
        ShowMainWindow();
        var displayName = result.FilePaths.Count > 1
            ? Loc.F("result.files.fmt", Path.GetFileName(result.FilePaths[0]), result.FilePaths.Count)
            : Path.GetFileName(result.FilePath);
        Tray.ShowBalloonTip(
            Loc.T("balloon.done.title"),
            Loc.F("balloon.done.body.fmt", displayName,
                result.Duration.ToString(@"hh\:mm\:ss"), result.Encoder.DisplayName),
            BalloonIcon.Info);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // ffmpeg 缺失（首次检测或“重新检测”后仍然缺失）→ 弹窗告诉用户放到程序根目录
        if (e.PropertyName == nameof(MainViewModel.FfmpegMissing))
        {
            WarnIfFfmpegMissing();
            return;
        }

        if (e.PropertyName != nameof(MainViewModel.State)) return;

        var color = _vm.State switch
        {
            RecorderState.Recording => IconFactory.Recording,
            RecorderState.Paused => IconFactory.Paused,
            _ => IconFactory.Idle
        };
        var old = Tray.Icon;
        Tray.Icon = IconFactory.Create(color);
        old?.Dispose();

        Tray.ToolTipText = _vm.State switch
        {
            RecorderState.Recording => Loc.T("tray.title.rec"),
            RecorderState.Paused => Loc.T("tray.title.paused"),
            _ => Loc.T("app.title.full")
        };
    }

    private void UpdatePreviewFlag() =>
        _vm.PreviewEnabled = IsVisible && WindowState != WindowState.Minimized;

    private void ShowMainWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>由单实例唤醒（第二个进程启动时）调用：显示并激活主窗口。</summary>
    public void ActivateFromTray() => ShowMainWindow();

    private void OnTrayDoubleClick(object sender, RoutedEventArgs e) => ShowMainWindow();
    private void OnTrayShow(object sender, RoutedEventArgs e) => ShowMainWindow();
    private void OnTrayToggle(object sender, RoutedEventArgs e) => _vm.PrimaryCommand.Execute(null);

    private void OnTrayPause(object sender, RoutedEventArgs e)
    {
        if (_vm.IsRecording) _vm.SecondaryCommand.Execute(null); // 暂停
        else if (_vm.IsPaused) _vm.PrimaryCommand.Execute(null); // 继续
    }

    private async void OnTrayExit(object sender, RoutedEventArgs e) => await ExitAsync();

    private void OnBalloonClicked(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_lastFile) && File.Exists(_lastFile))
            _vm.OpenLastFolderCommand.Execute(null);
    }

    private async Task ExitAsync()
    {
        _exiting = true;
        await _vm.StopIfRecordingAsync();
        Application.Current.Shutdown();
    }

    // ───────────────────────────── 标题栏按钮 ─────────────────────────────

    private void OnSettingsClick(object sender, RoutedEventArgs e) => OpenSettings(locateEncoder: false);

    /// <summary>打开关于窗口（作者与软件介绍）；已打开时聚焦而不是叠加新窗口。</summary>
    private void OnAboutClick(object sender, RoutedEventArgs e)
    {
        var existing = Application.Current.Windows.OfType<AboutWindow>().FirstOrDefault();
        if (existing is not null)
        {
            existing.Activate();
            return;
        }
        new AboutWindow { Owner = this }.ShowDialog();
    }

    /// <summary>打开设置窗口；locateEncoder 时展开高级设置并高亮编码器行（GPU 胶囊入口）。
    /// 已打开时聚焦而不是叠加新窗口。</summary>
    private void OpenSettings(bool locateEncoder)
    {
        var existing = Application.Current.Windows.OfType<SettingsWindow>().FirstOrDefault();
        if (existing is not null)
        {
            existing.Activate();
            return;
        }
        new SettingsWindow(_vm, locateEncoder) { Owner = this }.ShowDialog();
        _vm.SaveSettings();
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;


    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_exiting)
        {
            base.OnClosing(e);
            return;
        }

        if (_vm.CloseToTray)
        {
            // 仅当用户在设置中开启“关闭时最小化到托盘”才收起（默认关闭=直接退出）
            e.Cancel = true;
            Hide();
            Tray.ShowBalloonTip("MicaRec · 轻录屏",
                Loc.T(_vm.IsActive ? "balloon.recording" : "balloon.minimized"), BalloonIcon.Info);
            return;
        }

        e.Cancel = true;
        await ExitAsync(); // 默认：退出（录制中会先停止并保存）
    }

    protected override void OnClosed(EventArgs e)
    {
        _clickOverlay.Hide();
        _clickOverlay.Close();
        _borderOverlay.Hide();
        _borderOverlay.Close();
        // 先解除订阅再销毁：VM.Dispose → SaveSettings 会触发 ApplyHotkeys，
        // 彼时热键窗口句柄已失效，若仍执行注册会误报“快捷键注册失败”
        _vm.HotkeysChanged -= ApplyHotkeys;
        _hotkeys.Dispose();
        _vm.Dispose();
        Tray.Dispose();
        base.OnClosed(e);
    }
}
