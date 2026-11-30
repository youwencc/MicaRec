using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using ScreenRecorder.Core.Models;

namespace ScreenRecorder.App.Services;

/// <summary>主窗口预览区使用的缩略图：屏幕走 GDI 抓屏，窗口走 PrintWindow（仅空闲时低频刷新）。</summary>
public static class ThumbnailService
{
    public static BitmapSource? Capture(RegionRect bounds, int maxWidth)
    {
        if (bounds.IsEmpty) return null;

        try
        {
            using var full = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(full))
            {
                g.CopyFromScreen(bounds.X, bounds.Y, 0, 0, full.Size);
            }

            return Scale(full, maxWidth);
        }
        catch
        {
            // 锁屏、UAC 安全桌面等场景会抓取失败，忽略即可。
            return null;
        }
    }

    /// <summary>
    /// 抓取指定窗口的内容做预览。PrintWindow 从窗口自身表面渲染，窗口被遮挡也能抓到；
    /// PW_RENDERFULLCONTENT（0x2）支持 DirectComposition / 硬件渲染窗口（Win8.1+）。
    /// </summary>
    public static BitmapSource? CaptureWindow(long handle, int maxWidth)
    {
        var hwnd = (IntPtr)handle;
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || IsIconic(hwnd)) return null;

        try
        {
            // 优先 DWM 扩展框架边界（不含阴影），失败退回 GetWindowRect
            if (DwmGetWindowAttribute(hwnd, DwmwaExtendedFrameBounds, out var r, Marshal.SizeOf<RECT>()) != 0
                && !GetWindowRect(hwnd, out r))
            {
                return null;
            }
            var w = r.Right - r.Left;
            var h = r.Bottom - r.Top;
            if (w <= 0 || h <= 0) return null;

            using var full = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(full))
            {
                var hdc = g.GetHdc();
                try
                {
                    if (!PrintWindow(hwnd, hdc, PwRenderFullContent))
                        g.CopyFromScreen(r.Left, r.Top, 0, 0, full.Size); // PrintWindow 失败时按矩形抓屏兜底
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }
            }

            return Scale(full, maxWidth);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>等比缩放并转为可跨线程使用的 BitmapSource。</summary>
    private static BitmapSource Scale(Bitmap full, int maxWidth)
    {
        var width = Math.Min(maxWidth, full.Width);
        var height = Math.Max(1, (int)((double)full.Height * width / full.Width));
        using var small = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            g.DrawImage(full, 0, 0, width, height);
        }

        var hBitmap = small.GetHbitmap();
        try
        {
            var source = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze(); // 允许跨线程使用
            return source;
        }
        finally
        {
            DeleteObject(hBitmap);
        }
    }

    private const int DwmwaExtendedFrameBounds = 9;
    private const uint PwRenderFullContent = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT rect, int size);
}
