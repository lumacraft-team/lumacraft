using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// frameInterp 节点：视频工作流中由 <see cref="LumaCraft.Core.Video.VideoWorkflowProcessor"/>
/// 做序列级 RIFE 补帧（帧数翻倍/四倍）。
///
/// 单张图片输入时没有“相邻帧”，节点直通原图并记录跳过日志，
/// 这样同一份工作流既可以跑图片，也可以跑视频。
/// </summary>
public sealed class FrameInterpNode : IWorkflowNode
{
    public string Type => "frameInterp";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.Enum(
            "multiplier", "补帧倍数", ["2", "4"], "2",
            description: "2x/4x；仅视频工作流生效，单张图片直通"),
        NodeParameterDefinition.String(
            "model", "RIFE 模型", "rife-v425-lite", maxLength: 512,
            description: "模型 id，对应 models/catalog.json 中的 RIFE 条目"),
        NodeParameterDefinition.Bool("preferCuda", "优先 CUDA", true)
    ]);

    public Task<SKBitmap> ExecuteAsync(
        NodeExecutionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        Schema.Validate(request.Parameters.RawValues);

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("frameInterp 节点需要上游图像输入。");
        request.ReportProgress(1);
        request.LogInfo("单张图片输入，跳过补帧（补帧只在视频工作流中执行）。");
        return Task.FromResult(input);
    }
}
