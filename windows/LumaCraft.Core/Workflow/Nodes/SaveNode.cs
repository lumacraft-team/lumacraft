using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// save 节点：把当前图像保存到磁盘。
/// 参数：
/// - path：完整输出路径（可选；相对路径基于 directory / services.OutputDirectory）；
/// - directory：输出目录（可选，默认源图目录）；
/// - format：png / jpeg / jpg / webp（默认沿用源图扩展名，无法推断时 png）；
/// - quality：1..100（默认 90，仅 JPEG/WebP 有效）；
/// - suffix：文件名后缀（如 _enhanced）；
/// - overwrite：是否覆盖（默认 false，冲突时自动生成 “名称 (1)”）。
/// 节点直通返回输入位图，便于链路末端仍可预览结果。
/// </summary>
public sealed class SaveNode : IWorkflowNode
{
    public string Type => "save";

    public Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => ExecuteCore(request, cancellationToken), cancellationToken);
    }

    private static SKBitmap ExecuteCore(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        request.Parameters.EnsureNoUnknown(
            "path", "directory", "format", "quality", "suffix", "overwrite");

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("save 节点需要上游图像输入。");

        string? explicitPath = request.Parameters.GetOptionalString("path", 4096);
        string? directory = request.Parameters.GetOptionalString("directory", 4096);
        string? formatText = request.Parameters.GetOptionalString("format", 32);
        int quality;
        if (request.Parameters.Contains("quality"))
        {
            quality = request.Parameters.GetInt("quality", 90, 1, 100);
        }
        else
        {
            quality = request.State.TryGetValue(WorkflowStateKeys.PreferredImageQuality, out object? q) &&
                      q is int preferredQuality
                ? Math.Clamp(preferredQuality, 1, 100)
                : 90;
        }
        string suffix = request.Parameters.GetString("suffix", string.Empty, 64);
        bool overwrite = request.Parameters.GetBool("overwrite", false);

        ValidateSuffix(suffix);

        string? sourcePath = request.State.TryGetValue(WorkflowStateKeys.SourcePath, out object? sourceObject) &&
                             sourceObject is string sourceText
            ? sourceText
            : null;

        ImageFileFormat? requestedFormat = ParseFormat(formatText);
        bool forceLossless = string.IsNullOrEmpty(explicitPath) &&
            request.State.TryGetValue(WorkflowStateKeys.ForceLosslessOutput, out object? losslessFlag) &&
            losslessFlag is true;
        if (forceLossless)
        {
            // “无损压缩”必须是最终文件无损，而不只是中间位图无损。
            requestedFormat = ImageFileFormat.Png;
            quality = 100;
        }
        else if (requestedFormat is null &&
            string.IsNullOrEmpty(explicitPath) &&
            request.State.TryGetValue(WorkflowStateKeys.PreferredImageFormat, out object? preferred) &&
            preferred is string preferredText)
        {
            // compress 节点没有显式 save format 时接管：无损 PNG / WebP 选择
            // 不会被 save 节点按源图扩展名又改回 JPEG。
            requestedFormat = ParseFormat(preferredText);
        }
        string? defaultDirectory = directory ?? request.Services.OutputDirectory ?? SourceDirectory(sourcePath);

        string targetPath;
        ImageFileFormat format;

        if (!string.IsNullOrEmpty(explicitPath))
        {
            targetPath = ResolvePath(explicitPath, defaultDirectory);
            format = requestedFormat
                ?? SkiaImageCodec.InferFormat(targetPath)
                ?? throw new NodeExecutionException(
                    $"无法从扩展名“{Path.GetExtension(targetPath)}”推断图片格式，请设置 format 参数。");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(defaultDirectory))
            {
                throw new NodeExecutionException(
                    "save 节点未指定输出目录，且没有源图路径可推断。" +
                    "请设置 directory 参数，或通过 WorkflowServices.OutputDirectory 指定。");
            }

            string stem = sourcePath is not null ? Path.GetFileNameWithoutExtension(sourcePath) : "lumacraft";
            if (string.IsNullOrWhiteSpace(stem))
            {
                stem = "image";
            }

            format = requestedFormat ?? InferOrPng(sourcePath);
            string extension = SkiaImageCodec.GetExtension(format);
            targetPath = Path.GetFullPath(Path.Combine(defaultDirectory, stem + suffix + extension));
        }

        request.ReportProgress(0.1);

        string? savedPath = null;
        ImageCodecException? lastError = null;

        // 非覆盖模式下若发生“检查后文件被创建”的竞争，重新生成唯一名称
        for (int attempt = 0; attempt < 10; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string candidate = ResolveUniquePath(targetPath, overwrite);

            try
            {
                SkiaImageCodec.Save(input, candidate, format, quality, overwrite, cancellationToken);
                savedPath = candidate;
                break;
            }
            catch (ImageFileExistsException ex) when (!overwrite)
            {
                lastError = ex;
            }
            catch (ImageCodecException ex)
            {
                throw new NodeExecutionException(ex.Message, ex);
            }
        }

        if (savedPath is null)
        {
            throw new NodeExecutionException(
                $"无法生成不冲突的输出文件名（尝试 10 次）：{lastError?.Message ?? targetPath}");
        }

        if (!request.State.TryGetValue(WorkflowStateKeys.SavedFiles, out object? savedObject) ||
            savedObject is not List<string> savedList)
        {
            savedList = [];
            request.State[WorkflowStateKeys.SavedFiles] = savedList;
        }

        savedList.Add(savedPath);
        request.ReportProgress(1);
        request.LogInfo($"已保存：{savedPath}");

        // 直通：返回输入位图，引擎通过引用计数保证共享安全
        return input;
    }

    private static string ResolvePath(string path, string? defaultDirectory)
    {
        try
        {
            if (Path.IsPathRooted(path))
            {
                return Path.GetFullPath(path);
            }

            string baseDirectory = string.IsNullOrWhiteSpace(defaultDirectory)
                ? Directory.GetCurrentDirectory()
                : defaultDirectory;
            return Path.GetFullPath(Path.Combine(baseDirectory, path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new NodeExecutionException($"输出路径非法：{path}（{ex.Message}）", ex);
        }
    }

    private static string ResolveUniquePath(string targetPath, bool overwrite)
    {
        if (overwrite || !File.Exists(targetPath))
        {
            return targetPath;
        }

        string? directory = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrEmpty(directory))
        {
            throw new NodeExecutionException($"无法确定输出目录：{targetPath}");
        }

        string stem = Path.GetFileNameWithoutExtension(targetPath);
        string extension = Path.GetExtension(targetPath);

        for (int index = 1; index <= 9999; index++)
        {
            string candidate = Path.Combine(directory, $"{stem} ({index}){extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new NodeExecutionException("输出文件冲突过多，无法生成唯一文件名。");
    }

    private static ImageFileFormat? ParseFormat(string? formatText)
    {
        if (string.IsNullOrWhiteSpace(formatText))
        {
            return null;
        }

        return formatText.Trim().ToLowerInvariant() switch
        {
            "png" => ImageFileFormat.Png,
            "jpg" or "jpeg" => ImageFileFormat.Jpeg,
            "webp" => ImageFileFormat.Webp,
            _ => throw new NodeExecutionException(
                $"不支持的图片格式“{formatText}”，可选 png / jpeg / webp。")
        };
    }

    private static ImageFileFormat InferOrPng(string? sourcePath)
    {
        if (!string.IsNullOrWhiteSpace(sourcePath) &&
            SkiaImageCodec.InferFormat(sourcePath) is ImageFileFormat inferred &&
            inferred != ImageFileFormat.Tiff)
        {
            return inferred;
        }

        return ImageFileFormat.Png;
    }

    private static string? SourceDirectory(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return null;
        }

        try
        {
            return Path.GetDirectoryName(sourcePath);
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException)
        {
            return null;
        }
    }

    private static void ValidateSuffix(string suffix)
    {
        if (suffix.Length == 0)
        {
            return;
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        foreach (char c in suffix)
        {
            if (c is '/' or '\\' || Array.IndexOf(invalid, c) >= 0)
            {
                throw new NodeExecutionException($"suffix 含非法文件名字符“{c}”。");
            }
        }
    }
}
