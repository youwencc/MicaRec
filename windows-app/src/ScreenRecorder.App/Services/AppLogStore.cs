using System.Globalization;
using System.Windows.Media;
using Serilog.Core;
using Serilog.Events;

namespace ScreenRecorder.App.Services;

/// <summary>一条日志记录（供设置窗口“系统日志”列表显示）。</summary>
public sealed class LogEntry
{
    private static readonly Brush ErrorBrush = Freeze("#FF3B4E");
    private static readonly Brush WarnBrush = Freeze("#F0B840");
    private static readonly Brush InfoBrush = Freeze("#8FA0BC");
    private static readonly Brush MutedDetail = Freeze("#5C6C88");

    public LogEntry(DateTimeOffset time, LogEventLevel level, string source, string message, string? detail)
    {
        Time = time;
        Level = level;
        Source = source;
        Message = message;
        Detail = detail;
    }

    public DateTimeOffset Time { get; }
    public LogEventLevel Level { get; }
    public string Source { get; }
    public string Message { get; }

    /// <summary>异常/堆栈等附加信息（已压成单行，完整内容见 <see cref="Full"/>）。</summary>
    public string? Detail { get; }

    public bool HasDetail => !string.IsNullOrEmpty(Detail);

    public string LevelText => Level switch
    {
        LogEventLevel.Fatal => "FATAL",
        LogEventLevel.Error => "ERROR",
        LogEventLevel.Warning => "WARN",
        LogEventLevel.Information => "INFO",
        LogEventLevel.Debug => "DEBUG",
        _ => "TRACE"
    };

    public string TimeText => Time.LocalDateTime.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public string Line => $"[{TimeText}] {LevelText} {Source}: {Message}";

    public string Full => HasDetail ? Line + Environment.NewLine + "    " + Detail : Line;

    public Brush LevelBrush => Level >= LogEventLevel.Error ? ErrorBrush
        : Level == LogEventLevel.Warning ? WarnBrush
        : InfoBrush;

    public Brush DetailBrush => MutedDetail;

    private static Brush Freeze(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// 内存日志缓冲：作为 Serilog 的 sink 挂到全局 logger 上，保留最近若干条记录，
/// 供设置窗口“系统日志”查看 / 复制 / 导出。磁盘日志文件仍然只写 Error 及以上。
/// </summary>
public sealed class AppLogStore : ILogEventSink
{
    /// <summary>缓冲上限：够回溯最近的问题，又不至于撑占内存。</summary>
    private const int Capacity = 300;
    private const int MessageLimit = 600;
    private const int DetailLimit = 600;

    private readonly object _gate = new();
    private readonly List<LogEntry> _entries = new(); // 最新的排在最前面

    private AppLogStore() { }

    public static AppLogStore Instance { get; } = new();

    /// <summary>有新记录写入（可能在非 UI 线程触发，订阅方需自行切回 UI 线程）。</summary>
    public event Action? Changed;

    public void Emit(LogEvent logEvent)
    {
        if (logEvent is null) return;

        try
        {
            var entry = new LogEntry(
                logEvent.Timestamp,
                logEvent.Level,
                SourceOf(logEvent),
                Clip(logEvent.RenderMessage(CultureInfo.InvariantCulture), MessageLimit),
                Clip(Flatten(logEvent.Exception?.ToString()), DetailLimit));

            lock (_gate)
            {
                _entries.Insert(0, entry);
                while (_entries.Count > Capacity) _entries.RemoveAt(_entries.Count - 1);
            }

            Changed?.Invoke();
        }
        catch
        {
            // 日志本身绝不能把程序搞崩
        }
    }

    /// <summary>快照（按时间从新到旧）。</summary>
    public IReadOnlyList<LogEntry> Snapshot()
    {
        lock (_gate) return _entries.ToList();
    }

    /// <summary>（错误条数, 警告条数）。</summary>
    public (int Errors, int Warnings) Counts()
    {
        lock (_gate)
        {
            var errors = 0;
            var warnings = 0;
            foreach (var e in _entries)
            {
                if (e.Level >= LogEventLevel.Error) errors++;
                else if (e.Level == LogEventLevel.Warning) warnings++;
            }
            return (errors, warnings);
        }
    }

    /// <summary>清空内存缓冲（不影响磁盘上的日志文件）。</summary>
    public void Clear()
    {
        lock (_gate) _entries.Clear();
        Changed?.Invoke();
    }

    private static string SourceOf(LogEvent logEvent) =>
        logEvent.Properties.TryGetValue("SourceContext", out var v) && v is ScalarValue sv
            ? Shorten(sv.Value?.ToString())
            : "-";

    /// <summary>"ScreenRecorder.Core.Recorders.FfmpegRecorder" → "FfmpegRecorder"。</summary>
    private static string Shorten(string? context)
    {
        if (string.IsNullOrEmpty(context)) return "-";
        var i = context!.LastIndexOf('.');
        return i >= 0 && i < context.Length - 1 ? context[(i + 1)..] : context;
    }

    private static string? Flatten(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return text.Replace("\r", " ").Replace("\n", " ⏎ ");
    }

    private static string Clip(string? text, int limit)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length <= limit ? text : text[..limit] + "…";
    }
}
