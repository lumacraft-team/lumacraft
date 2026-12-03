using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// compress 节点：按目标格式/质量重新编码一次，降低超分后的输出体积。
///
/// 注意：JPEG/WebP 是有损重编码；PNG 本身无损，体积取决于内容。
/// 该节点返回“重新解码后的位图”，后续 save 节点仍会按自己的 format/quality 保存，
/// 因此建议 save 节点使用相同或相近的质量，避免二次有损。
///
/// 参数：
/// - format：jpeg / webp / png，默认 jpeg；
/// - quality：1..100，默认 88；
/// - lossless：true 时强制 PNG（JPEG 不可能无损）。
/// </summary>
public sealed class CompressNode : IWorkflowNode
{
    private const int MaxPixels = 100_000_000;

    public static NodeParameterSchema Schema { get; } = new(
    [
        NodeParameterDefinition.Enum("format", "输出格式", ["jpeg", "webp", "png"], "jpeg"),
        NodeParameterDefinition.Int("quality", "质量", 1, 100, 88, unit: "%"),
        NodeParameterDefinition.Bool("lossless", "无损（强制 PNG）", false, advanced: true),
    ]);

    public string Type => "compress";

    public Task<SKBitmap> ExecuteAsync(
        NodeExecutionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => ExecuteCore(request, cancellationToken), cancellationToken);
    }

    private static SKBitmap ExecuteCore(
        NodeExecutionRequest request,
        CancellationToken cancellationToken)
    {
        request.Parameters.EnsureNoUnknown("format", "quality", "lossless");

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("compress 节点需要上游图像输入。");

        string formatText = request.Parameters.GetOptionalString("format", 16) ?? "jpeg";
        int quality = request.Parameters.GetInt("quality", 88, 1, 100);
        bool lossless = request.Parameters.GetBool("lossless", false);

        long pixels = (long)input.Width * input.Height;
        if (pixels > MaxPixels)
        {
            throw new NodeExecutionException(
                $"图像像素过多，无法压缩（{input.Width}×{input.Height}，上限 {MaxPixels:N0}）。");
        }

        ImageFileFormat format = ParseFormat(formatText);
        if (lossless)
        {
            // JPEG 不存在无损重编码；强制 PNG。
            format = ImageFileFormat.Png;
            quality = 100;
        }

        // 仅改中间格式没有意义：save 节点会再编码一次。把 compress 的选择
        // 传给下游 save（save 显式设置 format/quality 时仍以 save 为准）。
        request.State[WorkflowStateKeys.PreferredImageFormat] =
            format.ToString().ToLowerInvariant();
        request.State[WorkflowStateKeys.PreferredImageQuality] = quality;
        request.State[WorkflowStateKeys.ForceLosslessOutput] = lossless;

        request.ReportProgress(0.1);
        cancellationToken.ThrowIfCancellationRequested();

        byte[] encoded;
        using (SKImage image = SKImage.FromBitmap(input))
        using (SKData data = image.Encode(ToSkFormat(format), quality))
        {
            if (data is null || data.Size == 0)
            {
                throw new NodeExecutionException("压缩编码失败：编码器没有返回数据。");
            }

            encoded = data.ToArray();
        }

        cancellationToken.ThrowIfCancellationRequested();
        request.ReportProgress(0.7);

        SKBitmap decoded = Decode(encoded)
            ?? throw new NodeExecutionException("压缩后的数据无法解码。");

        request.ReportProgress(1);
        request.LogInfo(
            $"已压缩：{input.Width}×{input.Height} → {format.ToString().ToLowerInvariant()}" +
            $"（质量 {quality}，{encoded.Length:N0} 字节）。");
        return decoded;
    }

    private static SKBitmap? Decode(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using SKCodec? codec = SKCodec.Create(data);
        if (codec is null)
        {
            return null;
        }

        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height,
            SKColorType.Rgba8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        SKCodecResult result = codec.GetPixels(info, bitmap.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            bitmap.Dispose();
            return null;
        }

        return bitmap;
    }

    private static ImageFileFormat ParseFormat(string text)
    {
        return text.Trim().ToLowerInvariant() switch
        {
            "jpg" or "jpeg" => ImageFileFormat.Jpeg,
            "webp" => ImageFileFormat.Webp,
            "png" => ImageFileFormat.Png,
            _ => throw new NodeExecutionException(
                $"不支持的压缩格式“{text}”，可用：jpeg / webp / png。"),
        };
    }

    private static SKEncodedImageFormat ToSkFormat(ImageFileFormat format) => format switch
    {
        ImageFileFormat.Png => SKEncodedImageFormat.Png,
        ImageFileFormat.Webp => SKEncodedImageFormat.Webp,
        _ => SKEncodedImageFormat.Jpeg,
    };
}
