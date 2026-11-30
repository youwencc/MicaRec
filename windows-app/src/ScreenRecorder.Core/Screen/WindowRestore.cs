using System.Runtime.InteropServices;

namespace ScreenRecorder.Core.Screen;

/// <summary>
/// 窗口录制辅助：gdigrab 按窗口 rect 做 BitBlt，窗口最小化（iconic）后 rect 被移到 (-32000,-32000)，
/// 抓到的是黑帧甚至直接失败；PrintWindow / WGC 对最小化窗口同样拿不到画面（OS 层不渲染）。
/// 解法：把最小化的目标窗口“不抢焦点”地还原并临时移到虚拟桌面之外——窗口保持正常渲染状态，
/// gdigrab 能连续抓到完整画面（实测有效）；恢复或停止录制时再移回原位。
/// </summary>
public static class WindowRestore
{
    private const int SwShownoactivate = 4;
    private static readonly IntPtr HwndBottom = new(1);
    private const uint SwpNozorder = 0x0004;
    private const uint SwpNoactivate = 0x0010;
    private const int SmXvirtualscreen = 76;
    private const int SmCxvirtualscreen = 78;

    public readonly record struct Rect(int X, int Y, int Width, int Height);

    public static bool IsAlive(IntPtr hWnd) => IsWindow(hWnd);

    public static bool IsMinimized(IntPtr hWnd) => IsWindow(hWnd) && IsIconic(hWnd);

    /// <summary>窗口当前是否为前台窗口（用户点击任务栏等主动激活时据此把窗口移回屏幕内）。</summary>
    public static bool IsForeground(IntPtr hWnd) => IsWindow(hWnd) && GetForegroundWindow() == hWnd;

    /// <summary>
    /// 把（可能最小化的）窗口无焦点还原并移到虚拟桌面右侧之外。
    /// 还原后的 rect 即用户最小化前看到的位置，通过 <paramref name="savedRect"/> 带回供恢复使用。
    /// </summary>
    public static bool MoveOffScreen(IntPtr hWnd, out Rect savedRect)
    {
        savedRect = default;
        if (!IsWindow(hWnd)) return false;

        // 注意：iconic 状态下 GetWindowRect 给的是 (-32000,-32000) 的占位 rect（约 160×28），
        // 必须先还原再取尺寸。
        if (IsIconic(hWnd)) ShowWindow(hWnd, SwShownoactivate);

        if (!GetWindowRect(hWnd, out var r)) return false;
        var w = r.Right - r.Left;
        var h = r.Bottom - r.Top;
        if (w <= 0 || h <= 0) return false;
        savedRect = new Rect(r.Left, r.Top, w, h);

        // 虚拟桌面右边界之外再留 100px 余量；纵坐标保持原位
        var x = GetSystemMetrics(SmXvirtualscreen) + GetSystemMetrics(SmCxvirtualscreen) + 100;
        return SetWindowPos(hWnd, HwndBottom, x, savedRect.Y, w, h, SwpNoactivate);
    }

    /// <summary>把移出屏幕的窗口放回指定 rect（不改 z 序、不抢焦点）。</summary>
    public static bool MoveToRect(IntPtr hWnd, Rect rect)
    {
        if (!IsWindow(hWnd)) return false;
        return SetWindowPos(hWnd, IntPtr.Zero, rect.X, rect.Y, rect.Width, rect.Height, SwpNozorder | SwpNoactivate);
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }
}
