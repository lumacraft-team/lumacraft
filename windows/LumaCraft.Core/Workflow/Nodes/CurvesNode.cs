using LumaCraft.Core.Grading;
using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// curves 节点：对 RGB 与亮度应用单调曲线。
///
/// 参数：luma / red / green / blue，格式 "x,y;x,y"（0..1 归一化，x 严格递增），
/// 空字符串表示恒等曲线。曲线先逐通道应用，再按亮度调整整体明暗（见 <see cref="CurveSet"/>）。
/// 节点级 strength 由引擎统一与输入混合；本节点内部按 strength 1 应用，不重复混合。
/// </summary>
public sealed class CurvesNode : IWorkflowNode
{
    public string Type => "curves";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.String(
            "luma", "亮度曲线", string.Empty, maxLength: 4096,
            description: "格式 x,y;x,y；0..1 归一化，x 严格递增；留空表示恒等"),
        NodeParameterDefinition.String(
            "red", "红色曲线", string.Empty, maxLength: 4096,
            description: "格式 x,y;x,y；留空表示恒等"),
        NodeParameterDefinition.String(
            "green", "绿色曲线", string.Empty, maxLength: 4096,
            description: "格式 x,y;x,y；留空表示恒等"),
        NodeParameterDefinition.String(
            "blue", "蓝色曲线", string.Empty, maxLength: 4096,
            description: "格式 x,y;x,y；留空表示恒等")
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
            ?? throw new NodeExecutionException("curves 节点需要上游图像输入。");

        Curve? luma = ParseCurve("luma", request.Parameters.GetString("luma", string.Empty, 4096));
        Curve? red = ParseCurve("red", request.Parameters.GetString("red", string.Empty, 4096));
        Curve? green = ParseCurve("green", request.Parameters.GetString("green", string.Empty, 4096));
        Curve? blue = ParseCurve("blue", request.Parameters.GetString("blue", string.Empty, 4096));

        var curves = new CurveSet { Luma = luma, Red = red, Green = green, Blue = blue };
        if (curves.IsIdentity())
        {
            request.ReportProgress(1);
            request.LogInfo("曲线均为恒等，直通原图。");
            return input;
        }

        request.ReportProgress(0.1);
        byte[] rgba = SkiaImageCodec.ToRgbaBytes(input);
        int width = input.Width;
        int height = input.Height;

        // 中性 ColorAdjustments 只作为曲线容器；节点强度由引擎统一混合。
        ColorAdjustments.ApplyToRgbaBytes(
            rgba, width, height, ColorAdjustments.Neutral, curves, 1f, cancellationToken);
        request.ReportProgress(0.9);

        SKBitmap result = SkiaImageCodec.FromRgbaBytes(rgba, width, height);
        request.ReportProgress(1);
        request.LogInfo("曲线调色完成（逐通道 + 亮度，单调插值）。");
        return result;
    }

    private static Curve? ParseCurve(string parameterName, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (!CurveText.TryParse(text, out Curve curve, out string? error))
        {
            throw new NodeParameterException(
                $"curves 参数“{parameterName}”曲线格式错误：{error ?? "无法解析曲线文本"}");
        }

        return curve;
    }
}
