using LumaCraft.Core.Imaging;

namespace LumaCraft.Core.Grading;

/// <summary>
/// 单个色轮通道：R/G/B + Master，取值 -1..1，0 为中性。
/// Master 同时叠加到三通道，用于整体提亮/压暗。
/// </summary>
public readonly record struct ColorWheelValue(float Red, float Green, float Blue, float Master)
{
    public static ColorWheelValue Neutral => default;

    public ColorWheelValue Sanitized()
    {
        return new ColorWheelValue(
            Finite(Red),
            Finite(Green),
            Finite(Blue),
            Finite(Master));
    }

    public bool IsNeutral()
    {
        return Red == 0f && Green == 0f && Blue == 0f && Master == 0f;
    }

    public ColorWheelValue Reset() => Neutral;

    private static float Finite(float value)
    {
        return float.IsFinite(value) ? Math.Clamp(value, -1f, 1f) : 0f;
    }
}

/// <summary>
/// 四向色轮：Lift / Gamma / Gain / Offset，均含 RGB + Master。
///
/// 近似 ASC CDL 实现（每个通道）：
/// <c>out = clamp(in * slope + offset, 0, 1) ^ power</c>
/// - Gain → slope（乘性）；
/// - Lift / Offset → offset（加性，权重不同）；
/// - Gamma → power（正向提亮中间调）；
/// - Master 按权重叠加到三通道。
///
/// 这是面向桌面/移动一致的近似实现，不追求与 DaVinci/ASC CDL 逐像素一致；
/// 首版 sRGB/Rec.709，不做 HDR/P3 色彩管理。
/// </summary>
public sealed record ColorWheels
{
    public ColorWheelValue Lift { get; init; }

    public ColorWheelValue Gamma { get; init; }

    public ColorWheelValue Gain { get; init; }

    public ColorWheelValue Offset { get; init; }

    public static ColorWheels Neutral { get; } = new();

    public ColorWheels Sanitized()
    {
        return new ColorWheels
        {
            Lift = Lift.Sanitized(),
            Gamma = Gamma.Sanitized(),
            Gain = Gain.Sanitized(),
            Offset = Offset.Sanitized()
        };
    }

    public bool IsIdentity()
    {
        return Lift.IsNeutral() && Gamma.IsNeutral() && Gain.IsNeutral() && Offset.IsNeutral();
    }

    public ColorWheels Reset() => Neutral;

    /// <summary>
    /// 对 RGBA8888 像素就地应用四向色轮。Strength 与原始像素混合（0 = 不变）。
    /// 大图按行并行；取消时抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    public static void ApplyToRgbaBytes(
        byte[] rgba,
        int width,
        int height,
        ColorWheels wheels,
        float strength = 1f,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        ArgumentNullException.ThrowIfNull(wheels);
        Validate(rgba, width, height, strength);

        ColorWheels safe = wheels.Sanitized();
        float blend = Math.Clamp(strength, 0f, 1f);
        if (safe.IsIdentity() || blend <= 0f)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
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

                float r = CdlChannel(originalR, 0, safe);
                float g = CdlChannel(originalG, 1, safe);
                float b = CdlChannel(originalB, 2, safe);

                rgba[offset] = ColorMath.ToByte(originalR + (r - originalR) * blend);
                rgba[offset + 1] = ColorMath.ToByte(originalG + (g - originalG) * blend);
                rgba[offset + 2] = ColorMath.ToByte(originalB + (b - originalB) * blend);
                rgba[offset + 3] = alpha;
            }
        });
    }

    /// <summary>单通道近似 CDL。正 gamma 提亮中间调，负 gamma 压暗。</summary>
    public static float CdlChannel(float value, int channel, ColorWheels wheels)
    {
        ArgumentNullException.ThrowIfNull(wheels);
        float lift = ChannelValue(wheels.Lift, channel);
        float gamma = ChannelValue(wheels.Gamma, channel);
        float gain = ChannelValue(wheels.Gain, channel);
        float offset = ChannelValue(wheels.Offset, channel);

        float slope = 1f + gain * 0.7f;
        float add = lift * 0.25f + offset * 0.15f;
        float power = 1f / (1f + gamma * 0.9f);
        float scaled = ColorMath.Clamp01(value * slope + add);
        return MathF.Pow(scaled, power);
    }

    private static float ChannelValue(ColorWheelValue wheel, int channel)
    {
        float baseValue = channel switch
        {
            0 => wheel.Red,
            1 => wheel.Green,
            _ => wheel.Blue
        };

        return Math.Clamp(baseValue + wheel.Master, -2f, 2f);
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
            throw new ArgumentOutOfRangeException(nameof(strength), strength, "色轮强度必须位于 0..1。");
        }
    }
}
