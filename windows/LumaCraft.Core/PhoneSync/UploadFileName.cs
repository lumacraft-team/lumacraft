using System.Text;

namespace LumaCraft.Core.PhoneSync;

/// <summary>
/// 上传文件名处理：percent 解码、路径穿越剥离、非法字符替换、保留名处理与长度截断。
///
/// 安全约束：
/// - 任何 `/`、`\` 及其编码形式都只保留最后一段，杜绝 `../../x.jpg`；
/// - Windows 保留字符与控制字符替换为 `_`；
/// - 末尾空格/点被去掉（Windows 文件系统不允许可靠创建）；
/// - CON/PRN/AUX/NUL/COM1-9/LPT1-9 等保留设备名前缀 `_`；
/// - 过长名称截断时保留扩展名。
/// 返回空字符串表示文件名不可用（服务端返回 400）。
/// </summary>
public static class UploadFileName
{
    /// <summary>清理后的文件名最大长度（Windows 单段限制 255，留出重名后缀余量）。</summary>
    public const int MaxFileNameLength = 180;

    private const string ReservedNames = "CON PRN AUX NUL COM1 COM2 COM3 COM4 COM5 COM6 COM7 COM8 COM9 LPT1 LPT2 LPT3 LPT4 LPT5 LPT6 LPT7 LPT8 LPT9";

    private static readonly char[] WindowsInvalidChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    /// <summary>
    /// 从 `X-Luma-Filename` 请求头值（percent-encoded UTF-8）得到安全文件名。
    /// 空值、纯空白、纯点号或解码异常返回 false。
    /// </summary>
    public static bool TryNormalize(string? encodedHeader, out string fileName)
    {
        fileName = string.Empty;
        if (string.IsNullOrWhiteSpace(encodedHeader))
        {
            return false;
        }

        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(encodedHeader.Trim());
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException or FormatException)
        {
            return false;
        }

        fileName = Sanitize(decoded);
        return fileName.Length > 0;
    }

    /// <summary>清理任意字符串（已解码）为安全文件名；不可用时返回空字符串。</summary>
    public static string Sanitize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        string working = name.Trim();

        // 只保留最后一段：同时处理 / 与 \（含百分号解码后的形式）
        int lastSeparator = working.LastIndexOfAny(['/', '\\']);
        if (lastSeparator >= 0)
        {
            working = working[(lastSeparator + 1)..];
        }

        try
        {
            working = working.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            // 非法 Unicode 序列：保持原样继续按字符清理
        }

        var builder = new StringBuilder(working.Length);
        foreach (char c in working)
        {
            if (char.IsControl(c) || Array.IndexOf(WindowsInvalidChars, c) >= 0)
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(c);
            }
        }

        string result = builder.ToString().Trim();
        result = result.TrimEnd('.');
        result = result.TrimEnd(' ');
        if (result.Length == 0)
        {
            return string.Empty;
        }

        // Windows 设备名（不论扩展名）需要前缀下划线
        string stem = Path.GetFileNameWithoutExtension(result);
        if (IsReservedDeviceName(stem))
        {
            result = "_" + result;
        }

        if (result.Length > MaxFileNameLength)
        {
            result = TruncatePreservingExtension(result, MaxFileNameLength);
        }

        return result;
    }

    private static string TruncatePreservingExtension(string name, int maxLength)
    {
        string extension = Path.GetExtension(name);
        // 异常长的“扩展名”不保留，避免截断后仍然超长
        if (extension.Length > 16 || extension.Length >= maxLength)
        {
            extension = string.Empty;
        }

        string stem = extension.Length > 0 ? name[..^extension.Length] : name;
        int allowed = maxLength - extension.Length;
        if (allowed <= 0)
        {
            return name[..maxLength];
        }

        string truncated = stem.Length > allowed ? stem[..allowed] : stem;
        truncated = truncated.TrimEnd('.', ' ');
        return truncated.Length == 0 ? extension.TrimStart('.') : truncated + extension;
    }

    private static bool IsReservedDeviceName(string stem)
    {
        if (stem.Length == 0)
        {
            return false;
        }

        // COM1 / LPT1 等也可能带空格（"CON " 已在上方 Trim 掉）
        foreach (string reserved in ReservedNames.Split(' '))
        {
            if (string.Equals(stem, reserved, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
