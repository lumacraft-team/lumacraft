using LumaCraft.Core.Imaging;
using LumaCraft.Core.Inference;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// 模型节点共用解析逻辑：通过 WorkflowServices.ModelPathResolver 或直接 .onnx 路径定位模型。
/// 缺失/损坏时返回可读错误，由节点决定是回退原图还是报错。
/// </summary>
internal static class ModelNodeSupport
{
    /// <summary>
    /// 模型节点特有的张量约定。固定尺寸用于模型元数据为动态、但实际只接受
    /// 特定尺寸的导出（NAFNet 量化版）；[-1,1] 归一化用于 RestoreFormer++。
    /// </summary>
    public sealed record ModelNodeRunOptions(
        int? FixedInputSize = null,
        bool InputMinusOneToOne = false,
        bool OutputMinusOneToOne = false,
        string? InputName = null,
        string? OutputName = null);

    public static bool TryResolveModelPath(
        NodeExecutionRequest request,
        string modelId,
        out string modelPath,
        out string error)
    {
        modelPath = string.Empty;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(modelId))
        {
            error = "模型 id 为空。";
            return false;
        }

        string trimmed = modelId.Trim();
        string? resolved;
        try
        {
            resolved = request.Services.ModelPathResolver?.Invoke(trimmed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = $"模型“{trimmed}”解析失败：{ex.Message}";
            return false;
        }
        if (!string.IsNullOrWhiteSpace(resolved))
        {
            try
            {
                string fullPath = Path.GetFullPath(resolved);
                if (File.Exists(fullPath))
                {
                    modelPath = fullPath;
                    return true;
                }

                error = $"模型“{trimmed}”解析到路径“{fullPath}”，但文件不存在，请重新下载或导入。";
                return false;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                error = $"模型“{trimmed}”路径非法：{ex.Message}";
                return false;
            }
        }

        // 允许直接把 .onnx 绝对/相对路径写进 model 参数，便于测试与高级用户
        try
        {
            if (File.Exists(trimmed))
            {
                modelPath = Path.GetFullPath(trimmed);
                return true;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"模型“{trimmed}”路径非法：{ex.Message}";
            return false;
        }

        error = $"模型“{trimmed}”未安装。请先在模型管理器中下载，或导入本地 .onnx 文件后重试。";
        return false;
    }

    /// <summary>
    /// 运行同尺寸图像模型；模型缺失/推理失败时回退原图并记录日志（取消除外）。
    /// 返回的位图可能等于 input（回退路径），调用方不得释放 input。
    /// </summary>
    public static async Task<SKBitmap> RunImageModelWithFallbackAsync(
        NodeExecutionRequest request,
        SKBitmap input,
        string modelId,
        int tileSize,
        int tileOverlap,
        bool preferCuda,
        string nodeLabel,
        CancellationToken cancellationToken,
        ModelNodeRunOptions? runOptions = null)
    {
        if (!TryResolveModelPath(request, modelId, out string modelPath, out string error))
        {
            request.ReportProgress(1);
            request.LogInfo($"{nodeLabel}：{error}已回退原图。");
            return input;
        }

        if (tileOverlap * 2 >= tileSize)
        {
            throw new NodeExecutionException(
                $"{nodeLabel}：tileOverlap（{tileOverlap}）必须小于 tileSize（{tileSize}）的一半。");
        }

        OnnxRunnerOptions baseOptions = request.Services.InferenceOptions ?? new OnnxRunnerOptions();
        var options = baseOptions with
        {
            TileSize = tileSize,
            TileOverlap = tileOverlap,
            PreferCuda = preferCuda,
            FixedInputWidth = runOptions?.FixedInputSize ?? 0,
            FixedInputHeight = runOptions?.FixedInputSize ?? 0,
            InputMinusOneToOne = runOptions?.InputMinusOneToOne ?? false,
            OutputMinusOneToOne = runOptions?.OutputMinusOneToOne ?? false,
            InputName = runOptions?.InputName,
            OutputName = runOptions?.OutputName
        };

        request.ReportProgress(0.02);
        try
        {
            using var runner = new OnnxRunner(modelPath, options);
            var relay = new CallbackProgress(value => request.ReportProgress(0.05 + value * 0.9));
            SKBitmap output = await runner
                .RunImageAsync(input, relay, cancellationToken)
                .ConfigureAwait(false);

            try
            {
                if (output.Width == input.Width && output.Height == input.Height)
                {
                    request.ReportProgress(1);
                    request.LogInfo(
                        $"{nodeLabel}：推理完成，设备 {(runner.IsCudaActive ? "CUDA" : "CPU")}。");
                    SKBitmap result = output;
                    output = null!;
                    return result;
                }

                // 模型可能带 padding/固定尺寸输出：高质量缩放回输入尺寸
                SKBitmap resized = SkiaImageCodec.Resize(
                    output, input.Width, input.Height, SkiaImageCodec.DefaultMaxPixels, cancellationToken);
                request.ReportProgress(1);
                request.LogInfo(
                    $"{nodeLabel}：推理输出 {output.Width}×{output.Height}，已缩放回输入尺寸。");
                return resized;
            }
            finally
            {
                output?.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (OnnxRunnerException ex)
        {
            request.LogInfo($"{nodeLabel}：模型推理失败，已回退原图。{ex.Message}");
            request.ReportProgress(1);
            return input;
        }
        catch (ImageCodecException ex)
        {
            request.LogInfo($"{nodeLabel}：输出处理失败，已回退原图。{ex.Message}");
            request.ReportProgress(1);
            return input;
        }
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
