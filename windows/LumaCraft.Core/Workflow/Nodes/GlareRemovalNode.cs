using System.Diagnostics;
using LumaCraft.Core.Imaging;
using LumaCraft.Core.Inference;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// 去光晕/过曝节点（glareRemoval）。
///
/// 处理链（模型优先，缺失时逐级降级，不中断工作流）：
/// 1. IAT 曝光校正 ONNX（Illumination Adaptive Transformer，90K 参数，BMVC 2022）：
///    按画面估计光照图，恢复过曝/欠曝区域；只对中高亮区域按 strength 混合，
///    避免整体色调被拉平；
/// 2. 眩光/死白掩膜：亮度 ≥ highlightThreshold 且低饱和的像素（典型镜头光晕、
///    高光溢出），外扩羽化后交给 LaMa inpainting 重建纹理；
/// 3. 两个模型都缺失时：对高光区域做保守的软膝压暗，减轻光晕观感，并记录日志。
///
/// IAT 权重由模型管理器下载（含 external data .data）；LaMa 复用去水印模型。
/// </summary>
public sealed class GlareRemovalNode : IWorkflowNode
{
    public string Type => "glareRemoval";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.String("model", "曝光校正模型 id", "iat-exposure", maxLength: 512),
        NodeParameterDefinition.Float("strength", "去光晕强度", 0, 1, 0.80, 0.05),
        NodeParameterDefinition.Enum("maskMode", "眩光掩膜", ["auto", "off"], "auto"),
        NodeParameterDefinition.Float(
            "highlightThreshold", "高光阈值", 0.70, 1.0, 0.90, 0.01,
            description: "亮度超过该值且低饱和的区域视为光晕/死白，交给修复模型"),
        NodeParameterDefinition.Bool("inpaint", "用 LaMa 修复光晕区域", true),
        NodeParameterDefinition.String("inpaintModel", "修复模型 id", "lama-inpaint-fp16", maxLength: 512),
        NodeParameterDefinition.Int("feather", "掩膜羽化", 0, 64, 12, 1, "px", advanced: true),
        NodeParameterDefinition.Int("tileSize", "IAT 分块边长", 64, 2048, 512, 32, "px", advanced: true),
        NodeParameterDefinition.Int("tileOverlap", "IAT 分块重叠", 0, 512, 32, 8, "px", advanced: true),
        NodeParameterDefinition.Bool("preferCuda", "优先 CUDA", true, advanced: true)
    ]);

    public async Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        Schema.Validate(request.Parameters.RawValues);

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("glareRemoval 节点需要上游图像输入。");

        string modelId = request.Parameters.GetString("model", "iat-exposure", 512);
        float strength = (float)request.Parameters.GetDouble("strength", 0.80, 0, 1);
        string maskMode = request.Parameters.GetString("maskMode", "auto", 8).ToLowerInvariant();
        float threshold = (float)request.Parameters.GetDouble("highlightThreshold", 0.90, 0.70, 1.0);
        bool inpaint = request.Parameters.GetBool("inpaint", true);
        string inpaintModel = request.Parameters.GetString("inpaintModel", "lama-inpaint-fp16", 512);
        int feather = request.Parameters.GetInt("feather", 12, 0, 64);
        int tileSize = request.Parameters.GetInt("tileSize", 512, 64, 2048);
        int tileOverlap = request.Parameters.GetInt("tileOverlap", 32, 0, 512);
        bool preferCuda = request.Parameters.GetBool("preferCuda", true);

        if (strength <= 0.001f)
        {
            request.ReportProgress(1);
            return input;
        }

        // ---- 1. IAT 曝光/光照校正 -----------------------------------------
        SKBitmap baseImage = input;
        bool ownsBase = false;
        if (ModelNodeSupport.TryResolveModelPath(request, modelId, out _, out string exposureError))
        {
            request.ReportProgress(0.02);
            var iatTimer = Stopwatch.StartNew();
            SKBitmap enhanced = await ModelNodeSupport.RunImageModelWithFallbackAsync(
                request,
                input,
                modelId,
                tileSize,
                tileOverlap,
                preferCuda,
                "曝光校正",
                cancellationToken,
                new ModelNodeSupport.ModelNodeRunOptions(
                    InputName: "input",
                    OutputName: "enhanced")).ConfigureAwait(false);

            if (!ReferenceEquals(enhanced, input))
            {
                SKBitmap blended = BlendHighlights(input, enhanced, strength, threshold);
                if (!ReferenceEquals(blended, enhanced))
                {
                    enhanced.Dispose();
                }

                baseImage = blended;
                ownsBase = true;
                request.LogInfo(
                    $"去光晕：IAT 曝光校正已应用（仅混合中高亮区域，耗时 {iatTimer.Elapsed.TotalSeconds:0.0}s）。");
            }
        }
        else
        {
            request.LogInfo($"去光晕：{exposureError}跳过曝光校正。");
        }

        SKBitmap current = baseImage;
        bool ownsCurrent = ownsBase;
        SKBitmap? result = null;
        try
        {
            // ---- 2. 眩光掩膜 + LaMa 修复 ----------------------------------
            if (maskMode != "off" && inpaint)
            {
                request.ReportProgress(0.35);
                byte[] mask = BuildGlareMask(current, threshold, feather, cancellationToken);
                int masked = mask.Count(static value => value > 0);
                if (masked == 0)
                {
                    request.LogInfo("去光晕：未检测到明显光晕/死白区域，跳过 LaMa。");
                }
                else if (ModelNodeSupport.TryResolveModelPath(
                    request, inpaintModel, out string inpaintPath, out string inpaintError))
                {
                    try
                    {
                        // 光晕区域只需要纹理合理，1024 长边比 2048 快约 4 倍；
                        // 之前 2048 在 CPU 回退时会像“卡死”。
                        using var runner = new LamaInpainter(inpaintPath, preferCuda, 1024, request.LogInfo);
                        runner.Prepare();
                        request.ReportProgress(0.45);
                        var lamaTimer = Stopwatch.StartNew();
                        SKBitmap repaired = runner.Inpaint(current, mask, feather, cancellationToken);
                        request.LogInfo(
                            $"去光晕：LaMa 已修复 {masked:N0} 个光晕像素" +
                            $"（{(runner.IsCudaActive ? "CUDA" : "CPU")}，" +
                            $"最长边 1024，耗时 {lamaTimer.Elapsed.TotalSeconds:0.0}s）。");
                        if (ownsCurrent)
                        {
                            current.Dispose();
                            ownsBase = false;
                        }

                        current = repaired;
                        ownsCurrent = true;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        request.LogInfo($"去光晕：LaMa 修复失败，保留曝光校正结果。{ex.Message}");
                    }
                }
                else
                {
                    request.LogInfo($"去光晕：{inpaintError}使用保守高光压暗代替。");
                    MaskedHighlightCompress(current, threshold, strength, cancellationToken);
                }
            }

            request.ReportProgress(1);
            if (ReferenceEquals(current, input))
            {
                return input;
            }

            result = current;
            current = null!;
            ownsCurrent = false;
            return result;
        }
        finally
        {
            if (ownsCurrent)
            {
                current?.Dispose();
            }

            if (ownsBase && !ReferenceEquals(baseImage, input) &&
                !ReferenceEquals(baseImage, result))
            {
                baseImage.Dispose();
            }
        }
    }

    /// <summary>只在中高亮区域把 IAT 输出按 strength 混回原图，暗部与中间调保持不动。</summary>
    private static SKBitmap BlendHighlights(
        SKBitmap original,
        SKBitmap enhanced,
        float strength,
        float threshold)
    {
        if (original.Width != enhanced.Width || original.Height != enhanced.Height)
        {
            return enhanced;
        }

        byte[] src = SkiaImageCodec.ToRgbaBytes(original);
        byte[] dst = SkiaImageCodec.ToRgbaBytes(enhanced);
        float start = Math.Clamp(threshold - 0.25f, 0.20f, 0.90f);
        float range = Math.Max(0.05f, 1f - start);
        for (int index = 0; index < src.Length; index += 4)
        {
            float r = src[index] / 255f;
            float g = src[index + 1] / 255f;
            float b = src[index + 2] / 255f;
            float luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            float weight = Math.Clamp((luma - start) / range, 0f, 1f);
            weight = weight * weight * (3f - 2f * weight) * strength;
            if (weight <= 0.0001f)
            {
                continue;
            }

            for (int channel = 0; channel < 3; channel++)
            {
                int value = src[index + channel];
                dst[index + channel] = (byte)Math.Clamp(
                    (int)MathF.Round(value + (dst[index + channel] - value) * weight),
                    0,
                    255);
            }
        }

        return SkiaImageCodec.FromRgbaBytes(dst, original.Width, original.Height);
    }

    /// <summary>
    /// 眩光掩膜：亮度 ≥ threshold 且饱和度 ≤ 0.35 的像素（死白/光晕），
    /// 再按 feather 外扩。彩色灯光/天空的高饱和区域不会被误判。
    /// </summary>
    private static byte[] BuildGlareMask(
        SKBitmap bitmap,
        float threshold,
        int feather,
        CancellationToken cancellationToken)
    {
        byte[] rgba = SkiaImageCodec.ToRgbaBytes(bitmap);
        int width = bitmap.Width;
        int height = bitmap.Height;
        var mask = new byte[width * height];
        int index = 0;
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            for (int x = 0; x < width; x++, index += 4)
            {
                float r = rgba[index] / 255f;
                float g = rgba[index + 1] / 255f;
                float b = rgba[index + 2] / 255f;
                float max = MathF.Max(r, MathF.Max(g, b));
                float min = MathF.Min(r, MathF.Min(g, b));
                float luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                float saturation = max > 0.0001f ? (max - min) / max : 0f;
                if (luma >= threshold && (saturation <= 0.35f || luma >= 0.985f))
                {
                    mask[y * width + x] = 255;
                }
            }
        }

        return feather > 0 ? Dilate(mask, width, height, feather) : mask;
    }

    /// <summary>可分离滑动窗口最大值膨胀，复杂度 O(w*h)，用于羽化掩膜外扩。</summary>
    private static byte[] Dilate(byte[] mask, int width, int height, int radius)
    {
        var horizontal = new byte[mask.Length];
        var deque = new int[Math.Max(width, height)];
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            int head = 0;
            int tail = 0;
            for (int x = 0; x < width + radius; x++)
            {
                if (x < width)
                {
                    while (tail > head && mask[row + deque[tail - 1]] <= mask[row + x])
                    {
                        tail--;
                    }

                    deque[tail++] = x;
                }

                if (x >= radius)
                {
                    int center = x - radius;
                    while (tail > head && deque[head] < center - radius)
                    {
                        head++;
                    }

                    if (tail > head)
                    {
                        horizontal[row + center] = mask[row + deque[head]];
                    }
                }
            }
        }

        var result = new byte[mask.Length];
        for (int x = 0; x < width; x++)
        {
            int head = 0;
            int tail = 0;
            for (int y = 0; y < height + radius; y++)
            {
                if (y < height)
                {
                    while (tail > head && horizontal[(deque[tail - 1]) * width + x] <=
                        horizontal[y * width + x])
                    {
                        tail--;
                    }

                    deque[tail++] = y;
                }

                if (y >= radius)
                {
                    int center = y - radius;
                    while (tail > head && deque[head] < center - radius)
                    {
                        head++;
                    }

                    if (tail > head)
                    {
                        result[center * width + x] = horizontal[deque[head] * width + x];
                    }
                }
            }
        }

        return result;
    }

    /// <summary>两个模型都不可用时的保守兜底：只压暗高光，不改变色相。</summary>
    private static bool MaskedHighlightCompress(
        SKBitmap bitmap,
        float threshold,
        float strength,
        CancellationToken cancellationToken)
    {
        byte[] rgba = SkiaImageCodec.ToRgbaBytes(bitmap);
        bool changed = false;
        int width = bitmap.Width;
        int height = bitmap.Height;
        int index = 0;
        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            for (int x = 0; x < width; x++, index += 4)
            {
                float r = rgba[index] / 255f;
                float g = rgba[index + 1] / 255f;
                float b = rgba[index + 2] / 255f;
                float luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                if (luma <= threshold)
                {
                    continue;
                }

                float t = Math.Clamp((luma - threshold) / Math.Max(0.01f, 1f - threshold), 0f, 1f);
                float scale = 1f - 0.25f * strength * t;
                rgba[index] = (byte)Math.Clamp((int)MathF.Round(rgba[index] * scale), 0, 255);
                rgba[index + 1] = (byte)Math.Clamp((int)MathF.Round(rgba[index + 1] * scale), 0, 255);
                rgba[index + 2] = (byte)Math.Clamp((int)MathF.Round(rgba[index + 2] * scale), 0, 255);
                changed = true;
            }
        }

        if (!changed)
        {
            return false;
        }

        SKBitmap compressed = SkiaImageCodec.FromRgbaBytes(rgba, width, height);
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint())
        {
            canvas.DrawBitmap(
                compressed,
                0,
                0,
                new SKSamplingOptions(SKFilterMode.Nearest),
                paint);
        }

        compressed.Dispose();
        return true;
    }
}
