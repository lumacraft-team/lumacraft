using System.IO;

namespace LumaCraft.Studio.Services;

/// <summary>
/// 应用路径解析。
/// 所有用户数据位于 %LOCALAPPDATA%/LumaCraft，符合架构文档约定；
/// 内置资源（models/catalog.json、workflows）优先使用随输出复制的副本，
/// 找不到时回退到仓库目录，便于直接从 Visual Studio / dotnet run 启动。
/// </summary>
public static class AppPaths
{
    private static readonly Lazy<string> RootDirectoryLazy = new(() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LumaCraft"));

    /// <summary>%LOCALAPPDATA%/LumaCraft</summary>
    public static string RootDirectory => RootDirectoryLazy.Value;

    public static string ModelsDirectory => Path.Combine(RootDirectory, "models");
    public static string WorkflowsDirectory => Path.Combine(RootDirectory, "workflows");
    public static string LogsDirectory => Path.Combine(RootDirectory, "logs");
    public static string LutDirectory => Path.Combine(RootDirectory, "luts");

    /// <summary>自定义背景图副本目录；复制后原图被移动/删除也不影响主题。</summary>
    public static string BackgroundsDirectory => Path.Combine(RootDirectory, "backgrounds");
    public static string SettingsPath => Path.Combine(RootDirectory, "settings.json");

    /// <summary>壳层布局（面板宽度/日志/窗口/浮动窗口），与 settings.json 分离，损坏时可单独回退。</summary>
    public static string UiLayoutPath => Path.Combine(RootDirectory, "ui-layout.json");

    /// <summary>手机同步设置目录（协议指定 %LOCALAPPDATA%/LumaCraft Studio）。</summary>
    public static string PhoneSyncDirectory => Path.Combine(GetLocalApplicationData(), "LumaCraft Studio");

    /// <summary>手机同步设置文件（配对码、token、设备、接收数、同步目录）。</summary>
    public static string PhoneSyncSettingsPath => Path.Combine(PhoneSyncDirectory, "phone-sync.json");

    /// <summary>应用安装/输出目录（含 models、workflows 副本）。</summary>
    public static string BaseDirectory => AppContext.BaseDirectory;

    /// <summary>内置模型目录文件路径；找不到时返回首选路径（调用方会得到明确的"不存在"错误）。</summary>
    public static string CatalogPath => FindExisting(
        Path.Combine(BaseDirectory, "models", "catalog.json"),
        Path.Combine(BaseDirectory, "..", "..", "..", "..", "models", "catalog.json"))
        ?? Path.Combine(BaseDirectory, "models", "catalog.json");

    /// <summary>内置预设工作流目录；找不到时返回输出目录下的 workflows。</summary>
    public static string BuiltInWorkflowsDirectory => FindExistingDirectory(
        Path.Combine(BaseDirectory, "workflows"),
        Path.Combine(BaseDirectory, "..", "..", "..", "..", "workflows"))
        ?? Path.Combine(BaseDirectory, "workflows");

    /// <summary>创建所需目录；单个目录失败只记录日志，不阻断启动。</summary>
    public static void EnsureDirectories()
    {
        foreach (string directory in new[] { RootDirectory, ModelsDirectory, WorkflowsDirectory, LogsDirectory, LutDirectory, BackgroundsDirectory })
        {
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                AppLog.Error($"无法创建目录“{directory}”", ex);
            }
        }
    }

    /// <summary>路径是否为合法的图片扩展名（用于导入过滤）。</summary>
    public static bool IsSupportedImage(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return Path.GetExtension(path).ToLowerInvariant() is
            ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif" or ".tif" or ".tiff";
    }

    /// <summary>路径是否为受支持的视频扩展名（图库与打开对话框共用）。</summary>
    public static bool IsSupportedVideo(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return Path.GetExtension(path).ToLowerInvariant() is
            ".mp4" or ".mov" or ".mkv" or ".avi" or ".webm" or ".m4v" or ".wmv";
    }

    /// <summary>图片或视频是否可进入图库。</summary>
    public static bool IsSupportedMedia(string path) =>
        IsSupportedImage(path) || IsSupportedVideo(path);

    /// <summary>把任意字符串规整为安全的文件名（用于用户工作流命名）。</summary>
    public static string SanitizeFileName(string name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback;
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (char c in name.Trim())
        {
            if (Array.IndexOf(invalid, c) >= 0 || c is '/' or '\\')
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(c);
            }
        }

        string result = builder.ToString().Trim().Trim('.');
        if (result.Length == 0)
        {
            return fallback;
        }

        return result.Length > 80 ? result[..80] : result;
    }

    /// <summary>读取 %LOCALAPPDATA%；极端账户下为空时退回临时目录，保证绝对路径。</summary>
    private static string GetLocalApplicationData()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(local) ? Path.GetTempPath() : local;
    }

    private static string? FindExisting(params string[] candidates)
    {
        foreach (string candidate in candidates)
        {
            try
            {
                string fullPath = Path.GetFullPath(candidate);
                if (File.Exists(fullPath))
                {
                    return fullPath;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // 非法候选路径直接跳过
            }
        }

        return null;
    }

    private static string? FindExistingDirectory(params string[] candidates)
    {
        foreach (string candidate in candidates)
        {
            try
            {
                string fullPath = Path.GetFullPath(candidate);
                if (Directory.Exists(fullPath))
                {
                    return fullPath;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // 非法候选路径直接跳过
            }
        }

        return null;
    }
}
