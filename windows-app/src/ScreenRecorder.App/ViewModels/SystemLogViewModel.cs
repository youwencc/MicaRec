using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ScreenRecorder.App.Services;
using ScreenRecorder.Core.Infrastructure;
using ScreenRecorder.Core.Localization;

namespace ScreenRecorder.App.ViewModels;

/// <summary>
/// 设置窗口「系统日志」分区的视图模型：默认收起，展开后显示软件运行期间记录的
/// 异常 / 警告 / 关键诊断信息，支持复制到剪贴板或导出成文件（便于随问题反馈一起发送）。
/// 数据来源是 <see cref="AppLogStore"/>（挂在全局 Serilog 上的内存缓冲），只保留最近若干条。
/// </summary>
public sealed partial class SystemLogViewModel : ObservableObject
{
    private DispatcherTimer? _statusTimer;

    public SystemLogViewModel()
    {
        AppLogStore.Instance.Changed += () => Ui(Refresh);
        Loc.Instance.LanguageChanged += () => Ui(Refresh);
        Refresh();
    }

    public ObservableCollection<LogEntry> Entries { get; } = new();

    /// <summary>列表为空（无异常、无警告）。</summary>
    [ObservableProperty] private bool _isEmpty = true;

    /// <summary>是否存在错误/致命级别的记录（收起时在标题旁标红提示）。</summary>
    [ObservableProperty] private bool _hasErrors;

    /// <summary>标题旁的错误数量胶囊文本，如“3 个错误”。</summary>
    [ObservableProperty] private string _errorText = string.Empty;

    /// <summary>“共 N 条 · 错误 M · 警告 K”。</summary>
    [ObservableProperty] private string _summary = string.Empty;

    /// <summary>复制/导出后的短暂提示（几秒后自动消失）。</summary>
    [ObservableProperty] private string _statusText = string.Empty;

    [RelayCommand]
    private void Refresh()
    {
        var entries = AppLogStore.Instance.Snapshot();
        var (errors, warnings) = AppLogStore.Instance.Counts();

        Entries.Clear();
        foreach (var e in entries) Entries.Add(e);

        IsEmpty = entries.Count == 0;
        HasErrors = errors > 0;
        ErrorText = Loc.F("sw.log.errors.fmt", errors);
        Summary = Loc.F("sw.log.summary.fmt", entries.Count, errors, warnings);
    }

    /// <summary>复制全部日志（含环境信息头部）到剪贴板。</summary>
    [RelayCommand]
    private void CopyLog()
    {
        var text = BuildText();
        try
        {
            Clipboard.SetText(text);
            SetStatus(Loc.T("sw.log.copied"));
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    /// <summary>导出为 .log 文件（默认落在“文档”目录，文件名带时间戳）。</summary>
    [RelayCommand]
    private void ExportLog()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.T("sw.log.export.title"),
            // 带上电脑名：多台机器反馈问题时，光看日志文件就能分清是哪台导出的
            FileName = $"MicaRec-log-{SafeMachineName()}-{DateTime.Now:yyyyMMdd-HHmmss}.log",
            DefaultExt = ".log",
            Filter = "日志文件 (*.log)|*.log|文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*"
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            File.WriteAllText(dialog.FileName, BuildText(), Encoding.UTF8);
            SetStatus(Loc.F("sw.log.exported.fmt", dialog.FileName));
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    /// <summary>在资源管理器中打开磁盘日志文件所在目录。</summary>
    [RelayCommand]
    private void OpenLogFolder()
    {
        try
        {
            Directory.CreateDirectory(App.LogDirectory);
            Process.Start("explorer.exe", $"\"{App.LogDirectory}\"");
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    /// <summary>清空屏幕上显示的记录（磁盘上的日志文件不受影响）。</summary>
    [RelayCommand]
    private void ClearLog()
    {
        AppLogStore.Instance.Clear();
        Refresh();
    }

    /// <summary>导出/复制的文本：环境信息头部 + 全部记录（按时间从早到晚）。主界面“复制日志”也复用。</summary>
    public string BuildText()
    {
        var (errors, warnings) = AppLogStore.Instance.Counts();
        var entries = AppLogStore.Instance.Snapshot();

        var sb = new StringBuilder();
        sb.AppendLine("MicaRec · 轻录屏 — 系统日志");
        sb.AppendLine($"导出时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"程序版本: {typeof(SystemLogViewModel).Assembly.GetName().Version}");
        sb.AppendLine($"操作系统: {Environment.OSVersion}");
        sb.AppendLine($"CPU: {MachineInfo.Cpu()}");
        sb.AppendLine($"显卡: {MachineInfo.GpuSummary()}");
        sb.AppendLine($".NET: {Environment.Version}");
        sb.AppendLine($"ffmpeg: {SafeFfmpegPath()}");
        sb.AppendLine($"日志目录: {App.LogDirectory}");
        sb.AppendLine($"共 {entries.Count} 条（错误 {errors} · 警告 {warnings}）");
        sb.AppendLine(new string('-', 72));
        for (var i = entries.Count - 1; i >= 0; i--) sb.AppendLine(entries[i].Full);
        return sb.ToString();
    }

    private static string SafeFfmpegPath()
    {
        try { return FfmpegLocator.Locate(); }
        catch (Exception ex) { return ex.Message; }
    }

    /// <summary>电脑名（NetBIOS 名，可能超过 15 字符带后缀）。剔除文件名非法字符。</summary>
    private static string SafeMachineName()
    {
        var name = Environment.MachineName;
        if (string.IsNullOrWhiteSpace(name)) return "PC";

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "PC" : cleaned;
    }

    private void SetStatus(string text)
    {
        StatusText = text;
        _statusTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _statusTimer.Stop();
        _statusTimer.Tick -= OnStatusTimeout;
        _statusTimer.Tick += OnStatusTimeout;
        _statusTimer.Start();
    }

    private void OnStatusTimeout(object? sender, EventArgs e)
    {
        _statusTimer?.Stop();
        StatusText = string.Empty;
    }

    private static void Ui(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        if (dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }
}
