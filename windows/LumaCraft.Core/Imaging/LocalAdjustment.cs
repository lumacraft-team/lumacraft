using LumaCraft.Core.Grading;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace LumaCraft.Core.Imaging;

/// <summary>局部掩膜形状。</summary>
public enum MaskType
{
    /// <summary>可旋转椭圆径向渐变。</summary>
    Radial,

    /// <summary>线性渐变。</summary>
    Linear,

    /// <summary>亮度范围选择。</summary>
    LumaRange,

    /// <summary>颜色范围选择（天空/绿植/肤色/自定义色相）。</summary>
    ColorRange
}

/// <summary>颜色范围目标；天空/绿植/肤色使用启发式阈值（无端侧模型）。</summary>
public enum ColorRangeTarget
{
    Sky,
    Greens,
    Skin,
    Custom
}

/// <summary>
/// 局部调色参数。
///
/// 掩膜支持：
/// - <see cref="MaskType.Radial"/>：可旋转椭圆；
/// - <see cref="MaskType.Linear"/>：起点到终点的线性渐变；
/// - <see cref="MaskType.LumaRange"/>：亮度区间；
/// - <see cref="MaskType.ColorRange"/>：天空/绿植/肤色/自定义色相。
///
/// <see cref="Feather"/> 0..1 控制边缘羽化，<see cref="Invert"/> 反转掩膜，
/// <see cref="Strength"/> 为局部效果总强度。局部参数与全局 <see cref="ColorAdjustments"/>
/// 组合使用：先全局调色，再按掩膜叠加局部曝光/对比/饱和/白平衡。
///
/// 性能说明：全分辨率掩膜会分配 width×height 个 float（12MP 约 48MB）。
/// UI 预览应在降采样图上生成掩膜，保存时再对全分辨率烘焙；处理分块并支持取消。
/// </summary>
public sealed record LocalAdjustmentSettings
{
    public MaskType MaskType { get; init; } = MaskType.Radial;

    // 径向
    public float CenterX { get; init; } = 0.5f;

    public float CenterY { get; init; } = 0.5f;

    public float RadiusX { get; init; } = 0.35f;

    public float RadiusY { get; init; } = 0.35f;

    public float AngleDegrees { get; init; }

    // 线性
    public float StartX { get; init; } = 0.5f;

    public float StartY { get; init; }

    public float EndX { get; init; } = 0.5f;

    public float EndY { get; init; } = 1f;

    // 亮度范围
    public float LumaMin { get; init; } = 0.25f;

    public float LumaMax { get; init; } = 0.75f;

    // 颜色范围
    public ColorRangeTarget ColorTarget { get; init; } = ColorRangeTarget.Sky;

    public float CustomHueCenter { get; init; } = 200f;

    public float CustomHueRange { get; init; } = 30f;

    // 掩膜控制
    public float Feather { get; init; } = 0.2f;

    public bool Invert { get; init; }

    public float Strength { get; init; } = 1f;

    // 局部参数
    public float Exposure { get; init; }

    public float Contrast { get; init; }

    public float Saturation { get; init; }

    public float Temperature { get; init; }

    public float Tint { get; init; }

    public LocalAdjustmentSettings Sanitized()
    {
        float lumaMin = Math.Min(Finite(LumaMin, 0.25f), Finite(LumaMax, 0.75f));
        float lumaMax = Math.Max(Finite(LumaMin, 0.25f), Finite(LumaMax, 0.75f));
        return this with
        {
            CenterX = ColorMath.Clamp(Finite(CenterX, 0.5f), 0f, 1f),
            CenterY = ColorMath.Clamp(Finite(CenterY, 0.5f), 0f, 1f),
            RadiusX = ColorMath.Clamp(Finite(RadiusX, 0.35f), 0.01f, 2f),
            RadiusY = ColorMath.Clamp(Finite(RadiusY, 0.35f), 0.01f, 2f),
            AngleDegrees = ColorMath.Clamp(Finite(AngleDegrees, 0f), -180f, 180f),
            StartX = ColorMath.Clamp(Finite(StartX, 0.5f), 0f, 1f),
            StartY = ColorMath.Clamp(Finite(StartY, 0f), 0f, 1f),
            EndX = ColorMath.Clamp(Finite(EndX, 0.5f), 0f, 1f),
            EndY = ColorMath.Clamp(Finite(EndY, 1f), 0f, 1f),
            LumaMin = ColorMath.Clamp(lumaMin, 0f, 1f),
            LumaMax = ColorMath.Clamp(lumaMax, 0f, 1f),
            CustomHueCenter = ((Finite(CustomHueCenter, 200f) % 360f) + 360f) % 360f,
            CustomHueRange = ColorMath.Clamp(Finite(CustomHueRange, 30f), 1f, 180f),
            Feather = ColorMath.Clamp(Finite(Feather, 0.2f), 0f, 1f),
            Strength = ColorMath.Clamp(Finite(Strength, 1f), 0f, 1f),
            Exposure = ColorMath.Clamp(Finite(Exposure, 0f), -5f, 5f),
            Contrast = ColorMath.Clamp(Finite(Contrast, 0f), -1f, 1f),
            Saturation = ColorMath.Clamp(Finite(Saturation, 0f), -1f, 1f),
            Temperature = ColorMath.Clamp(Finite(Temperature, 0f), -1f, 1f),
            Tint = ColorMath.Clamp(Finite(Tint, 0f), -1f, 1f)
        };
    }

    /// <summary>强度为 0 或所有局部参数为 0 时无需生成掩膜/烘焙。</summary>
    public bool IsIdentity()
    {
        return Strength <= 0f ||
               (Exposure == 0f && Contrast == 0f && Saturation == 0f &&
                Temperature == 0f && Tint == 0f);
    }

    private static float Finite(float value, float fallback)
    {
        return float.IsFinite(value) ? value : fallback;
    }
}

/// <summary>
/// 局部调色处理器：几何/亮度/颜色范围掩膜、羽化、掩膜预览与按掩膜烘焙。
///
/// 可选主体掩膜（BiRefNet / 旧 U²-Net）见 <see cref="SubjectMaskGenerator"/>；模型缺失或推理失败时
/// 由工作流节点回退到常规掩膜并记录日志。
/// </summary>
public static class LocalAdjustment
{
    /// <summary>
    /// 生成掩膜（0..1 几何权重，已应用 Invert，但不乘 Strength）。
    /// 像素内容只用于亮度范围与颜色范围掩膜。
    /// </summary>
    public static float[] GenerateMask(
        byte[] rgba,
        int width,
        int height,
        LocalAdjustmentSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ValidateSize(rgba, width, height);
        LocalAdjustmentSettings safe = settings.Sanitized();
        var mask = new float[width * height];

        float feather = safe.Feather;
        float cosAngle = MathF.Cos(safe.AngleDegrees * MathF.PI / 180f);
        float sinAngle = MathF.Sin(safe.AngleDegrees * MathF.PI / 180f);
        float lineX = safe.EndX - safe.StartX;
        float lineY = safe.EndY - safe.StartY;
        float lineLengthSquared = lineX * lineX + lineY * lineY;

        cancellationToken.ThrowIfCancellationRequested();
        var options = new ParallelOptions { CancellationToken = cancellationToken };
        Parallel.For(0, height, options, y =>
        {
            int rowOffset = y * width * 4;
            int maskOffset = y * width;
            float py = (y + 0.5f) / height;
            for (int x = 0; x < width; x++)
            {
                float px = (x + 0.5f) / width;
                float weight = safe.MaskType switch
                {
                    MaskType.Radial => RadialWeight(px, py, safe, cosAngle, sinAngle, feather),
                    MaskType.Linear => LinearWeight(px, py, safe, lineX, lineY, lineLengthSquared, feather),
                    MaskType.LumaRange => LumaRangeWeight(
                        ColorMath.Luma(
                            rgba[rowOffset + x * 4] / 255f,
                            rgba[rowOffset + x * 4 + 1] / 255f,
                            rgba[rowOffset + x * 4 + 2] / 255f),
                        safe,
                        feather),
                    MaskType.ColorRange => ColorRangeWeight(rgba, rowOffset + x * 4, safe, feather),
                    _ => 0f
                };

                mask[maskOffset + x] = safe.Invert ? 1f - weight : weight;
            }
        });

        return mask;
    }

    /// <summary>生成灰度 RGBA 掩膜预览（白色 = 选中，黑色 = 未选中）。</summary>
    public static byte[] GenerateMaskPreviewRgba(
        byte[] rgba,
        int width,
        int height,
        LocalAdjustmentSettings settings,
        CancellationToken cancellationToken = default)
    {
        float[] mask = GenerateMask(rgba, width, height, settings, cancellationToken);
        return MaskToPreview(mask);
    }

    /// <summary>把掩膜转换为灰度 RGBA 预览。</summary>
    public static byte[] MaskToPreview(ReadOnlySpan<float> mask)
    {
        var preview = new byte[mask.Length * 4];
        for (int i = 0; i < mask.Length; i++)
        {
            int offset = i * 4;
            byte value = ColorMath.ToByte(mask[i]);
            preview[offset] = value;
            preview[offset + 1] = value;
            preview[offset + 2] = value;
            preview[offset + 3] = 255;
        }

        return preview;
    }

    /// <summary>
    /// 按掩膜就地应用局部调色。maskOverride 为 null 时内部生成。
    /// 掩膜长度必须等于 width×height。
    /// </summary>
    public static void ApplyToRgbaBytes(
        byte[] rgba,
        int width,
        int height,
        LocalAdjustmentSettings settings,
        float[]? maskOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        ArgumentNullException.ThrowIfNull(settings);
        ValidateSize(rgba, width, height);
        LocalAdjustmentSettings safe = settings.Sanitized();
        if (safe.IsIdentity())
        {
            return;
        }

        float[] mask = maskOverride ?? GenerateMask(rgba, width, height, safe, cancellationToken);
        if (mask.Length != width * height)
        {
            throw new ArgumentException(
                $"掩膜数量 {mask.Length} 与尺寸 {width}×{height} 不匹配。", nameof(maskOverride));
        }

        float exposureFactor = MathF.Pow(2f, safe.Exposure);
        float wbR = (1f + 0.22f * safe.Temperature) * (1f + 0.05f * safe.Tint);
        float wbG = 1f - 0.15f * safe.Tint;
        float wbB = (1f - 0.22f * safe.Temperature) * (1f + 0.05f * safe.Tint);
        float contrastFactor = safe.Contrast >= 0f ? 1f + safe.Contrast : 1f + safe.Contrast * 0.8f;
        float saturationFactor = Math.Clamp(1f + safe.Saturation, 0f, 2f);
        float strength = safe.Strength;

        cancellationToken.ThrowIfCancellationRequested();
        var options = new ParallelOptions { CancellationToken = cancellationToken };
        Parallel.For(0, height, options, y =>
        {
            int rowOffset = y * width * 4;
            int maskOffset = y * width;
            for (int x = 0; x < width; x++)
            {
                float blend = mask[maskOffset + x] * strength;
                if (blend <= 0f || float.IsNaN(blend))
                {
                    continue;
                }

                int offset = rowOffset + x * 4;
                byte alpha = rgba[offset + 3];
                float originalR = rgba[offset] * (1f / 255f);
                float originalG = rgba[offset + 1] * (1f / 255f);
                float originalB = rgba[offset + 2] * (1f / 255f);

                float r = ColorMath.Clamp01(originalR * wbR * exposureFactor);
                float g = ColorMath.Clamp01(originalG * wbG * exposureFactor);
                float b = ColorMath.Clamp01(originalB * wbB * exposureFactor);

                r = ColorMath.Clamp01((r - 0.5f) * contrastFactor + 0.5f);
                g = ColorMath.Clamp01((g - 0.5f) * contrastFactor + 0.5f);
                b = ColorMath.Clamp01((b - 0.5f) * contrastFactor + 0.5f);

                if (safe.Saturation != 0f)
                {
                    float luma = ColorMath.Luma(r, g, b);
                    r = ColorMath.Clamp01(luma + (r - luma) * saturationFactor);
                    g = ColorMath.Clamp01(luma + (g - luma) * saturationFactor);
                    b = ColorMath.Clamp01(luma + (b - luma) * saturationFactor);
                }

                rgba[offset] = ColorMath.ToByte(originalR + (r - originalR) * blend);
                rgba[offset + 1] = ColorMath.ToByte(originalG + (g - originalG) * blend);
                rgba[offset + 2] = ColorMath.ToByte(originalB + (b - originalB) * blend);
                rgba[offset + 3] = alpha;
            }
        });
    }

    private static float RadialWeight(
        float px,
        float py,
        LocalAdjustmentSettings settings,
        float cosAngle,
        float sinAngle,
        float feather)
    {
        float dx = (px - settings.CenterX) / settings.RadiusX;
        float dy = (py - settings.CenterY) / settings.RadiusY;
        float rotatedX = dx * cosAngle + dy * sinAngle;
        float rotatedY = -dx * sinAngle + dy * cosAngle;
        float distance = MathF.Sqrt(rotatedX * rotatedX + rotatedY * rotatedY);
        return feather <= 0.001f
            ? distance <= 1f ? 1f : 0f
            : 1f - ColorMath.SmoothStep(1f - feather, 1f, distance);
    }

    private static float LinearWeight(
        float px,
        float py,
        LocalAdjustmentSettings settings,
        float lineX,
        float lineY,
        float lineLengthSquared,
        float feather)
    {
        if (lineLengthSquared <= 1e-6f)
        {
            return 0.5f;
        }

        float t = ((px - settings.StartX) * lineX + (py - settings.StartY) * lineY) / lineLengthSquared;
        float half = MathF.Max(feather * 0.5f, 0.0005f);
        return ColorMath.SmoothStep(0.5f - half, 0.5f + half, t);
    }

    private static float LumaRangeWeight(float luma, LocalAdjustmentSettings settings, float feather)
    {
        float soft = feather * 0.25f;
        float low = luma >= settings.LumaMin
            ? 1f
            : soft <= 0.0001f ? 0f : ColorMath.SmoothStep(settings.LumaMin - soft, settings.LumaMin, luma);
        float high = luma <= settings.LumaMax
            ? 1f
            : soft <= 0.0001f ? 0f : 1f - ColorMath.SmoothStep(settings.LumaMax, settings.LumaMax + soft, luma);
        return low * high;
    }

    private static float ColorRangeWeight(
        byte[] rgba,
        int offset,
        LocalAdjustmentSettings settings,
        float feather)
    {
        float r = rgba[offset] / 255f;
        float g = rgba[offset + 1] / 255f;
        float b = rgba[offset + 2] / 255f;
        float hue = ColorMath.HueDegrees(r, g, b);
        float saturation = ColorMath.Saturation(r, g, b);
        float luma = ColorMath.Luma(r, g, b);
        float hueFeather = feather * 60f;

        return settings.ColorTarget switch
        {
            ColorRangeTarget.Sky => ColorMath.SmoothStep(0f, 0.03f + feather * 0.1f, b - r) *
                                    HueWeight(hue, 220f, 40f, hueFeather) *
                                    ColorMath.SmoothStep(0.10f - feather * 0.08f, 0.10f, saturation) *
                                    LowerWeight(luma, 0.08f, feather * 0.2f),
            ColorRangeTarget.Greens => ColorMath.SmoothStep(0f, 0.03f + feather * 0.1f, g - b) *
                                       HueWeight(hue, 120f, 55f, hueFeather) *
                                       ColorMath.SmoothStep(0.10f - feather * 0.08f, 0.10f, saturation) *
                                       LowerWeight(luma, 0.05f, feather * 0.2f),
            ColorRangeTarget.Skin => SkinWeight(r, g, b, feather),
            ColorRangeTarget.Custom => HueWeight(hue, settings.CustomHueCenter, settings.CustomHueRange, hueFeather) *
                                       ColorMath.SmoothStep(0.08f - feather * 0.08f, 0.08f, saturation),
            _ => 0f
        };
    }

    private static float SkinWeight(float r, float g, float b, float feather)
    {
        float r255 = r * 255f;
        float g255 = g * 255f;
        float b255 = b * 255f;
        float cb = 128f - 0.168736f * r255 - 0.331264f * g255 + 0.5f * b255;
        float cr = 128f + 0.5f * r255 - 0.418688f * g255 - 0.081312f * b255;
        float y = 0.299f * r255 + 0.587f * g255 + 0.114f * b255;
        float soft = feather * 35f;
        return BandWeight(cb, 77f, 127f, soft) *
               BandWeight(cr, 133f, 173f, soft) *
               LowerWeight(y / 255f, 0.12f, feather * 0.25f) *
               UpperWeight(y / 255f, 0.98f, feather * 0.05f);
    }

    private static float HueWeight(float hue, float center, float halfRange, float featherDegrees)
    {
        if (hue < 0f)
        {
            return 0f;
        }

        float distance = ColorMath.HueDistance(hue, center);
        if (distance <= halfRange)
        {
            return 1f;
        }

        if (featherDegrees <= 0.0001f)
        {
            return 0f;
        }

        return 1f - ColorMath.SmoothStep(halfRange, halfRange + featherDegrees, distance);
    }

    private static float LowerWeight(float value, float min, float feather)
    {
        if (value >= min)
        {
            return 1f;
        }

        return feather <= 0.0001f ? 0f : ColorMath.SmoothStep(min - feather, min, value);
    }

    private static float UpperWeight(float value, float max, float feather)
    {
        if (value <= max)
        {
            return 1f;
        }

        return feather <= 0.0001f ? 0f : 1f - ColorMath.SmoothStep(max, max + feather, value);
    }

    private static float BandWeight(float value, float min, float max, float soft)
    {
        float low = soft <= 0.0001f
            ? (value >= min ? 1f : 0f)
            : ColorMath.SmoothStep(min - soft, min + soft, value);
        float high = soft <= 0.0001f
            ? (value <= max ? 1f : 0f)
            : 1f - ColorMath.SmoothStep(max - soft, max + soft, value);
        return low * high;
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

/// <summary>主体分割失败时抛出；调用方应回退到常规掩膜并记录。</summary>
public sealed class SubjectMaskException : Exception
{
    public SubjectMaskException(string message) : base(message) { }

    public SubjectMaskException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>主体掩膜结果；Mask 长度 = Width×Height，值域 0..1。</summary>
public sealed record SubjectMaskResult(float[] Mask, int Width, int Height);

/// <summary>
/// 可选主体掩膜生成器（模型安装后才可用）。
///
/// 支持：
/// - BiRefNet-lite：固定 1024×1024，RGB 0..1 + ImageNet 均值/方差归一化，
///   输出单通道 logits，内部做 sigmoid，再双线性缩放回原图；
/// - 旧 U²-Net 本地模型：使用模型元数据中的固定尺寸（动态时回退 320），
///   第一输出 min-max 兜底，保持导入旧模型仍可用。
///
/// 推理本身同步且不可取消，取消在推理前后检查；使用 CPU，避免与工作流其他 CUDA
/// 会话争用显存（主体分割是可选低频操作）。BiRefNet 1024 输入的内存峰值较高。
/// </summary>
public static class SubjectMaskGenerator
{
    /// <summary>旧 U²-Net 动态输入时的默认尺寸。</summary>
    public const int ModelInputSize = 320;

    /// <summary>BiRefNet-lite 的固定输入尺寸。</summary>
    public const int BiRefNetInputSize = 1024;

    private static readonly float[] ImageNetMean = [0.485f, 0.456f, 0.406f];
    private static readonly float[] ImageNetStd = [0.229f, 0.224f, 0.225f];

    /// <summary>同步生成主体掩膜；兼容旧调用（无 model id）。</summary>
    public static SubjectMaskResult Generate(
        SKBitmap image,
        string modelPath,
        CancellationToken cancellationToken = default)
    {
        return Generate(image, modelPath, modelId: null, cancellationToken);
    }

    /// <summary>
    /// 同步生成主体掩膜；模型缺失/损坏/签名不符时抛 <see cref="SubjectMaskException"/>。
    /// <paramref name="modelId"/> 用于识别 BiRefNet；为空时根据输入张量名兜底识别。
    /// </summary>
    public static SubjectMaskResult Generate(
        SKBitmap image,
        string modelPath,
        string? modelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            throw new SubjectMaskException("主体分割模型路径为空，请先在模型管理器中下载。");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(modelPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new SubjectMaskException($"模型路径非法：{modelPath}（{ex.Message}）", ex);
        }

        var info = new FileInfo(fullPath);
        if (!info.Exists || info.Length <= 0)
        {
            throw new SubjectMaskException(
                $"主体分割模型未安装或文件为空：{fullPath}。请先在模型管理器中下载。");
        }

        cancellationToken.ThrowIfCancellationRequested();

        SKBitmap? resizedInput = null;
        try
        {
            using var session = new InferenceSession(fullPath, CreateSessionOptions());
            if (session.InputMetadata.Count == 0)
            {
                throw new SubjectMaskException("主体分割模型没有输入张量。");
            }

            KeyValuePair<string, NodeMetadata> inputPair = session.InputMetadata.First();
            string inputName = inputPair.Key;
            int[] inputDimensions = inputPair.Value.Dimensions ?? [];
            if (!inputPair.Value.IsTensor || inputPair.Value.ElementType != typeof(float))
            {
                throw new SubjectMaskException("主体分割模型输入不是 float32 张量。");
            }

            if (inputDimensions.Length != 4 ||
                (inputDimensions[1] > 0 && inputDimensions[1] != 3))
            {
                throw new SubjectMaskException(
                    $"主体分割模型输入维度为 [{string.Join(", ", inputDimensions)}]，仅支持 [N,3,H,W]。");
            }

            bool isBiRefNet =
                (!string.IsNullOrWhiteSpace(modelId) &&
                 modelId.Contains("birefnet", StringComparison.OrdinalIgnoreCase)) ||
                Path.GetFileName(fullPath).Contains("birefnet", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(inputName, "input_image", StringComparison.OrdinalIgnoreCase);

            int inputWidth = inputDimensions[3] > 0 ? inputDimensions[3] : -1;
            int inputHeight = inputDimensions[2] > 0 ? inputDimensions[2] : -1;
            if (inputWidth <= 0 || inputHeight <= 0)
            {
                inputWidth = isBiRefNet ? BiRefNetInputSize : ModelInputSize;
                inputHeight = isBiRefNet ? BiRefNetInputSize : ModelInputSize;
            }

            resizedInput = SkiaImageCodec.Resize(
                image, inputWidth, inputHeight, SkiaImageCodec.DefaultMaxPixels, cancellationToken);
            DenseTensor<float> input = isBiRefNet
                ? ToBiRefNetTensor(resizedInput, cancellationToken)
                : TensorUtils.ToTensor(resizedInput, cancellationToken);

            string outputName = SelectMaskOutputName(session.OutputMetadata);
            var inputs = new[] { NamedOnnxValue.CreateFromTensor(inputName, input) };
            cancellationToken.ThrowIfCancellationRequested();
            using var outputs = session.Run(inputs, new[] { outputName });
            cancellationToken.ThrowIfCancellationRequested();

            float[] mask = ReadFirstOutputMask(outputs, applySigmoid: isBiRefNet);
            float[] resized = ResizeMask(
                mask, inputWidth, inputHeight, image.Width, image.Height, cancellationToken);
            return new SubjectMaskResult(resized, image.Width, image.Height);
        }
        catch (SubjectMaskException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or InvalidOperationException
                                       or ArgumentException or IOException or UnauthorizedAccessException)
        {
            throw new SubjectMaskException($"主体分割推理失败：{ex.Message}", ex);
        }
        finally
        {
            resizedInput?.Dispose();
        }
    }

    /// <summary>BiRefNet 输入：RGB 0..1 后按 ImageNet 均值/方差逐通道归一化。</summary>
    private static DenseTensor<float> ToBiRefNetTensor(
        SKBitmap bitmap,
        CancellationToken cancellationToken)
    {
        int width = bitmap.Width;
        int height = bitmap.Height;
        byte[] rgba = SkiaImageCodec.ToRgbaBytes(bitmap);
        int area = checked(width * height);
        var data = new float[area * 3];
        const float Inv255 = 1f / 255f;

        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            int rowOffset = y * width;
            for (int x = 0; x < width; x++)
            {
                int source = (rowOffset + x) * 4;
                int target = rowOffset + x;
                data[target] = (rgba[source] * Inv255 - ImageNetMean[0]) / ImageNetStd[0];
                data[area + target] =
                    (rgba[source + 1] * Inv255 - ImageNetMean[1]) / ImageNetStd[1];
                data[area * 2 + target] =
                    (rgba[source + 2] * Inv255 - ImageNetMean[2]) / ImageNetStd[2];
            }
        }

        return new DenseTensor<float>(data, new[] { 1, 3, height, width });
    }

    /// <summary>选择第一个 float 掩膜输出；BiRefNet 只有一个 output_image。</summary>
    private static string SelectMaskOutputName(IReadOnlyDictionary<string, NodeMetadata> metadata)
    {
        foreach (KeyValuePair<string, NodeMetadata> pair in metadata)
        {
            if (pair.Value.IsTensor && pair.Value.ElementType == typeof(float))
            {
                return pair.Key;
            }
        }

        throw new SubjectMaskException("主体分割模型没有 float32 输出张量。");
    }

    private static SessionOptions CreateSessionOptions()
    {
        return new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
    }

    private static float[] ReadFirstOutputMask(
        IDisposableReadOnlyCollection<DisposableNamedOnnxValue> outputs,
        bool applySigmoid)
    {
        if (outputs.Count == 0)
        {
            throw new SubjectMaskException("主体分割模型没有输出。");
        }

        Tensor<float> tensor = outputs[0].AsTensor<float>();
        DenseTensor<float> dense = tensor.ToDenseTensor();
        ReadOnlySpan<int> dimensions = dense.Dimensions;
        if (dimensions.Length < 2)
        {
            throw new SubjectMaskException($"主体分割输出维度非法（秩 {dimensions.Length}）。");
        }

        int height = dimensions[^2];
        int width = dimensions[^1];
        if (width <= 0 || height <= 0)
        {
            throw new SubjectMaskException($"主体分割输出尺寸非法（{width}×{height}）。");
        }

        int plane = checked(width * height);
        if (dense.Length < plane)
        {
            throw new SubjectMaskException(
                $"主体分割输出元素不足：需要 {plane}，实际 {dense.Length}。");
        }

        ReadOnlySpan<float> buffer = dense.Buffer.Span;
        var mask = new float[plane];
        if (applySigmoid)
        {
            // BiRefNet ONNX 输出是 logits（没有内置 sigmoid）。
            for (int i = 0; i < plane; i++)
            {
                mask[i] = Sigmoid(buffer[i]);
            }

            return mask;
        }

        float min = float.PositiveInfinity;
        float max = float.NegativeInfinity;
        for (int i = 0; i < plane; i++)
        {
            float value = buffer[i];
            if (!float.IsFinite(value))
            {
                value = 0f;
            }

            mask[i] = value;
            if (value < min) min = value;
            if (value > max) max = value;
        }

        // 旧 U²-Net 导出通常已过 sigmoid；对未归一化的导出做 min-max 兜底。
        if (min < 0f || max > 1f)
        {
            float range = max - min;
            if (range > 1e-6f)
            {
                for (int i = 0; i < plane; i++)
                {
                    mask[i] = ColorMath.Clamp01((mask[i] - min) / range);
                }
            }
            else
            {
                Array.Clear(mask);
            }
        }

        return mask;
    }

    private static float Sigmoid(float value)
    {
        if (!float.IsFinite(value))
        {
            return value > 0f ? 1f : 0f;
        }

        if (value >= 0f)
        {
            return 1f / (1f + MathF.Exp(-value));
        }

        float exp = MathF.Exp(value);
        return exp / (1f + exp);
    }

    private static float[] ResizeMask(
        float[] mask,
        int sourceWidth,
        int sourceHeight,
        int width,
        int height,
        CancellationToken cancellationToken)
    {
        var result = new float[width * height];
        float scaleX = (float)sourceWidth / width;
        float scaleY = (float)sourceHeight / height;

        for (int y = 0; y < height; y++)
        {
            if ((y & 63) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            float sy = (y + 0.5f) * scaleY - 0.5f;
            int y0 = (int)MathF.Floor(sy);
            float ty = sy - y0;
            int y0Clamped = Math.Clamp(y0, 0, sourceHeight - 1);
            int y1Clamped = Math.Clamp(y0 + 1, 0, sourceHeight - 1);

            for (int x = 0; x < width; x++)
            {
                float sx = (x + 0.5f) * scaleX - 0.5f;
                int x0 = (int)MathF.Floor(sx);
                float tx = sx - x0;
                int x0Clamped = Math.Clamp(x0, 0, sourceWidth - 1);
                int x1Clamped = Math.Clamp(x0 + 1, 0, sourceWidth - 1);

                float top = ColorMath.Lerp(
                    mask[y0Clamped * sourceWidth + x0Clamped],
                    mask[y0Clamped * sourceWidth + x1Clamped],
                    tx);
                float bottom = ColorMath.Lerp(
                    mask[y1Clamped * sourceWidth + x0Clamped],
                    mask[y1Clamped * sourceWidth + x1Clamped],
                    tx);
                result[y * width + x] = ColorMath.Clamp01(ColorMath.Lerp(top, bottom, ty));
            }
        }

        return result;
    }
}
