using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace ScreenRecorder.App.Services;

/// <summary>
/// 窗口外观：改用不透明窗口后，圆角与投影交给 DWM（Win11 原生），
/// 不再用 AllowsTransparency 自绘切角——分层窗口会关掉 ClearType 并走软件合成。
/// Win10 没有 DWMWA_WINDOW_CORNER_PREFERENCE，退回 SetWindowRgn 裁圆角：
/// 会有 1px 级锯齿，但比直角更接近设计稿，且不影响文字锐度。
///
/// 关键点：Win10 的窗口区域一旦设上就“固定”了，窗口尺寸变化后必须重建，
/// 否则多出来的部分不会被绘制（表现为底部/右侧一条桌面透出来，看着像界面被裁掉）。
/// 主窗是 SizeToContent 的——错误条、结果条一出现高度就变，所以这里必须盯住 WM_SIZE。
/// </summary>
internal static class WindowEffects
{
    private const int DwmwaWindowCornerPreference = 33; // DWMWA_WINDOW_CORNER_PREFERENCE
    private const int DwmwcpRound = 2;                  // DWMWCP_ROUND

    private const int WmSize = 0x0005;

    /// <summary>Win10 自绘圆角半径（DIP），与设计稿窗口圆角一致。</summary>
    private const double FallbackRadius = 12;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr hRgn, bool redraw);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    /// <summary>给窗口加圆角：Win11 走 DWM；Win10 用窗口区域裁剪，尺寸变化时重建。</summary>
    public static void ApplyRoundedCorners(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (Environment.OSVersion.Version.Build >= 22000)
        {
            var preference = DwmwcpRound;
            try
            {
                DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));
            }
            catch (DllNotFoundException)
            {
                // 极老系统无 dwmapi，忽略即可：窗口保持直角
            }
            return;
        }

        ApplyRegion(window, hwnd);

        // 用 WM_SIZE 而不是 SizeChanged：WM_SIZE 的 lParam 直接给出新的客户区宽高，
        // 不依赖“此刻 GetWindowRect 是否已经更新”，SizeToContent 下也不会有半帧延迟。
        var source = HwndSource.FromHwnd(hwnd);
        source?.AddHook((IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg == WmSize)
            {
                var w = (int)(lParam.ToInt64() & 0xFFFF);
                var h2 = (int)((lParam.ToInt64() >> 16) & 0xFFFF);
                if (w > 0 && h2 > 0) ApplyRegionSize(window, hwnd, w, h2);
            }
            return IntPtr.Zero;
        });

        // 换到不同 DPI 的显示器时，圆角半径要按新缩放重算
        window.DpiChanged += (_, _) => ApplyRegion(window, hwnd);
    }

    /// <summary>用当前窗口矩形裁剪（初始化 / DPI 变化时用）。</summary>
    private static void ApplyRegion(Window window, IntPtr hwnd)
    {
        if (!GetWindowRect(hwnd, out var rect)) return;
        ApplyRegionSize(window, hwnd, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }

    /// <summary>用给定像素尺寸重建圆角区域（WM_SIZE 通知的尺寸）。</summary>
    private static void ApplyRegionSize(Window window, IntPtr hwnd, int width, int height)
    {
        if (width <= 0 || height <= 0) return;

        var scale = VisualTreeHelper.GetDpi(window).DpiScaleX;
        if (scale <= 0) scale = 1;
        var radius = (int)Math.Round(FallbackRadius * scale * 2); // CreateRoundRectRgn 的椭圆宽高
        if (radius < 2) radius = 2;

        try
        {
            var rgn = CreateRoundRectRgn(0, 0, width + 1, height + 1, radius, radius);
            if (rgn == IntPtr.Zero) return;
            // 成功后区域句柄归系统所有，不能再 DeleteObject
            if (SetWindowRgn(hwnd, rgn, true) == 0)
            {
                // 失败时句柄仍归调用方，先删掉避免泄漏
                DeleteObject(rgn);
            }
        }
        catch (DllNotFoundException)
        {
            // 无 gdi32（理论上不存在），保持直角
        }
    }
}
