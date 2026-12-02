using System.Text;
using LumaCraft.Core.Ocr;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// OCR → 文档节点：识别当前图片文字，写出独立的 txt / md / docx 文档。
///
/// 这是“第二条输出”：文档与图片保存互不依赖，节点把输入图原样传给下游，
/// 文档路径追加到 WorkflowStateKeys.SavedFiles，工作流结果可直接列出。
/// 参数：
/// - language：BCP-47 语言标签，空 = 系统默认；
/// - format：md（默认）/ txt / docx；
/// - path：完整输出路径（可选）；
/// - directory：输出目录（可选，默认源图目录 / services.OutputDirectory）；
/// - suffix：文件名后缀（默认 _ocr）；
/// - overwrite：是否覆盖同名文件（默认 false）；
/// - includeCoordinates：md/txt 中是否附带每行坐标。
/// </summary>
public sealed class OcrDocumentNode : IWorkflowNode
{
    public string Type => "ocrDocument";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.String("language", "识别语言", string.Empty, maxLength: 32,
            description: "例如 zh-Hans、en-US；留空使用系统默认语言"),
        NodeParameterDefinition.Enum("format", "文档格式", ["md", "txt", "docx"], "md"),
        NodeParameterDefinition.String("path", "输出路径", string.Empty, maxLength: 4096, advanced: true),
        NodeParameterDefinition.String("directory", "输出目录", string.Empty, maxLength: 4096, advanced: true),
        NodeParameterDefinition.String("suffix", "文件名后缀", "_ocr", maxLength: 64, advanced: true),
        NodeParameterDefinition.Bool("overwrite", "允许覆盖同名文件", false, advanced: true),
        NodeParameterDefinition.Bool("includeCoordinates", "附带文字坐标", false, advanced: true)
    ]);

    public Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => ExecuteCore(request, cancellationToken), cancellationToken);
    }

    private static SKBitmap ExecuteCore(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        request.Parameters.EnsureNoUnknown(
            "language", "format", "path", "directory", "suffix", "overwrite", "includeCoordinates");

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("ocrDocument 节点需要上游图像输入。");
        IOcrService ocr = request.Services.Ocr
            ?? throw new NodeExecutionException(
                "当前运行环境未提供 OCR 服务（仅 Windows 桌面版内置系统 OCR）。");

        string language = request.Parameters.GetString("language", string.Empty, 32);
        string format = request.Parameters.GetString("format", "md", 16).ToLowerInvariant();
        string? explicitPath = request.Parameters.GetOptionalString("path", 4096);
        string? directory = request.Parameters.GetOptionalString("directory", 4096);
        string suffix = request.Parameters.GetString("suffix", "_ocr", 64);
        bool overwrite = request.Parameters.GetBool("overwrite", false);
        bool includeCoordinates = request.Parameters.GetBool("includeCoordinates", false);

        request.ReportProgress(0.05);
        OcrPageResult page = ocr.RecognizeAsync(
                input,
                string.IsNullOrWhiteSpace(language) ? null : language.Trim(),
                cancellationToken)
            .GetAwaiter()
            .GetResult();
        cancellationToken.ThrowIfCancellationRequested();

        string text = BuildText(page, includeCoordinates);
        if (text.Trim().Length == 0)
        {
            request.LogInfo("OCR 未识别到文字，仍写出空文档。");
        }

        string? sourcePath = request.State.TryGetValue(WorkflowStateKeys.SourcePath, out object? sourceObject) &&
                             sourceObject is string sourceText
            ? sourceText
            : null;
        string defaultDirectory = directory
            ?? request.Services.OutputDirectory
            ?? (sourcePath is null ? Environment.CurrentDirectory : Path.GetDirectoryName(sourcePath))
            ?? Environment.CurrentDirectory;

        string stem = sourcePath is null ? "document" : Path.GetFileNameWithoutExtension(sourcePath);
        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = "document";
        }

        string extension = format switch
        {
            "txt" => ".txt",
            "docx" => ".docx",
            _ => ".md"
        };
        string target = string.IsNullOrWhiteSpace(explicitPath)
            ? Path.Combine(defaultDirectory, stem + suffix + extension)
            : Path.IsPathRooted(explicitPath)
                ? explicitPath
                : Path.Combine(defaultDirectory, explicitPath);
        target = Path.GetFullPath(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target) ?? defaultDirectory);
        if (!overwrite)
        {
            target = MakeUniquePath(target);
        }

        bool docx = extension == ".docx";
        if (docx)
        {
            string[] paragraphs = page.Lines
                .Select(static line => line.Text)
                .Where(static line => line.Length > 0)
                .ToArray();
            DocxWriter.Write(target, "OCR 文字提取", paragraphs);
        }
        else
        {
            string content = extension == ".md"
                ? BuildMarkdown(page, text)
                : text;
            File.WriteAllText(target, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        if (!request.State.TryGetValue(WorkflowStateKeys.SavedFiles, out object? savedObject) ||
            savedObject is not List<string> savedList)
        {
            savedList = [];
            request.State[WorkflowStateKeys.SavedFiles] = savedList;
        }

        savedList.Add(target);
        request.ReportProgress(1);
        request.LogInfo($"OCR 文档已写出：{target}（{page.Lines.Count} 行）");

        // 直通图像，文档作为独立产物存在。
        return input;
    }

    private static string BuildText(OcrPageResult page, bool includeCoordinates)
    {
        var builder = new StringBuilder();
        foreach (OcrTextLine line in page.Lines)
        {
            if (line.Text.Length == 0)
            {
                continue;
            }

            if (includeCoordinates)
            {
                builder.Append($"[{line.X},{line.Y},{line.Width},{line.Height}] ");
            }

            builder.AppendLine(line.Text);
        }

        return builder.ToString().TrimEnd();
    }

    private static string BuildMarkdown(OcrPageResult page, string text)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# OCR 文字提取");
        builder.AppendLine();
        builder.AppendLine($"> 图片尺寸：{page.Width}×{page.Height} · 识别行数：{page.Lines.Count}");
        builder.AppendLine();
        builder.AppendLine(text);
        return builder.ToString();
    }

    private static string MakeUniquePath(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }

        string directory = Path.GetDirectoryName(path) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        for (int index = 1; index <= 9999; index++)
        {
            string candidate = Path.Combine(directory, $"{stem} ({index}){extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new NodeExecutionException($"无法生成不冲突的文档文件名：{path}");
    }
}
