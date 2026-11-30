using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using ScreenRecorder.App.Services;
using ScreenRecorder.Core.Infrastructure;
using ScreenRecorder.Core.Localization;
using Serilog;
using Serilog.Events;

namespace ScreenRecorder.App;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private EventWaitHandle? _activateSignal;

    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScreenRecorder", "logs");

    /// <summary>界面上显示的版本号（v1.26），取自程序集版本，改 csproj 的 Version 即可。</summary>
    public static string VersionText { get; } = BuildVersionText();

    private static string BuildVersionText()
    {
        var v = typeof(App).Assembly.GetName().Version;
        if (v is null) return "v1.26";

        // 1.26.0.0 → "v1.26"；带修订号时完整显示（如 v1.26.1）
        var text = v.Revision > 0 ? $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}"
            : v.Build > 0 ? $"{v.Major}.{v.Minor}.{v.Build}"
            : $"{v.Major}.{v.Minor}";
        return "v" + text;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 先应用保存的语言（XAML 资源 Loc 供全部窗口绑定），再处理单实例
        Resources["Loc"] = Loc.Instance;
        Loc.Instance.SetLanguage(SettingsStore.Load().Language);
        Loc.Instance.LanguageChanged += SyncWindowLanguage;

        // 单实例：重复启动时唤起已有窗口而不是开新进程
        _singleInstance = new Mutex(true, "MicaRec.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            TryActivateExisting();
            Shutdown();
            return;
        }

        // 两条通道：
        //  1) 内存缓冲（AppLogStore）：从 Information 起，供设置窗口「系统日志」查看 / 复制 / 导出，
        //     编码器回退、ffmpeg 启动失败等关键线索都在这一层；
        //  2) 磁盘文件：Error 及以上 + 带 EnvInfo 标记的环境信息。
        //     环境信息（版本 / 系统 / CPU / 显卡 / ffmpeg 路径）必须落盘——用户反馈问题时
        //     往往只发这个日志文件，没有硬件型号就无从判断是不是显卡不匹配；
        //     但整体不能降到 Information，否则每次启动十几条探测日志会把 1MB 的滚动文件刷满。
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.Sink(AppLogStore.Instance, LogEventLevel.Information)
            .WriteTo.Logger(lc => lc
                .Filter.ByIncludingOnly(e =>
                    e.Level >= LogEventLevel.Error || e.Properties.ContainsKey("EnvInfo"))
                .WriteTo.File(
                    Path.Combine(LogDirectory, "screenrecorder.log"),
                    rollOnFileSizeLimit: true,
                    fileSizeLimitBytes: 1_048_576,
                    retainedFileCountLimit: 2,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {SourceContext} {Message:lj}{NewLine}{Exception}"))
            .CreateLogger();

        // 环境信息统一带 EnvInfo 标记，这样它们既能进内存日志，也能落盘
        var env = Log.ForContext("EnvInfo", true);
        env.Information("MicaRec · 轻录屏 启动，版本 {Version}", typeof(App).Assembly.GetName().Version);
        env.Information("运行环境：{OS} · .NET {Runtime}", Environment.OSVersion, Environment.Version);
        // CPU / 显卡型号先记下来：用户反馈"有独显却用 CPU 录制"时，这两行是第一个要看的
        env.Information("CPU：{Cpu}", MachineInfo.Cpu());
        env.Information("显卡：{Gpu}", MachineInfo.GpuSummary());
        env.Information("ffmpeg 路径：{Path}", FfmpegLocator.Locate());

        // 各类“逃出 try/catch”的异常也要进日志，否则界面上的系统日志会漏掉最严重的那几条
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Fatal(args.Exception, "未处理的 UI 异常");
            MessageBox.Show(Loc.F("err.unhandled.fmt", args.Exception.Message),
                "MicaRec · 轻录屏", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) Log.Fatal(ex, "未捕获的异常（进程即将终止）");
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "未观察的任务异常");
            args.SetObserved();
        };

        var window = new Views.MainWindow();
        MainWindow = window;
        window.Show();

        // 监听后续实例的唤起信号
        _activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "MicaRec.ActivateInstance");
        var handle = _activateSignal;
        ThreadPool.RegisterWaitForSingleObject(
            handle, (_, _) => window.Dispatcher.BeginInvoke(window.ActivateFromTray),
            null, Timeout.Infinite, executeOnlyOnce: false);
    }

    /// <summary>通知已运行的实例把主窗口带到前台。</summary>
    private static void TryActivateExisting()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting("MicaRec.ActivateInstance", out var handle))
            {
                handle.Set();
                handle.Dispose();
                return;
            }
        }
        catch { /* 唤醒失败则退回普通提示 */ }

        MessageBox.Show(Loc.T("err.alreadyrunning"), "MicaRec · 轻录屏",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>语言切换时同步所有已打开窗口的 Language（影响绑定文化与字体回退）。</summary>
    private static void SyncWindowLanguage()
    {
        var xml = XmlLanguage.GetLanguage(Loc.Instance.CurrentLanguage);
        foreach (Window w in Current.Windows) w.Language = xml;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Information("MicaRec · 轻录屏 退出");
        Log.CloseAndFlush();
        _activateSignal?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
