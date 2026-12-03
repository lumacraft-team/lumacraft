using LumaCraft.Core.Imaging;

namespace LumaCraft.Core.Grading;

/// <summary>
/// DaVinci 风格 HSL 颜色曲线：横轴不是 RGB 通道值，而是色相/饱和度/亮度。
///
/// - Hue vs Hue：按输入色相改色相（换色）；
/// - Hue vs Sat：按输入色相调饱和度；
/// - Hue vs Lum：按输入色相调亮度；
/// - Lum vs Sat：按输入亮度调饱和度；
/// - Sat vs Lum：按输入饱和度调亮度。
///
/// 颜色曲线使用与 RGB 曲线相同的单调插值文本（"x,y;x,y"，0..1），
/// Hue vs Hue 的中性曲线是 y=x，其余四条的中性曲线是 y=0.5。
/// 首版在 HSV 空间近似实现，不做 HDR/P3 色彩管理，不承诺与 DaVinci 逐像素一致。
/// </summary>
public sealed record HslCurves
{
    public const string HueNeutralText = CurveText.IdentityText;
    public const string FactorNeutralText = "0,0.5;1,0.5";

    public string HueVsHue { get; init; } = HueNeutralText;

    public string HueVsSat { get; init; } = FactorNeutralText;

    public string HueVsLum { get; init; } = FactorNeutralText;

    public string LumVsSat { get; init; } = FactorNeutralText;

    public string SatVsLum { get; init; } = FactorNeutralText;

    public static HslCurves Neutral { get; } = new();

    /// <summary>5 条曲线是否全部为中性（非法文本按非中性处理，避免静默丢弃）。</summary>
    public bool IsIdentity()
    {
        return IsHueIdentity(HueVsHue) &&
               IsFactorNeutral(HueVsSat) &&
               IsFactorNeutral(HueVsLum) &&
               IsFactorNeutral(LumVsSat) &&
               IsFactorNeutral(SatVsLum);
    }

    /// <summary>对 RGBA8888 像素就地应用颜色曲线；strength 为 0..1 与原始像素混合。</summary>
    public void ApplyToRgbaBytes(
        byte[] rgba,
        int width,
        int height,
        float strength = 1f,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "图像宽高必须为正数。");
        }

        long expected = (long)width * height * 4;
        if (rgba.Length < expected)
        {
            throw new ArgumentException(
                $"RGBA 缓冲区过小：需要 {expected} 字节，实际 {rgba.Length} 字节。",
                nameof(rgba));
        }

        float blend = float.IsFinite(strength) ? Math.Clamp(strength, 0f, 1f) : 0f;
        if (blend <= 0f || IsIdentity())
        {
            return;
        }

        float[] hueMap = BuildLut(ParseOrNeutral(HueVsHue, hueMode: true));
        float[] hueSat = BuildFactorLut(ParseOrNeutral(HueVsSat, hueMode: false));
        float[] hueLum = BuildFactorLut(ParseOrNeutral(HueVsLum, hueMode: false));
        float[] lumSat = BuildFactorLut(ParseOrNeutral(LumVsSat, hueMode: false));
        float[] satLum = BuildFactorLut(ParseOrNeutral(SatVsLum, hueMode: false));

        cancellationToken.ThrowIfCancellationRequested();
        var options = new ParallelOptions { CancellationToken = cancellationToken };
        Parallel.For(0, height, options, y =>
        {
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int offset = row + x * 4;
                byte alpha = rgba[offset + 3];
                float r = rgba[offset] / 255f;
                float g = rgba[offset + 1] / 255f;
                float b = rgba[offset + 2] / 255f;

                RgbToHsv(r, g, b, out float h, out float s, out float v);
                float luma = ColorMath.Luma(r, g, b);

                int hueBin = ToBin(h);
                int lumaBin = ToBin(luma);
                int satBin = ToBin(s);

                // 所有选择器都用输入值，避免曲线顺序影响结果。
                float targetHue = hueMap[hueBin];
                float hueDelta = targetHue - h;
                if (hueDelta > 0.5f)
                {
                    hueDelta -= 1f;
                }
                else if (hueDelta < -0.5f)
                {
                    hueDelta += 1f;
                }

                float newHue = WrapHue(h + hueDelta);
                float newSat = Math.Clamp(s * hueSat[hueBin] * lumSat[lumaBin], 0f, 1f);
                float newVal = Math.Clamp(v * hueLum[hueBin] * satLum[satBin], 0f, 1f);

                HsvToRgb(newHue, newSat, newVal, out float nr, out float ng, out float nb);
                if (blend < 1f)
                {
                    nr = r + (nr - r) * blend;
                    ng = g + (ng - g) * blend;
                    nb = b + (nb - b) * blend;
                }

                rgba[offset] = ToByte(nr);
                rgba[offset + 1] = ToByte(ng);
                rgba[offset + 2] = ToByte(nb);
                rgba[offset + 3] = alpha;
            }

            if ((y & 63) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        });
    }

    /// <summary>中性文本：Hue vs Hue 为对角线，其余为 0.5 水平线。</summary>
    public static string NeutralText(string mode)
    {
        return string.Equals(mode, "HueVsHue", StringComparison.OrdinalIgnoreCase)
            ? HueNeutralText
            : FactorNeutralText;
    }

    private static bool IsHueIdentity(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        return CurveText.TryParse(text, out Curve curve, out _) && curve.IsIdentity();
    }

    private static bool IsFactorNeutral(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!CurveText.TryParse(text, out Curve curve, out _))
        {
            return false;
        }

        foreach (CurvePoint point in curve.ControlPoints)
        {
            if (MathF.Abs(point.Y - 0.5f) > 1e-4f)
            {
                return false;
            }
        }

        return true;
    }

    private static Curve ParseOrNeutral(string? text, bool hueMode)
    {
        if (!string.IsNullOrWhiteSpace(text) && CurveText.TryParse(text, out Curve parsed, out _))
        {
            return parsed;
        }

        return hueMode
            ? Curve.Identity
            : Curve.FromPairs((0f, 0.5f), (1f, 0.5f));
    }

    private static float[] BuildLut(Curve curve)
    {
        var values = new float[256];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = curve.Sample(i / (float)(values.Length - 1));
        }

        return values;
    }

    private static float[] BuildFactorLut(Curve curve)
    {
        float[] sampled = BuildLut(curve);
        for (int i = 0; i < sampled.Length; i++)
        {
            // 0.5 为中性；0..1 映射到 0..2 倍。
            sampled[i] = Math.Clamp(1f + (sampled[i] - 0.5f) * 2f, 0f, 2f);
        }

        return sampled;
    }

    private static int ToBin(float value)
    {
        int index = (int)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f, MidpointRounding.AwayFromZero);
        return Math.Clamp(index, 0, 255);
    }

    private static float WrapHue(float hue)
    {
        hue %= 1f;
        return hue < 0f ? hue + 1f : hue;
    }

    private static void RgbToHsv(float r, float g, float b, out float h, out float s, out float v)
    {
        float max = MathF.Max(r, MathF.Max(g, b));
        float min = MathF.Min(r, MathF.Min(g, b));
        float delta = max - min;
        v = max;
        s = max <= 1e-6f ? 0f : delta / max;

        if (delta <= 1e-6f)
        {
            h = 0f;
            return;
        }

        if (max == r)
        {
            h = (g - b) / delta;
            if (h < 0f)
            {
                h += 6f;
            }
        }
        else if (max == g)
        {
            h = (b - r) / delta + 2f;
        }
        else
        {
            h = (r - g) / delta + 4f;
        }

        h /= 6f;
    }

    private static void HsvToRgb(float h, float s, float v, out float r, out float g, out float b)
    {
        if (s <= 1e-6f)
        {
            r = g = b = v;
            return;
        }

        float hh = WrapHue(h) * 6f;
        int sector = (int)MathF.Floor(hh);
        float f = hh - sector;
        float p = v * (1f - s);
        float q = v * (1f - s * f);
        float t = v * (1f - s * (1f - f));

        (r, g, b) = sector switch
        {
            0 => (v, t, p),
            1 => (q, v, p),
            2 => (p, v, t),
            3 => (p, q, v),
            4 => (t, p, v),
            _ => (v, p, q)
        };
    }

    private static byte ToByte(float value)
    {
        if (!float.IsFinite(value) || value <= 0f)
        {
            return 0;
        }

        if (value >= 1f)
        {
            return 255;
        }

        return (byte)MathF.Round(value * 255f, MidpointRounding.AwayFromZero);
    }
}
