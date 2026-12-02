using System.IO;
using System.Text;

namespace LumaCraft.Studio.Services;

/// <summary>
/// 文件日志：%LOCALAPPDATA%/LumaCraft/logs/lumacraft-yyyyMMdd.log。
/// 所有写入都在锁内完成并吞掉 IO 异常——日志失败绝不能让应用崩溃。
/// 启动时清理 30 天前的日志，限制磁盘占用。
/// </summary>
public static class AppLog
{
    private static readonly object Sync = new();
    private static bool _initialized;

    /// <summary>当前日志文件路径（初始化后可用）。</summary>
    public static string CurrentLogPath { get; private set; } = string.Empty;

    public static void Initialize()
    {
        lock (Sync)
        {
            if (_initialized)
            {
                return;
            }

            _initialized = true;
            try
            {
                Directory.CreateDirectory(AppPaths.LogsDirectory);
                CurrentLogPath = Path.Combine(
                    AppPaths.LogsDirectory, $"lumacraft-{DateTime.Now:yyyyMMdd}.log");
                CleanupOldLogs();
                WriteRaw(LogLevel.Info, "日志系统已启动。", null);
            }
            catch (Exception)
            {
                CurrentLogPath = string.Empty;
            }
        }
    }

    public static void Debug(string message) => Write(LogLevel.Debug, message, null);
    public static void Info(string message) => Write(LogLevel.Info, message, null);
    public static void Warn(string message) => Write(LogLevel.Warning, message, null);
    public static void Error(string message, Exception? exception = null) => Write(LogLevel.Error, message, exception);

    /// <summary>写日志并同步广播到 UI 日志面板。</summary>
    public static void Write(LogLevel level, string message, Exception? exception)
    {
        if (!_initialized)
        {
            Initialize();
        }

        string text = message;
        if (exception is not null)
        {
            text += $" | {exception.GetType().Name}: {exception.Message}";
        }

        lock (Sync)
        {
            WriteRaw(level, text, exception);
        }

        UiLog.Write(level, text, "应用");
    }

    private static void WriteRaw(LogLevel level, string message, Exception? exception)
    {
        if (string.IsNullOrEmpty(CurrentLogPath))
        {
            return;
        }

        try
        {
            var builder = new StringBuilder(256);
            builder.Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                .Append(" [").Append(level).Append("] ")
                .Append(message.Replace('\r', ' ').Replace('\n', ' '))
                .AppendLine();
            if (exception is not null)
            {
                builder.AppendLine(exception.ToString());
            }

            File.AppendAllText(CurrentLogPath, builder.ToString(), Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 磁盘满 / 权限拒绝时放弃写文件，仍保证应用继续运行
        }
    }

    private static void CleanupOldLogs()
    {
        try
        {
            DateTime threshold = DateTime.Now.AddDays(-30);
            foreach (string file in Directory.EnumerateFiles(AppPaths.LogsDirectory, "lumacraft-*.log"))
            {
                try
                {
                    if (File.GetLastWriteTime(file) < threshold)
                    {
                        File.Delete(file);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 单个旧日志删除失败不影响启动
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 日志目录枚举失败不阻断启动
        }
    }
}
