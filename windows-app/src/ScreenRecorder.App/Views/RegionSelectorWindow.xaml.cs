using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ScreenRecorder.Core.Localization;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Core.Screen;

namespace ScreenRecorder.App.Views;

/// <summary>比例预设。</summary>
/// <param name="Ratio">比例标签（如 "16:9"），显示在尺寸旁。</param>
/// <param name="Width">标称宽；0 表示“自由框选”（不锁定比例）。</param>
public sealed record RegionPreset(string Display, string Ratio, int Width, int Height)
{
    public override string ToString() => Display;
}

/// <summary>
/// 区域选择遮罩：覆盖所选显示器。
///  - 自由模式：拖拽框选，松开即确认；
///  - 预设模式（下拉选择比例后）：选区锁定宽高比，可整体拖动、拖四角等比缩放，
///    Enter / 双击选区 / 确认按钮生效，拖选区外空白回到自由框选。
/// 窗口位置用 SetWindowPos 按物理像素设置（避免多显示器不同缩放比下 WPF 的 DIP 换算偏差），
/// 结果换算为相对于该显示器左上角的物理像素范围（宽高取偶数）。
/// </summary>
public partial class RegionSelectorWindow : Window
{
    private const int MinPhysical = 64;            // 选区最小物理尺寸
    private const double HandleHit = 14;           // 角柄命中半径（DIP）
    private const double PresetFillRatio = 0.9;    // 预设初始选区占屏幕比例上限

    private static readonly RegionPreset FreePreset = new(Loc.T("region.preset.free"), "", 0, 0);

    private static readonly RegionPreset[] Presets =
    {
        new("16:9 · 1920×1080", "16:9", 1920, 1080),
        new("16:9 · 3840×2160", "16:9", 3840, 2160),
        new("4:3 · 640×480", "4:3", 640, 480),
        new("4:3 · 1024×768", "4:3", 1024, 768),
        new("21:9 · 2560×1080", "21:9", 2560, 1080),
        new("21:9 · 3440×1440", "21:9", 3440, 1440)
    };

    private static readonly Brush FreeFrameBrush = Freeze("#38BDF8");
    private static readonly Brush PresetFrameBrush = Freeze("#F5485A");

    private enum DragMode { None, FreeSelect, MovePreset, ResizePreset }

    private readonly ScreenInfo _screen;
    private readonly string _freeHint;
    private readonly string _presetHint;
    private Point? _start;
    private Rect _selection = Rect.Empty;
    private DragMode _mode = DragMode.None;
    private bool _presetMode;      // 预设选区待确认
    private double _ratio;         // 预设宽高比（W/H）；0 = 自由
    private string _ratioLabel = string.Empty; // 显示在尺寸旁的比例标签
    private int _corner;           // 命中的角（1 左上 2 右上 3 左下 4 右下）
    private Point _dragOrigin;
    private Rect _resizeAnchor;

    private RegionSelectorWindow(ScreenInfo screen)
    {
        InitializeComponent();
        _screen = screen;

        _freeHint = Loc.T("region.hint.free");
        _presetHint = Loc.T("region.hint.preset");
        HintText.Text = _freeHint;
        PresetLabel.Text = Loc.T("region.presets");
        AdjustBtn.Content = Loc.T("region.adjust");
        ConfirmBtn.Content = Loc.T("region.confirm");
        PresetBox.ItemsSource = new[] { FreePreset }.Concat(Presets).ToList();
        PresetBox.SelectedIndex = 0;
        ActionsPanel.SizeChanged += (_, _) => PlaceActionsPanel(); // 测量完成/DPI 变化后重摆

        SourceInitialized += (_, _) => PositionOnScreen();
        DpiChanged += (_, _) => PositionOnScreen();
        SizeChanged += (_, _) => FullRect.Rect = new Rect(0, 0, ActualWidth, ActualHeight);
        Loaded += (_, _) =>
        {
            Activate();
            Focus();
        };
    }

    public RegionRect? Result { get; private set; }

    /// <summary>显示遮罩并等待用户框选；取消返回 null。</summary>
    public static RegionRect? Pick(ScreenInfo screen)
    {
        var window = new RegionSelectorWindow(screen);
        window.ShowDialog();
        return window.Result;
    }

    private void PositionOnScreen()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var b = _screen.Bounds;
        SetWindowPos(hwnd, new IntPtr(-1) /* HWND_TOPMOST */, b.X, b.Y, b.Width, b.Height, 0x0010 /* SWP_NOACTIVATE */);
    }

    private double DpiX => VisualTreeHelper.GetDpi(this).DpiScaleX;
    private double DpiY => VisualTreeHelper.GetDpi(this).DpiScaleY;

    // ───────────────────────────── 鼠标交互 ─────────────────────────────

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);

        if (_presetMode)
        {
            // 角柄命中优先（角柄允许点在选区边角外侧），否则会误入“选区外→自由框选”分支
            var corner = HitCorner(p);
            if (corner != 0)
            {
                _corner = corner;
                _mode = DragMode.ResizePreset;
                _dragOrigin = p;
                _resizeAnchor = _selection;
                HideActions(); // 拖拽中隐藏按钮，露出角柄
                CaptureMouse();
                return;
            }

            if (_selection.Contains(p))
            {
                if (e.ClickCount == 2)
                {
                    ConfirmSelection();
                    return;
                }
                // 选区内拖动：移动位置
                _mode = DragMode.MovePreset;
                _dragOrigin = p;
                HideActions();
                CaptureMouse();
                return;
            }
            // 选区外：落到自由框选
        }

        // 重新框选，松开即确认
        _start = p;
        _selection = Rect.Empty;
        _presetMode = false;
        _ratio = 0;
        _ratioLabel = string.Empty;
        _mode = DragMode.FreeSelect;
        Frame.BorderBrush = FreeFrameBrush;
        HideActions();
        HintText.Text = _freeHint;
        Frame.Visibility = Visibility.Visible;
        SizeTag.Visibility = Visibility.Visible;
        CaptureMouse();
        UpdateSelection(p);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        switch (_mode)
        {
            case DragMode.FreeSelect:
                if (_start is not null) UpdateSelection(p);
                break;
            case DragMode.MovePreset:
                MoveSelection(p);
                break;
            case DragMode.ResizePreset:
                ResizeSelection(p);
                break;
            default:
                if (_presetMode && _selection.Contains(p))
                    Cursor = HitCorner(p) != 0 ? Cursors.SizeNWSE : Cursors.SizeAll;
                else
                    Cursor = Cursors.Cross;
                break;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_mode == DragMode.FreeSelect)
        {
            if (_start is null) return;
            ReleaseMouseCapture();
            UpdateSelection(e.GetPosition(this));
            _start = null;
            _mode = DragMode.None;

            var px = ToPhysical(_selection).Normalize();
            if (px.Width < MinPhysical || px.Height < MinPhysical)
            {
                // 选得太小视为误操作，重新选。
                HoleRect.Rect = Rect.Empty;
                Frame.Visibility = Visibility.Collapsed;
                SizeTag.Visibility = Visibility.Collapsed;
                return;
            }

            Result = px;
            Close();
        }
        else if (_mode == DragMode.ResizePreset)
        {
            // 缩放完成：选区锁定，右下角显示 继续调整 / 确认
            ReleaseMouseCapture();
            _mode = DragMode.None;
            ShowActions();
        }
        else if (_mode == DragMode.MovePreset)
        {
            // 移动完成：同样显示操作按钮
            ReleaseMouseCapture();
            _mode = DragMode.None;
            ShowActions();
        }
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e) => Close();

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
        else if (e.Key == Key.Enter && _presetMode) ConfirmSelection();
    }

    // ───────────────────────────── 选区绘制 / 几何 ─────────────────────────────

    private void UpdateSelection(Point current)
    {
        var s = _start!.Value;
        var x1 = Math.Clamp(Math.Min(s.X, current.X), 0, ActualWidth);
        var y1 = Math.Clamp(Math.Min(s.Y, current.Y), 0, ActualHeight);
        var x2 = Math.Clamp(Math.Max(s.X, current.X), 0, ActualWidth);
        var y2 = Math.Clamp(Math.Max(s.Y, current.Y), 0, ActualHeight);
        _selection = new Rect(x1, y1, x2 - x1, y2 - y1);
        RefreshSelectionVisual();
    }

    private void RefreshSelectionVisual()
    {
        // Rect.Empty 的坐标是 ∞，画到 Canvas 上会抛 ArgumentException 崩溃
        if (_selection.IsEmpty) return;
        HoleRect.Rect = _selection;
        Canvas.SetLeft(Frame, _selection.X);
        Canvas.SetTop(Frame, _selection.Y);
        Frame.Width = _selection.Width;
        Frame.Height = _selection.Height;

        var px = ToPhysical(_selection);
        SizeText.Text = _presetMode && !string.IsNullOrEmpty(_ratioLabel)
            ? $"{px.Width} × {px.Height} · {_ratioLabel}"
            : $"{px.Width} × {px.Height}";
        Canvas.SetLeft(SizeTag, _selection.X);
        Canvas.SetTop(SizeTag, Math.Max(0, _selection.Y - 28));
        PlaceActionsPanel();
    }

    private RegionRect ToPhysical(Rect r) => new(
        (int)Math.Round(r.X * DpiX),
        (int)Math.Round(r.Y * DpiY),
        (int)Math.Round(r.Width * DpiX),
        (int)Math.Round(r.Height * DpiY));

    /// <summary>命中角柄：1 左上 2 右上 3 左下 4 右下，0 = 未命中。</summary>
    private int HitCorner(Point p)
    {
        var r = _selection;
        if (r.IsEmpty) return 0;
        if (Math.Abs(p.X - r.Left) <= HandleHit && Math.Abs(p.Y - r.Top) <= HandleHit) return 1;
        if (Math.Abs(p.X - r.Right) <= HandleHit && Math.Abs(p.Y - r.Top) <= HandleHit) return 2;
        if (Math.Abs(p.X - r.Left) <= HandleHit && Math.Abs(p.Y - r.Bottom) <= HandleHit) return 3;
        if (Math.Abs(p.X - r.Right) <= HandleHit && Math.Abs(p.Y - r.Bottom) <= HandleHit) return 4;
        return 0;
    }

    private void MoveSelection(Point p)
    {
        var dx = p.X - _dragOrigin.X;
        var dy = p.Y - _dragOrigin.Y;
        _dragOrigin = p;
        var x = Math.Clamp(_selection.X + dx, 0, Math.Max(0, ActualWidth - _selection.Width));
        var y = Math.Clamp(_selection.Y + dy, 0, Math.Max(0, ActualHeight - _selection.Height));
        _selection = new Rect(x, y, _selection.Width, _selection.Height);
        RefreshSelectionVisual();
    }

    /// <summary>从命中的角等比缩放选区（对角为锚点），限制在屏幕内。</summary>
    private void ResizeSelection(Point p)
    {
        var r = _resizeAnchor;
        double ax, ay;
        int sx, sy;
        switch (_corner)
        {
            case 1: ax = r.Right; ay = r.Bottom; sx = -1; sy = -1; break; // 左上，锚右下
            case 2: ax = r.Left; ay = r.Bottom; sx = 1; sy = -1; break;   // 右上，锚左下
            case 3: ax = r.Right; ay = r.Top; sx = -1; sy = 1; break;     // 左下，锚右上
            default: ax = r.Left; ay = r.Top; sx = 1; sy = 1; break;      // 右下，锚左上
        }

        var dx = Math.Max((p.X - ax) * sx, 0);
        var dy = Math.Max((p.Y - ay) * sy, 0);
        var dw = Math.Max(Math.Max(dx, dy * _ratio), MinPhysical / DpiX);

        var maxW = sx < 0 ? ax : ActualWidth - ax;
        var maxH = sy < 0 ? ay : ActualHeight - ay;
        dw = Math.Min(dw, Math.Min(maxW, maxH * _ratio));

        var dh = dw / _ratio;
        var nx = sx < 0 ? ax - dw : ax;
        var ny = sy < 0 ? ay - dh : ay;
        _selection = new Rect(nx, ny, dw, dh);
        RefreshSelectionVisual();
    }

    // ───────────────────────────── 比例预设 ─────────────────────────────

    private void OnPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PresetBox.SelectedItem is not RegionPreset p) return;
        if (p.Width <= 0 || p.Height <= 0)
        {
            ExitPresetMode(); // “自由框选”
            return;
        }
        StartPreset(p);
    }

    /// <summary>进入预设模式：按比例生成初始选区（占屏幕 90% 以内，居中），等待用户调整/确认。</summary>
    private void StartPreset(RegionPreset p)
    {
        _ratio = (double)p.Width / p.Height;
        _ratioLabel = p.Ratio;
        var b = _screen.Bounds;
        var scale = Math.Min(1.0, Math.Min(b.Width * PresetFillRatio / p.Width, b.Height * PresetFillRatio / p.Height));
        var pw = ((int)Math.Round(p.Width * scale)) & ~1;
        var ph = ((int)Math.Round(p.Height * scale)) & ~1;
        var px = Math.Max(0, (b.Width - pw) / 2);
        var py = Math.Max(0, (b.Height - ph) / 2);
        _selection = new Rect(px / DpiX, py / DpiY, pw / DpiX, ph / DpiY);

        _presetMode = true;
        _start = null;
        _mode = DragMode.None;
        Frame.BorderBrush = PresetFrameBrush;
        Frame.Visibility = Visibility.Visible;
        SizeTag.Visibility = Visibility.Visible;
        HintText.Text = _presetHint;
        RefreshSelectionVisual();
        ShowActions();

        // 焦点还给窗口，避免 ComboBox 吃掉 Enter 确认
        Keyboard.ClearFocus();
        Focus();
    }

    private void ExitPresetMode()
    {
        _presetMode = false;
        _ratio = 0;
        _ratioLabel = string.Empty;
        _selection = Rect.Empty;
        _mode = DragMode.None;
        Frame.BorderBrush = FreeFrameBrush;
        Frame.Visibility = Visibility.Collapsed;
        SizeTag.Visibility = Visibility.Collapsed;
        HoleRect.Rect = Rect.Empty;
        HideActions();
        HintText.Text = _freeHint;
    }

    /// <summary>选区右下角显示 继续调整 / 确认 按钮。</summary>
    private void ShowActions()
    {
        ActionsPanel.Visibility = Visibility.Visible;
        // 刚从 Collapsed 变可见时 ActualWidth 还是 0，先强制测量再定位，
        // 否则面板会锚在选区角上、整体溢出到选区外
        ActionsPanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        PlaceActionsPanel();
    }

    private void HideActions() => ActionsPanel.Visibility = Visibility.Collapsed;

    /// <summary>操作按钮定位到选区右下角内侧；放不下时外移，并始终夹在屏幕内。</summary>
    private void PlaceActionsPanel()
    {
        if (ActionsPanel.Visibility != Visibility.Visible || _selection.IsEmpty) return;
        var w = ActionsPanel.ActualWidth > 0 ? ActionsPanel.ActualWidth : ActionsPanel.DesiredSize.Width;
        var h = ActionsPanel.ActualHeight > 0 ? ActionsPanel.ActualHeight : ActionsPanel.DesiredSize.Height;
        var x = _selection.Right - w - 8;
        var y = _selection.Bottom - h - 8;
        if (x < _selection.Left + 8) x = _selection.Right + 8;
        if (y < _selection.Top + 8) y = _selection.Bottom + 8;
        x = Math.Clamp(x, 4, Math.Max(4, ActualWidth - w - 4));
        y = Math.Clamp(y, 4, Math.Max(4, ActualHeight - h - 4));
        Canvas.SetLeft(ActionsPanel, x);
        Canvas.SetTop(ActionsPanel, y);
    }

    private void OnAdjustClick(object sender, RoutedEventArgs e)
    {
        // 继续调整：隐藏按钮（露出角柄），拖拽完成后会再次出现
        HideActions();
        Focus();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e) => ConfirmSelection();

    private void ConfirmSelection()
    {
        if (_selection.IsEmpty) return;
        var px = ToPhysical(_selection).Normalize();
        if (px.Width < MinPhysical || px.Height < MinPhysical) return;
        Result = px;
        Close();
    }

    private static Brush Freeze(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
}
