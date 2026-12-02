using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// resize 节点：缩放图像。
/// 参数（二选一）：
/// - width / height：可只给一个，另一个按比例计算；
/// - scale：等比缩放倍数（0.01..16）。
/// 可选 maxPixels 限制输出像素。
/// </summary>
public sealed class ResizeNode : IWorkflowNode
{
    public string Type => "resize";

    public Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => ExecuteCore(request, cancellationToken), cancellationToken);
    }

    private static SKBitmap ExecuteCore(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        request.Parameters.EnsureNoUnknown("width", "height", "scale", "maxPixels");

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("resize 节点需要上游图像输入，请检查链路是否从 load 开始。");

        int? width = request.Parameters.GetOptionalInt("width", 1, SkiaImageCodec.MaxDimension);
        int? height = request.Parameters.GetOptionalInt("height", 1, SkiaImageCodec.MaxDimension);
        bool hasScale = request.Parameters.Contains("scale");
        double scale = hasScale ? request.Parameters.GetDouble("scale", 1, 0.01, 16) : 1;
        int maxPixels = request.Parameters.GetInt(
            "maxPixels", SkiaImageCodec.DefaultMaxPixels, 1_000_000, 100_000_000);

        if (hasScale && (width is not null || height is not null))
        {
            throw new NodeExecutionException("resize 参数冲突：scale 不能与 width/height 同时使用。");
        }

        if (!hasScale && width is null && height is null)
        {
            throw new NodeExecutionException("resize 需要 width、height 或 scale 参数。");
        }

        int targetWidth;
        int targetHeight;

        if (width is not null && height is not null)
        {
            targetWidth = width.Value;
            targetHeight = height.Value;
        }
        else if (width is not null)
        {
            targetWidth = width.Value;
            targetHeight = ComputeDimension((double)input.Height * targetWidth / input.Width, "高度");
        }
        else if (height is not null)
        {
            targetHeight = height.Value;
            targetWidth = ComputeDimension((double)input.Width * targetHeight / input.Height, "宽度");
        }
        else
        {
            targetWidth = ComputeDimension(input.Width * scale, "宽度");
            targetHeight = ComputeDimension(input.Height * scale, "高度");
        }

        if (targetWidth > SkiaImageCodec.MaxDimension || targetHeight > SkiaImageCodec.MaxDimension)
        {
            throw new NodeExecutionException(
                $"目标尺寸过大（{targetWidth}×{targetHeight}，单边上限 {SkiaImageCodec.MaxDimension}）。");
        }

        long pixels = (long)targetWidth * targetHeight;
        if (pixels > maxPixels)
        {
            throw new NodeExecutionException(
                $"目标像素过多（{targetWidth}×{targetHeight} = {pixels:N0}，上限 {maxPixels:N0}）。");
        }

        request.ReportProgress(0.1);

        try
        {
            SKBitmap resized = SkiaImageCodec.Resize(input, targetWidth, targetHeight, maxPixels, cancellationToken);
            request.ReportProgress(1);
            request.LogInfo($"缩放：{input.Width}×{input.Height} → {targetWidth}×{targetHeight}");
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

    private static int ComputeDimension(double value, string dimensionName)
    {
        if (!double.IsFinite(value) || value < 1 || value > SkiaImageCodec.MaxDimension)
        {
            throw new NodeExecutionException(
                $"{dimensionName}计算结果超出范围（{value:F0}，上限 {SkiaImageCodec.MaxDimension}）。");
        }

        return (int)Math.Round(value, MidpointRounding.AwayFromZero);
    }
}
