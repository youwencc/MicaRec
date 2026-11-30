using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Serilog;

namespace ScreenRecorder.App.Services;

public enum HotkeyAction
{
    /// <summary>开始录制。</summary>
    Start,

    /// <summary>暂停 / 继续。</summary>
    PauseResume,

    /// <summary>停止录制并保存。</summary>
    Stop
}

/// <summary>全部快捷键配置（值为 "Ctrl+Alt+R" 形式的字符串，null = 未设置）。</summary>
public sealed class HotkeyConfig
{
    public bool Enabled { get; init; } = true;
    public string? Start { get; init; }
    public string? Pause { get; init; }
    public string? Stop { get; init; }
}

/// <summary>
/// 全局热键：基于 RegisterHotKey，主窗口隐藏到托盘时依然生效。
/// 通过 HwndSource 挂钩 WM_HOTKEY，事件在 UI 线程触发。
/// </summary>
public sealed class HotkeyManager : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x1, ModControl = 0x2, ModShift = 0x4, ModWin = 0x8;
    private const uint ModNoRepeat = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private const int IdStart = 1, IdPause = 2, IdStop = 3;

    private static readonly ILogger Log = Serilog.Log.ForContext<HotkeyManager>();

    private readonly Dictionary<int, HotkeyAction> _actions = new()
    {
        [IdStart] = HotkeyAction.Start,
        [IdPause] = HotkeyAction.PauseResume,
        [IdStop] = HotkeyAction.Stop
    };

    private HwndSource? _source;
    private HwndSourceHook? _hook;
    private readonly List<int> _registered = new();

    /// <summary>热键按下（UI 线程）。</summary>
    public event Action<HotkeyAction>? Pressed;

    /// <summary>挂钩窗口消息并在之后调用 <see cref="Apply"/>。</summary>
    public void Attach(Window window)
    {
        if (_source is not null) return;
        var hwnd = new WindowInteropHelper(window).Handle;
        _source = HwndSource.FromHwnd(hwnd);
        _hook = Hook;
        _source.AddHook(_hook);
    }

    /// <summary>
    /// 按配置重新注册全部热键。
    /// 返回注册失败的组合（通常是被其他程序占用），已注册成功的照常生效。
    /// </summary>
    public IReadOnlyList<string> Apply(HotkeyConfig config)
    {
        UnregisterAll();
        // Dispose 后（窗口句柄已释放）不再尝试注册，避免退出路径误报失败
        if (!config.Enabled || _source is null) return Array.Empty<string>();

        var failures = new List<string>();
        TryRegister(IdStart, config.Start, failures);
        TryRegister(IdPause, config.Pause, failures);
        TryRegister(IdStop, config.Stop, failures);
        return failures;
    }

    private void TryRegister(int id, string? combo, List<string> failures)
    {
        if (string.IsNullOrWhiteSpace(combo))
        {
            Log.Information("热键 id={Id} 未设置，跳过注册", id);
            return;
        }
        var (mods, vk) = Parse(combo);
        if (mods == 0 || vk == 0)
        {
            failures.Add($"{combo}（无法识别）");
            return;
        }

        var hwnd = _source?.Handle ?? IntPtr.Zero;
        if (hwnd != IntPtr.Zero && RegisterHotKey(hwnd, id, mods | ModNoRepeat, vk))
        {
            _registered.Add(id); // 记录成功项，UnregisterAll 才能释放；否则重新 Apply 会因占用而失败
            Log.Information("热键已注册: {Combo} (id={Id}, hwnd={Hwnd})", combo, id, hwnd);
        }
        else
        {
            Log.Warning("热键注册失败: {Combo} (id={Id})", combo, id);
            failures.Add(combo);
        }
    }

    private void UnregisterAll()
    {
        var hwnd = _source?.Handle ?? IntPtr.Zero;
        foreach (var id in _registered)
        {
            if (hwnd != IntPtr.Zero) UnregisterHotKey(hwnd, id);
        }
        _registered.Clear();
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmHotkey) return IntPtr.Zero;
        if (_actions.TryGetValue(wParam.ToInt32(), out var action))
        {
            handled = true;
            Pressed?.Invoke(action);
        }
        return IntPtr.Zero;
    }

    /// <summary>"Ctrl+Alt+R" → (MOD_CONTROL | MOD_ALT, VK_R)。修饰键缺失或键无法识别返回 (0, 0)。</summary>
    public static (uint Mods, uint Vk) Parse(string combo)
    {
        uint mods = 0;
        uint vk = 0;
        foreach (var raw in combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl" or "control": mods |= ModControl; break;
                case "alt": mods |= ModAlt; break;
                case "shift": mods |= ModShift; break;
                case "win" or "windows": mods |= ModWin; break;
                default:
                    // 纯数字（"Ctrl+1"）→ D1..D9/D0：Format 输出 "1"，这里要能解析回来
                    if (raw.Length == 1 && char.IsDigit(raw[0]))
                    {
                        if (vk != 0) return (0, 0);
                        var dkey = raw[0] == '0' ? Key.D0 : (Key)(Key.D1 + (raw[0] - '1'));
                        vk = (uint)KeyInterop.VirtualKeyFromKey(dkey);
                    }
                    else if (Enum.TryParse<Key>(raw, ignoreCase: true, out var key) &&
                             key is not Key.None and not Key.Escape && vk == 0)
                    {
                        vk = (uint)KeyInterop.VirtualKeyFromKey(key);
                    }
                    else
                    {
                        return (0, 0); // 未知 token
                    }
                    break;
            }
        }
        // 必须带修饰键（F1-F24 等功能键除外），避免抢占普通按键。
        if (mods == 0 && !IsFunctionKeyToken(combo)) return (0, 0);
        return (mods, vk);
    }

    private static bool IsFunctionKeyToken(string combo) =>
        combo.Trim().ToUpperInvariant() is { } t && t.StartsWith('F') &&
        int.TryParse(t[1..], out var n) && n is >= 1 and <= 24;

    /// <summary>修饰键 + Key → 显示字符串，如 "Ctrl+Alt+F5"。</summary>
    public static string Format(ModifierKeys mods, Key key)
    {
        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(Prettify(key));
        return string.Join('+', parts);
    }

    private static string Prettify(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
        Key.OemMinus => "-",
        Key.OemPlus => "=",
        Key.OemPeriod => ".",
        Key.OemComma => ",",
        Key.OemQuestion => "/",
        Key.OemTilde => "`",
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        Key.OemSemicolon => ";",
        Key.OemQuotes => "'",
        Key.Back => "Backspace",
        _ => key.ToString()
    };

    public void Dispose()
    {
        UnregisterAll();
        if (_source is not null && _hook is not null) _source.RemoveHook(_hook);
        _source = null;
        _hook = null;
    }
}
