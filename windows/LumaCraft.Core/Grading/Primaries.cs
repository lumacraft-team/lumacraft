using LumaCraft.Core.Imaging;

namespace LumaCraft.Core.Grading;

/// <summary>
/// 主调色参数：色温、色调、曝光、对比度、轴心、饱和度、色相。
///
/// 与 <see cref="ColorWheels"/> 叠加使用：典型顺序为先色轮（Lift/Gamma/Gain/Offset），
/// 再主调色，最后全局 <see cref="ColorAdjustments"/> 与曲线。全部为近似实现，
/// 首版 sRGB/Rec.709，不做 HDR/P3。
/// </summary>
public sealed record Primaries
{
    /// <summary>色温 -1（冷）..1（暖），经验 RGB 增益，未逐机型标定。</summary>
    public float Temperature { get; init; }

    /// <summary>色调 -1（绿）..1（品红）。</summary>
    public float Tint { get; init; }

    /// <summary>曝光 EV，-5..5。</summary>
    public float Exposure { get; init; }

    /// <summary>对比度 -1..1。</summary>
    public float Contrast { get; init; }

    /// <summary>对比度轴心 0.05..0.95。</summary>
    public float Pivot { get; init; } = 0.5f;

    /// <summary>饱和度 -1..1。</summary>
    public float Saturation { get; init; }

    /// <summary>色相旋转 -180..180 度。</summary>
    public float HueDegrees { get; init; }

    public static Primaries Neutral { get; } = new();

    public Primaries Sanitized()
    {
        return new Primaries
        {
            Temperature = Finite(Temperature).Clamp(-1f, 1f),
            Tint = Finite(Tint).Clamp(-1f, 1f),
            Exposure = Finite(Exposure).Clamp(-5f, 5f),
            Contrast = Finite(Contrast).Clamp(-1f, 1f),
            Pivot = Finite(Pivot, 0.5f).Clamp(0.05f, 0.95f),
            Saturation = Finite(Saturation).Clamp(-1f, 1f),
            HueDegrees = Finite(HueDegrees).Clamp(-180f, 180f)
        };
    }

    public bool IsIdentity()
    {
        return Temperature == 0f && Tint == 0f && Exposure == 0f &&
               Contrast == 0f && Saturation == 0f && HueDegrees == 0f;
    }

    /// <summary>
    /// 对 RGBA8888 像素就地应用主调色。Strength 与原始像素混合（0 = 不变）。
    /// </summary>
    public static void ApplyToRgbaBytes(
        byte[] rgba,
        int width,
        int height,
        Primaries primaries,
        float strength = 1f,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        ArgumentNullException.ThrowIfNull(primaries);
        Validate(rgba, width, height, strength);

        Primaries safe = primaries.Sanitized();
        float blend = Math.Clamp(strength, 0f, 1f);
        if (safe.IsIdentity() || blend <= 0f)
        {
            return;
        }

        float exposureFactor = MathF.Pow(2f, safe.Exposure);
        float wbR = (1f + 0.22f * safe.Temperature) * (1f + 0.05f * safe.Tint);
        float wbG = 1f - 0.15f * safe.Tint;
        float wbB = (1f - 0.22f * safe.Temperature) * (1f + 0.05f * safe.Tint);
        float contrastFactor = safe.Contrast >= 0f ? 1f + safe.Contrast : 1f + safe.Contrast * 0.8f;
        float saturationFactor = Math.Clamp(1f + safe.Saturation, 0f, 2f);
        bool rotateHue = safe.HueDegrees != 0f;

        cancellationToken.ThrowIfCancellationRequested();
        var options = new ParallelOptions { CancellationToken = cancellationToken };
        Parallel.For(0, height, options, y =>
        {
            Span<float> rotated = stackalloc float[3];
            int rowOffset = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int offset = rowOffset + x * 4;
                byte alpha = rgba[offset + 3];
                float originalR = rgba[offset] * (1f / 255f);
                float originalG = rgba[offset + 1] * (1f / 255f);
                float originalB = rgba[offset + 2] * (1f / 255f);

                float r = ColorMath.Clamp01(originalR * wbR * exposureFactor);
                float g = ColorMath.Clamp01(originalG * wbG * exposureFactor);
                float b = ColorMath.Clamp01(originalB * wbB * exposureFactor);

                r = ColorMath.Clamp01((r - safe.Pivot) * contrastFactor + safe.Pivot);
                g = ColorMath.Clamp01((g - safe.Pivot) * contrastFactor + safe.Pivot);
                b = ColorMath.Clamp01((b - safe.Pivot) * contrastFactor + safe.Pivot);

                if (safe.Saturation != 0f)
                {
                    float luma = ColorMath.Luma(r, g, b);
                    r = ColorMath.Clamp01(luma + (r - luma) * saturationFactor);
                    g = ColorMath.Clamp01(luma + (g - luma) * saturationFactor);
                    b = ColorMath.Clamp01(luma + (b - luma) * saturationFactor);
                }

                if (rotateHue)
                {
                    ColorMath.ApplyHueRotation(r, g, b, safe.HueDegrees, rotated);
                    r = rotated[0];
                    g = rotated[1];
                    b = rotated[2];
                }

                rgba[offset] = ColorMath.ToByte(originalR + (r - originalR) * blend);
                rgba[offset + 1] = ColorMath.ToByte(originalG + (g - originalG) * blend);
                rgba[offset + 2] = ColorMath.ToByte(originalB + (b - originalB) * blend);
                rgba[offset + 3] = alpha;
            }
        });
    }

    private static float Finite(float value, float fallback = 0f)
    {
        return float.IsFinite(value) ? value : fallback;
    }

    private static void Validate(byte[] rgba, int width, int height, float strength)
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
            throw new ArgumentOutOfRangeException(nameof(strength), strength, "主调色强度必须位于 0..1。");
        }
    }
}
