namespace LumaCraft.Core.Imaging;

/// <summary>
/// 颜色数学工具（与 Android shared/color/ColorMath.kt 行为对齐）。
///
/// 所有函数按 sRGB/Rec.709 的 0..1 归一化值处理；NaN/Inf 一律钳制到安全值，
/// 保证单个坏像素不会污染整张图或让调色结果出现脏数据。
/// 首版不做 HDR/P3/色彩管理，仅做显示空间近似调色。
/// </summary>
public static class ColorMath
{
    public const float LumaR = 0.2126f;
    public const float LumaG = 0.7152f;
    public const float LumaB = 0.0722f;

    /// <summary>Rec.709 亮度。</summary>
    public static float Luma(float r, float g, float b)
    {
        return LumaR * r + LumaG * g + LumaB * b;
    }

    /// <summary>钳制到 [0,1]；NaN 按 0 处理（宁可不变色，也不传播 NaN）。</summary>
    public static float Clamp01(float value)
    {
        if (float.IsNaN(value))
        {
            return 0f;
        }

        return value <= 0f ? 0f : value >= 1f ? 1f : value;
    }

    /// <summary>区间钳制；NaN 返回下界。</summary>
    public static float Clamp(float value, float min, float max)
    {
        if (float.IsNaN(value))
        {
            return min;
        }

        return value < min ? min : value > max ? max : value;
    }

    public static float Lerp(float a, float b, float t) => a + (b - a) * t;

    /// <summary>
    /// 平滑阶跃。edge0 与 edge1 相等时退化为硬阈值；
    /// 支持 edge1 &lt; edge0（反向渐变），内部自动交换。
    /// </summary>
    public static float SmoothStep(float edge0, float edge1, float x)
    {
        if (float.IsNaN(x))
        {
            return 0f;
        }

        if (edge0 == edge1)
        {
            return x >= edge1 ? 1f : 0f;
        }

        float low = MathF.Min(edge0, edge1);
        float high = MathF.Max(edge0, edge1);
        float t = Clamp01((x - low) / (high - low));
        float smooth = t * t * (3f - 2f * t);
        return edge1 >= edge0 ? smooth : 1f - smooth;
    }

    /// <summary>Rec.709 电光转换（线性光 → 编码值），Log 还原路径使用。</summary>
    public static float Rec709Encode(float linear)
    {
        float value = Clamp01(linear);
        if (value <= 0f)
        {
            return 0f;
        }

        if (value >= 1f)
        {
            return 1f;
        }

        return value <= 0.0031308f
            ? value * 12.92f
            : Clamp01(1.055f * MathF.Pow(value, 1f / 2.4f) - 0.055f);
    }

    /// <summary>8 位量化：四舍五入并做越界防御。</summary>
    public static byte ToByte(float value)
    {
        float clamped = Clamp01(value);
        return (byte)MathF.Round(clamped * 255f, MidpointRounding.AwayFromZero);
    }

    /// <summary>把浮点 RGB 写入 RGBA 字节缓冲的指定偏移（alpha 由调用方保留）。</summary>
    public static void WriteRgba(Span<byte> rgba, int offset, byte alpha, float r, float g, float b)
    {
        rgba[offset] = ToByte(r);
        rgba[offset + 1] = ToByte(g);
        rgba[offset + 2] = ToByte(b);
        rgba[offset + 3] = alpha;
    }

    /// <summary>RGB → HSL 色相（0..360）；无彩色返回 -1。</summary>
    public static float HueDegrees(float r, float g, float b)
    {
        float max = MathF.Max(r, MathF.Max(g, b));
        float min = MathF.Min(r, MathF.Min(g, b));
        float delta = max - min;
        if (delta <= 1e-6f)
        {
            return -1f;
        }

        float hue;
        if (max == r)
        {
            hue = 60f * (((g - b) / delta) % 6f);
        }
        else if (max == g)
        {
            hue = 60f * (((b - r) / delta) + 2f);
        }
        else
        {
            hue = 60f * (((r - g) / delta) + 4f);
        }

        return ((hue % 360f) + 360f) % 360f;
    }

    /// <summary>HSV 饱和度（0..1）。</summary>
    public static float Saturation(float r, float g, float b)
    {
        float max = MathF.Max(r, MathF.Max(g, b));
        float min = MathF.Min(r, MathF.Min(g, b));
        if (max <= 1e-6f)
        {
            return 0f;
        }

        return Clamp01((max - min) / max);
    }

    /// <summary>两个色相角之间的最短距离（0..180）。</summary>
    public static float HueDistance(float a, float b)
    {
        float diff = MathF.Abs(a - b) % 360f;
        return diff > 180f ? 360f - diff : diff;
    }

    /// <summary>
    /// 确定性噪声：相同坐标始终得到相同值（颗粒效果逐帧稳定，便于测试）。
    /// 返回 -1..1。
    /// </summary>
    public static float HashNoise(int x, int y)
    {
        unchecked
        {
            int h = x * 374761393 + y * 668265263;
            h = (h ^ (int)((uint)h >> 13)) * 1274126177;
            int bits = (h ^ (int)((uint)h >> 16)) & 0xFFFF;
            return bits / 32767.5f - 1f;
        }
    }

    /// <summary>像素中心到画面中心的归一化半径（中心 0，角落约 1），用于暗角。</summary>
    public static float NormalizedRadius(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return 0f;
        }

        float dx = (x + 0.5f) / width * 2f - 1f;
        float dy = (y + 0.5f) / height * 2f - 1f;
        return MathF.Sqrt(dx * dx + dy * dy) / MathF.Sqrt(2f);
    }

    /// <summary>
    /// YIQ 色相旋转。相比 HSV 往返转换，YIQ 是线性矩阵运算，逐像素处理无断崖；
    /// 角度单位为度，结果写入 outValues[0..2]。
    /// </summary>
    public static void ApplyHueRotation(float r, float g, float b, float degrees, Span<float> outValues)
    {
        if (outValues.Length < 3)
        {
            throw new ArgumentException("输出缓冲至少需要 3 个元素。", nameof(outValues));
        }

        float radians = degrees * (MathF.PI / 180f);
        float cos = MathF.Cos(radians);
        float sin = MathF.Sin(radians);
        float y = 0.299f * r + 0.587f * g + 0.114f * b;
        float i = 0.596f * r - 0.274f * g - 0.322f * b;
        float q = 0.211f * r - 0.523f * g + 0.312f * b;
        float i2 = i * cos - q * sin;
        float q2 = i * sin + q * cos;
        outValues[0] = Clamp01(y + 0.956f * i2 + 0.621f * q2);
        outValues[1] = Clamp01(y - 0.272f * i2 - 0.647f * q2);
        outValues[2] = Clamp01(y - 1.106f * i2 + 1.703f * q2);
    }
}
