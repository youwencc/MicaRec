using System.Windows;
using System.Windows.Input;
using ScreenRecorder.Core.Localization;

namespace ScreenRecorder.App.Views;

/// <summary>
/// 「存为常用」的命名对话框：预填自动名称（如 “1920×1080 @ (100,200)”），用户可改；
/// 确定返回 true（Name 为输入值），取消返回 false。
/// </summary>
public partial class RegionNameWindow : Window
{
    public RegionNameWindow(string defaultName)
    {
        InitializeComponent();
        NameBox.Text = defaultName;
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    /// <summary>用户输入的名称（已去除首尾空白）。</summary>
    public string RegionName => NameBox.Text.Trim();

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }
}
