using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// beautify 节点：肤色掩膜 + 边缘保护平滑 + 提亮/暖肤。
///
/// 参数：
/// - smooth（0..1，默认 0.5）：平滑强度；内部用降采样再采样的近似高斯模糊，
///   并按原图/模糊图的亮度差做边缘保护，避免把五官轮廓抹平（近似双边滤波）；
/// - brighten（0..1，默认 0.12）：肤色区域提亮量；
/// - warm（-1..1，默认 0.08）：肤色区域暖肤（红加/蓝减）；
/// - skinOnly（默认 true）：仅作用于肤色；关闭后作用于全图（调试/风格化用）；
/// - maxPixels：像素上限，防止超大图内存峰值。
///
/// 说明：不做五官重塑/换脸；只做轻量肤质与肤色调优。alpha 保持不变。
/// </summary>
public sealed class BeautifyNode : IWorkflowNode
{
    public string Type => "beautify";

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.Float("smooth", "柔肤强度", 0, 1, 0.5, step: 0.01),
        NodeParameterDefinition.Float("brighten", "提亮", 0, 1, 0.12, step: 0.01),
        NodeParameterDefinition.Float("warm", "暖肤", -1, 1, 0.08, step: 0.01),
        NodeParameterDefinition.Bool("skinOnly", "仅肤色区域", true),
        NodeParameterDefinition.Int(
            "maxPixels", "最大像素数", 1_000_000, 100_000_000,
            SkiaImageCodec.DefaultMaxPixels, step: 1_000_000, advanced: true)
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
            ?? throw new NodeExecutionException("beautify 节点需要上游图像输入。");

        float smooth = (float)request.Parameters.GetDouble("smooth", 0.5, 0, 1);
        float brighten = (float)request.Parameters.GetDouble("brighten", 0.12, 0, 1);
        float warm = (float)request.Parameters.GetDouble("warm", 0.08, -1, 1);
        bool skinOnly = request.Parameters.GetBool("skinOnly", true);
        int maxPixels = request.Parameters.GetInt(
            "maxPixels", SkiaImageCodec.DefaultMaxPixels, 1_000_000, 100_000_000);

        int width = input.Width;
        int height = input.Height;
        long pixels = (long)width * height;
        if (pixels > maxPixels)
        {
            throw new NodeExecutionException(
                $"图像像素过多，无法美化（{width}×{height} = {pixels:N0}，上限 {maxPixels:N0}）。");
        }

        if (smooth <= 0 && brighten <= 0 && warm == 0)
        {
            request.ReportProgress(1);
            request.LogInfo("美化参数均为 0，直通原图。");
            return input;
        }

        request.ReportProgress(0.05);
        byte[] rgba = SkiaImageCodec.ToRgbaBytes(input);
        byte[] blurSource = rgba;
        SKBitmap? small = null;

        try
        {
            if (smooth > 0 && width >= 8 && height >= 8)
            {
                // 降采样近似模糊：小图保留原图，避免缩放开销与过度模糊
                double scale = 0.25 - 0.15 * smooth;
                int sampleWidth = Math.Clamp(
                    (int)Math.Round(width * scale, MidpointRounding.AwayFromZero), 2, width);
                int sampleHeight = Math.Clamp(
                    (int)Math.Round(height * scale, MidpointRounding.AwayFromZero), 2, height);

                small = SkiaImageCodec.Resize(
                    input, sampleWidth, sampleHeight, SkiaImageCodec.DefaultMaxPixels, cancellationToken);
                blurSource = SkiaImageCodec.ToRgbaBytes(small);
            }

            cancellationToken.ThrowIfCancellationRequested();
            int sampleWidthActual = small?.Width ?? width;
            int sampleHeightActual = small?.Height ?? height;

            var options = new ParallelOptions { CancellationToken = cancellationToken };
            Parallel.For(0, height, options, y =>
            {
                int rowOffset = y * width * 4;
                for (int x = 0; x < width; x++)
                {
                    int offset = rowOffset + x * 4;
                    byte alpha = rgba[offset + 3];
                    float originalR = rgba[offset] * (1f / 255f);
                    float originalG = rgba[offset + 1] * (1f / 255f);
                    float originalB = rgba[offset + 2] * (1f / 255f);

                    float skin = skinOnly
                        ? SkinWeight(originalR, originalG, originalB)
                        : 1f;
                    if (skin <= 0.001f)
                    {
                        continue;
                    }

                    float r = originalR;
                    float g = originalG;
                    float b = originalB;

                    if (smooth > 0 && blurSource.Length >= 4)
                    {
                        SampleBilinear(
                            blurSource, sampleWidthActual, sampleHeightActual,
                            x, y, width, height,
                            out float blurR, out float blurG, out float blurB);

                        // 边缘保护：原图与模糊图亮度差越大，越接近原图（近似双边滤波）
                        float originalLuma = ColorMath.Luma(originalR, originalG, originalB);
                        float blurLuma = ColorMath.Luma(blurR, blurG, blurB);
                        float edge = ColorMath.SmoothStep(0.02f, 0.12f, MathF.Abs(originalLuma - blurLuma));
                        float blend = smooth * skin * (1f - edge);
                        r = originalR + (blurR - originalR) * blend;
                        g = originalG + (blurG - originalG) * blend;
                        b = originalB + (blurB - originalB) * blend;
                    }

                    if (brighten > 0)
                    {
                        float delta = brighten * skin * 0.25f;
                        r += delta * (1f - r);
                        g += delta * (1f - g);
                        b += delta * (1f - b);
                    }

                    if (warm != 0)
                    {
                        r += warm * skin * 0.08f;
                        b -= warm * skin * 0.08f;
                    }

                    rgba[offset] = ColorMath.ToByte(r);
                    rgba[offset + 1] = ColorMath.ToByte(g);
                    rgba[offset + 2] = ColorMath.ToByte(b);
                    rgba[offset + 3] = alpha;
                }
            });
        }
        finally
        {
            small?.Dispose();
        }

        request.ReportProgress(0.95);
        SKBitmap result = SkiaImageCodec.FromRgbaBytes(rgba, width, height);
        request.ReportProgress(1);
        request.LogInfo(
            $"美化完成：柔肤 {smooth:F2}、提亮 {brighten:F2}、暖肤 {warm:F2}" +
            (skinOnly ? "（仅肤色）" : "（全图）"));
        return result;
    }

    private static void SampleBilinear(
        byte[] rgba,
        int sourceWidth,
        int sourceHeight,
        int x,
        int y,
        int width,
        int height,
        out float r,
        out float g,
        out float b)
    {
        float sx = (x + 0.5f) * sourceWidth / width - 0.5f;
        float sy = (y + 0.5f) * sourceHeight / height - 0.5f;
        int x0 = (int)MathF.Floor(sx);
        int y0 = (int)MathF.Floor(sy);
        float tx = sx - x0;
        float ty = sy - y0;
        int x0c = Math.Clamp(x0, 0, sourceWidth - 1);
        int x1c = Math.Clamp(x0 + 1, 0, sourceWidth - 1);
        int y0c = Math.Clamp(y0, 0, sourceHeight - 1);
        int y1c = Math.Clamp(y0 + 1, 0, sourceHeight - 1);

        int o00 = (y0c * sourceWidth + x0c) * 4;
        int o10 = (y0c * sourceWidth + x1c) * 4;
        int o01 = (y1c * sourceWidth + x0c) * 4;
        int o11 = (y1c * sourceWidth + x1c) * 4;
        r = BilinearChannel(rgba, o00, o10, o01, o11, tx, ty) / 255f;
        g = BilinearChannel(rgba, o00 + 1, o10 + 1, o01 + 1, o11 + 1, tx, ty) / 255f;
        b = BilinearChannel(rgba, o00 + 2, o10 + 2, o01 + 2, o11 + 2, tx, ty) / 255f;
    }

    private static float BilinearChannel(
        byte[] rgba, int o00, int o10, int o01, int o11, float tx, float ty)
    {
        float top = rgba[o00] + (rgba[o10] - rgba[o00]) * tx;
        float bottom = rgba[o01] + (rgba[o11] - rgba[o01]) * tx;
        return top + (bottom - top) * ty;
    }

    /// <summary>YCbCr 肤色权重（0..1，带柔和边界）。</summary>
    private static float SkinWeight(float r, float g, float b)
    {
        float r255 = r * 255f;
        float g255 = g * 255f;
        float b255 = b * 255f;
        float cb = 128f - 0.168736f * r255 - 0.331264f * g255 + 0.5f * b255;
        float cr = 128f + 0.5f * r255 - 0.418688f * g255 - 0.081312f * b255;
        float y = 0.299f * r255 + 0.587f * g255 + 0.114f * b255;

        float cbWeight = ColorMath.SmoothStep(71f, 83f, cb) * (1f - ColorMath.SmoothStep(121f, 133f, cb));
        float crWeight = ColorMath.SmoothStep(127f, 139f, cr) * (1f - ColorMath.SmoothStep(167f, 179f, cr));
        float yWeight = ColorMath.SmoothStep(20f, 35f, y) * (1f - ColorMath.SmoothStep(245f, 255f, y));
        return cbWeight * crWeight * yWeight;
    }
}
