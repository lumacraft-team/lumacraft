using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// faceRestore 节点：调用 RestoreFormer++ 等 512 输入的人脸修复 ONNX 模型。
///
/// 参数：model（默认 restoreformerpp-512）、tileSize（固定 512，匹配模型）、
/// tileOverlap、preferCuda。缺失模型或推理失败时回退原图并记录日志。
///
/// RestoreFormer++：固定输入 [1,3,512,512]，RGB 归一化到 [-1,1]；输出 15 个张量，
/// 通用推理器只读取张量 0 的 [1,3,512,512] 恢复图并转回 [0,1]。
/// 已知限制：本节点不做人脸检测/裁切，而是把整图按 512 分块送入模型；
/// 因此非人脸区域也可能被模型修改，这不是“自动识别人脸”。接入人脸检测前
/// 建议把它用于已裁切的人脸图或人像特写。许可证见 catalog.json：
/// 代码/权重 Apache-2.0，但训练数据 FFHQ 为 CC BY-NC-SA（非商用限制）。
/// </summary>
public sealed class FaceRestoreNode : IWorkflowNode
{
    public string Type => "faceRestore";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.String("model", "模型 id", "restoreformerpp-512", maxLength: 512),
        NodeParameterDefinition.Int(
            "tileSize", "分块边长", 64, 512, 512, step: 64, unit: "px", advanced: true,
            description: "RestoreFormer++ 固定 512 输入；更小分块会补边后裁回"),
        NodeParameterDefinition.Int("tileOverlap", "分块重叠", 0, 512, 32, step: 8, unit: "px", advanced: true),
        NodeParameterDefinition.Bool("preferCuda", "优先 CUDA", true, advanced: true)
    ]);

    public async Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Schema.Validate(request.Parameters.RawValues);

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("faceRestore 节点需要上游图像输入。");

        string modelId = request.Parameters.GetString("model", "restoreformerpp-512", 512);
        int tileSize = request.Parameters.GetInt("tileSize", 512, 64, 512);
        int tileOverlap = request.Parameters.GetInt("tileOverlap", 32, 0, 512);
        bool preferCuda = request.Parameters.GetBool("preferCuda", true);

        // RestoreFormer++ 的输入归一化为 [-1,1]，输出张量 0 也为 [-1,1]。
        // 旧 GFPGAN/GPEN 模型使用 0..1，仅在模型 id/路径明确为 RestoreFormer 时启用转换。
        bool restoreFormer = modelId.Contains("restoreformer", StringComparison.OrdinalIgnoreCase);
        ModelNodeSupport.ModelNodeRunOptions? runOptions = restoreFormer
            ? new ModelNodeSupport.ModelNodeRunOptions(
                FixedInputSize: 512,
                InputMinusOneToOne: true,
                OutputMinusOneToOne: true)
            : null;

        return await ModelNodeSupport.RunImageModelWithFallbackAsync(
            request,
            input,
            modelId,
            tileSize,
            tileOverlap,
            preferCuda,
            "人脸修复",
            cancellationToken,
            runOptions)
            .ConfigureAwait(false);
    }
}
