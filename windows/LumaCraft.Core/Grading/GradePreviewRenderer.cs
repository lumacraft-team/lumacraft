using LumaCraft.Core.Imaging;
using LumaCraft.Core.Lut;

namespace LumaCraft.Core.Grading;

/// <summary>
/// 调色预览渲染器：严格按 docs/manual-grading.md 第 3 节的固定顺序处理 RGBA 预览帧。
///
/// 1. 色轮（strength 1）
/// 2. 主调色（strength 1）
/// 3. 曲线（Luma/R/G/B），再应用高光/阴影/自然饱和/清晰度/暗角/颗粒
/// 4. LUT（强度 = LutStrength）
/// 5. 锐化（3×3 反锐化，与 SharpenNode 公式一致）
/// 6. 全局强度混合：out = original + (graded - original) * GlobalStrength
///
/// 降噪/超分按产品约定不在预览中执行（需要 ONNX 模型），但参数会进入自动工作流。
/// 本类只做纯 CPU 计算，不依赖 UI 线程；不修改调用方传入的原始缓冲区。
/// </summary>
public static class GradePreviewRenderer
{
    /// <summary>渲染预览；返回新的 RGBA8888 缓冲区（alpha 与原始帧一致）。</summary>
    public static byte[] Render(
        ReadOnlySpan<byte> originalRgba,
        int width,
        int height,
        GradeState state,
        Lut3D? lut = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "图像宽高必须为正数。");
        }

        long expected = (long)width * height * 4;
        if (originalRgba.Length < expected)
        {
            throw new ArgumentException(
                $"RGBA 缓冲区过小：需要 {expected} 字节，实际 {originalRgba.Length} 字节。",
                nameof(originalRgba));
        }

        cancellationToken.ThrowIfCancellationRequested();
        byte[] source = originalRgba[..(int)expected].ToArray();
        byte[] work = (byte[])source.Clone();

        ColorWheels.ApplyToRgbaBytes(work, width, height, state.Wheels, 1f, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        Primaries.ApplyToRgbaBytes(work, width, height, state.Primaries, 1f, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // 只填高光/阴影/自然饱和/清晰度/暗角/颗粒；曝光/对比/白平衡/饱和/色相由 Primaries 负责，
        // 避免与主调色重复作用。
        var adjustments = new ColorAdjustments
        {
            Highlights = state.Adjustments.Highlights,
            Shadows = state.Adjustments.Shadows,
            Vibrance = state.Adjustments.Vibrance,
            Clarity = state.Adjustments.Clarity,
            Vignette = state.Adjustments.Vignette,
            Grain = state.Adjustments.Grain
        };

        var curves = new CurveSet
        {
            Luma = CurveText.ParseOrIdentity(state.LumaCurve),
            Red = CurveText.ParseOrIdentity(state.RedCurve),
            Green = CurveText.ParseOrIdentity(state.GreenCurve),
            Blue = CurveText.ParseOrIdentity(state.BlueCurve)
        };

        // 与自动工作流节点顺序一致：先曲线，再全局调整。
        // 两次调用分别只启用曲线/调整，避免把两组参数混在一个节点里导致预览与导出顺序不一致。
        ColorAdjustments.ApplyToRgbaBytes(
            work, width, height, ColorAdjustments.Neutral, curves, 1f, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (!adjustments.IsIdentity())
        {
            ColorAdjustments.ApplyToRgbaBytes(
                work, width, height, adjustments, null, 1f, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (!state.Hsl.IsIdentity())
        {
            state.Hsl.ApplyToRgbaBytes(work, width, height, 1f, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (lut is not null && state.LutStrength > 0)
        {
            lut.ApplyToRgbaBytes(
                work,
                width,
                height,
                (float)Math.Clamp(state.LutStrength, 0, 1),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (state.Sharpen > 0)
        {
            ApplySharpen(
                work,
                width,
                height,
                (float)Math.Clamp(state.Sharpen, 0, 5),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }

        ApplyGlobalStrength(work, source, (float)Math.Clamp(state.GlobalStrength, 0, 1), cancellationToken);
        return work;
    }

    /// <summary>与 SharpenNode 一致的 3×3 反锐化（中心 + 四邻域，边缘 clamp 采样）。</summary>
    private static void ApplySharpen(
        byte[] rgba,
        int width,
        int height,
        float amount,
        CancellationToken cancellationToken)
    {
        if (amount <= 0f)
        {
            return;
        }

        byte[] source = (byte[])rgba.Clone();
        float centerWeight = 1f + 4f * amount;
        float neighborWeight = amount;
        var options = new ParallelOptions { CancellationToken = cancellationToken };

        Parallel.For(0, height, options, y =>
        {
            int upY = Math.Max(0, y - 1);
            int downY = Math.Min(height - 1, y + 1);

            for (int x = 0; x < width; x++)
            {
                int leftX = Math.Max(0, x - 1);
                int rightX = Math.Min(width - 1, x + 1);

                int index = (y * width + x) * 4;
                int up = (upY * width + x) * 4;
                int down = (downY * width + x) * 4;
                int left = (y * width + leftX) * 4;
                int right = (y * width + rightX) * 4;

                for (int channel = 0; channel < 3; channel++)
                {
                    float value =
                        source[index + channel] * centerWeight -
                        (source[up + channel] + source[down + channel] +
                         source[left + channel] + source[right + channel]) * neighborWeight;
                    rgba[index + channel] = ClampByte(value);
                }

                // alpha 保持原值
            }
        });
    }

    private static void ApplyGlobalStrength(
        byte[] work,
        byte[] original,
        float strength,
        CancellationToken cancellationToken)
    {
        if (strength >= 1f - 1e-6f)
        {
            return;
        }

        if (strength <= 0f)
        {
            Buffer.BlockCopy(original, 0, work, 0, work.Length);
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var options = new ParallelOptions { CancellationToken = cancellationToken };
        int pixels = work.Length / 4;

        Parallel.For(0, pixels, options, pixel =>
        {
            int offset = pixel * 4;
            for (int channel = 0; channel < 3; channel++)
            {
                int index = offset + channel;
                work[index] = (byte)MathF.Round(
                    original[index] + (work[index] - original[index]) * strength,
                    MidpointRounding.AwayFromZero);
            }
        });
    }

    private static byte ClampByte(float value)
    {
        if (!float.IsFinite(value) || value <= 0f)
        {
            return 0;
        }

        if (value >= 255f)
        {
            return 255;
        }

        return (byte)MathF.Round(value, MidpointRounding.AwayFromZero);
    }
}
