namespace LumaCraft.Studio.Services;

/// <summary>日志级别（UI 与文件共用）。</summary>
public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error
}

/// <summary>一条应用/工作流日志。</summary>
public sealed record UiLogEntry(DateTimeOffset Timestamp, LogLevel Level, string Source, string Message)
{
    public string LevelText => Level switch
    {
        LogLevel.Debug => "DBG",
        LogLevel.Info => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        _ => "???"
    };

    public string Formatted =>
        $"{Timestamp:HH:mm:ss} [{LevelText}] {Source}{(Source.Length > 0 ? " · " : string.Empty)}{Message}";
}

/// <summary>
/// 进程内日志广播：工作流引擎与应用日志统一进入 UI 日志面板。
/// 订阅者异常在此吞掉并写文件，避免日志本身导致崩溃。
/// </summary>
public static class UiLog
{
    private static readonly object Sync = new();

    public static event Action<UiLogEntry>? EntryAdded;

    public static void Write(LogLevel level, string message, string source = "应用")
    {
        var entry = new UiLogEntry(DateTimeOffset.Now, level, source ?? string.Empty, message ?? string.Empty);
        Action<UiLogEntry>? handlers;
        lock (Sync)
        {
            handlers = EntryAdded;
        }

        if (handlers is null)
        {
            return;
        }

        foreach (Action<UiLogEntry> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(entry);
            }
            catch (Exception ex)
            {
                AppLog.Error("日志订阅者处理失败", ex);
            }
        }
    }

    public static void Info(string message, string source = "应用") => Write(LogLevel.Info, message, source);
    public static void Warn(string message, string source = "应用") => Write(LogLevel.Warning, message, source);
    public static void Error(string message, string source = "应用") => Write(LogLevel.Error, message, source);
}
