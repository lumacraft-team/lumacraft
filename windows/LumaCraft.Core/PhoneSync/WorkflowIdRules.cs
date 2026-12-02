using System.IO;

namespace LumaCraft.Core.PhoneSync;

/// <summary>
/// 手机可请求的电脑工作流 id 规则（docs/p2p-v2.md 5）：
/// id 是工作流文件名（不含 .json），只允许位于白名单目录（用户工作流目录与安装目录），
/// 禁止路径分隔符、控制字符与 ".."，杜绝目录穿越。
/// </summary>
public static class WorkflowIdRules
{
    public const int MaxIdLength = 128;

    /// <summary>校验 id 是否是安全的单段文件名。</summary>
    public static bool IsValid(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > MaxIdLength)
        {
            return false;
        }

        if (!string.Equals(id, id.Trim(), StringComparison.Ordinal))
        {
            return false;
        }

        if (id is "." or ".." || id.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (id[0] == '.' || id[^1] == '.')
        {
            return false;
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        foreach (char c in id)
        {
            if (char.IsControl(c) || c is '/' or '\\' || Array.IndexOf(invalid, c) >= 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 在白名单目录中解析 <c>id + ".json"</c>。路径必须确实位于某个目录内，
    /// 并且文件存在；否则返回 false。
    /// </summary>
    public static bool TryResolve(
        string? id,
        IEnumerable<string>? directories,
        out string fullPath)
    {
        fullPath = string.Empty;
        if (!IsValid(id) || directories is null)
        {
            return false;
        }

        foreach (string directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            try
            {
                string root = Path.GetFullPath(directory);
                if (!Directory.Exists(root))
                {
                    continue;
                }

                string candidate = Path.GetFullPath(Path.Combine(root, id + ".json"));
                string rootPrefix = root.EndsWith(Path.DirectorySeparatorChar)
                    ? root
                    : root + Path.DirectorySeparatorChar;
                if (!candidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (File.Exists(candidate))
                {
                    fullPath = candidate;
                    return true;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                           or PathTooLongException or IOException
                                           or UnauthorizedAccessException)
            {
                // 单个目录不可用不影响其他白名单目录
            }
        }

        return false;
    }

    /// <summary>解析路径，不存在返回 null。</summary>
    public static string? Resolve(string? id, IEnumerable<string>? directories)
    {
        return TryResolve(id, directories, out string path) ? path : null;
    }
}
