using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// segmentSubject 节点：BiRefNet-lite 主体分割（兼容旧 U²-Net 本地模型）。
///
/// 参数：
/// - model（默认 birefnet-lite-fp16）：模型 id 或 .onnx 路径；
/// - mode：mask（输出灰度掩膜）或 cutout（保留主体、背景透明，默认）；
/// - invert：反转主体/背景。
///
/// BiRefNet-lite：固定 1024×1024 输入、RGB 0..1 + ImageNet 均值/方差归一化，
/// 输出单通道 logits，生成器内部做 sigmoid 后双线性缩放回原图。
/// 旧 U²-Net 模型按输入名/尺寸识别，仍使用 320 或模型固定尺寸 + min-max 兜底。
/// 模型未安装或推理失败时回退原图并记录日志，不中断工作流。
/// 已知限制：模型可选下载；BiRefNet 1024 输入在 CPU 上较慢且内存峰值较高。
/// </summary>
public sealed class SegmentSubjectNode : IWorkflowNode
{
    public string Type => "segmentSubject";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.String("model", "模型 id", "birefnet-lite-fp16", maxLength: 512),
        NodeParameterDefinition.Enum("mode", "输出模式", ["cutout", "mask"], "cutout"),
        NodeParameterDefinition.Bool("invert", "反转主体", false)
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
            ?? throw new NodeExecutionException("segmentSubject 节点需要上游图像输入。");

        string modelId = request.Parameters.GetString("model", "birefnet-lite-fp16", 512);
        string mode = request.Parameters.GetString("mode", "cutout", 16).ToLowerInvariant();
        bool invert = request.Parameters.GetBool("invert", false);

        if (!ModelNodeSupport.TryResolveModelPath(request, modelId, out string modelPath, out string error))
        {
            request.ReportProgress(1);
            request.LogInfo($"主体分割：{error}已回退原图。");
            return input;
        }

        request.ReportProgress(0.05);
        SubjectMaskResult maskResult;
        try
        {
            maskResult = SubjectMaskGenerator.Generate(input, modelPath, modelId, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SubjectMaskException ex)
        {
            request.ReportProgress(1);
            request.LogInfo($"主体分割失败，已回退原图。{ex.Message}");
            return input;
        }

        request.ReportProgress(0.9);

        if (string.Equals(mode, "mask", StringComparison.OrdinalIgnoreCase))
        {
            if (invert)
            {
                for (int i = 0; i < maskResult.Mask.Length; i++)
                {
                    maskResult.Mask[i] = 1f - maskResult.Mask[i];
                }
            }

            byte[] preview = LocalAdjustment.MaskToPreview(maskResult.Mask);
            SKBitmap maskBitmap = SkiaImageCodec.FromRgbaBytes(preview, maskResult.Width, maskResult.Height);
            request.ReportProgress(1);
            request.LogInfo($"主体掩膜已生成（{maskResult.Width}×{maskResult.Height}）。");
            return maskBitmap;
        }

        byte[] rgba = SkiaImageCodec.ToRgbaBytes(input);
        for (int i = 0; i < maskResult.Mask.Length; i++)
        {
            float value = invert ? 1f - maskResult.Mask[i] : maskResult.Mask[i];
            byte alpha = ColorMath.ToByte(value);
            rgba[i * 4 + 3] = (byte)(rgba[i * 4 + 3] * alpha / 255);
        }

        SKBitmap result = SkiaImageCodec.FromRgbaBytes(rgba, maskResult.Width, maskResult.Height);
        request.ReportProgress(1);
        request.LogInfo($"主体分割完成，已输出透明背景。");
        return result;
    }
}
