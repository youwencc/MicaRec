using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace ScreenRecorder.App.Services;

/// <summary>
/// 运行时绘制图标：MicaRec 品牌底（蓝→紫渐变圆角方块 + 白色录制圆点），
/// 托盘图标右下角叠加状态徽章（绿=空闲 / 红=录制中 / 蓝=已暂停）。
/// </summary>
public static class IconFactory
{
    public static readonly System.Drawing.Color Idle = System.Drawing.Color.FromArgb(62, 207, 107);      // #3ECF6B
    public static readonly System.Drawing.Color Recording = System.Drawing.Color.FromArgb(240, 74, 74);  // #F04A4A
    public static readonly System.Drawing.Color Paused = System.Drawing.Color.FromArgb(74, 140, 247);    // #4A8CF7

    /// <summary>绘制品牌图标（无状态徽章），用于主窗口图标。</summary>
    public static Icon CreateBrand(int size = 64) => Draw(size, badge: null);

    /// <summary>绘制托盘图标：品牌底 + 右下角状态徽章。</summary>
    public static Icon Create(System.Drawing.Color stateColor) => Draw(64, badge: stateColor);

    private static Icon Draw(int size, System.Drawing.Color? badge)
    {
        using var bitmap = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.Transparent);
            float s = size / 64f;

            // 蓝→紫渐变圆角方块（与界面 LogoGradientBrush 一致）
            using var path = RoundedRect(2 * s, 2 * s, 60 * s, 60 * s, 14 * s);
            using var gradient = new LinearGradientBrush(
                new PointF(0, 0), new PointF(size, size),
                System.Drawing.Color.FromArgb(255, 74, 140, 247),
                System.Drawing.Color.FromArgb(255, 122, 92, 255));
            g.FillPath(gradient, path);

            // 白色录制圆点
            using var core = new SolidBrush(System.Drawing.Color.White);
            var d = 22 * s;
            g.FillEllipse(core, 32 * s - d / 2, 29 * s - d / 2, d, d);

            // 状态徽章：右下角小圆（描白边保证在任何底色上可见）
            if (badge is { } color)
            {
                var bd = 20 * s;
                using var ring = new Pen(System.Drawing.Color.White, 2.5f * s);
                g.DrawEllipse(ring, 62 * s - bd - 2 * s, 62 * s - bd - 2 * s, bd, bd);
                using var fill = new SolidBrush(color);
                g.FillEllipse(fill, 62 * s - bd - 2 * s, 62 * s - bd - 2 * s, bd, bd);
            }
        }

        var hIcon = bitmap.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath RoundedRect(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        var d = r * 2;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static BitmapSource ToImageSource(Icon icon)
    {
        var source = Imaging.CreateBitmapSourceFromHIcon(
            icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        source.Freeze();
        return source;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
