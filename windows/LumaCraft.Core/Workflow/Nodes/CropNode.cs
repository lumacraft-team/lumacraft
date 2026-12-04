using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// crop 节点：按比例裁切图像，图片与视频帧通用。
/// 参数：x/y（左上角，0..1）、width/height（宽高占比，0..1）。
/// </summary>
public sealed class CropNode : IWorkflowNode
{
    public string Type => "crop";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.Float("x", "左 (0–1)", 0, 1, 0),
        NodeParameterDefinition.Float("y", "上 (0–1)", 0, 1, 0),
        NodeParameterDefinition.Float("width", "宽 (0–1)", 0.01, 1, 1),
        NodeParameterDefinition.Float("height", "高 (0–1)", 0.01, 1, 1)
    ]);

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
        request.Parameters.EnsureNoUnknown("x", "y", "width", "height");

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("crop 节点需要上游图像输入。");

        double x = request.Parameters.GetDouble("x", 0, 0, 1);
        double y = request.Parameters.GetDouble("y", 0, 0, 1);
        double width = request.Parameters.GetDouble("width", 1, 0.01, 1);
        double height = request.Parameters.GetDouble("height", 1, 0.01, 1);

        int left = Math.Clamp((int)Math.Round(input.Width * x), 0, input.Width - 1);
        int top = Math.Clamp((int)Math.Round(input.Height * y), 0, input.Height - 1);
        int cropWidth = Math.Clamp(
            (int)Math.Round(input.Width * width), 1, input.Width - left);
        int cropHeight = Math.Clamp(
            (int)Math.Round(input.Height * height), 1, input.Height - top);

        if (left == 0 && top == 0 && cropWidth == input.Width && cropHeight == input.Height)
        {
            request.ReportProgress(1);
            request.LogInfo($"裁切：保持 {input.Width}×{input.Height}");
            return input;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var info = new SKImageInfo(cropWidth, cropHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        var result = new SKBitmap(info);
        try
        {
            using var canvas = new SKCanvas(result);
            canvas.DrawBitmap(
                input,
                new SKRect(left, top, left + cropWidth, top + cropHeight),
                new SKRect(0, 0, cropWidth, cropHeight),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
            request.ReportProgress(1);
            request.LogInfo(
                $"裁切：{input.Width}×{input.Height} → {cropWidth}×{cropHeight}" +
                $"（x={left}, y={top}）");
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }
}
