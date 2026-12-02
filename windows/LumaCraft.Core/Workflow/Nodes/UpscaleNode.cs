using LumaCraft.Core.Imaging;
using LumaCraft.Core.Inference;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// upscale 节点：调用 ONNX 超分模型（CUDA 优先、CPU 回退）。
/// 参数：
/// - model（必填）：catalog.json 中的模型 id，或直接给出 .onnx 绝对路径；
/// - scale（默认 4）：期望输出倍率，必须 ≤ 模型原生倍率（大于原生时无法无中生有）；
/// - tileSize / tileOverlap：分块与重叠，覆盖 WorkflowServices.InferenceOptions 默认值；
/// - preferCuda：是否优先 CUDA；
/// - maxOutputPixels：输出像素上限。
/// 模型原生倍率高于期望倍率时，会高质量降采样到目标尺寸。
/// </summary>
public sealed class UpscaleNode : IWorkflowNode
{
    public string Type => "upscale";

    public async Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        request.Parameters.EnsureNoUnknown(
            "model", "scale", "tileSize", "tileOverlap", "preferCuda", "maxOutputPixels");

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("upscale 节点需要上游图像输入，请从 load 或 resize 开始。");

        string modelId = request.Parameters.GetString("model", string.Empty, 512);
        if (modelId.Length == 0)
        {
            throw new NodeExecutionException("upscale 节点缺少 model 参数（模型 id）。");
        }

        int requestedScale = request.Parameters.GetInt("scale", 4, 1, 8);
        OnnxRunnerOptions baseOptions = request.Services.InferenceOptions ?? new OnnxRunnerOptions();
        int tileSize = request.Parameters.GetInt("tileSize", baseOptions.TileSize, 32, 4096);
        int tileOverlap = request.Parameters.GetInt("tileOverlap", baseOptions.TileOverlap, 0, 1024);
        bool preferCuda = request.Parameters.GetBool("preferCuda", baseOptions.PreferCuda);
        int maxOutputPixels = request.Parameters.GetInt(
            "maxOutputPixels", baseOptions.MaxOutputPixels, 1_000_000, 400_000_000);

        if ((long)tileOverlap * 2 >= tileSize)
        {
            throw new NodeExecutionException(
                $"tileOverlap（{tileOverlap}）必须小于 tileSize（{tileSize}）的一半。");
        }

        string modelPath = ResolveModelPath(request, modelId);
        var options = baseOptions with
        {
            TileSize = tileSize,
            TileOverlap = tileOverlap,
            PreferCuda = preferCuda,
            MaxOutputPixels = maxOutputPixels
        };

        request.ReportProgress(0.02);

        try
        {
            using var runner = new OnnxRunner(modelPath, options);
            var relay = new CallbackProgress(value => request.ReportProgress(0.05 + value * 0.9));

            SKBitmap? nativeOutput = null;
            try
            {
                nativeOutput = await runner
                    .RunImageAsync(input, relay, cancellationToken)
                    .ConfigureAwait(false);

                if (nativeOutput.Width % input.Width != 0 || nativeOutput.Height % input.Height != 0)
                {
                    throw new NodeExecutionException(
                        $"模型输出 {nativeOutput.Width}×{nativeOutput.Height} 不是输入 " +
                        $"{input.Width}×{input.Height} 的整数倍，无法确定放大倍率。");
                }

                int nativeScaleX = nativeOutput.Width / input.Width;
                int nativeScaleY = nativeOutput.Height / input.Height;
                if (nativeScaleX != nativeScaleY)
                {
                    throw new NodeExecutionException(
                        $"模型横纵倍率不一致（{nativeScaleX}x / {nativeScaleY}x），暂不支持。");
                }

                int nativeScale = nativeScaleX;
                string device = runner.IsCudaActive ? "CUDA" : "CPU";
                request.LogInfo($"超分推理完成：模型原生 {nativeScale}x，设备 {device}。");
                if (!runner.IsCudaActive && !string.IsNullOrWhiteSpace(runner.ProviderFallbackReason))
                {
                    request.LogInfo($"CUDA 不可用，已回退 CPU：{runner.ProviderFallbackReason}");
                }

                if (requestedScale > nativeScale)
                {
                    throw new NodeExecutionException(
                        $"模型原生倍率为 {nativeScale}x，无法输出 {requestedScale}x。" +
                        "请降低 scale 或更换更高倍率模型。");
                }

                if (requestedScale == nativeScale)
                {
                    SKBitmap result = nativeOutput;
                    nativeOutput = null;
                    request.ReportProgress(1);
                    return result;
                }

                long targetWidth = (long)input.Width * requestedScale;
                long targetHeight = (long)input.Height * requestedScale;
                if (targetWidth > int.MaxValue || targetHeight > int.MaxValue)
                {
                    throw new NodeExecutionException("目标尺寸超出支持范围。");
                }

                SKBitmap downscaled = SkiaImageCodec.Resize(
                    nativeOutput,
                    (int)targetWidth,
                    (int)targetHeight,
                    maxOutputPixels,
                    cancellationToken);

                request.ReportProgress(1);
                request.LogInfo($"已降采样到 {targetWidth}×{targetHeight}（{requestedScale}x）。");
                return downscaled;
            }
            finally
            {
                nativeOutput?.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (OnnxRunnerException ex)
        {
            throw new NodeExecutionException(ex.Message, ex);
        }
        catch (ImageCodecException ex)
        {
            throw new NodeExecutionException(ex.Message, ex);
        }
    }

    private static string ResolveModelPath(NodeExecutionRequest request, string modelId)
    {
        string? resolved = request.Services.ModelPathResolver?.Invoke(modelId);
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            if (File.Exists(resolved))
            {
                return Path.GetFullPath(resolved);
            }

            throw new NodeExecutionException(
                $"模型“{modelId}”解析到路径“{resolved}”，但文件不存在。请重新下载或导入。");
        }

        // 允许直接把 .onnx 路径写进 model 参数，便于测试与高级用户
        if (File.Exists(modelId))
        {
            return Path.GetFullPath(modelId);
        }

        throw new NodeExecutionException(
            $"模型“{modelId}”未安装。请先在模型管理器中下载，或导入本地 .onnx 文件。");
    }

    private sealed class CallbackProgress : IProgress<double>
    {
        private readonly Action<double> _callback;

        public CallbackProgress(Action<double> callback)
        {
            _callback = callback;
        }

        public void Report(double value)
        {
            try
            {
                _callback(Math.Clamp(value, 0, 1));
            }
            catch
            {
                // 进度回调异常不得中断推理
            }
        }
    }
}
