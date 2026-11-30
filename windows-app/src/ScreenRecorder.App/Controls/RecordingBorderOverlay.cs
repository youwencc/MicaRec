using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using ScreenRecorder.Core.Models;
using Serilog;

namespace ScreenRecorder.App.Controls;

/// <summary>
/// 区域录制的“安全框”：录制期间沿选区外侧显示一圈红线，标示画面边界。
/// 四条红线完全落在录制矩形之外（与选区之间另留安全间隙），ddagrab/gdigrab 只抓选区矩形，
/// 因此红线只给用户看，不会被录进视频。
/// 摆位全部使用物理像素，并通过 GetWindowRect 回读校验、偏差自动重摆，
/// 保证任意分辨率 / DPI 缩放下位置准确；实际位置写入日志便于诊断。
/// </summary>
public sealed class RecordingBorderOverlay
{
    private const int Thickness = 3; // 线宽（物理像素）
    private const int Gap = 4;       // 线与录制边缘的空隙（物理像素），吸收系统级偏差
    private const uint SwpNoactivate = 0x0010;

    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly ILogger _log = Log.ForContext<RecordingBorderOverlay>();
    private static readonly Brush LineBrush = Freeze("#F5485A");

    private readonly Window[] _strips;
    private (int X, int Y, int W, int H)[]? _lastRects;

    public RecordingBorderOverlay()
    {
        _strips = Enumerable.Range(0, 4).Select(_ =>
        {
            var win = new Window
            {
                WindowStyle = WindowStyle.None,
                // 不透明纯色窗口：整个窗口就是一条红线，不引入透明合成层的任何坐标怪癖
                AllowsTransparency = false,
                ResizeMode = ResizeMode.NoResize,
                Topmost = true,
                ShowInTaskbar = false,
                ShowActivated = false,
                Focusable = false,
                IsHitTestVisible = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                // 先藏在屏幕外，由 PlaceExactly 用物理像素就位后再显示
                Left = -2000,
                Top = -2000,
                Background = LineBrush
            };
            // 跨 DPI 显示器时 WPF 会自动缩放窗口 rect，这里强制回摆到目标物理位置
            win.DpiChanged += OnStripDpiChanged;
            return win;
        }).ToArray();
    }

    /// <summary>显示红线框。region 为相对显示器左上角的物理像素范围，monitor 为该显示器在虚拟桌面中的范围。</summary>
    public void Show(RegionRect region, RegionRect monitor)
    {
        Hide();
        var x = monitor.X + region.X;
        var y = monitor.Y + region.Y;
        var w = region.Width;
        var h = region.Height;
        var o = Thickness + Gap; // 线内缘离录制边缘的距离

        _lastRects = new (int, int, int, int)[]
        {
            (x - o, y - o, w + 2 * o, Thickness),        // 上
            (x - o, y + h + Gap, w + 2 * o, Thickness),  // 下
            (x - o, y, Thickness, h),                    // 左
            (x + w + Gap, y, Thickness, h)               // 右
        };

        for (var i = 0; i < 4; i++)
        {
            var win = _strips[i];
            var helper = new WindowInteropHelper(win);
            var hwnd = helper.Handle;
            if (hwnd == IntPtr.Zero)
            {
                helper.EnsureHandle();
                hwnd = helper.Handle;
                if (hwnd == IntPtr.Zero) continue;
            }

            SetClickThrough(hwnd);
            var rect = _lastRects[i];
            PlaceExactly(hwnd, rect); // 先就位
            if (!win.IsVisible) win.Show();
            SetClickThrough(hwnd);
            PlaceExactly(hwnd, rect); // 显示后再校验一次
        }
        _log.Information("显示录制安全框: region={Region} monitor={Monitor} gap={Gap}", region, monitor, Gap);
    }

    public void Hide()
    {
        _lastRects = null;
        foreach (var w in _strips) w.Hide();
    }

    public void Close()
    {
        _lastRects = null;
        foreach (var w in _strips) w.Close();
    }

    private void OnStripDpiChanged(object sender, DpiChangedEventArgs e)
    {
        if (_lastRects is null) return;
        for (var i = 0; i < 4; i++)
        {
            var hwnd = new WindowInteropHelper(_strips[i]).Handle;
            if (hwnd != IntPtr.Zero) PlaceExactly(hwnd, _lastRects[i]);
        }
    }

    /// <summary>
    /// 摆位并用 GetWindowRect 回读校验；有偏差立即重摆（最多 3 次），
    /// 仍无法对齐时记 Warning（目标/实际值都在日志里，便于诊断 DPI 相关问题）。
    /// </summary>
    private void PlaceExactly(IntPtr hwnd, (int X, int Y, int W, int H) rect)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (!SetWindowPos(hwnd, HwndTopmost, rect.X, rect.Y, rect.W, rect.H, SwpNoactivate)) return;
            if (!GetWindowRect(hwnd, out var r)) return;
            if (r.Left == rect.X && r.Top == rect.Y
                && r.Right - r.Left == rect.W && r.Bottom - r.Top == rect.H) return;

            if (attempt >= 2)
            {
                _log.Warning(
                    "红线窗口摆位偏差: 目标({X},{Y},{W},{H}) 实际({L},{T})-({R},{B})",
                    rect.X, rect.Y, rect.W, rect.H, r.Left, r.Top, r.Right, r.Bottom);
                return;
            }
        }
    }

    private static void SetClickThrough(IntPtr hwnd)
    {
        var ex = GetWindowLong(hwnd, GwlExstyle);
        SetWindowLong(hwnd, GwlExstyle, ex | WsExTransparent | WsExToolwindow | WsExNoactivate);
    }

    private static Brush Freeze(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    private const int GwlExstyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolwindow = 0x00000080;
    private const int WsExNoactivate = 0x08000000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }
}
