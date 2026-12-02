using System.IO;

namespace LumaCraft.Studio.Services;

/// <summary>
/// 批量文件夹扫描：后台枚举支持的图片格式，按完整路径去重，跳过符号链接/目录联接，
/// 默认只扫描根目录直接文件（递归需显式开启），并限制单次加入数量。
/// </summary>
public static class BatchFolderScanner
{
    public const int DefaultMaxItems = 5000;

    public static readonly string[] SupportedExtensions =
    {
        ".jpg", ".jpeg", ".png", ".webp", ".tif", ".tiff", ".bmp",
    };

    public sealed class ScanResult
    {
        public List<string> Files { get; } = new();
        public int TotalFound { get; set; }
        public int SkippedDirectories { get; set; }
        public bool Truncated => TotalFound > Files.Count;
    }

    /// <summary>扫描文件夹；不跟随 ReparsePoint，避免符号链接/目录联接循环。</summary>
    public static ScanResult Scan(string root, bool includeSubfolders, int maxItems = DefaultMaxItems)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new ArgumentException("文件夹路径为空。", nameof(root));
        }

        if (maxItems < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxItems));
        }

        var result = new ScanResult();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(root);

        int guard = 0;
        while (pending.Count > 0 && guard++ < 100_000)
        {
            string directory = pending.Pop();
            try
            {
                foreach (string file in Directory.EnumerateFiles(directory))
                {
                    if (!SupportedExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string fullPath;
                    try
                    {
                        fullPath = Path.GetFullPath(file);
                    }
                    catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
                    {
                        continue;
                    }

                    if (seen.Add(fullPath))
                    {
                        result.TotalFound++;
                        if (result.Files.Count < maxItems)
                        {
                            result.Files.Add(fullPath);
                        }
                    }
                }

                if (!includeSubfolders)
                {
                    continue;
                }

                foreach (string subdirectory in Directory.EnumerateDirectories(directory))
                {
                    try
                    {
                        FileAttributes attributes = File.GetAttributes(subdirectory);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }

                        pending.Push(subdirectory);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        result.SkippedDirectories++;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                result.SkippedDirectories++;
            }
        }

        result.Files.Sort(StringComparer.CurrentCultureIgnoreCase);
        return result;
    }
}
