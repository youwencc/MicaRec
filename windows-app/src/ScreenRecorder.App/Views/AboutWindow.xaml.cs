using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Navigation;
using ScreenRecorder.Core.Localization;

namespace ScreenRecorder.App.Views;

/// <summary>关于窗口：作者与软件介绍（与设置窗口同风格、同宽高）。</summary>
public partial class AboutWindow : Window
{
    // 特性胶囊数据：按“·”切分本地化文案生成，语言切换时重建
    private readonly ObservableCollection<string> _featureChips = new();
    public System.Collections.Generic.IReadOnlyList<string> FeatureChips => _featureChips;

    /// <summary>版本徽章文字（v1.26），取自程序集版本，不再硬编码。</summary>
    public string VersionText => App.VersionText;

    public AboutWindow()
    {
        InitializeComponent();
        Language = XmlLanguage.GetLanguage(Loc.Instance.CurrentLanguage);
        Icon = Services.IconFactory.ToImageSource(Services.IconFactory.CreateBrand());
        SourceInitialized += (_, _) => Services.WindowEffects.ApplyRoundedCorners(this);
        RebuildChips();
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) => Loc.Instance.LanguageChanged -= OnLanguageChanged;
        DataContext = this;
    }

    private void OnLanguageChanged() => RebuildChips();

    private void RebuildChips()
    {
        _featureChips.Clear();
        foreach (var chip in Loc.T("about.features")
                     .Split('·')
                     .Select(s => s.Trim())
                     .Where(s => s.Length > 0))
        {
            _featureChips.Add(chip);
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    /// <summary>“去 B 站关注”：打开作者 B 站主页。</summary>
    private void OnFollowAuthor(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("https://space.bilibili.com/595098830") { UseShellExecute = true });

    /// <summary>“去抖音关注”：打开作者抖音主页。</summary>
    private void OnFollowDouyin(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("https://v.douyin.com/9DHE-6tRfZo/") { UseShellExecute = true });

    private void OnNavigateWebsite(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
}
