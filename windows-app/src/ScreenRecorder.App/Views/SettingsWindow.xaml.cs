using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Navigation;
using System.Windows.Threading;
using ScreenRecorder.App.Controls;
using ScreenRecorder.App.Services;
using ScreenRecorder.App.ViewModels;
using ScreenRecorder.Core.Localization;

namespace ScreenRecorder.App.Views;

public partial class SettingsWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly bool _locateEncoder;
    private readonly AppSettings _snapshot;
    private DispatcherTimer? _encoderHighlightTimer;

    /// <param name="locateEncoder">true 时（标题栏 GPU 胶囊入口）展开高级设置并高亮定位到编码器设置行。</param>
    public SettingsWindow(MainViewModel viewModel, bool locateEncoder = false)
    {
        InitializeComponent();
        _vm = viewModel;
        _locateEncoder = locateEncoder;
        _snapshot = viewModel.CaptureSettings(); // “取消”时回滚到打开时的状态
        DataContext = viewModel;
        Language = XmlLanguage.GetLanguage(Loc.Instance.CurrentLanguage);
        Icon = Services.IconFactory.ToImageSource(Services.IconFactory.CreateBrand());
        SourceInitialized += (_, _) => Services.WindowEffects.ApplyRoundedCorners(this);
        Loaded += OnLoadedLocateEncoder;
        Loaded += OnLoadedFitHeight;

        // 点击特效实时预览：样式/颜色/大小/深浅任一变化都同步到预览渲染器
        SyncClickEffectPreview();
        viewModel.Options.PropertyChanged += OnOptionsPropertyChanged;

        // 低分辨率屏幕：窗口高度不超过工作区（预留任务栏空间），保证一屏放得下
        var work = SystemParameters.WorkArea;
        if (Height > work.Height - 24)
            Height = Math.Max(480, work.Height - 24);
    }

    // ───────────────────────────── 点击特效预览 ─────────────────────────────

    private void OnOptionsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(RecordingOptionsViewModel.ClickStyle):
            case nameof(RecordingOptionsViewModel.ClickLeftColor):
            case nameof(RecordingOptionsViewModel.ClickRightColor):
            case nameof(RecordingOptionsViewModel.ClickHaloSize):
            case nameof(RecordingOptionsViewModel.ClickIntensity):
                SyncClickEffectPreview();
                break;
        }
    }

    /// <summary>把当前点击特效配置同步到预览面板（预览与录制覆盖层共用 <see cref="ClickEffectRenderer"/>）。</summary>
    private void SyncClickEffectPreview()
    {
        var o = _vm.Options;
        var r = ClickEffectPreview.Renderer;
        r.Style = o.ClickStyle;
        r.LeftColor = ClickEffectRenderer.FromHex(o.ClickLeftColor, ClickEffectRenderer.DefaultLeft);
        r.RightColor = ClickEffectRenderer.FromHex(o.ClickRightColor, ClickEffectRenderer.DefaultRight);
        r.SizeScale = o.ClickHaloSize / 100.0;
        r.Intensity = o.ClickIntensity / 100.0;
    }

    private void OnLoadedLocateEncoder(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoadedLocateEncoder;
        if (!_locateEncoder) return;

        AdvancedExpander.IsExpanded = true;
        EncoderRowHost.BringIntoView();

        // 高亮提示位置，1.6 秒后还原
        EncoderRowHost.BorderBrush = FindResource("AccentBrush") as Brush;
        _encoderHighlightTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _encoderHighlightTimer.Tick += (_, _) =>
        {
            _encoderHighlightTimer.Stop();
            EncoderRowHost.BorderBrush = Brushes.Transparent;
        };
        _encoderHighlightTimer.Start();
    }

    /// <summary>布局完成后按内容实际高度收缩窗口，消除上下多余空白；此后内容尺寸变化（折叠/展开高级设置等）随时重算。</summary>
    private void OnLoadedFitHeight(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoadedFitHeight;
        if (ContentScroll.Content is FrameworkElement fe)
            fe.SizeChanged += (_, _) => FitHeightToContent(); // 内容高度变化后窗口随之收放
        ContentScroll.ScrollChanged += (_, args) =>
        {
            // 折叠/展开高级设置、日志增删条目等只改变内容长度，不改视口高度，靠 ExtentHeightChange 触发
            if (Math.Abs(args.ExtentHeightChange) > 4) FitHeightToContent();
        };
        FitHeightToContent();
    }

    /// <summary>窗口高度双向贴合内容：矮于视口则收缩消除空白，高于工作区则顶到上限走滚动。</summary>
    private void FitHeightToContent()
    {
        if (ContentScroll.Content is not FrameworkElement fe) return;
        // 取 ScrollViewer 的 ExtentHeight：ScrollContentPresenter 会把"比视口矮"的内容拉伸到视口高度，
        // 内容的 ActualHeight 因此恒等于视口高，旧算法永远算出"无需收缩"，窗口底部会多出一条空白带。
        var extent = ContentScroll.ExtentHeight;
        if (extent <= 0) extent = fe.ActualHeight;
        if (extent <= 0) return;
        var chrome = ActualHeight - ContentScroll.ActualHeight; // 标题栏 + 按钮区 + 窗口边框
        var need = Math.Ceiling(extent + chrome + 2);
        var max = SystemParameters.WorkArea.Height - 24;
        var target = Math.Min(Math.Max(need, 480), max);
        if (Math.Abs(target - ActualHeight) <= 4) return; // 布局圆整余量，避免微小抖动反复调整
        Top -= (target - ActualHeight) / 2; // 高度变化后窗口在屏幕上仍保持居中
        Height = target;
    }

    private void OnNavigateWebsite(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    /// <summary>取消：丢弃本次打开设置窗口以来的全部改动，回滚到打开时快照后关闭。</summary>
    private void OnCancel(object sender, RoutedEventArgs e)
    {
        _vm.RestoreSettings(_snapshot);
        Close();
    }

    /// <summary>设置窗口关闭即保存（“保存设置”按钮 / 标题栏 X / Esc 取消后的收尾——取消已先回滚，此处落盘的是回滚后的值）。</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        _vm.Options.PropertyChanged -= OnOptionsPropertyChanged; // 窗口即开即弃，退订防泄漏
        _vm.SaveSettings();
    }
}
