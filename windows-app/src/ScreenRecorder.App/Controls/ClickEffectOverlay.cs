using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ScreenRecorder.App.Services;
using ScreenRecorder.Core.Models;

namespace ScreenRecorder.App.Controls;

/// <summary>
/// 鼠标点击特效覆盖层：铺满整个虚拟屏幕的透明置顶窗口（点击穿透），
/// 在每次鼠标按下处按用户配置的样式播放点击动效（见 <see cref="ClickEffectRenderer"/>）。
/// 桌面合成器会把该层一并录进视频。
/// </summary>
public sealed class ClickEffectOverlay : Window
{
    private const int GwlExstyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExToolWindow = 0x80;
    private const int WsExNoactivate = 0x0800_0000;

    private readonly Canvas _canvas = new();
    private readonly MouseHook _hook = new();
    private readonly ClickEffectRenderer _renderer = new();

    public ClickEffectOverlay()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        IsHitTestVisible = false;
        Focusable = false;

        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        Content = _canvas;
        _hook.MouseDown += OnMouseDown;
    }

    /// <summary>应用用户自定义配置（样式 / 左右键颜色 / 光圈大小 / 深浅），改动即时生效。</summary>
    /// <param name="sizeScale">光圈大小倍率（百分比 ÷100）。</param>
    /// <param name="intensity">特效深浅系数（百分比 ÷100）。</param>
    public void Configure(ClickEffectStyle style, Color left, Color right, double sizeScale, double intensity)
    {
        _renderer.Style = style;
        _renderer.LeftColor = left;
        _renderer.RightColor = right;
        _renderer.SizeScale = sizeScale;
        _renderer.Intensity = intensity;
    }

    /// <summary>显示覆盖层并安装鼠标钩子。</summary>
    public new void Show()
    {
        if (IsVisible) return;
        base.Show();
        _hook.Install();
    }

    /// <summary>隐藏覆盖层并卸载钩子。</summary>
    public new void Hide()
    {
        _hook.Remove();
        _canvas.Children.Clear();
        base.Hide();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // 点击穿透 + 不抢焦点：录制时用户操作不能被覆盖层挡住
        var hwnd = new WindowInteropHelper(this).Handle;
        var ex = NativeMethods.GetWindowLong(hwnd, GwlExstyle);
        NativeMethods.SetWindowLong(hwnd, GwlExstyle, ex | WsExTransparent | WsExToolWindow | WsExNoactivate);
    }

    private void OnMouseDown(Point screenPx)
    {
        // 钩子回调给出物理像素，转成 WPF 的 DIP 坐标
        var source = PresentationSource.FromVisual(this) as HwndSource;
        var dip = source?.CompositionTarget.TransformFromDevice.Transform(screenPx) ?? screenPx;
        var local = new Point(dip.X - Left, dip.Y - Top);
        if (local.X < 0 || local.Y < 0 || local.X > Width || local.Y > Height) return;

        bool rightClick = Mouse.RightButton == MouseButtonState.Pressed;
        _renderer.Spawn(_canvas, local, rightClick);
    }

    protected override void OnClosed(EventArgs e)
    {
        _hook.Dispose();
        base.OnClosed(e);
    }

    private static class NativeMethods
    {
        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        public static extern int GetWindowLong(IntPtr hwnd, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
        public static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    }
}
