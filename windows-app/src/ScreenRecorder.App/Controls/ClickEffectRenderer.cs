using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using ScreenRecorder.Core.Models;

namespace ScreenRecorder.App.Controls;

/// <summary>
/// 点击特效绘制器：按当前样式 / 左右键颜色 / 光圈大小 / 深浅，在给定 Canvas 上播放一次点击动效。
/// 绘制逻辑与覆盖层窗口解耦，设置窗口的实时预览复用同一份实现，保证"预览即所得"。
/// 性能约束与覆盖层一致：只用变换/透明度动画与冻结画刷，不用 Blur/DropShadow 等位图效果，
/// 保证录制中高频点击不掉帧。
/// </summary>
public sealed class ClickEffectRenderer
{
    /// <summary>光圈基础直径（DIP），实际尺寸 = 基准 × 光圈大小倍率。</summary>
    private const double RingBase = 44;

    /// <summary>默认配色，与 App.xaml 深海军蓝主题令牌一致：左键琥珀黄 / 右键主题蓝。</summary>
    public static readonly Color DefaultLeft = Color.FromRgb(0xF0, 0xB8, 0x40);
    public static readonly Color DefaultRight = Color.FromRgb(0x3E, 0x8B, 0xFF);

    private static readonly IEasingFunction Ease = new CubicEase { EasingMode = EasingMode.EaseOut };

    public ClickEffectStyle Style { get; set; } = ClickEffectStyle.Ripple;
    public Color LeftColor { get; set; } = DefaultLeft;
    public Color RightColor { get; set; } = DefaultRight;

    /// <summary>光圈大小倍率（UI 上为 50%–250%，内部换算成 0.5–2.5 使用）。</summary>
    public double SizeScale { get; set; } = 1.0;

    /// <summary>特效深浅系数（UI 上为 30%–100%），乘进画刷 alpha。</summary>
    public double Intensity { get; set; } = 1.0;

    // 左右键画刷缓存：颜色与深浅不变时跨点击复用（已冻结，点击路径零画刷分配）
    private SolidColorBrush? _leftBrush;
    private SolidColorBrush? _rightBrush;
    private (Color Base, double Intensity) _leftKey;
    private (Color Base, double Intensity) _rightKey;

    /// <summary>播放一次点击动效。<paramref name="center"/> 为 Canvas 内坐标（DIP）。</summary>
    public void Spawn(Canvas canvas, Point center, bool rightClick)
    {
        var scale = Math.Clamp(SizeScale, 0.4, 3.0);
        var brush = BrushFor(rightClick ? RightColor : LeftColor, rightClick);

        switch (Style)
        {
            case ClickEffectStyle.Glow: SpawnGlow(canvas, center, brush, scale); break;
            case ClickEffectStyle.Sonar: SpawnSonar(canvas, center, brush, scale); break;
            case ClickEffectStyle.Cross: SpawnCross(canvas, center, brush, scale); break;
            case ClickEffectStyle.Burst: SpawnBurst(canvas, center, brush, scale); break;
            default: SpawnRipple(canvas, center, brush, scale); break;
        }
    }

    // ───────────────────────────── 五种样式 ─────────────────────────────

    /// <summary>涟漪：中心圆点 + 主扩散环 + 延迟 70ms 的更淡次环，全程 ~490ms，干净不拖沓。</summary>
    private void SpawnRipple(Canvas canvas, Point c, Brush brush, double s)
    {
        SpawnDot(canvas, c, brush, 12 * s);
        SpawnRing(canvas, c, brush, RingBase * s, stroke: 3.0 * s, 0.45, 1.5, 0.9, 420, 0);
        SpawnRing(canvas, c, brush, RingBase * s, stroke: 1.5 * s, 0.45, 1.12, 0.45, 420, 70);
    }

    /// <summary>光斑：填充圆如墨晕般柔和放大消散，附带细描边环收紧轮廓。</summary>
    private void SpawnGlow(Canvas canvas, Point c, Brush brush, double s)
    {
        SpawnFill(canvas, c, brush, RingBase * s, 0.3, 1.3, 0.55, 450, 0);
        SpawnRing(canvas, c, brush, RingBase * s, stroke: 2.0 * s, 0.45, 1.05, 0.5, 320, 0);
        SpawnDot(canvas, c, brush, 9 * s);
    }

    /// <summary>声呐：三重波纹依次扩散，扫描感强，远距离也能看清点击位置。</summary>
    private void SpawnSonar(Canvas canvas, Point c, Brush brush, double s)
    {
        SpawnDot(canvas, c, brush, 8 * s);
        SpawnRing(canvas, c, brush, RingBase * s, stroke: 2.5 * s, 0.3, 2.1, 0.85, 430, 0);
        SpawnRing(canvas, c, brush, RingBase * s, stroke: 2.0 * s, 0.3, 1.65, 0.55, 430, 90);
        SpawnRing(canvas, c, brush, RingBase * s, stroke: 1.5 * s, 0.3, 1.2, 0.35, 430, 180);
    }

    /// <summary>十字准星：四条短臂从中心向上下左右展开并消散。</summary>
    private void SpawnCross(Canvas canvas, Point c, Brush brush, double s)
    {
        SpawnDot(canvas, c, brush, 8 * s);
        var gap = 7 * s;    // 臂与中心的起始间距
        var reach = 24 * s; // 臂展开距离

        Arm(dirX: 0, dirY: -1, width: 2.5 * s, height: 12 * s);
        Arm(dirX: 0, dirY: 1, width: 2.5 * s, height: 12 * s);
        Arm(dirX: -1, dirY: 0, width: 12 * s, height: 2.5 * s);
        Arm(dirX: 1, dirY: 0, width: 12 * s, height: 2.5 * s);
        return;

        void Arm(double dirX, double dirY, double width, double height)
        {
            var arm = new Rectangle
            {
                Width = width,
                Height = height,
                RadiusX = width / 2,
                RadiusY = width / 2,
                Fill = brush
            };
            Canvas.SetLeft(arm, c.X - width / 2 + dirX * gap);
            Canvas.SetTop(arm, c.Y - height / 2 + dirY * gap);
            PlayTranslateFade(canvas, arm, dirX * reach, dirY * reach, 0.9, 380, 0);
        }
    }

    /// <summary>迸发：粒子从中心向八方飞散（长短交替形成层次）。</summary>
    private void SpawnBurst(Canvas canvas, Point c, Brush brush, double s)
    {
        SpawnDot(canvas, c, brush, 10 * s);
        const int count = 8;
        for (var i = 0; i < count; i++)
        {
            var angle = i * (2 * Math.PI / count) - Math.PI / 2; // 从正上方开始顺时针铺开
            var size = (i % 2 == 0 ? 6.5 : 5.0) * s;
            var dist = (24 + (i % 2) * 9) * s;
            var particle = new Ellipse { Width = size, Height = size, Fill = brush };
            Canvas.SetLeft(particle, c.X - size / 2);
            Canvas.SetTop(particle, c.Y - size / 2);
            PlayTranslateFade(canvas, particle, Math.Cos(angle) * dist, Math.Sin(angle) * dist, 0.95, 400, 0);
        }
    }

    // ───────────────────────────── 元素与动画 ─────────────────────────────

    /// <summary>中心圆点：快速弹出后淡出，给出"按下去"的实感。</summary>
    private static void SpawnDot(Canvas canvas, Point c, Brush brush, double size)
    {
        var dot = new Ellipse { Width = size, Height = size, Fill = brush };
        Canvas.SetLeft(dot, c.X - size / 2);
        Canvas.SetTop(dot, c.Y - size / 2);
        PlayScaleFade(canvas, dot, 0.5, 1.15, 1.0, durationMs: 130, fadeDurationMs: 220, fadeDelayMs: 80, delayMs: 0);
    }

    private static void SpawnRing(Canvas canvas, Point c, Brush brush, double size, double stroke,
        double scaleFrom, double scaleTo, double opacityFrom, int durationMs, int delayMs)
    {
        // 延迟期间不可见，动画启动时由 From 值接管
        var ring = new Ellipse { Width = size, Height = size, Stroke = brush, StrokeThickness = stroke, Opacity = 0 };
        Canvas.SetLeft(ring, c.X - size / 2);
        Canvas.SetTop(ring, c.Y - size / 2);
        PlayScaleFade(canvas, ring, scaleFrom, scaleTo, opacityFrom, durationMs, fadeDurationMs: durationMs, fadeDelayMs: 0, delayMs);
    }

    private static void SpawnFill(Canvas canvas, Point c, Brush brush, double size,
        double scaleFrom, double scaleTo, double opacityFrom, int durationMs, int delayMs)
    {
        var fill = new Ellipse { Width = size, Height = size, Fill = brush, Opacity = 0 };
        Canvas.SetLeft(fill, c.X - size / 2);
        Canvas.SetTop(fill, c.Y - size / 2);
        PlayScaleFade(canvas, fill, scaleFrom, scaleTo, opacityFrom, durationMs, fadeDurationMs: durationMs, fadeDelayMs: 0, delayMs);
    }

    /// <summary>
    /// 缩放扩散 + 透明度淡出，完成后移除元素。
    /// X 与 Y 必须是独立动画实例（同一实例不能挂两个属性槽）——否则 ScaleY 恒为初值，圆环被压扁。
    /// </summary>
    private static void PlayScaleFade(Canvas canvas, FrameworkElement el,
        double scaleFrom, double scaleTo, double opacityFrom,
        int durationMs, int fadeDurationMs, int fadeDelayMs, int delayMs)
    {
        var half = el.Width / 2;
        el.RenderTransform = new ScaleTransform(scaleFrom, scaleFrom, half, half);
        el.Opacity = delayMs > 0 ? 0 : opacityFrom;

        var begin = TimeSpan.FromMilliseconds(delayMs);
        var growX = new DoubleAnimation(scaleFrom, scaleTo, TimeSpan.FromMilliseconds(durationMs))
        { EasingFunction = Ease, BeginTime = begin };
        var growY = growX.Clone();
        var fade = new DoubleAnimation(opacityFrom, 0, TimeSpan.FromMilliseconds(fadeDurationMs))
        { BeginTime = begin + TimeSpan.FromMilliseconds(fadeDelayMs) };

        var storyboard = new Storyboard();
        Storyboard.SetTarget(growX, el);
        Storyboard.SetTargetProperty(growX, new PropertyPath("RenderTransform.ScaleX"));
        Storyboard.SetTarget(growY, el);
        Storyboard.SetTargetProperty(growY, new PropertyPath("RenderTransform.ScaleY"));
        Storyboard.SetTarget(fade, el);
        Storyboard.SetTargetProperty(fade, new PropertyPath("Opacity"));
        storyboard.Children.Add(growX);
        storyboard.Children.Add(growY);
        storyboard.Children.Add(fade);

        storyboard.Completed += (_, _) => canvas.Children.Remove(el);
        canvas.Children.Add(el);
        storyboard.Begin(el);
    }

    /// <summary>平移展开 + 透明度淡出（十字臂 / 粒子），完成后移除元素。</summary>
    private static void PlayTranslateFade(Canvas canvas, FrameworkElement el,
        double dx, double dy, double opacityFrom, int durationMs, int delayMs)
    {
        el.RenderTransform = new TranslateTransform();
        el.Opacity = delayMs > 0 ? 0 : opacityFrom;

        var begin = TimeSpan.FromMilliseconds(delayMs);
        var moveX = new DoubleAnimation(dx, TimeSpan.FromMilliseconds(durationMs))
        { EasingFunction = Ease, BeginTime = begin };
        var moveY = new DoubleAnimation(dy, TimeSpan.FromMilliseconds(durationMs))
        { EasingFunction = Ease, BeginTime = begin };
        var fade = new DoubleAnimation(opacityFrom, 0, TimeSpan.FromMilliseconds(durationMs)) { BeginTime = begin };

        var storyboard = new Storyboard();
        Storyboard.SetTarget(moveX, el);
        Storyboard.SetTargetProperty(moveX, new PropertyPath("RenderTransform.X"));
        Storyboard.SetTarget(moveY, el);
        Storyboard.SetTargetProperty(moveY, new PropertyPath("RenderTransform.Y"));
        Storyboard.SetTarget(fade, el);
        Storyboard.SetTargetProperty(fade, new PropertyPath("Opacity"));
        storyboard.Children.Add(moveX);
        storyboard.Children.Add(moveY);
        storyboard.Children.Add(fade);

        storyboard.Completed += (_, _) => canvas.Children.Remove(el);
        canvas.Children.Add(el);
        storyboard.Begin(el);
    }

    // ───────────────────────────── 画刷 / 颜色 ─────────────────────────────

    /// <summary>取左右键画刷：颜色与深浅未变时直接复用缓存（冻结画刷，点击路径零分配）。</summary>
    private Brush BrushFor(Color baseColor, bool right)
    {
        var intensity = Math.Clamp(Intensity, 0.05, 1.0);
        var key = (baseColor, intensity);

        if (right)
        {
            if (_rightBrush is not null && _rightKey == key) return _rightBrush;
            _rightKey = key;
            return _rightBrush = FreezeWithAlpha(baseColor, intensity);
        }

        if (_leftBrush is not null && _leftKey == key) return _leftBrush;
        _leftKey = key;
        return _leftBrush = FreezeWithAlpha(baseColor, intensity);
    }

    private static SolidColorBrush FreezeWithAlpha(Color baseColor, double intensity)
    {
        var brush = new SolidColorBrush(Color.FromArgb(
            (byte)Math.Round(baseColor.A * intensity), baseColor.R, baseColor.G, baseColor.B));
        brush.Freeze();
        return brush;
    }

    /// <summary>解析 "#RRGGBB" / "#AARRGGBB" / 命名颜色；失败返回 <paramref name="fallback"/>。</summary>
    public static Color FromHex(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try
        {
            return (Color)ColorConverter.ConvertFromString(hex.Trim());
        }
        catch
        {
            return fallback;
        }
    }
}
