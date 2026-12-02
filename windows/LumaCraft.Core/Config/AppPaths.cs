using System.IO;

namespace LumaCraft.Core.Config;

/// <summary>目录可用性检查结果。<see cref="IsUsable"/> 为 true 表示存在、可写且满足磁盘余量要求。</summary>
public sealed record DirectoryCheckResult(
    string Path,
    bool Exists,
    bool Writable,
    long AvailableFreeSpaceBytes,
    string? Error)
{
    /// <summary>是否可用：目录存在、可写且没有错误。</summary>
    public bool IsUsable => Exists && Writable && Error is null;
}

/// <summary>
/// 应用路径解析（Core 层，不依赖 WPF）。
///
/// 所有用户数据默认位于 %LOCALAPPDATA%/LumaCraft；设置中的目录为空时回退到这里的默认值。
/// 所有方法都不抛出“路径非法”异常：无法解析时返回默认值或带错误信息的结果，避免配置损坏导致启动崩溃。
/// </summary>
public static class AppPaths
{
    /// <summary>应用数据目录名。</summary>
    public const string FolderName = "LumaCraft";

    /// <summary>用户模型目录文件名（与内置 catalog.json 合并）。</summary>
    public const string UserCatalogFileName = "catalog.user.json";

    private static readonly Lazy<string> RootDirectoryLazy = new(() =>
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
        {
            // 极简账户/服务账户下 LocalApplicationData 可能为空：退回临时目录，避免相对路径漂移
            local = Path.GetTempPath();
        }

        return Path.Combine(local, FolderName);
    });

    private static readonly Lazy<string> ExportDirectoryLazy = new(() =>
    {
        string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (string.IsNullOrWhiteSpace(pictures))
        {
            // 某些无配置文件账户下 MyPictures 为空，退回用户目录，仍保证是绝对路径
            pictures = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (string.IsNullOrWhiteSpace(pictures))
        {
            pictures = Path.GetTempPath();
        }

        return Path.Combine(pictures, FolderName);
    });

    /// <summary>%LOCALAPPDATA%/LumaCraft</summary>
    public static string RootDirectory => RootDirectoryLazy.Value;

    /// <summary>settings.json 的默认位置。</summary>
    public static string SettingsPath => Path.Combine(RootDirectory, "settings.json");

    /// <summary>默认模型目录。</summary>
    public static string DefaultModelsDirectory => Path.Combine(RootDirectory, "models");

    /// <summary>默认工作流目录。</summary>
    public static string DefaultWorkflowsDirectory => Path.Combine(RootDirectory, "workflows");

    /// <summary>默认日志目录。</summary>
    public static string DefaultLogsDirectory => Path.Combine(RootDirectory, "logs");

    /// <summary>默认临时目录（抽帧 / 中间文件）。</summary>
    public static string DefaultTempDirectory => Path.Combine(RootDirectory, "temp");

    /// <summary>默认导出目录（%USERPROFILE%/Pictures/LumaCraft）。</summary>
    public static string DefaultExportDirectory => ExportDirectoryLazy.Value;

    /// <summary>外部工具根目录（FFmpeg 等，不随仓库分发）。</summary>
    public static string ToolsDirectory => Path.Combine(RootDirectory, "tools");

    /// <summary>FFmpeg 本地放置目录（%LOCALAPPDATA%/LumaCraft/tools/ffmpeg）。</summary>
    public static string FfmpegToolsDirectory => Path.Combine(ToolsDirectory, "ffmpeg");

    /// <summary>模型目录中的用户 catalog 路径。</summary>
    public static string GetUserCatalogPath(string modelsDirectory)
    {
        if (string.IsNullOrWhiteSpace(modelsDirectory))
        {
            throw new ArgumentException("模型目录不能为空。", nameof(modelsDirectory));
        }

        return Path.Combine(modelsDirectory, UserCatalogFileName);
    }

    /// <summary>
    /// 解析用户配置的目录：空值或非法值回退 <paramref name="fallback"/>。
    /// 支持 %ENV% 展开；只接受绝对路径（相对路径容易随工作目录漂移，按非法处理）。
    /// </summary>
    public static string ResolveDirectory(string? configured, string fallback)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return fallback;
        }

        if (TryNormalizeDirectory(configured, out string? normalized, out _))
        {
            return normalized!;
        }

        return fallback;
    }

    /// <summary>
    /// 规范化目录路径。成功返回 true 并输出去尾分隔符的绝对路径；
    /// 失败返回 false，并给出可直接展示给用户的原因。
    /// </summary>
    public static bool TryNormalizeDirectory(string? configured, out string? normalized, out string? error)
    {
        normalized = null;
        error = null;

        if (string.IsNullOrWhiteSpace(configured))
        {
            error = "路径为空。";
            return false;
        }

        string expanded;
        try
        {
            expanded = Environment.ExpandEnvironmentVariables(configured.Trim());
        }
        catch (ArgumentException ex)
        {
            error = $"路径中的环境变量无法展开：{ex.Message}";
            return false;
        }

        try
        {
            if (!Path.IsPathFullyQualified(expanded))
            {
                error = $"必须是绝对路径：{expanded}";
                return false;
            }

            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"路径非法：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// 检查目录是否可用：存在（可按需创建）、可写、磁盘剩余空间满足要求。
    /// 不抛出异常；不可用时在 <see cref="DirectoryCheckResult.Error"/> 中返回中文原因。
    /// </summary>
    public static DirectoryCheckResult CheckDirectory(
        string? path,
        bool createIfMissing = false,
        long requiredFreeBytes = 0)
    {
        if (!TryNormalizeDirectory(path, out string? fullPath, out string? normalizeError))
        {
            return new DirectoryCheckResult(path ?? string.Empty, false, false, 0, normalizeError);
        }

        bool exists = Directory.Exists(fullPath);
        if (!exists && createIfMissing)
        {
            try
            {
                Directory.CreateDirectory(fullPath!);
                exists = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return new DirectoryCheckResult(
                    fullPath!, false, false, 0, $"无法创建目录：{ex.Message}");
            }
        }

        if (!exists)
        {
            return new DirectoryCheckResult(fullPath!, false, false, 0, "目录不存在。");
        }

        long available = GetAvailableFreeSpace(fullPath!);

        // 可写性检查：创建并删除一个临时文件。使用 DeleteOnClose 降低残留风险。
        string probePath = Path.Combine(fullPath!, $".lumacraft-write-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using (new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1,
                       FileOptions.DeleteOnClose))
            {
                // 只验证创建权限
            }

            if (File.Exists(probePath))
            {
                File.Delete(probePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new DirectoryCheckResult(fullPath!, true, false, available, $"目录不可写：{ex.Message}");
        }
        finally
        {
            TryDeleteFile(probePath);
        }

        if (requiredFreeBytes > 0 && available >= 0 && available < requiredFreeBytes)
        {
            return new DirectoryCheckResult(
                fullPath!,
                true,
                true,
                available,
                $"磁盘剩余空间不足：需要 {FormatBytes(requiredFreeBytes)}，当前 {FormatBytes(available)}。");
        }

        return new DirectoryCheckResult(fullPath!, true, true, available, null);
    }

    /// <summary>路径是否位于指定目录内（含自身），大小写按平台规则比较。</summary>
    public static bool IsPathWithin(string path, string directory)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            string fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (string.Equals(fullPath, fullDirectory, PathComparison))
            {
                return true;
            }

            string prefix = fullDirectory + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(prefix, PathComparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>判断两个路径是否指向同一位置（大小写按平台规则）。</summary>
    public static bool PathsEqual(string left, string right)
    {
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), PathComparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>返回磁盘剩余空间；无法探测（如网络驱动器）时返回 -1。</summary>
    public static long GetAvailableFreeSpace(string directory)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrEmpty(root))
            {
                return -1;
            }

            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : -1;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 探测文件清理失败不影响结论
        }
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 0 => "未知",
        < 1024 => $"{bytes} B",
        < 1024L * 1024 => $"{bytes / 1024.0:F1} KiB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MiB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GiB"
    };
}
