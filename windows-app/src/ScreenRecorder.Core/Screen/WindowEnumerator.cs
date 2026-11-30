using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace ScreenRecorder.Core.Screen;

public sealed record WindowInfo(long Handle, string Title, string ProcessName)
{
    public string DisplayName =>
        string.IsNullOrEmpty(ProcessName) ? Title : $"{Title}  ·  {ProcessName}";

    // ComboBox 选中框未展开时走 ToString() 渲染（下拉面板在 Popup 内，容器延迟生成）
    public override string ToString() => DisplayName;
}

/// <summary>枚举可录制的顶层窗口（可见、未最小化、非工具窗口、非 UWP 隐藏窗口）。</summary>
public static class WindowEnumerator
{
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExAppWindow = 0x00040000;
    private const uint GwOwner = 4;
    private const int DwmwaCloaked = 14;

    public static IReadOnlyList<WindowInfo> GetWindows()
    {
        var result = new List<WindowInfo>();
        var self = (uint)Environment.ProcessId;

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;

            var length = GetWindowTextLength(hWnd);
            if (length == 0) return true;

            var ex = GetWindowLongW(hWnd, GwlExStyle);
            var isAppWindow = (ex & WsExAppWindow) != 0;
            if ((ex & WsExToolWindow) != 0 && !isAppWindow) return true;
            if (GetWindow(hWnd, GwOwner) != IntPtr.Zero && !isAppWindow) return true;

            if (DwmGetWindowAttribute(hWnd, DwmwaCloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            GetWindowThreadProcessId(hWnd, out var pid);
            if (pid == self) return true;

            var sb = new StringBuilder(length + 1);
            GetWindowText(hWnd, sb, sb.Capacity);
            var title = sb.ToString();
            if (title == "Program Manager") return true;

            var processName = string.Empty;
            try { processName = Process.GetProcessById((int)pid).ProcessName; } catch { /* 权限不足 */ }

            result.Add(new WindowInfo(hWnd.ToInt64(), title, processName));
            return true;
        }, IntPtr.Zero);

        return result;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
}
