using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace LumaCraft.Core.Imaging;

/// <summary>
/// 位图与 NCHW float 张量之间的转换。
///
/// 约定：
/// - 张量布局 [1, 3, H, W]，通道顺序 RGB（与 ONNX 图像模型一致）；
/// - 数值范围 0..1（<c>normalize = true</c>），不做 ImageNet 均值方差归一化，
///   因为 Real-ESRGAN 等超分模型直接消费 0..1 图像；
/// - 输出 alpha 固定 255（模型只处理 RGB）。
///
/// 使用 ONNX Runtime 自带的 <see cref="DenseTensor{T}"/>：它与
/// <c>NamedOnnxValue.CreateFromTensor</c> 可直接对接，避免多余的张量桥接。
/// </summary>
public static class TensorUtils
{
    /// <summary>
    /// SKBitmap → DenseTensor&lt;float&gt;（[1,3,H,W]，RGB 0..1）。
    /// 大图转换会周期性检查取消。
    /// </summary>
    public static DenseTensor<float> ToTensor(SKBitmap bitmap, CancellationToken cancellationToken = default)
    {
        return ToTensorCore(bitmap, valueScale: 1f, valueBias: 0f, cancellationToken);
    }

    /// <summary>
    /// SKBitmap → DenseTensor&lt;float&gt;（[1,3,H,W]）。
    /// <paramref name="minusOneToOne"/> 为 true 时把 RGB 0..1 映射到 [-1,1]，
    /// 供 RestoreFormer++ 等输入归一化为 [-1,1] 的模型使用。
    /// </summary>
    public static DenseTensor<float> ToTensor(
        SKBitmap bitmap,
        bool minusOneToOne,
        CancellationToken cancellationToken = default)
    {
        return ToTensorCore(
            bitmap,
            valueScale: minusOneToOne ? 2f : 1f,
            valueBias: minusOneToOne ? -1f : 0f,
            cancellationToken);
    }

    private static DenseTensor<float> ToTensorCore(
        SKBitmap bitmap,
        float valueScale,
        float valueBias,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        int width = bitmap.Width;
        int height = bitmap.Height;
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentException("位图为空或尺寸非法。", nameof(bitmap));
        }

        long pixelCount = (long)width * height;
        if (pixelCount > int.MaxValue / 3)
        {
            throw new ArgumentException($"位图过大，无法转换为张量（{width}×{height}）。", nameof(bitmap));
        }

        cancellationToken.ThrowIfCancellationRequested();
        byte[] rgba = SkiaImageCodec.ToRgbaBytes(bitmap);

        int area = width * height;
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
                data[target] = rgba[source] * Inv255 * valueScale + valueBias;
                data[area + target] = rgba[source + 1] * Inv255 * valueScale + valueBias;
                data[area * 2 + target] = rgba[source + 2] * Inv255 * valueScale + valueBias;
            }
        }

        return new DenseTensor<float>(data, new[] { 1, 3, height, width });
    }

    /// <summary>
    /// 通用张量 → SKBitmap。接受 [1,3,H,W] 或 [3,H,W]，仅支持 3 通道。
    /// 非有限值按 0 处理，超出 0..1 自动 clamp。
    /// </summary>
    public static SKBitmap ToBitmap(Tensor<float> tensor)
    {
        ArgumentNullException.ThrowIfNull(tensor);
        var dense = tensor as DenseTensor<float> ?? tensor.ToDenseTensor();
        return ToBitmap(dense);
    }

    /// <summary>
    /// 通用张量 → SKBitmap；<paramref name="minusOneToOne"/> 为 true 时把 [-1,1]
    /// 映射到 [0,1]，供 RestoreFormer++ 等输出范围为 [-1,1] 的模型使用。
    /// </summary>
    public static SKBitmap ToBitmap(Tensor<float> tensor, bool minusOneToOne)
    {
        ArgumentNullException.ThrowIfNull(tensor);
        var dense = tensor as DenseTensor<float> ?? tensor.ToDenseTensor();
        return ToBitmapCore(dense, minusOneToOne ? 0.5f : 1f, minusOneToOne ? 0.5f : 0f);
    }

    /// <summary>DenseTensor&lt;float&gt; → SKBitmap（[1,3,H,W] 或 [3,H,W]）。</summary>
    public static SKBitmap ToBitmap(DenseTensor<float> tensor)
    {
        return ToBitmapCore(tensor, valueScale: 1f, valueBias: 0f);
    }

    private static SKBitmap ToBitmapCore(DenseTensor<float> tensor, float valueScale, float valueBias)
    {
        ArgumentNullException.ThrowIfNull(tensor);

        ReadOnlySpan<int> dimensions = tensor.Dimensions;
        int height;
        int width;

        if (dimensions.Length == 4)
        {
            if (dimensions[0] != 1)
            {
                throw new ArgumentException(
                    $"仅支持批大小为 1 的张量，实际为 {dimensions[0]}。", nameof(tensor));
            }

            if (dimensions[1] != 3)
            {
                throw new ArgumentException(
                    $"仅支持 3 通道（RGB）张量，实际通道数为 {dimensions[1]}。", nameof(tensor));
            }

            height = dimensions[2];
            width = dimensions[3];
        }
        else if (dimensions.Length == 3)
        {
            if (dimensions[0] != 3)
            {
                throw new ArgumentException(
                    $"仅支持 3 通道（RGB）张量，实际通道数为 {dimensions[0]}。", nameof(tensor));
            }

            height = dimensions[1];
            width = dimensions[2];
        }
        else
        {
            throw new ArgumentException(
                $"张量维度必须为 [1,3,H,W] 或 [3,H,W]，实际秩为 {dimensions.Length}。", nameof(tensor));
        }

        if (width <= 0 || height <= 0)
        {
            throw new ArgumentException($"张量尺寸非法（{width}×{height}）。", nameof(tensor));
        }

        int area = checked(width * height);
        long expectedLength = (long)area * 3;
        if (tensor.Length < expectedLength)
        {
            throw new ArgumentException(
                $"张量元素数量不足：需要 {expectedLength}，实际 {tensor.Length}。", nameof(tensor));
        }

        var buffer = tensor.Buffer.Span;
        var rgba = new byte[area * 4];

        for (int y = 0; y < height; y++)
        {
            int rowOffset = y * width;
            for (int x = 0; x < width; x++)
            {
                int source = rowOffset + x;
                int target = source * 4;
                rgba[target] = ToByte(buffer[source] * valueScale + valueBias);
                rgba[target + 1] = ToByte(buffer[area + source] * valueScale + valueBias);
                rgba[target + 2] = ToByte(buffer[area * 2 + source] * valueScale + valueBias);
                rgba[target + 3] = 255;
            }
        }

        return SkiaImageCodec.FromRgbaBytes(rgba, width, height);
    }

    private static byte ToByte(float value)
    {
        if (!float.IsFinite(value))
        {
            return value > 0f ? (byte)255 : (byte)0;
        }

        return (byte)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f, MidpointRounding.AwayFromZero);
    }
}
