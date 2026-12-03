using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// modelAi 节点：AI 模型前的 1K 预处理。
///
/// 规则：
/// - 图像最长边大于用户设置（默认 1024）时，等比缩放到该最长边；
/// - 最长边小于等于阈值时直接跳过，不改变像素；
/// - lossless=true（默认）时把下游 save 强制为 PNG，避免缩放后再被 JPEG 有损压缩。
///
/// 参数：maxEdge（最长边，默认 1024）、lossless（默认 true）。
/// </summary>
public sealed class ModelAiNode : IWorkflowNode
{
    public const int DefaultMaxEdge = 1024;

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.Int(
            "maxEdge", "最长边（1K=1024）", 256, 16384, DefaultMaxEdge, unit: "px"),
        NodeParameterDefinition.Bool("lossless", "无损压缩（输出 PNG）", true)
    ]);

    public string Type => "modelAi";

    public Task<SKBitmap> ExecuteAsync(
        NodeExecutionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => ExecuteCore(request, cancellationToken), cancellationToken);
    }

    private static SKBitmap ExecuteCore(
        NodeExecutionRequest request,
        CancellationToken cancellationToken)
    {
        request.Parameters.EnsureNoUnknown("maxEdge", "lossless");

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("modelAi 节点需要上游图像输入。");

        int maxEdge = request.Parameters.GetInt(
            "maxEdge", DefaultMaxEdge, 256, SkiaImageCodec.MaxDimension);
        bool lossless = request.Parameters.GetBool("lossless", true);

        int longest = Math.Max(input.Width, input.Height);
        if (longest <= maxEdge)
        {
            request.ReportProgress(1);
            request.LogInfo($"模型 AI：{input.Width}×{input.Height} 未超过 {maxEdge}px，跳过缩放。");
            return input;
        }

        double scale = (double)maxEdge / longest;
        int targetWidth = Math.Max(1, (int)Math.Round(input.Width * scale, MidpointRounding.AwayFromZero));
        int targetHeight = Math.Max(1, (int)Math.Round(input.Height * scale, MidpointRounding.AwayFromZero));
        long pixels = (long)targetWidth * targetHeight;
        if (pixels > SkiaImageCodec.DefaultMaxPixels)
        {
            throw new NodeExecutionException(
                $"模型 AI 目标尺寸过大（{targetWidth}×{targetHeight}）。");
        }

        request.ReportProgress(0.1);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            SKBitmap resized = SkiaImageCodec.Resize(
                input, targetWidth, targetHeight, SkiaImageCodec.DefaultMaxPixels, cancellationToken);

            if (lossless)
            {
                // 缩放本身是重采样；这里保证后续保存不再叠加 JPEG 有损压缩。
                request.State[WorkflowStateKeys.PreferredImageFormat] = "png";
                request.State[WorkflowStateKeys.PreferredImageQuality] = 100;
                request.State[WorkflowStateKeys.ForceLosslessOutput] = true;
            }

            request.ReportProgress(1);
            request.LogInfo(
                $"模型 AI：{input.Width}×{input.Height} → {targetWidth}×{targetHeight}" +
                (lossless ? "（无损 PNG）" : string.Empty));
            return resized;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ImageCodecException ex)
        {
            throw new NodeExecutionException(ex.Message, ex);
        }
    }
}
