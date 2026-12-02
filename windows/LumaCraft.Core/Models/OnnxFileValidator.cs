using System.IO;

namespace LumaCraft.Core.Models;

/// <summary>
/// 本地 ONNX 文件的轻量校验（不加载推理引擎，避免注册模型时占用显存）。
///
/// 只做“明显损坏”检查：扩展名、非空、大小上限与 protobuf 首字段合理性；
/// 真正的算子/输入签名校验在推理会话创建时进行（不在注册阶段承诺模型可用）。
/// </summary>
public static class OnnxFileValidator
{
    /// <summary>单个 ONNX 文件最大字节数（与目录 sizeBytes 上限一致）。</summary>
    public const long MaxOnnxBytes = 100L * 1024 * 1024 * 1024;

    /// <summary>校验失败时抛出 <see cref="ModelCatalogException"/>。</summary>
    public static void Validate(string path)
    {
        if (!TryValidate(path, out string? error))
        {
            throw new ModelCatalogException(error!);
        }
    }

    /// <summary>校验本地 ONNX 文件；失败返回 false 并输出中文原因。</summary>
    public static bool TryValidate(string? path, out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "模型文件路径不能为空。";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"模型文件路径非法：{ex.Message}";
            return false;
        }

        if (!File.Exists(fullPath))
        {
            error = $"模型文件不存在：{fullPath}";
            return false;
        }

        if (!fullPath.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase))
        {
            error = $"仅支持 .onnx 模型文件：{fullPath}";
            return false;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"无法读取模型文件信息：{ex.Message}";
            return false;
        }

        if (info.Length <= 0)
        {
            error = $"模型文件为空：{fullPath}";
            return false;
        }

        if (info.Length > MaxOnnxBytes)
        {
            error = $"模型文件过大（{info.Length:N0} 字节，上限 {MaxOnnxBytes:N0}）：{fullPath}";
            return false;
        }

        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 16);
            Span<byte> header = stackalloc byte[16];
            int read = stream.Read(header);
            if (read < 2)
            {
                error = $"模型文件过短，疑似损坏：{fullPath}";
                return false;
            }

            if (!LooksLikeProtobufModel(header[..read]))
            {
                error = $"文件头不符合 ONNX（Protobuf）格式，疑似损坏或不是模型文件：{fullPath}";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"无法读取模型文件：{ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// ONNX ModelProto 顶层字段为 1..8；首字节是 protobuf tag。
    /// 这里接受字段号 1..15 且 wire type 合法（0/1/2/5），用于排除 HTML/文本/压缩包等误选文件。
    /// </summary>
    private static bool LooksLikeProtobufModel(ReadOnlySpan<byte> header)
    {
        byte first = header[0];
        int fieldNumber = first >> 3;
        int wireType = first & 0x07;
        if (fieldNumber is < 1 or > 15)
        {
            return false;
        }

        return wireType is 0 or 1 or 2 or 5;
    }
}
