using System.Runtime.InteropServices;
using ScreenRecorder.Core.Localization;
using ScreenRecorder.Core.Models;

namespace ScreenRecorder.Core.Screen;

public sealed record ScreenInfo(int Index, string DeviceName, RegionRect Bounds, bool IsPrimary)
{
    public string DisplayName => Loc.F("screen.display.fmt",
        (Index + 1).ToString(), IsPrimary ? Loc.T("screen.primary") : string.Empty,
        Bounds.Width, Bounds.Height);

    // ComboBox 选中框未展开时走 ToString() 渲染（下拉面板在 Popup 内，容器延迟生成）
    public override string ToString() => DisplayName;
}

/// <summary>
/// 枚举显示器（物理像素坐标，要求进程为 PerMonitorV2 DPI 感知，见 app.manifest）。
/// 主显示器排在第 0 位，与 ddagrab 的 output_idx 在绝大多数单显卡环境下一致。
/// </summary>
public static class ScreenEnumerator
{
    private const uint MonitorinfofPrimary = 1;

    public static IReadOnlyList<ScreenInfo> GetScreens()
    {
        var raw = new List<(string name, RegionRect bounds, bool primary)>();

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMonitor, IntPtr _, ref Rect _, IntPtr _) =>
        {
            var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
            if (GetMonitorInfo(hMonitor, ref info))
            {
                var r = info.Monitor;
                raw.Add((info.Device, new RegionRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top),
                    (info.Flags & MonitorinfofPrimary) != 0));
            }
            return true;
        }, IntPtr.Zero);

        return raw
            .OrderByDescending(m => m.primary)
            .Select((m, i) => new ScreenInfo(i, m.name, m.bounds, m.primary))
            .ToList();
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfoEx lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Device;
    }
}
