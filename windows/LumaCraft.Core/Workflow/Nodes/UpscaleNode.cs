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
            "model", "scale", "strength", "tileSize", "tileOverlap", "preferCuda", "maxOutputPixels");

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("upscale 节点需要上游图像输入，请从 load 或 resize 开始。");

        string modelId = request.Parameters.GetString("model", string.Empty, 512);
        if (modelId.Length == 0)
        {
            throw new NodeExecutionException("upscale 节点缺少 model 参数（模型 id）。");
        }

        int requestedScale = request.Parameters.GetInt("scale", 4, 1, 8);
        double strength = request.Parameters.GetDouble("strength", 1, 0, 1);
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

            // HEART 等模型内部使用 reflect pad，输入边小于 17px 时会在 Pad 节点失败。
            // 对过小的图先做边缘复制补边，推理后裁回原图对应的倍数区域。
            const int minimumModelInput = 17;
            SKBitmap? paddedInput = null;
            SKBitmap modelInput = input;
            if (input.Width < minimumModelInput || input.Height < minimumModelInput)
            {
                paddedInput = PadEdge(
                    input,
                    Math.Max(input.Width, minimumModelInput),
                    Math.Max(input.Height, minimumModelInput));
                modelInput = paddedInput;
            }

            SKBitmap? nativeOutput = null;
            try
            {
                nativeOutput = await runner
                    .RunImageAsync(modelInput, relay, cancellationToken)
                    .ConfigureAwait(false);

                if (nativeOutput.Width % modelInput.Width != 0 ||
                    nativeOutput.Height % modelInput.Height != 0)
                {
                    throw new NodeExecutionException(
                        $"模型输出 {nativeOutput.Width}×{nativeOutput.Height} 不是输入 " +
                        $"{modelInput.Width}×{modelInput.Height} 的整数倍，无法确定放大倍率。");
                }

                int nativeScaleX = nativeOutput.Width / modelInput.Width;
                int nativeScaleY = nativeOutput.Height / modelInput.Height;
                if (nativeScaleX != nativeScaleY)
                {
                    throw new NodeExecutionException(
                        $"模型横纵倍率不一致（{nativeScaleX}x / {nativeScaleY}x），暂不支持。");
                }

                int nativeScale = nativeScaleX;
                if (paddedInput is not null)
                {
                    int cropWidth = input.Width * nativeScale;
                    int cropHeight = input.Height * nativeScale;
                    SKBitmap cropped = CropTopLeft(nativeOutput, cropWidth, cropHeight);
                    nativeOutput.Dispose();
                    nativeOutput = cropped;
                }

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
                    return ApplyStrength(input, result, strength, maxOutputPixels, cancellationToken);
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
                return ApplyStrength(input, downscaled, strength, maxOutputPixels, cancellationToken);
            }
            finally
            {
                nativeOutput?.Dispose();
                paddedInput?.Dispose();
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

    /// <summary>用边缘像素复制把过小的图补到模型可接受的最小尺寸。</summary>
    private static SKBitmap PadEdge(SKBitmap source, int width, int height)
    {
        var padded = new SKBitmap(width, height, source.ColorType, source.AlphaType);
        using var canvas = new SKCanvas(padded);
        canvas.DrawBitmap(
            source,
            0,
            0,
            new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));

        if (width > source.Width)
        {
            canvas.DrawBitmap(
                source,
                new SKRect(source.Width - 1, 0, source.Width, source.Height),
                new SKRect(source.Width, 0, width, source.Height),
                new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
        }

        if (height > source.Height)
        {
            canvas.DrawBitmap(
                source,
                new SKRect(0, source.Height - 1, source.Width, source.Height),
                new SKRect(0, source.Height, source.Width, height),
                new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
        }

        if (width > source.Width && height > source.Height)
        {
            canvas.DrawBitmap(
                source,
                new SKRect(source.Width - 1, source.Height - 1, source.Width, source.Height),
                new SKRect(source.Width, source.Height, width, height),
                new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
        }

        return padded;
    }

    /// <summary>裁掉补边推理产生的右侧/底部区域。</summary>
    private static SKBitmap CropTopLeft(SKBitmap source, int width, int height)
    {
        var cropped = new SKBitmap(width, height, source.ColorType, source.AlphaType);
        using var canvas = new SKCanvas(cropped);
        canvas.DrawBitmap(
            source,
            new SKRect(0, 0, width, height),
            new SKRect(0, 0, width, height),
            new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
        return cropped;
    }

    /// <summary>
    /// 按强度把超分结果与“高质量缩放到同尺寸的原图”混合。
    /// strength=0 返回输入（超分关闭）；strength=1 返回原超分结果。
    /// </summary>
    private static SKBitmap ApplyStrength(
        SKBitmap input,
        SKBitmap result,
        double strength,
        int maxOutputPixels,
        CancellationToken cancellationToken)
    {
        if (strength >= 1)
        {
            return result;
        }

        if (ReferenceEquals(result, input))
        {
            return result;
        }

        if (strength <= 0)
        {
            result.Dispose();
            return input;
        }

        using SKBitmap baseline = SkiaImageCodec.Resize(
            input,
            result.Width,
            result.Height,
            maxOutputPixels,
            cancellationToken);
        byte[] source = SkiaImageCodec.ToRgbaBytes(baseline);
        byte[] target = SkiaImageCodec.ToRgbaBytes(result);
        float blend = (float)Math.Clamp(strength, 0, 1);
        var options = new ParallelOptions { CancellationToken = cancellationToken };
        Parallel.For(0, result.Height, options, y =>
        {
            int row = y * result.Width * 4;
            for (int x = 0; x < result.Width; x++)
            {
                int offset = row + x * 4;
                for (int channel = 0; channel < 3; channel++)
                {
                    int index = offset + channel;
                    target[index] = (byte)Math.Clamp(
                        MathF.Round(source[index] + (target[index] - source[index]) * blend),
                        0,
                        255);
                }
            }
        });

        SKBitmap blended = SkiaImageCodec.FromRgbaBytes(target, result.Width, result.Height);
        result.Dispose();
        return blended;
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
