using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Inference;

/// <summary>
/// 调色页 AI 预览：在降采样图上运行降噪/超分，再把结果缩放回预览尺寸。
///
/// 预览不是全分辨率输出，AI 模型只在最长边 [maxSide] 内运行，目的是让用户看到
/// AI 阶段的效果方向（降噪质感/超分细节），而不是替代“应用”时的高质量结果。
/// 模型缺失或推理失败由调用方决定是否回退纯调色预览。
/// </summary>
public static class AiPreviewRunner
{
    public static SKBitmap Run(
        SKBitmap input,
        string modelPath,
        bool denoise,
        double strength,
        int scale,
        bool preferCuda,
        int maxSide,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!File.Exists(modelPath))
        {
            throw new FileNotFoundException("AI 预览模型不存在。", modelPath);
        }

        int safeMaxSide = Math.Clamp(maxSide, 256, 1024);
        double factor = Math.Min(1.0, safeMaxSide / (double)Math.Max(input.Width, input.Height));
        int workWidth = Math.Max(1, (int)Math.Round(input.Width * factor));
        int workHeight = Math.Max(1, (int)Math.Round(input.Height * factor));
        using SKBitmap working = (workWidth == input.Width && workHeight == input.Height)
            ? input.Copy()
            : SkiaImageCodec.Resize(input, workWidth, workHeight, 4_000_000, cancellationToken);

        var options = new OnnxRunnerOptions
        {
            PreferCuda = preferCuda,
            TileSize = 256,
            TileOverlap = 16,
            MaxInputPixels = 4_000_000,
            MaxOutputPixels = denoise ? 16_000_000 : 64_000_000,
            MaxDimension = 16384,
            ExpectedScale = denoise ? null : Math.Clamp(scale, 1, 8)
        };

        using var runner = new OnnxRunner(modelPath, options);
        using SKBitmap native = runner.RunImage(working, cancellationToken: cancellationToken);
        using SKBitmap fitted = (native.Width == input.Width && native.Height == input.Height)
            ? native.Copy()
            : SkiaImageCodec.Resize(native, input.Width, input.Height, 16_000_000, cancellationToken);

        if (strength >= 0.999)
        {
            return fitted.Copy();
        }

        using SKBitmap source = SkiaImageCodec.Resize(
            input, input.Width, input.Height, 16_000_000, cancellationToken);
        byte[] original = SkiaImageCodec.ToRgbaBytes(source);
        byte[] enhanced = SkiaImageCodec.ToRgbaBytes(fitted);
        float blend = (float)Math.Clamp(strength, 0, 1);
        for (int i = 0; i + 3 < original.Length; i += 4)
        {
            if ((i & 0x3FFF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            for (int channel = 0; channel < 3; channel++)
            {
                int index = i + channel;
                enhanced[index] = (byte)Math.Clamp(
                    MathF.Round(original[index] + (enhanced[index] - original[index]) * blend),
                    0,
                    255);
            }
        }

        return SkiaImageCodec.FromRgbaBytes(enhanced, input.Width, input.Height);
    }
}
