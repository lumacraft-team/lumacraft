using LumaCraft.Core.Imaging;

namespace LumaCraft.Core.Grading;

/// <summary>
/// 全局调色参数（桌面强化版）。
///
/// 数值范围约定（构造后由 <see cref="Sanitized"/> 统一钳制，UI 可直接传滑杆值）：
/// - Exposure：-5..5 EV；
/// - Contrast/Highlights/Shadows/Temperature/Tint/Saturation/Vibrance/Clarity/Vignette：-1..1；
/// - Grain：0..1；
/// - Pivot：0.05..0.95（对比度轴心）。
///
/// 边界说明：首版按 sRGB/Rec.709 近似处理，不做 HDR/P3/色彩管理，
/// 不承诺与 DaVinci Resolve 等商业软件逐像素一致。
/// </summary>
public sealed record ColorAdjustments
{
    public float Exposure { get; init; }

    public float Contrast { get; init; }

    public float Highlights { get; init; }

    public float Shadows { get; init; }

    public float Temperature { get; init; }

    public float Tint { get; init; }

    public float Saturation { get; init; }

    public float Vibrance { get; init; }

    public float Clarity { get; init; }

    public float Vignette { get; init; }

    public float Grain { get; init; }

    public float Pivot { get; init; } = 0.5f;

    /// <summary>中性参数（不改变像素）。</summary>
    public static ColorAdjustments Neutral { get; } = new();

    /// <summary>钳制到合法范围；NaN/Inf 回退到中性值。</summary>
    public ColorAdjustments Sanitized()
    {
        return new ColorAdjustments
        {
            Exposure = Finite(Exposure).Clamp(-5f, 5f),
            Contrast = Finite(Contrast).Clamp(-1f, 1f),
            Highlights = Finite(Highlights).Clamp(-1f, 1f),
            Shadows = Finite(Shadows).Clamp(-1f, 1f),
            Temperature = Finite(Temperature).Clamp(-1f, 1f),
            Tint = Finite(Tint).Clamp(-1f, 1f),
            Saturation = Finite(Saturation).Clamp(-1f, 1f),
            Vibrance = Finite(Vibrance).Clamp(-1f, 1f),
            Clarity = Finite(Clarity).Clamp(-1f, 1f),
            Vignette = Finite(Vignette).Clamp(-1f, 1f),
            Grain = Finite(Grain).Clamp(0f, 1f),
            Pivot = Finite(Pivot, 0.5f).Clamp(0.05f, 0.95f)
        };
    }

    /// <summary>所有调整均为中性（Pivot 只在 Contrast 非零时有意义）。</summary>
    public bool IsIdentity()
    {
        return Exposure == 0f && Contrast == 0f && Highlights == 0f && Shadows == 0f &&
               Temperature == 0f && Tint == 0f && Saturation == 0f && Vibrance == 0f &&
               Clarity == 0f && Vignette == 0f && Grain == 0f;
    }

    /// <summary>
    /// 对 RGBA8888 像素就地应用全局调色，alpha 保持不变。
    ///
    /// 处理顺序（产品约定）：白平衡 → 曝光 → 阴影/高光 → 对比度 → 饱和度/自然饱和度 →
    /// 曲线 → 清晰度 → 暗角 → 颗粒。大图按行并行；启用清晰度时改用逐行顺序处理，
    /// 只额外保留两行原始像素，避免复制整张图造成内存峰值。
    /// </summary>
    public static void ApplyToRgbaBytes(
        byte[] rgba,
        int width,
        int height,
        ColorAdjustments adjustments,
        CurveSet? curves = null,
        float strength = 1f,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        ArgumentNullException.ThrowIfNull(adjustments);
        ValidateArguments(rgba, width, height, strength);

        ColorAdjustments safe = adjustments.Sanitized();
        float blend = Math.Clamp(strength, 0f, 1f);
        CurveLuts? curveLuts = curves is not null && !curves.IsIdentity() ? curves.BuildLuts() : null;

        if (blend <= 0f || (safe.IsIdentity() && curveLuts is null))
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (safe.Clarity != 0f)
        {
            ApplyWithClarity(rgba, width, height, safe, curveLuts, blend, cancellationToken);
            return;
        }

        var options = new ParallelOptions { CancellationToken = cancellationToken };
        Parallel.For(0, height, options, y => ApplyRow(rgba, width, height, y, safe, curveLuts, blend));
    }

    private static void ApplyRow(
        byte[] rgba,
        int width,
        int height,
        int y,
        ColorAdjustments adjustments,
        CurveLuts? curveLuts,
        float blend)
    {
        int rowOffset = y * width * 4;
        Span<float> curveOutput = stackalloc float[3];
        for (int x = 0; x < width; x++)
        {
            int offset = rowOffset + x * 4;
            byte alpha = rgba[offset + 3];
            float originalR = rgba[offset] * (1f / 255f);
            float originalG = rgba[offset + 1] * (1f / 255f);
            float originalB = rgba[offset + 2] * (1f / 255f);

            float r = originalR;
            float g = originalG;
            float b = originalB;
            ApplyBase(ref r, ref g, ref b, adjustments, curveLuts, curveOutput);
            ApplyVignetteAndGrain(ref r, ref g, ref b, x, y, width, height, adjustments);

            rgba[offset] = ColorMath.ToByte(originalR + (r - originalR) * blend);
            rgba[offset + 1] = ColorMath.ToByte(originalG + (g - originalG) * blend);
            rgba[offset + 2] = ColorMath.ToByte(originalB + (b - originalB) * blend);
            rgba[offset + 3] = alpha;
        }
    }

    private static void ApplyWithClarity(
        byte[] rgba,
        int width,
        int height,
        ColorAdjustments adjustments,
        CurveLuts? curveLuts,
        float blend,
        CancellationToken cancellationToken)
    {
        int rowBytes = width * 4;
        var previousRow = new byte[rowBytes];
        var currentRow = new byte[rowBytes];
        Buffer.BlockCopy(rgba, 0, previousRow, 0, rowBytes);

        Span<float> curveOutput = stackalloc float[3];
        for (int y = 0; y < height; y++)
        {
            if ((y & 15) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            Buffer.BlockCopy(rgba, y * rowBytes, currentRow, 0, rowBytes);
            int rowOffset = y * rowBytes;
            int nextRowOffset = y + 1 < height ? rowOffset + rowBytes : rowOffset;

            for (int x = 0; x < width; x++)
            {
                int offset = rowOffset + x * 4;
                byte alpha = rgba[offset + 3];
                float originalR = rgba[offset] * (1f / 255f);
                float originalG = rgba[offset + 1] * (1f / 255f);
                float originalB = rgba[offset + 2] * (1f / 255f);

                float r = originalR;
                float g = originalG;
                float b = originalB;
                ApplyBase(ref r, ref g, ref b, adjustments, curveLuts, curveOutput);

                // 邻域亮度取原始像素（上一行/当前行副本/下一行未处理），避免已写回结果污染梯度
                float luma = ColorMath.Luma(r, g, b);
                float sum = 0f;
                int count = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int sampleY = Math.Clamp(y + dy, 0, height - 1);
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int sampleX = Math.Clamp(x + dx, 0, width - 1);
                        float sampleLuma = sampleY < y
                            ? RowLuma(previousRow, sampleX)
                            : sampleY == y
                                ? RowLuma(currentRow, sampleX)
                                : RowLuma(rgba, nextRowOffset, sampleX);
                        sum += sampleLuma;
                        count++;
                    }
                }

                float detail = (luma - sum / count) * adjustments.Clarity * 0.8f;
                r += detail;
                g += detail;
                b += detail;

                ApplyVignetteAndGrain(ref r, ref g, ref b, x, y, width, height, adjustments);

                rgba[offset] = ColorMath.ToByte(originalR + (r - originalR) * blend);
                rgba[offset + 1] = ColorMath.ToByte(originalG + (g - originalG) * blend);
                rgba[offset + 2] = ColorMath.ToByte(originalB + (b - originalB) * blend);
                rgba[offset + 3] = alpha;
            }

            (previousRow, currentRow) = (currentRow, previousRow);
        }
    }

    private static float RowLuma(byte[] row, int x)
    {
        int offset = x * 4;
        return ColorMath.Luma(row[offset] * (1f / 255f), row[offset + 1] * (1f / 255f), row[offset + 2] * (1f / 255f));
    }

    private static float RowLuma(byte[] rgba, int rowOffset, int x)
    {
        int offset = rowOffset + x * 4;
        return ColorMath.Luma(rgba[offset] * (1f / 255f), rgba[offset + 1] * (1f / 255f), rgba[offset + 2] * (1f / 255f));
    }

    private static void ApplyBase(
        ref float r,
        ref float g,
        ref float b,
        ColorAdjustments adjustments,
        CurveLuts? curveLuts,
        Span<float> curveOutput = default)
    {
        float exposureFactor = MathF.Pow(2f, adjustments.Exposure);
        float wbR = (1f + 0.22f * adjustments.Temperature) * (1f + 0.05f * adjustments.Tint);
        float wbG = 1f - 0.15f * adjustments.Tint;
        float wbB = (1f - 0.22f * adjustments.Temperature) * (1f + 0.05f * adjustments.Tint);

        // 白平衡 + 曝光：亮度按倍率放大，超出范围直接钳制（首版不做高光恢复）
        r = ColorMath.Clamp01(r * wbR * exposureFactor);
        g = ColorMath.Clamp01(g * wbG * exposureFactor);
        b = ColorMath.Clamp01(b * wbB * exposureFactor);

        float luma = ColorMath.Luma(r, g, b);
        if (adjustments.Shadows != 0f)
        {
            float mask = (1f - luma) * (1f - luma);
            float delta = adjustments.Shadows * 0.35f * mask;
            r += delta * (1f - r);
            g += delta * (1f - g);
            b += delta * (1f - b);
        }

        if (adjustments.Highlights != 0f)
        {
            float mask = luma * luma;
            float factor = 1f + adjustments.Highlights * 0.5f * mask;
            r *= factor;
            g *= factor;
            b *= factor;
        }

        r = ColorMath.Clamp01(r);
        g = ColorMath.Clamp01(g);
        b = ColorMath.Clamp01(b);

        float contrastFactor = adjustments.Contrast >= 0f
            ? 1f + adjustments.Contrast
            : 1f + adjustments.Contrast * 0.8f;
        float pivot = adjustments.Pivot;
        r = ColorMath.Clamp01((r - pivot) * contrastFactor + pivot);
        g = ColorMath.Clamp01((g - pivot) * contrastFactor + pivot);
        b = ColorMath.Clamp01((b - pivot) * contrastFactor + pivot);

        if (adjustments.Saturation != 0f || adjustments.Vibrance != 0f)
        {
            luma = ColorMath.Luma(r, g, b);
            float max = MathF.Max(r, MathF.Max(g, b));
            float min = MathF.Min(r, MathF.Min(g, b));
            float chroma = ColorMath.Clamp01(max - min);
            float saturationFactor = Math.Clamp(
                1f + adjustments.Saturation + adjustments.Vibrance * (1f - chroma) * 0.5f,
                0f,
                2.5f);
            r = ColorMath.Clamp01(luma + (r - luma) * saturationFactor);
            g = ColorMath.Clamp01(luma + (g - luma) * saturationFactor);
            b = ColorMath.Clamp01(luma + (b - luma) * saturationFactor);
        }

        if (curveLuts is not null)
        {
            // stackalloc 缓冲由调用方提供；普通行处理路径在内部自行分配
            if (curveOutput.Length < 3)
            {
                Span<float> local = stackalloc float[3];
                curveLuts.ApplyToRgb(r, g, b, local);
                r = local[0];
                g = local[1];
                b = local[2];
            }
            else
            {
                curveLuts.ApplyToRgb(r, g, b, curveOutput);
                r = curveOutput[0];
                g = curveOutput[1];
                b = curveOutput[2];
            }
        }
    }

    private static void ApplyVignetteAndGrain(
        ref float r,
        ref float g,
        ref float b,
        int x,
        int y,
        int width,
        int height,
        ColorAdjustments adjustments)
    {
        if (adjustments.Vignette != 0f)
        {
            float radius = ColorMath.NormalizedRadius(x, y, width, height);
            float mask = ColorMath.SmoothStep(0.55f, 1f, radius);
            float factor = 1f + adjustments.Vignette * 0.6f * mask;
            r *= factor;
            g *= factor;
            b *= factor;
        }

        if (adjustments.Grain > 0f)
        {
            float noise = ColorMath.HashNoise(x, y) * adjustments.Grain * 0.08f;
            r += noise;
            g += noise;
            b += noise;
        }
    }

    private static float Finite(float value, float fallback = 0f)
    {
        return float.IsFinite(value) ? value : fallback;
    }

    private static void ValidateArguments(byte[] rgba, int width, int height, float strength)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "图像宽高必须为正数。");
        }

        long expected = (long)width * height * 4;
        if (rgba.Length < expected)
        {
            throw new ArgumentException($"RGBA 缓冲区过小：需要 {expected} 字节，实际 {rgba.Length} 字节。", nameof(rgba));
        }

        if (!float.IsFinite(strength) || strength < 0f || strength > 1f)
        {
            throw new ArgumentOutOfRangeException(nameof(strength), strength, "调色强度必须位于 0..1。");
        }
    }
}

internal static class FloatExtensions
{
    public static float Clamp(this float value, float min, float max)
    {
        if (float.IsNaN(value))
        {
            return min;
        }

        return value < min ? min : value > max ? max : value;
    }
}
