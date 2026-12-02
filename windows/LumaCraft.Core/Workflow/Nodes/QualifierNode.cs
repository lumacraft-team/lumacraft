using LumaCraft.Core.Grading;
using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// qualifier 节点：HSL 限定器（色相/饱和度/亮度范围 + 羽化）遮罩局部调色。
///
/// 可输出灰度掩膜预览（previewMask=true），或按掩膜叠加曝光/对比/饱和/色温/色调。
/// 近似实现：HSV/Rec.709 亮度，非感知均匀色彩空间，不承诺与 DaVinci 逐像素一致。
/// </summary>
public sealed class QualifierNode : IWorkflowNode
{
    public string Type => "qualifier";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.Float("hueCenter", "色相中心", 0, 360, 0, unit: "°"),
        NodeParameterDefinition.Float("hueRange", "色相半宽", 0, 180, 30, unit: "°"),
        NodeParameterDefinition.Float("hueFeather", "色相羽化", 0, 90, 10, unit: "°"),
        NodeParameterDefinition.Float("saturationMin", "饱和度下限", 0, 1, 0),
        NodeParameterDefinition.Float("saturationMax", "饱和度上限", 0, 1, 1),
        NodeParameterDefinition.Float("saturationFeather", "饱和度羽化", 0, 1, 0.05),
        NodeParameterDefinition.Float("lumaMin", "亮度下限", 0, 1, 0),
        NodeParameterDefinition.Float("lumaMax", "亮度上限", 0, 1, 1),
        NodeParameterDefinition.Float("lumaFeather", "亮度羽化", 0, 1, 0.05),
        NodeParameterDefinition.Bool("invert", "反转掩膜", false),
        NodeParameterDefinition.Bool("previewMask", "输出掩膜预览", false, advanced: true),
        NodeParameterDefinition.Float("exposure", "局部曝光", -5, 5, 0, unit: "EV", group: "局部调色"),
        NodeParameterDefinition.Float("contrast", "局部对比度", -1, 1, 0, group: "局部调色"),
        NodeParameterDefinition.Float("saturation", "局部饱和度", -1, 1, 0, group: "局部调色"),
        NodeParameterDefinition.Float("temperature", "局部色温", -1, 1, 0, group: "局部调色"),
        NodeParameterDefinition.Float("tint", "局部色调", -1, 1, 0, group: "局部调色")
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
            ?? throw new NodeExecutionException("qualifier 节点需要上游图像输入。");

        var qualifier = new Qualifier
        {
            HueCenter = (float)request.Parameters.GetDouble("hueCenter", 0, 0, 360),
            HueRange = (float)request.Parameters.GetDouble("hueRange", 30, 0, 180),
            HueFeather = (float)request.Parameters.GetDouble("hueFeather", 10, 0, 90),
            SaturationMin = (float)request.Parameters.GetDouble("saturationMin", 0, 0, 1),
            SaturationMax = (float)request.Parameters.GetDouble("saturationMax", 1, 0, 1),
            SaturationFeather = (float)request.Parameters.GetDouble("saturationFeather", 0.05, 0, 1),
            LumaMin = (float)request.Parameters.GetDouble("lumaMin", 0, 0, 1),
            LumaMax = (float)request.Parameters.GetDouble("lumaMax", 1, 0, 1),
            LumaFeather = (float)request.Parameters.GetDouble("lumaFeather", 0.05, 0, 1),
            Invert = request.Parameters.GetBool("invert", false)
        };
        bool previewMask = request.Parameters.GetBool("previewMask", false);

        int width = input.Width;
        int height = input.Height;
        request.ReportProgress(0.1);
        byte[] rgba = SkiaImageCodec.ToRgbaBytes(input);
        float[] mask = qualifier.BuildMask(rgba, width, height, cancellationToken);
        request.ReportProgress(0.7);

        if (previewMask)
        {
            byte[] preview = LocalAdjustment.MaskToPreview(mask);
            SKBitmap maskBitmap = SkiaImageCodec.FromRgbaBytes(preview, width, height);
            request.ReportProgress(1);
            request.LogInfo("已输出限定器掩膜预览。");
            return maskBitmap;
        }

        var corrections = new LocalAdjustmentSettings
        {
            Feather = 0,
            Strength = 1,
            Invert = false,
            Exposure = (float)request.Parameters.GetDouble("exposure", 0, -5, 5),
            Contrast = (float)request.Parameters.GetDouble("contrast", 0, -1, 1),
            Saturation = (float)request.Parameters.GetDouble("saturation", 0, -1, 1),
            Temperature = (float)request.Parameters.GetDouble("temperature", 0, -1, 1),
            Tint = (float)request.Parameters.GetDouble("tint", 0, -1, 1)
        };

        if (corrections.IsIdentity())
        {
            request.ReportProgress(1);
            request.LogInfo("限定器局部参数均为 0，直通原图（可用 previewMask=true 查看掩膜）。");
            return input;
        }

        LocalAdjustment.ApplyToRgbaBytes(rgba, width, height, corrections, mask, cancellationToken);
        request.ReportProgress(0.95);
        SKBitmap result = SkiaImageCodec.FromRgbaBytes(rgba, width, height);
        request.ReportProgress(1);
        request.LogInfo("限定器局部调色完成。");
        return result;
    }
}
