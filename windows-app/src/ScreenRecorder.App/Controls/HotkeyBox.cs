using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ScreenRecorder.App.Services;
using ScreenRecorder.Core.Localization;

namespace ScreenRecorder.App.Controls;

/// <summary>
/// 快捷键捕获框：聚焦后按下组合键即完成设置，Esc 清除（=不设置）。
/// 必须带 Ctrl/Alt/Shift/Win 修饰键（F1-F24 可单独使用），防止抢占普通按键。
/// </summary>
public class HotkeyBox : TextBox
{
    public static readonly DependencyProperty HotkeyValueProperty =
        DependencyProperty.Register(nameof(HotkeyValue), typeof(string), typeof(HotkeyBox),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnHotkeyValueChanged));

    private static readonly Key[] ModifierKeysOnly =
    {
        Key.LeftCtrl, Key.RightCtrl, Key.LeftShift, Key.RightShift,
        Key.LeftAlt, Key.RightAlt, Key.LWin, Key.RWin
    };

    public string? HotkeyValue
    {
        get => (string?)GetValue(HotkeyValueProperty);
        set => SetValue(HotkeyValueProperty, value);
    }

    public HotkeyBox()
    {
        IsReadOnly = true;
        Cursor = Cursors.Hand;
        PreviewKeyDown += OnPreviewKeyDown;
        UpdateText();
    }

    private static void OnHotkeyValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((HotkeyBox)d).UpdateText();
    }

    private void UpdateText() =>
        Text = string.IsNullOrEmpty(HotkeyValue) ? Loc.T("hk.empty") : HotkeyValue;

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = true;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Escape)
        {
            HotkeyValue = null;
            return;
        }
        if (Array.IndexOf(ModifierKeysOnly, key) >= 0) return; // 只按了修饰键，等待主键

        var mods = Keyboard.Modifiers;
        var isFunction = key is >= Key.F1 and <= Key.F24;
        if (mods == ModifierKeys.None && !isFunction)
        {
            // 拒绝无修饰键的普通按键
            Text = Loc.T("hk.needmod");
            return;
        }

        HotkeyValue = HotkeyManager.Format(mods, key);
    }
}
