using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// localAdjust 节点：Power Window / 局部调色。
///
/// 支持径向、线性、亮度范围、颜色范围（天空/绿植/肤色/自定义色相）掩膜 + 羽化；
/// 可选 BiRefNet 主体掩膜（模型安装后；兼容旧 U²-Net 本地模型），
/// 缺失/失败时自动回退常规掩膜并记录日志。
/// 局部参数：曝光/对比/饱和度/色温/色调；输出尺寸不变。
/// </summary>
public sealed class LocalAdjustNode : IWorkflowNode
{
    public string Type => "localAdjust";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.Enum("maskType", "掩膜类型",
            ["radial", "linear", "lumaRange", "colorRange"], "radial"),
        NodeParameterDefinition.Enum("colorTarget", "颜色目标",
            ["sky", "greens", "skin", "custom"], "sky"),
        NodeParameterDefinition.Float("centerX", "中心 X", 0, 1, 0.5),
        NodeParameterDefinition.Float("centerY", "中心 Y", 0, 1, 0.5),
        NodeParameterDefinition.Float("radiusX", "半径 X", 0.01, 2, 0.35),
        NodeParameterDefinition.Float("radiusY", "半径 Y", 0.01, 2, 0.35),
        NodeParameterDefinition.Float("angle", "旋转角度", -180, 180, 0, unit: "°"),
        NodeParameterDefinition.Float("startX", "起点 X", 0, 1, 0.5),
        NodeParameterDefinition.Float("startY", "起点 Y", 0, 1, 0),
        NodeParameterDefinition.Float("endX", "终点 X", 0, 1, 0.5),
        NodeParameterDefinition.Float("endY", "终点 Y", 0, 1, 1),
        NodeParameterDefinition.Float("lumaMin", "亮度下限", 0, 1, 0.25),
        NodeParameterDefinition.Float("lumaMax", "亮度上限", 0, 1, 0.75),
        NodeParameterDefinition.Float("customHueCenter", "自定义色相中心", 0, 360, 200, unit: "°"),
        NodeParameterDefinition.Float("customHueRange", "自定义色相半宽", 1, 180, 30, unit: "°"),
        NodeParameterDefinition.Float("feather", "羽化", 0, 1, 0.2),
        NodeParameterDefinition.Bool("invert", "反转掩膜", false),
        NodeParameterDefinition.Float("exposure", "局部曝光", -5, 5, 0, unit: "EV"),
        NodeParameterDefinition.Float("contrast", "局部对比度", -1, 1, 0),
        NodeParameterDefinition.Float("saturation", "局部饱和度", -1, 1, 0),
        NodeParameterDefinition.Float("temperature", "局部色温", -1, 1, 0),
        NodeParameterDefinition.Float("tint", "局部色调", -1, 1, 0),
        NodeParameterDefinition.Bool("previewMask", "输出掩膜预览", false, advanced: true),
        NodeParameterDefinition.Bool("subjectMask", "使用主体掩膜（BiRefNet）", false, advanced: true),
        NodeParameterDefinition.String("subjectModel", "主体模型 id", "birefnet-lite-fp16", maxLength: 512, advanced: true)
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
            ?? throw new NodeExecutionException("localAdjust 节点需要上游图像输入。");

        LocalAdjustmentSettings settings = ReadSettings(request);
        bool previewMask = request.Parameters.GetBool("previewMask", false);
        bool subjectMask = request.Parameters.GetBool("subjectMask", false);
        string subjectModel = request.Parameters.GetString("subjectModel", "birefnet-lite-fp16", 512);
        int width = input.Width;
        int height = input.Height;

        if (!previewMask && settings.IsIdentity())
        {
            request.ReportProgress(1);
            request.LogInfo("局部参数均为 0，直通原图。");
            return input;
        }

        request.ReportProgress(0.05);
        byte[] rgba = SkiaImageCodec.ToRgbaBytes(input);
        float[]? subject = null;

        if (subjectMask)
        {
            if (ModelNodeSupport.TryResolveModelPath(request, subjectModel, out string modelPath, out string error))
            {
                try
                {
                    SubjectMaskResult maskResult = SubjectMaskGenerator.Generate(
                        input, modelPath, subjectModel, cancellationToken);
                    subject = maskResult.Mask;
                    if (settings.Invert)
                    {
                        for (int i = 0; i < subject.Length; i++)
                        {
                            subject[i] = 1f - subject[i];
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (SubjectMaskException ex)
                {
                    request.LogInfo($"主体掩膜失败，回退常规掩膜：{ex.Message}");
                }
            }
            else
            {
                request.LogInfo($"主体掩膜不可用，回退常规掩膜：{error}");
            }
        }

        request.ReportProgress(0.35);

        if (previewMask)
        {
            byte[] preview = subject is not null
                ? LocalAdjustment.MaskToPreview(subject)
                : LocalAdjustment.GenerateMaskPreviewRgba(rgba, width, height, settings, cancellationToken);
            SKBitmap maskBitmap = SkiaImageCodec.FromRgbaBytes(preview, width, height);
            request.ReportProgress(1);
            request.LogInfo("已输出局部掩膜预览。");
            return maskBitmap;
        }

        LocalAdjustmentSettings applySettings = subject is null ? settings : settings with { Invert = false };
        LocalAdjustment.ApplyToRgbaBytes(rgba, width, height, applySettings, subject, cancellationToken);
        request.ReportProgress(0.95);

        SKBitmap result = SkiaImageCodec.FromRgbaBytes(rgba, width, height);
        request.ReportProgress(1);
        request.LogInfo(
            $"局部调色完成：{settings.MaskType}，羽化 {settings.Feather:F2}" +
            (subject is null ? string.Empty : "（主体掩膜）"));
        return result;
    }

    private static LocalAdjustmentSettings ReadSettings(NodeExecutionRequest request)
    {
        MaskType maskType = ParseMaskType(request.Parameters.GetString("maskType", "radial", 32));
        ColorRangeTarget colorTarget = ParseColorTarget(
            request.Parameters.GetString("colorTarget", "sky", 32));

        return new LocalAdjustmentSettings
        {
            MaskType = maskType,
            ColorTarget = colorTarget,
            CenterX = (float)request.Parameters.GetDouble("centerX", 0.5, 0, 1),
            CenterY = (float)request.Parameters.GetDouble("centerY", 0.5, 0, 1),
            RadiusX = (float)request.Parameters.GetDouble("radiusX", 0.35, 0.01, 2),
            RadiusY = (float)request.Parameters.GetDouble("radiusY", 0.35, 0.01, 2),
            AngleDegrees = (float)request.Parameters.GetDouble("angle", 0, -180, 180),
            StartX = (float)request.Parameters.GetDouble("startX", 0.5, 0, 1),
            StartY = (float)request.Parameters.GetDouble("startY", 0, 0, 1),
            EndX = (float)request.Parameters.GetDouble("endX", 0.5, 0, 1),
            EndY = (float)request.Parameters.GetDouble("endY", 1, 0, 1),
            LumaMin = (float)request.Parameters.GetDouble("lumaMin", 0.25, 0, 1),
            LumaMax = (float)request.Parameters.GetDouble("lumaMax", 0.75, 0, 1),
            CustomHueCenter = (float)request.Parameters.GetDouble("customHueCenter", 200, 0, 360),
            CustomHueRange = (float)request.Parameters.GetDouble("customHueRange", 30, 1, 180),
            Feather = (float)request.Parameters.GetDouble("feather", 0.2, 0, 1),
            Invert = request.Parameters.GetBool("invert", false),
            Exposure = (float)request.Parameters.GetDouble("exposure", 0, -5, 5),
            Contrast = (float)request.Parameters.GetDouble("contrast", 0, -1, 1),
            Saturation = (float)request.Parameters.GetDouble("saturation", 0, -1, 1),
            Temperature = (float)request.Parameters.GetDouble("temperature", 0, -1, 1),
            Tint = (float)request.Parameters.GetDouble("tint", 0, -1, 1)
        };
    }

    private static MaskType ParseMaskType(string text)
    {
        return text.Trim().ToLowerInvariant() switch
        {
            "radial" => MaskType.Radial,
            "linear" => MaskType.Linear,
            "lumarange" => MaskType.LumaRange,
            "colorrange" => MaskType.ColorRange,
            _ => throw new NodeExecutionException(
                $"未知掩膜类型“{text}”，可选 radial / linear / lumaRange / colorRange。")
        };
    }

    private static ColorRangeTarget ParseColorTarget(string text)
    {
        return text.Trim().ToLowerInvariant() switch
        {
            "sky" => ColorRangeTarget.Sky,
            "greens" => ColorRangeTarget.Greens,
            "skin" => ColorRangeTarget.Skin,
            "custom" => ColorRangeTarget.Custom,
            _ => throw new NodeExecutionException(
                $"未知颜色目标“{text}”，可选 sky / greens / skin / custom。")
        };
    }
}
