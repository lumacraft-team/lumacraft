using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// denoise 节点：调用 NAFNet-SIDD 等图像降噪 ONNX 模型。
///
/// 参数：model（默认 nafnet-denoise-sidd-w64）、tileSize/tileOverlap、preferCuda。
/// 模型输入为 [b,3,H,W] RGB 0..1 动态尺寸，输出同尺寸；分块可控制高分辨率照片的内存峰值。
/// 模型缺失/推理失败时回退原图并记录日志（不中断工作流）；用户取消照常抛出。
/// 已知限制：模型由用户可选下载，不随仓库分发权重；较大模型（约 446 MB）在 CPU 上较慢。
/// </summary>
public sealed class DenoiseNode : IWorkflowNode
{
    public string Type => "denoise";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.String("model", "模型 id", "nafnet-denoise-sidd-w64", maxLength: 512),
        NodeParameterDefinition.Float("strength", "强度", 0, 1, 1),
        NodeParameterDefinition.Int("tileSize", "分块边长", 32, 2048, 256, step: 32, unit: "px", advanced: true),
        NodeParameterDefinition.Int("tileOverlap", "分块重叠", 0, 512, 16, step: 8, unit: "px", advanced: true),
        NodeParameterDefinition.Bool("preferCuda", "优先 CUDA", true, advanced: true)
    ]);

    public async Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Schema.Validate(request.Parameters.RawValues);

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("denoise 节点需要上游图像输入。");

        string modelId = request.Parameters.GetString("model", "nafnet-denoise-sidd-w64", 512);
        double strength = request.Parameters.GetDouble("strength", 1, 0, 1);
        int tileSize = request.Parameters.GetInt("tileSize", 256, 32, 2048);
        int tileOverlap = request.Parameters.GetInt("tileOverlap", 16, 0, 512);
        bool preferCuda = request.Parameters.GetBool("preferCuda", true);

        SKBitmap result = await ModelNodeSupport.RunImageModelWithFallbackAsync(
            request, input, modelId, tileSize, tileOverlap, preferCuda, "降噪", cancellationToken)
            .ConfigureAwait(false);

        if (strength >= 1 || ReferenceEquals(result, input))
        {
            return result;
        }

        try
        {
            if (strength <= 0)
            {
                return input;
            }

            request.ReportProgress(0.95);
            SKBitmap blended = Blend(input, result, (float)strength, cancellationToken);
            request.LogInfo($"降噪强度 {strength:F2}：已与输入混合。");
            return blended;
        }
        finally
        {
            if (!ReferenceEquals(result, input))
            {
                result.Dispose();
            }
        }
    }

    /// <summary>把模型结果按强度与输入混合；调用方负责释放 result。</summary>
    private static SKBitmap Blend(
        SKBitmap input,
        SKBitmap result,
        float strength,
        CancellationToken cancellationToken)
    {
        if (input.Width != result.Width || input.Height != result.Height)
        {
            throw new NodeExecutionException("降噪输出尺寸与输入不一致，无法按强度混合。");
        }

        byte[] source = SkiaImageCodec.ToRgbaBytes(input);
        byte[] target = SkiaImageCodec.ToRgbaBytes(result);
        int width = input.Width;
        int height = input.Height;
        var options = new ParallelOptions { CancellationToken = cancellationToken };
        Parallel.For(0, height, options, y =>
        {
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int offset = row + x * 4;
                for (int channel = 0; channel < 3; channel++)
                {
                    int index = offset + channel;
                    target[index] = (byte)Math.Clamp(
                        MathF.Round(source[index] + (target[index] - source[index]) * strength),
                        0,
                        255);
                }
            }
        });

        return SkiaImageCodec.FromRgbaBytes(target, width, height);
    }
}
