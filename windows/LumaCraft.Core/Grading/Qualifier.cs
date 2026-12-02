using LumaCraft.Core.Imaging;

namespace LumaCraft.Core.Grading;

/// <summary>
/// HSL 限定器（Qualifier）：按色相/饱和度/亮度范围生成 0..1 掩膜，用于局部调色。
///
/// 与 <see cref="LumaCraft.Core.Imaging.LocalAdjustment"/> 的颜色范围不同，这里面向专业调色：
/// 用户可自由指定色相中心/半宽、饱和度与亮度上下界，并分别设置羽化。
/// 每个维度独立平滑后相乘，得到柔和的三维选择区。
///
/// 近似说明：掩膜基于 HSV/Rec.709 亮度，非感知均匀色彩空间；不承诺与 DaVinci 的
/// HSL 限定器逐像素一致。
/// </summary>
public sealed record Qualifier
{
    /// <summary>色相中心 0..360。</summary>
    public float HueCenter { get; init; }

    /// <summary>色相半宽 0..180；180 表示全色相。</summary>
    public float HueRange { get; init; } = 30f;

    /// <summary>色相羽化 0..90 度。</summary>
    public float HueFeather { get; init; } = 10f;

    public float SaturationMin { get; init; }

    public float SaturationMax { get; init; } = 1f;

    public float SaturationFeather { get; init; } = 0.05f;

    public float LumaMin { get; init; }

    public float LumaMax { get; init; } = 1f;

    public float LumaFeather { get; init; } = 0.05f;

    public bool Invert { get; init; }

    public Qualifier Sanitized()
    {
        float satMin = Math.Min(Finite(SaturationMin, 0f), Finite(SaturationMax, 1f)).Clamp(0f, 1f);
        float satMax = Math.Max(Finite(SaturationMin, 0f), Finite(SaturationMax, 1f)).Clamp(0f, 1f);
        float lumaMin = Math.Min(Finite(LumaMin, 0f), Finite(LumaMax, 1f)).Clamp(0f, 1f);
        float lumaMax = Math.Max(Finite(LumaMin, 0f), Finite(LumaMax, 1f)).Clamp(0f, 1f);
        return this with
        {
            HueCenter = ((Finite(HueCenter, 0f) % 360f) + 360f) % 360f,
            HueRange = Finite(HueRange, 30f).Clamp(0f, 180f),
            HueFeather = Finite(HueFeather, 10f).Clamp(0f, 90f),
            SaturationMin = satMin,
            SaturationMax = satMax,
            SaturationFeather = Finite(SaturationFeather, 0.05f).Clamp(0f, 1f),
            LumaMin = lumaMin,
            LumaMax = lumaMax,
            LumaFeather = Finite(LumaFeather, 0.05f).Clamp(0f, 1f)
        };
    }

    /// <summary>全色相、全饱和、全亮度且无羽化时视为“选择所有像素”。</summary>
    public bool IsFullRange()
    {
        Qualifier safe = Sanitized();
        return safe.HueRange >= 180f &&
               safe.SaturationMin <= 0f && safe.SaturationMax >= 1f &&
               safe.LumaMin <= 0f && safe.LumaMax >= 1f;
    }

    /// <summary>
    /// 生成掩膜（不修改像素）。掩膜长度 = width × height，值域 0..1。
    /// 大图按行并行；取消时抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    public float[] BuildMask(
        byte[] rgba,
        int width,
        int height,
        CancellationToken cancellationToken = default)
    {
        ValidateSize(rgba, width, height);
        Qualifier safe = Sanitized();
        var mask = new float[width * height];
        cancellationToken.ThrowIfCancellationRequested();

        var options = new ParallelOptions { CancellationToken = cancellationToken };
        Parallel.For(0, height, options, y =>
        {
            int rowOffset = y * width * 4;
            int maskOffset = y * width;
            for (int x = 0; x < width; x++)
            {
                int offset = rowOffset + x * 4;
                float r = rgba[offset] * (1f / 255f);
                float g = rgba[offset + 1] * (1f / 255f);
                float b = rgba[offset + 2] * (1f / 255f);

                float hueWeight = HueWeight(ColorMath.HueDegrees(r, g, b), safe);
                float saturationWeight = BandWeight(
                    ColorMath.Saturation(r, g, b), safe.SaturationMin, safe.SaturationMax, safe.SaturationFeather, foldInside: false);
                float lumaWeight = BandWeight(
                    ColorMath.Luma(r, g, b), safe.LumaMin, safe.LumaMax, safe.LumaFeather, foldInside: false);
                float combined = hueWeight * saturationWeight * lumaWeight;
                mask[maskOffset + x] = safe.Invert ? 1f - combined : combined;
            }
        });

        return mask;
    }

    /// <summary>把掩膜转换为 RGBA 灰度预览（白色 = 选中）。</summary>
    public byte[] BuildMaskPreviewRgba(
        byte[] rgba,
        int width,
        int height,
        CancellationToken cancellationToken = default)
    {
        float[] mask = BuildMask(rgba, width, height, cancellationToken);
        var preview = new byte[mask.Length * 4];
        for (int i = 0; i < mask.Length; i++)
        {
            byte gray = ColorMath.ToByte(mask[i]);
            int offset = i * 4;
            preview[offset] = gray;
            preview[offset + 1] = gray;
            preview[offset + 2] = gray;
            preview[offset + 3] = 255;
        }

        return preview;
    }

    private static float HueWeight(float hue, Qualifier qualifier)
    {
        // 全色相范围应包含无彩色（灰色）；饱和度范围会另行过滤
        if (qualifier.HueRange >= 180f)
        {
            return 1f;
        }

        if (hue < 0f)
        {
            return 0f;
        }

        float distance = ColorMath.HueDistance(hue, qualifier.HueCenter);
        if (distance <= qualifier.HueRange)
        {
            return 1f;
        }

        if (qualifier.HueFeather <= 0.0001f)
        {
            return 0f;
        }

        return 1f - ColorMath.SmoothStep(
            qualifier.HueRange, qualifier.HueRange + qualifier.HueFeather, distance);
    }

    /// <summary>
    /// 区间权重。羽化向区间外侧扩展，保证 min/max 端点本身权重为 1
    /// （foldInside=true 时改为向内折叠，用于亮度带宽的柔和过渡）。
    /// </summary>
    private static float BandWeight(float value, float min, float max, float feather, bool foldInside)
    {
        if (foldInside)
        {
            float lowInside = ColorMath.SmoothStep(min, min + feather, value);
            float highInside = 1f - ColorMath.SmoothStep(max - feather, max, value);
            return lowInside * highInside;
        }

        float low = feather <= 0.0001f
            ? (value >= min ? 1f : 0f)
            : ColorMath.SmoothStep(min - feather, min, value);
        float high = feather <= 0.0001f
            ? (value <= max ? 1f : 0f)
            : 1f - ColorMath.SmoothStep(max, max + feather, value);
        return low * high;
    }

    private static float Finite(float value, float fallback)
    {
        return float.IsFinite(value) ? value : fallback;
    }

    private static void ValidateSize(ReadOnlySpan<byte> rgba, int width, int height)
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

        if ((long)width * height > Array.MaxLength)
        {
            throw new ArgumentException("图像像素过多，无法生成掩膜。");
        }
    }
}
