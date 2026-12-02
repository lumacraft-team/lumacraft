using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// deblur 节点：调用 NAFNet 去模糊 ONNX 模型。
///
/// 参数：model（默认 nafnet-deblur）、tileSize/tileOverlap、preferCuda。
/// 模型缺失/推理失败时回退原图并记录日志（不中断工作流）；用户取消照常抛出。
/// 已知限制：当前量化 NAFNet 在 256×256 / 384×256 输入上会失败，因此固定把每个
/// 分块补边到 512×512 推理（默认 tileSize 512），再裁回有效区域。
/// 模型由用户可选下载，不随仓库分发。
/// </summary>
public sealed class DeblurNode : IWorkflowNode
{
    public string Type => "deblur";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.String("model", "模型 id", "nafnet-deblur", maxLength: 512),
        NodeParameterDefinition.Int(
            "tileSize", "分块边长", 32, 512, 512, step: 32, unit: "px", advanced: true,
            description: "量化模型固定按 512×512 补边推理；分块越小越省内存但边界补边更多"),
        NodeParameterDefinition.Int("tileOverlap", "分块重叠", 0, 512, 16, step: 8, unit: "px", advanced: true),
        NodeParameterDefinition.Bool("preferCuda", "优先 CUDA", true, advanced: true)
    ]);

    public async Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Schema.Validate(request.Parameters.RawValues);

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("deblur 节点需要上游图像输入。");

        string modelId = request.Parameters.GetString("model", "nafnet-deblur", 512);
        int tileSize = request.Parameters.GetInt("tileSize", 512, 32, 512);
        int tileOverlap = request.Parameters.GetInt("tileOverlap", 16, 0, 512);
        bool preferCuda = request.Parameters.GetBool("preferCuda", true);

        return await ModelNodeSupport.RunImageModelWithFallbackAsync(
            request,
            input,
            modelId,
            tileSize,
            tileOverlap,
            preferCuda,
            "去模糊",
            cancellationToken,
            new ModelNodeSupport.ModelNodeRunOptions(FixedInputSize: 512))
            .ConfigureAwait(false);
    }
}
