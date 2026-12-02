using LumaCraft.Core.AutoGrade;
using LumaCraft.Core.Grading;
using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// autoGrade 节点：启发式自动调色（3 选 1 或指定风格）。
///
/// 参数：
/// - style：auto（默认，取最高分建议）或 StyleLibrary 中的风格 id；
/// - useMetadata：是否读取源图 EXIF/LC_META 作为先验（默认 true）；
/// - maxDimension：分析降采样长边（默认 512，越大越慢）；
/// - applyLut：是否应用风格的 LUT（默认 true）。
///
/// 输出尺寸与输入一致；失败（未知风格/解码失败）抛节点异常，由引擎统一包装。
/// 边界：启发式建议不是大模型；UI 文案应标注“端侧智能分析”。
/// </summary>
public sealed class AutoGradeNode : IWorkflowNode
{
    public string Type => "autoGrade";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.String(
            "style", "风格", "auto", maxLength: 128,
            description: "auto 或风格 id（如 natural / portrait / cinema）"),
        NodeParameterDefinition.Bool(
            "useMetadata", "使用拍摄元数据", true,
            description: "读取 EXIF/LC_META 的 ISO、快门、白平衡、曝光补偿作为先验"),
        NodeParameterDefinition.Int(
            "maxDimension", "分析降采样长边", 64, 2048, 512, step: 32, unit: "px",
            advanced: true,
            description: "分析用降采样图长边；越大越准确但越慢"),
        NodeParameterDefinition.Bool(
            "applyLut", "应用风格 LUT", true, advanced: true,
            description: "关闭后只应用调色参数与曲线")
    ]);

    public Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => ExecuteCore(request, cancellationToken), cancellationToken);
    }

    private static SKBitmap ExecuteCore(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        Schema.Validate(request.Parameters.RawValues);

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("autoGrade 节点需要上游图像输入。");

        string styleId = request.Parameters.GetString("style", "auto", 128);
        bool useMetadata = request.Parameters.GetBool("useMetadata", true);
        int maxDimension = request.Parameters.GetInt("maxDimension", 512, 64, 2048);
        bool applyLut = request.Parameters.GetBool("applyLut", true);

        ImageMetadataResult? metadata = null;
        if (useMetadata &&
            request.State.TryGetValue(WorkflowStateKeys.SourcePath, out object? sourceObject) &&
            sourceObject is string sourcePath)
        {
            try
            {
                metadata = new MetadataReader().Read(sourcePath, cancellationToken);
                if (metadata.Warning is not null)
                {
                    request.LogInfo($"元数据读取降级：{metadata.Warning}");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // 元数据只是先验，读取失败不影响自动调色主流程
                request.LogInfo($"元数据读取失败，已忽略：{ex.Message}");
            }
        }

        request.ReportProgress(0.05);
        var analyzer = new Analyzer();
        AnalysisResult analysis;
        try
        {
            analysis = analyzer.Analyze(input, metadata, StyleLibrary.Default, maxDimension, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ImageCodecException ex)
        {
            throw new NodeExecutionException($"自动调色分析失败：{ex.Message}", ex);
        }

        request.ReportProgress(0.35);

        StylePreset style;
        if (string.IsNullOrWhiteSpace(styleId) ||
            string.Equals(styleId, "auto", StringComparison.OrdinalIgnoreCase))
        {
            string? bestId = analysis.Best?.StyleId;
            StylePreset? best = bestId is null ? null : StyleLibrary.Default.Find(bestId);
            style = best ?? throw new NodeExecutionException("自动调色没有可用风格建议。");
        }
        else
        {
            style = StyleLibrary.Default.Find(styleId)
                ?? throw new NodeExecutionException(
                    $"未知风格“{styleId}”。可用风格：{string.Join('、', StyleLibrary.Default.Styles.Select(static s => s.Id))}");
        }

        GradeRecipe recipe = analyzer.BuildRecipe(style, analysis.Statistics, analysis.Priors);
        int width = input.Width;
        int height = input.Height;

        byte[] rgba;
        try
        {
            rgba = SkiaImageCodec.ToRgbaBytes(input);
        }
        catch (ImageCodecException ex)
        {
            throw new NodeExecutionException(ex.Message, ex);
        }

        ColorAdjustments.ApplyToRgbaBytes(
            rgba, width, height, recipe.Adjustments, recipe.Curves, recipe.Strength, cancellationToken);
        request.ReportProgress(0.7);

        if (applyLut && recipe.Lut is not null)
        {
            recipe.Lut.ApplyToRgbaBytes(rgba, width, height, recipe.Strength, cancellationToken);
        }

        request.ReportProgress(0.95);
        SKBitmap result = SkiaImageCodec.FromRgbaBytes(rgba, width, height);
        request.ReportProgress(1);

        string reasons = string.Empty;
        if (analysis.Best is StyleSuggestion bestSuggestion &&
            bestSuggestion.Reasons.Count > 0 &&
            string.Equals(bestSuggestion.StyleId, style.Id, StringComparison.OrdinalIgnoreCase))
        {
            reasons = $"；理由：{string.Join('；', bestSuggestion.Reasons)}";
        }
        request.LogInfo(
            $"自动调色：风格“{style.Name}”（{style.Id}），强度 {recipe.Strength:F2}{reasons}");
        return result;
    }
}
