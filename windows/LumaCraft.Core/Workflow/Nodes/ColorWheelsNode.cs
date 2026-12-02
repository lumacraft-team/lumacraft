using LumaCraft.Core.Grading;
using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// colorWheels 节点：四向色轮（Lift/Gamma/Gain/Offset，RGB+Master）+ 主调色。
///
/// 近似 ASC CDL：out = clamp(in * slope + offset, 0, 1) ^ power。
/// 参数均为 -1..1（曝光 -5..5 EV，色相 -180..180°），0 为中性。
/// 节点级 strength 由引擎统一与输入混合；本节点内部不重复混合。
/// </summary>
public sealed class ColorWheelsNode : IWorkflowNode
{
    public string Type => "colorWheels";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.Float("liftR", "Lift R", -1, 1, 0),
        NodeParameterDefinition.Float("liftG", "Lift G", -1, 1, 0),
        NodeParameterDefinition.Float("liftB", "Lift B", -1, 1, 0),
        NodeParameterDefinition.Float("liftMaster", "Lift Master", -1, 1, 0),
        NodeParameterDefinition.Float("gammaR", "Gamma R", -1, 1, 0),
        NodeParameterDefinition.Float("gammaG", "Gamma G", -1, 1, 0),
        NodeParameterDefinition.Float("gammaB", "Gamma B", -1, 1, 0),
        NodeParameterDefinition.Float("gammaMaster", "Gamma Master", -1, 1, 0),
        NodeParameterDefinition.Float("gainR", "Gain R", -1, 1, 0),
        NodeParameterDefinition.Float("gainG", "Gain G", -1, 1, 0),
        NodeParameterDefinition.Float("gainB", "Gain B", -1, 1, 0),
        NodeParameterDefinition.Float("gainMaster", "Gain Master", -1, 1, 0),
        NodeParameterDefinition.Float("offsetR", "Offset R", -1, 1, 0),
        NodeParameterDefinition.Float("offsetG", "Offset G", -1, 1, 0),
        NodeParameterDefinition.Float("offsetB", "Offset B", -1, 1, 0),
        NodeParameterDefinition.Float("offsetMaster", "Offset Master", -1, 1, 0),
        NodeParameterDefinition.Float("temperature", "色温", -1, 1, 0, group: "主调色"),
        NodeParameterDefinition.Float("tint", "色调", -1, 1, 0, group: "主调色"),
        NodeParameterDefinition.Float("exposure", "曝光", -5, 5, 0, unit: "EV", group: "主调色"),
        NodeParameterDefinition.Float("contrast", "对比度", -1, 1, 0, group: "主调色"),
        NodeParameterDefinition.Float("pivot", "对比轴心", 0.05, 0.95, 0.5, group: "主调色"),
        NodeParameterDefinition.Float("saturation", "饱和度", -1, 1, 0, group: "主调色"),
        NodeParameterDefinition.Float("hue", "色相旋转", -180, 180, 0, unit: "°", group: "主调色")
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
            ?? throw new NodeExecutionException("colorWheels 节点需要上游图像输入。");

        var wheels = new ColorWheels
        {
            Lift = Wheel(request, "lift"),
            Gamma = Wheel(request, "gamma"),
            Gain = Wheel(request, "gain"),
            Offset = Wheel(request, "offset")
        };
        var primaries = new Primaries
        {
            Temperature = (float)request.Parameters.GetDouble("temperature", 0, -1, 1),
            Tint = (float)request.Parameters.GetDouble("tint", 0, -1, 1),
            Exposure = (float)request.Parameters.GetDouble("exposure", 0, -5, 5),
            Contrast = (float)request.Parameters.GetDouble("contrast", 0, -1, 1),
            Pivot = (float)request.Parameters.GetDouble("pivot", 0.5, 0.05, 0.95),
            Saturation = (float)request.Parameters.GetDouble("saturation", 0, -1, 1),
            HueDegrees = (float)request.Parameters.GetDouble("hue", 0, -180, 180)
        };

        if (wheels.IsIdentity() && primaries.IsIdentity())
        {
            request.ReportProgress(1);
            request.LogInfo("色轮与主调色均为中性，直通原图。");
            return input;
        }

        request.ReportProgress(0.1);
        byte[] rgba = SkiaImageCodec.ToRgbaBytes(input);
        int width = input.Width;
        int height = input.Height;

        ColorWheels.ApplyToRgbaBytes(rgba, width, height, wheels, 1f, cancellationToken);
        request.ReportProgress(0.7);
        Primaries.ApplyToRgbaBytes(rgba, width, height, primaries, 1f, cancellationToken);
        request.ReportProgress(0.95);

        SKBitmap result = SkiaImageCodec.FromRgbaBytes(rgba, width, height);
        request.ReportProgress(1);
        request.LogInfo("色轮/主调色完成（近似 ASC CDL，非 DaVinci 克隆）。");
        return result;
    }

    private static ColorWheelValue Wheel(NodeExecutionRequest request, string prefix)
    {
        return new ColorWheelValue(
            (float)request.Parameters.GetDouble(prefix + "R", 0, -1, 1),
            (float)request.Parameters.GetDouble(prefix + "G", 0, -1, 1),
            (float)request.Parameters.GetDouble(prefix + "B", 0, -1, 1),
            (float)request.Parameters.GetDouble(prefix + "Master", 0, -1, 1));
    }
}
