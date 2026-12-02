using LumaCraft.Core.Grading;
using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// colorAdjust 节点：高光 / 阴影 / 自然饱和度 / 清晰度 / 暗角 / 颗粒。
///
/// 与调色页“细节”分区的参数一一对应；曝光、对比、白平衡、饱和度、色相由
/// colorWheels 节点负责，避免重复作用。strength 与输入混合（0 = 原图），
/// 用于把调色页的全局强度写入工作流。
/// </summary>
public sealed class ColorAdjustNode : IWorkflowNode
{
    public string Type => "colorAdjust";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.Float("highlights", "高光", -1, 1, 0),
        NodeParameterDefinition.Float("shadows", "阴影", -1, 1, 0),
        NodeParameterDefinition.Float("vibrance", "自然饱和度", -1, 1, 0),
        NodeParameterDefinition.Float("clarity", "清晰度", -1, 1, 0),
        NodeParameterDefinition.Float("vignette", "暗角", -1, 1, 0),
        NodeParameterDefinition.Float("grain", "颗粒", 0, 1, 0),
        NodeParameterDefinition.Float("strength", "强度", 0, 1, 1)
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
            ?? throw new NodeExecutionException("colorAdjust 节点需要上游图像输入。");

        var adjustments = new ColorAdjustments
        {
            Highlights = (float)request.Parameters.GetDouble("highlights", 0, -1, 1),
            Shadows = (float)request.Parameters.GetDouble("shadows", 0, -1, 1),
            Vibrance = (float)request.Parameters.GetDouble("vibrance", 0, -1, 1),
            Clarity = (float)request.Parameters.GetDouble("clarity", 0, -1, 1),
            Vignette = (float)request.Parameters.GetDouble("vignette", 0, -1, 1),
            Grain = (float)request.Parameters.GetDouble("grain", 0, 0, 1)
        };
        double strength = request.Parameters.GetDouble("strength", 1, 0, 1);

        if (adjustments.IsIdentity() || strength <= 0)
        {
            request.ReportProgress(1);
            request.LogInfo("全局调整均为中性，直通原图。");
            return input;
        }

        request.ReportProgress(0.05);
        byte[] rgba = SkiaImageCodec.ToRgbaBytes(input);
        ColorAdjustments.ApplyToRgbaBytes(
            rgba,
            input.Width,
            input.Height,
            adjustments,
            curves: null,
            strength: (float)strength,
            cancellationToken: cancellationToken);
        request.ReportProgress(0.9);

        SKBitmap result = SkiaImageCodec.FromRgbaBytes(rgba, input.Width, input.Height);
        request.ReportProgress(1);
        request.LogInfo(
            $"全局调整完成：高光 {adjustments.Highlights:F2}、阴影 {adjustments.Shadows:F2}、" +
            $"自然饱和 {adjustments.Vibrance:F2}、清晰度 {adjustments.Clarity:F2}、" +
            $"暗角 {adjustments.Vignette:F2}、颗粒 {adjustments.Grain:F2}，强度 {strength:F2}。");
        return result;
    }
}
