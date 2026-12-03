using LumaCraft.Core.Grading;
using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// hslCurves 节点：DaVinci 风格颜色曲线。
///
/// 参数：hueVsHue / hueVsSat / hueVsLum / lumVsSat / satVsLum，
/// 格式 "x,y;x,y"（0..1）；Hue vs Hue 中性为对角线，其余中性为 y=0.5。
/// 节点级 strength 由引擎统一混合；本节点内部按 strength 1 应用。
/// </summary>
public sealed class HslCurvesNode : IWorkflowNode
{
    public string Type => "hslCurves";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.String(
            "hueVsHue", "色相 → 色相", HslCurves.HueNeutralText, maxLength: 4096,
            description: "按输入色相换色；中性曲线 y=x"),
        NodeParameterDefinition.String(
            "hueVsSat", "色相 → 饱和度", HslCurves.FactorNeutralText, maxLength: 4096,
            description: "按输入色相调饱和度；中性曲线 y=0.5"),
        NodeParameterDefinition.String(
            "hueVsLum", "色相 → 亮度", HslCurves.FactorNeutralText, maxLength: 4096,
            description: "按输入色相调亮度；中性曲线 y=0.5"),
        NodeParameterDefinition.String(
            "lumVsSat", "亮度 → 饱和度", HslCurves.FactorNeutralText, maxLength: 4096,
            description: "按输入亮度调饱和度；中性曲线 y=0.5"),
        NodeParameterDefinition.String(
            "satVsLum", "饱和度 → 亮度", HslCurves.FactorNeutralText, maxLength: 4096,
            description: "按输入饱和度调亮度；中性曲线 y=0.5")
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
            ?? throw new NodeExecutionException("hslCurves 节点需要上游图像输入。");

        var curves = new HslCurves
        {
            HueVsHue = request.Parameters.GetString("hueVsHue", HslCurves.HueNeutralText, 4096),
            HueVsSat = request.Parameters.GetString("hueVsSat", HslCurves.FactorNeutralText, 4096),
            HueVsLum = request.Parameters.GetString("hueVsLum", HslCurves.FactorNeutralText, 4096),
            LumVsSat = request.Parameters.GetString("lumVsSat", HslCurves.FactorNeutralText, 4096),
            SatVsLum = request.Parameters.GetString("satVsLum", HslCurves.FactorNeutralText, 4096)
        };

        if (curves.IsIdentity())
        {
            request.ReportProgress(1);
            request.LogInfo("HSL 颜色曲线均为中性，直通原图。");
            return input;
        }

        request.ReportProgress(0.1);
        byte[] rgba = SkiaImageCodec.ToRgbaBytes(input);
        int width = input.Width;
        int height = input.Height;
        curves.ApplyToRgbaBytes(rgba, width, height, 1f, cancellationToken);
        request.ReportProgress(0.9);

        SKBitmap result = SkiaImageCodec.FromRgbaBytes(rgba, width, height);
        request.ReportProgress(1);
        request.LogInfo("HSL 颜色曲线完成（色相 / 饱和度 / 亮度互调）。");
        return result;
    }
}
