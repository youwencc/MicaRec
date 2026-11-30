using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ScreenRecorder.App.Controls;

/// <summary>
/// 点击特效实时预览板：按当前配置循环播放点击动效（左右键颜色交替、落点小幅随机），
/// 复用 <see cref="ClickEffectRenderer"/>，保证与录制时的实际效果一致。
/// 仅可见时运转定时器，设置窗口关闭即停。
/// </summary>
public sealed class ClickEffectPreviewPanel : Canvas
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(1150) };
    private readonly Random _random = new();
    private bool _rightNext;

    public ClickEffectRenderer Renderer { get; } = new();

    public ClickEffectPreviewPanel()
    {
        ClipToBounds = true;
        _timer.Tick += (_, _) => SpawnOnce();
        IsVisibleChanged += (_, e) =>
        {
            _timer.IsEnabled = IsVisible;
            if (e.NewValue is true) SpawnOnce(); // 出现即播一次，不用等 1.15s
        };
    }

    private void SpawnOnce()
    {
        if (ActualWidth < 60 || ActualHeight < 60) return;
        // 落点在中心附近小幅随机，避免每次都打在同一点
        var x = ActualWidth * (0.5 + (_random.NextDouble() - 0.5) * 0.36);
        var y = ActualHeight * (0.5 + (_random.NextDouble() - 0.5) * 0.36);
        Renderer.Spawn(this, new Point(x, y), _rightNext);
        _rightNext = !_rightNext;
    }
}
