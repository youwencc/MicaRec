using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace ScreenRecorder.App.Controls;

/// <summary>
/// 紧凑颜色选择器：18×18 色块按钮（tooltip 显示当前 HEX），点击弹出深色面板——
/// 20 个预设色 + 自定义 HEX 输入（Enter / 失焦应用，非法输入回退显示当前值）。
/// <see cref="SelectedColor"/> 用 "#RRGGBB" 字符串做双向绑定，便于随 settings.json 持久化。
/// </summary>
public sealed class ColorPickerBox : Border
{
    public static readonly DependencyProperty SelectedColorProperty =
        DependencyProperty.Register(nameof(SelectedColor), typeof(string), typeof(ColorPickerBox),
            new FrameworkPropertyMetadata("#FFFFFF", FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnSelectedColorChanged));

    /// <summary>预设色板：在深色界面与常见视频画面上都足够醒目。</summary>
    private static readonly string[] Palette =
    {
        "#F5485A", "#FF7A45", "#F0B840", "#FFE58F", "#BAE637",
        "#2FD972", "#00E5A0", "#13C2C2", "#40A9FF", "#3E8BFF",
        "#2F54EB", "#7A5CFF", "#9254DE", "#F759AB", "#FF85C0",
        "#FFFFFF", "#C0C7D1", "#8FA0BC", "#4A5568", "#101828"
    };

    private static readonly Brush DefaultBorder = Freeze("#263450");
    private static readonly Brush HoverBorder = Freeze("#5C6C88");
    private static readonly Brush PanelBackground = Freeze("#141E33");
    private static readonly Brush PanelBorder = Freeze("#33456B");
    private static readonly Brush SwatchOutline = Freeze("#80FFFFFF");

    private readonly Border _swatch = new()
    {
        Width = 18,
        Height = 18,
        CornerRadius = new CornerRadius(3),
        BorderBrush = SwatchOutline,
        BorderThickness = new Thickness(1)
    };
    private readonly Popup _popup = new() { Placement = PlacementMode.Bottom, AllowsTransparency = true };
    private readonly List<Border> _paletteItems = [];
    private readonly TextBox _hexBox;
    private readonly ToolTip _toolTip = new();

    public string SelectedColor
    {
        get => (string)GetValue(SelectedColorProperty);
        set => SetValue(SelectedColorProperty, value);
    }

    public ColorPickerBox()
    {
        Cursor = Cursors.Hand;
        Background = Freeze("#0C1322");
        BorderBrush = DefaultBorder;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(4);
        Padding = new Thickness(4);
        Child = _swatch;
        ToolTip = _toolTip;

        MouseLeftButtonDown += (_, _) => { RefreshPaletteSelection(); _popup.IsOpen = true; };
        MouseEnter += (_, _) => BorderBrush = HoverBorder;
        MouseLeave += (_, _) => BorderBrush = DefaultBorder;

        _hexBox = BuildHexBox();
        _popup.Child = BuildPanel(_hexBox);
        UpdateVisual();
    }

    // ───────────────────────────── 弹出面板 ─────────────────────────────

    private Border BuildPanel(TextBox hexBox)
    {
        var grid = new UniformGrid { Columns = 5, Rows = 4 };
        foreach (var hex in Palette)
        {
            var item = new Border
            {
                Width = 34,
                Height = 26,
                CornerRadius = new CornerRadius(4),
                Background = Freeze(hex),
                Margin = new Thickness(2),
                Cursor = Cursors.Hand,
                Tag = hex
            };
            item.MouseLeftButtonDown += (_, _) =>
            {
                ApplyColor(hex);
                _popup.IsOpen = false;
            };
            _paletteItems.Add(item);
            grid.Children.Add(item);
        }

        // 自定义 HEX：# 提示 + 输入框（Enter 或失焦应用，非法输入恢复显示当前值）
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 9, 2, 1) };
        row.Children.Add(new TextBlock
        {
            Text = "HEX",
            FontSize = 12.5,
            Foreground = Freeze("#5C6C88"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });
        row.Children.Add(hexBox);

        return new Border
        {
            Background = PanelBackground,
            BorderBrush = PanelBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 4, 8, 8),
            Child = new StackPanel { Children = { grid, row } }
        };
    }

    private TextBox BuildHexBox()
    {
        var box = new TextBox { Width = 92, FontSize = 13, FontFamily = new FontFamily("Consolas") };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                ApplyFromHexBox();
                _popup.IsOpen = false;
            }
            else if (e.Key == Key.Escape)
            {
                box.Text = SelectedColor;
                _popup.IsOpen = false;
            }
        };
        box.LostFocus += (_, _) => ApplyFromHexBox();
        return box;
    }

    private void ApplyFromHexBox()
    {
        if (!TryParseHex(_hexBox.Text, out var color))
        {
            _hexBox.Text = SelectedColor; // 非法输入：恢复显示当前值
            return;
        }
        ApplyColor($"#{color.R:X2}{color.G:X2}{color.B:X2}");
    }

    private void ApplyColor(string hex)
    {
        SelectedColor = hex;
        _hexBox.Text = hex;
    }

    /// <summary>打开面板时给与当前颜色一致的预设色加白描边（无匹配则全部还原）。</summary>
    private void RefreshPaletteSelection()
    {
        var current = Normalize(SelectedColor);
        foreach (var item in _paletteItems)
        {
            var match = string.Equals(Normalize((string)item.Tag), current, StringComparison.OrdinalIgnoreCase);
            item.BorderBrush = match ? SwatchOutline : null;
            item.BorderThickness = match ? new Thickness(2) : new Thickness(0);
        }
        _hexBox.Text = SelectedColor;
    }

    // ───────────────────────────── 绑定同步 ─────────────────────────────

    private static void OnSelectedColorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((ColorPickerBox)d).UpdateVisual();

    private void UpdateVisual()
    {
        var color = ClickEffectRenderer.FromHex(SelectedColor, Colors.White);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        _swatch.Background = brush;
        _toolTip.Content = Normalize(color);
    }

    private static string Normalize(string? hex) => Normalize(ClickEffectRenderer.FromHex(hex, Colors.White));

    private static string Normalize(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    private static bool TryParseHex(string? text, out Color color)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            color = default;
            return false;
        }
        try
        {
            color = (Color)ColorConverter.ConvertFromString(text.Trim());
            return true;
        }
        catch
        {
            color = default;
            return false;
        }
    }

    private static SolidColorBrush Freeze(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
