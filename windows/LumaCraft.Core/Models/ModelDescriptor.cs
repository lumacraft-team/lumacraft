namespace LumaCraft.Core.Models;

/// <summary>
/// 单个 ONNX 模型的目录条目。字段与 models/catalog.json 一一对应。
/// 该类型不可变；所有合法性检查集中在 <see cref="Validate"/>，供目录加载与下载器复用。
/// </summary>
public sealed class ModelDescriptor
{
    public const int MaxIdLength = 64;
    public const int MaxFileNameLength = 260;
    public const int MaxUrlLength = 2048;
    public const int MaxDisplayNameLength = 200;
    public const int MaxLicenseLength = 100;
    public const int MaxDescriptionLength = 2000;
    public const long MaxSizeBytes = 100L * 1024 * 1024 * 1024;

    /// <summary>稳定标识，用于工作流引用（例如 realesrgan-x4plus-fp16）。</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>UI 展示名称。</summary>
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>相对于模型目录的文件名，允许子目录，例如 fp16/model.onnx。</summary>
    public string FileName { get; init; } = string.Empty;

    /// <summary>下载地址；为空表示仅支持本地导入。</summary>
    public string Url { get; init; } = string.Empty;

    /// <summary>期望的 SHA256（小写十六进制）；空字符串表示跳过校验。</summary>
    public string Sha256 { get; init; } = string.Empty;

    /// <summary>文件字节数；0 表示未知（下载时以服务器返回为准）。</summary>
    public long SizeBytes { get; init; }

    /// <summary>模型许可证，例如 BSD-3-Clause。</summary>
    public string License { get; init; } = string.Empty;

    /// <summary>来源与用途说明。</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>
    /// 可选的外部权重文件下载地址（ONNX external data，例如 iat_exposure.onnx.data）。
    /// 为空表示模型是单文件。
    /// </summary>
    public string CompanionUrl { get; init; } = string.Empty;

    /// <summary>外部权重文件 SHA256（小写十六进制）；空字符串表示跳过校验。</summary>
    public string CompanionSha256 { get; init; } = string.Empty;

    /// <summary>外部权重文件字节数；0 表示未知。</summary>
    public long CompanionSizeBytes { get; init; }

    /// <summary>是否声明了外部权重文件。</summary>
    public bool HasCompanion => !string.IsNullOrWhiteSpace(CompanionUrl);

    /// <summary>外部权重文件名：与 ONNX 同目录、文件名为 ONNX 文件名 + .data。</summary>
    public string CompanionFileName => NormalizedFileName + ".data";

    /// <summary>是否配置了 SHA256。</summary>
    public bool HasSha256 => !string.IsNullOrWhiteSpace(Sha256);

    /// <summary>规范化后的 SHA256（小写）；未配置时为空。</summary>
    public string NormalizedSha256 => Sha256.Trim().ToLowerInvariant();

    /// <summary>规范化后的相对文件名（统一使用 '/' 分隔，便于跨平台与日志展示）。</summary>
    public string NormalizedFileName => FileName.Replace('\\', '/');

    /// <summary>复制一份并写入完整性信息（SHA256 / 文件大小），用于注册本地模型。</summary>
    public ModelDescriptor WithIntegrity(string sha256, long sizeBytes)
    {
        return new ModelDescriptor
        {
            Id = Id,
            DisplayName = DisplayName,
            FileName = FileName,
            Url = Url,
            Sha256 = sha256 ?? string.Empty,
            SizeBytes = sizeBytes,
            License = License,
            Description = Description,
            CompanionUrl = CompanionUrl,
            CompanionSha256 = CompanionSha256,
            CompanionSizeBytes = CompanionSizeBytes
        };
    }

    /// <summary>
    /// 校验条目。任何非法字段抛 <see cref="ModelCatalogException"/>，并说明具体字段。
    /// </summary>
    public void Validate()
    {
        ValidateId(Id);

        if (string.IsNullOrWhiteSpace(DisplayName))
        {
            throw new ModelCatalogException($"模型“{Id}”缺少 displayName。");
        }

        if (DisplayName.Length > MaxDisplayNameLength)
        {
            throw new ModelCatalogException(
                $"模型“{Id}”的 displayName 过长（{DisplayName.Length}，上限 {MaxDisplayNameLength}）。");
        }

        ValidateFileName(FileName, Id);

        if (!string.IsNullOrWhiteSpace(Url))
        {
            if (Url.Length > MaxUrlLength)
            {
                throw new ModelCatalogException($"模型“{Id}”的 url 过长（上限 {MaxUrlLength} 字符）。");
            }

            if (!Uri.TryCreate(Url, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new ModelCatalogException($"模型“{Id}”的 url 必须是 http/https 绝对地址：{Url}");
            }
        }

        string sha = Sha256.Trim();
        if (sha.Length > 0 && (sha.Length != 64 || !IsHex(sha)))
        {
            throw new ModelCatalogException(
                $"模型“{Id}”的 sha256 必须是 64 位十六进制字符串（或留空）：{Sha256}");
        }

        if (SizeBytes < 0 || SizeBytes > MaxSizeBytes)
        {
            throw new ModelCatalogException($"模型“{Id}”的 sizeBytes 非法：{SizeBytes}");
        }

        if (string.IsNullOrWhiteSpace(License))
        {
            throw new ModelCatalogException($"模型“{Id}”缺少 license（许可证必须明示）。");
        }

        if (License.Length > MaxLicenseLength)
        {
            throw new ModelCatalogException($"模型“{Id}”的 license 过长（上限 {MaxLicenseLength} 字符）。");
        }

        if (Description.Length > MaxDescriptionLength)
        {
            throw new ModelCatalogException(
                $"模型“{Id}”的 description 过长（{Description.Length}，上限 {MaxDescriptionLength}）。");
        }

        if (!string.IsNullOrWhiteSpace(CompanionUrl))
        {
            if (CompanionUrl.Length > MaxUrlLength)
            {
                throw new ModelCatalogException(
                    $"模型“{Id}”的 companionUrl 过长（上限 {MaxUrlLength} 字符）。");
            }

            if (!Uri.TryCreate(CompanionUrl, UriKind.Absolute, out Uri? companionUri) ||
                (companionUri.Scheme != Uri.UriSchemeHttp &&
                    companionUri.Scheme != Uri.UriSchemeHttps))
            {
                throw new ModelCatalogException(
                    $"模型“{Id}”的 companionUrl 必须是 http/https 绝对地址：{CompanionUrl}");
            }

            if (CompanionSizeBytes < 0 || CompanionSizeBytes > MaxSizeBytes)
            {
                throw new ModelCatalogException(
                    $"模型“{Id}”的 companionSizeBytes 非法：{CompanionSizeBytes}");
            }

            string companionSha = CompanionSha256.Trim();
            if (companionSha.Length > 0 &&
                (companionSha.Length != 64 || !IsHex(companionSha)))
            {
                throw new ModelCatalogException(
                    $"模型“{Id}”的 companionSha256 必须是 64 位十六进制字符串（或留空）：{CompanionSha256}");
            }
        }
    }

    /// <summary>校验模型 id：允许字母、数字、点、下划线、连字符。</summary>
    public static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ModelCatalogException("模型 id 不能为空。");
        }

        if (id.Length > MaxIdLength)
        {
            throw new ModelCatalogException($"模型 id 过长（{id.Length}，上限 {MaxIdLength}）：{id}");
        }

        bool hasAlphaNumeric = false;
        foreach (char c in id)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                hasAlphaNumeric = true;
                continue;
            }

            if (c is '-' or '_' or '.')
            {
                continue;
            }

            throw new ModelCatalogException($"模型 id 含非法字符“{c}”：{id}");
        }

        if (!hasAlphaNumeric)
        {
            throw new ModelCatalogException($"模型 id 至少需要包含一个字母或数字：{id}");
        }
    }

    /// <summary>
    /// 校验相对文件名：禁止绝对路径、盘符、通配符、上跳目录与非法字符，
    /// 并要求 .onnx 扩展名，避免下载/导入错误类型的文件。
    /// </summary>
    public static void ValidateFileName(string fileName, string modelId)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new ModelCatalogException($"模型“{modelId}”缺少 fileName。");
        }

        if (fileName.Length > MaxFileNameLength)
        {
            throw new ModelCatalogException(
                $"模型“{modelId}”的 fileName 过长（{fileName.Length}，上限 {MaxFileNameLength}）。");
        }

        if (Path.IsPathRooted(fileName) || fileName.Contains(':'))
        {
            throw new ModelCatalogException($"模型“{modelId}”的 fileName 不能是绝对路径：{fileName}");
        }

        if (!fileName.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase))
        {
            throw new ModelCatalogException($"模型“{modelId}”的 fileName 必须以 .onnx 结尾：{fileName}");
        }

        string[] segments = fileName.Replace('\\', '/').Split('/');
        foreach (string segment in segments)
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                throw new ModelCatalogException($"模型“{modelId}”的 fileName 含非法路径段“{segment}”：{fileName}");
            }

            if (segment.EndsWith('.') || segment.EndsWith(' '))
            {
                throw new ModelCatalogException(
                    $"模型“{modelId}”的 fileName 路径段不能以点或空格结尾：{segment}");
            }

            foreach (char c in segment)
            {
                if (c < 32 || c is ':' or '*' or '?' or '"' or '<' or '>' or '|')
                {
                    throw new ModelCatalogException(
                        $"模型“{modelId}”的 fileName 含非法字符“{(c < 32 ? $"\\u{(int)c:X4}" : c.ToString())}”：{fileName}");
                }
            }
        }
    }

    private static bool IsHex(string value)
    {
        foreach (char c in value)
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }
}
