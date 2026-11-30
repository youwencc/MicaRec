using System.Runtime.InteropServices;

namespace ScreenRecorder.App.Services;

/// <summary>
/// 全局鼠标低级钩子（WH_MOUSE_LL），仅用于捕获"点击发生"事件以绘制点击特效。
/// 钩子回调必须快速返回，事件只抛坐标，绘制由 UI 层完成。
/// </summary>
public sealed class MouseHook : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;

    private IntPtr _hook;
    private NativeMethods.MouseProc? _proc; // 防 GC 回收委托

    /// <summary>鼠标按下（屏幕物理像素坐标，UI 线程触发）。</summary>
    public event Action<System.Windows.Point>? MouseDown;

    public bool Installed => _hook != IntPtr.Zero;

    public void Install()
    {
        if (_hook != IntPtr.Zero) return;
        _proc = HookProc;
        _hook = NativeMethods.SetWindowsHookEx(WhMouseLl, _proc, NativeMethods.GetModuleHandle(null), 0);
    }

    public void Remove()
    {
        if (_hook == IntPtr.Zero) return;
        NativeMethods.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    private IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            var msg = wParam.ToInt32();
            if (msg is WmLButtonDown or WmRButtonDown)
            {
                var info = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                MouseDown?.Invoke(new System.Windows.Point(info.pt.x, info.pt.y));
            }
        }
        return NativeMethods.CallNextHookEx(_hook, code, wParam, lParam);
    }

    public void Dispose() => Remove();

    private static class NativeMethods
    {
        public delegate IntPtr MouseProc(int code, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int x, y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData, flags, time;
            public UIntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, MouseProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        public static extern IntPtr GetModuleHandle(string? lpModuleName);
    }
}
