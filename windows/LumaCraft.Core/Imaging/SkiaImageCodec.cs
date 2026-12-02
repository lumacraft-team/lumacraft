using SkiaSharp;

namespace LumaCraft.Core.Imaging;

/// <summary>图片解码 / 编码 / 缩放失败时抛出，消息可直接展示给用户。</summary>
public class ImageCodecException : Exception
{
    public ImageCodecException(string message) : base(message) { }

    public ImageCodecException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>目标文件已存在且 overwrite=false 时抛出；保存节点可据此生成新文件名重试。</summary>
public sealed class ImageFileExistsException : ImageCodecException
{
    public ImageFileExistsException(string path)
        : base($"目标文件已存在且不允许覆盖：{path}")
    {
        Path = path;
    }

    /// <summary>冲突的目标路径。</summary>
    public string Path { get; }
}

/// <summary>Core 层支持的导出格式。TIFF 需通过 FFmpeg 编码（Skia 不支持）。</summary>
public enum ImageFileFormat
{
    Png,
    Jpeg,
    Webp,
    Bmp,
    Tiff
}

/// <summary>
/// 基于 SkiaSharp 的图片编解码封装。
///
/// 设计要点：
/// 1. 所有入口验证参数并对损坏 / 超大 / 截断文件给出明确错误，不让异常穿透为崩溃；
/// 2. 解码统一转 RGBA8888，并应用 EXIF 方向，保证后续 LUT / 张量处理看到的是正向像素；
/// 3. 保存采用“同目录临时文件 + 原子替换”，失败不会留下半截目标文件；
/// 4. 大图按像素上限直接拒绝，避免一次性分配造成 OOM。
/// </summary>
public static class SkiaImageCodec
{
    /// <summary>默认最大解码像素数（约 60 MP，RGBA 位图约 240 MiB）。</summary>
    public const int DefaultMaxPixels = 60_000_000;

    /// <summary>Skia 位图的单边最大尺寸兜底。</summary>
    public const int MaxDimension = 32768;

    /// <summary>默认最大输入文件字节数（512 MiB），防止误选超大文件。</summary>
    public const long DefaultMaxEncodedBytes = 512L * 1024 * 1024;

    /// <summary>
    /// 解码图片文件。自动应用 EXIF 方向；统一输出 RGBA8888。
    /// 超过 <paramref name="maxPixels"/> 或文件损坏时抛出 <see cref="ImageCodecException"/>。
    /// </summary>
    public static SKBitmap DecodeFile(
        string path,
        int maxPixels = DefaultMaxPixels,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("图片路径不能为空。", nameof(path));
        }

        if (maxPixels <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPixels), "像素上限必须为正数。");
        }

        cancellationToken.ThrowIfCancellationRequested();

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ImageCodecException($"图片路径非法：{path}（{ex.Message}）", ex);
        }

        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            throw new ImageCodecException($"图片文件不存在：{fullPath}");
        }

        if (info.Length <= 0)
        {
            throw new ImageCodecException($"图片文件为空：{fullPath}");
        }

        if (info.Length > DefaultMaxEncodedBytes)
        {
            throw new ImageCodecException(
                $"图片文件过大（{info.Length:N0} 字节，上限 {DefaultMaxEncodedBytes:N0} 字节）：{fullPath}");
        }

        try
        {
            using var stream = new FileStream(
                fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
            using var codec = SKCodec.Create(stream);
            if (codec is null)
            {
                throw new ImageCodecException($"无法识别图片格式或文件已损坏：{fullPath}");
            }

            SKImageInfo codecInfo = codec.Info;
            int width = codecInfo.Width;
            int height = codecInfo.Height;
            if (width <= 0 || height <= 0)
            {
                throw new ImageCodecException($"图片尺寸非法（{width}×{height}）：{fullPath}");
            }

            if (width > MaxDimension || height > MaxDimension)
            {
                throw new ImageCodecException(
                    $"图片单边尺寸过大（{width}×{height}，上限 {MaxDimension}）：{fullPath}");
            }

            long pixels = (long)width * height;
            if (pixels > maxPixels)
            {
                throw new ImageCodecException(
                    $"图片像素过多（{width}×{height} = {pixels:N0}，上限 {maxPixels:N0}），请先缩小图片。");
            }

            // 统一到 RGBA8888 + 预乘 alpha，便于 LUT 与张量转换；导出前会反预乘
            var imageInfo = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
            SKBitmap? bitmap = new SKBitmap(imageInfo);
            try
            {
                var result = codec.GetPixels(imageInfo, bitmap.GetPixels());
                cancellationToken.ThrowIfCancellationRequested();

                if (result != SKCodecResult.Success)
                {
                    throw new ImageCodecException(DescribeCodecResult(result, fullPath));
                }

                var oriented = ApplyOrientation(bitmap, codec.EncodedOrigin);
                if (ReferenceEquals(oriented, bitmap))
                {
                    // 无方向变换：所有权转交给调用方，不再在 catch 中释放
                    bitmap = null!;
                }
                else
                {
                    bitmap.Dispose();
                    bitmap = null!;
                }

                return oriented;
            }
            catch
            {
                bitmap?.Dispose();
                throw;
            }
        }
        catch (ImageCodecException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or ArgumentException or InvalidOperationException)
        {
            throw new ImageCodecException($"图片解码失败（{fullPath}）：{ex.Message}", ex);
        }
    }

    /// <summary>
    /// 保存位图。格式可显式指定，否则根据扩展名推断（png/jpg/jpeg/webp）。
    /// 写入同目录临时文件后原子替换；失败时目标文件保持原状（或不存在）。
    /// </summary>
    public static void Save(
        SKBitmap bitmap,
        string path,
        ImageFileFormat? format = null,
        int quality = 90,
        bool overwrite = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            throw new ImageCodecException("待保存的位图为空或尺寸非法。");
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("输出路径不能为空。", nameof(path));
        }

        if (quality is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(quality), quality, "图片质量必须位于 1..100。");
        }

        ImageFileFormat resolvedFormat = format ?? InferFormat(path)
            ?? throw new ImageCodecException(
                $"无法从扩展名推断图片格式（{Path.GetExtension(path)}），请显式指定 png/jpeg/webp/bmp。");

        if (resolvedFormat == ImageFileFormat.Tiff)
        {
            throw new ImageCodecException(
                "Skia 不支持 TIFF 编码；请在 CV 工具箱中使用 FFmpeg 转换，或选择 PNG/JPEG/WebP/BMP。");
        }

        cancellationToken.ThrowIfCancellationRequested();

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ImageCodecException($"输出路径非法：{path}（{ex.Message}）", ex);
        }

        string directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
        if (directory.Length == 0)
        {
            throw new ImageCodecException($"无法确定输出目录：{fullPath}");
        }

        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new ImageCodecException($"无法创建输出目录“{directory}”：{ex.Message}", ex);
        }

        if (!overwrite && File.Exists(fullPath))
        {
            throw new ImageFileExistsException(fullPath);
        }

        string tempPath = Path.Combine(
            directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                bool encoded = bitmap.Encode(stream, ToSkFormat(resolvedFormat), quality);
                stream.Flush(flushToDisk: true);
                if (!encoded)
                {
                    throw new ImageCodecException($"图片编码失败（{resolvedFormat}）：{fullPath}");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, fullPath, overwrite);
        }
        catch (ImageCodecException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ImageCodecException($"保存图片失败（{fullPath}）：{ex.Message}", ex);
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    /// <summary>
    /// 高质量缩放。`SKCubicResampler.Mitchell` 在细节与振铃之间折中，适合照片。
    /// </summary>
    public static SKBitmap Resize(
        SKBitmap source,
        int width,
        int height,
        int maxPixels = DefaultMaxPixels,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Width <= 0 || source.Height <= 0)
        {
            throw new ImageCodecException("源位图为空或尺寸非法。");
        }

        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "目标宽高必须为正数。");
        }

        if (width > MaxDimension || height > MaxDimension)
        {
            throw new ImageCodecException($"目标尺寸过大（{width}×{height}，单边上限 {MaxDimension}）。");
        }

        long pixels = (long)width * height;
        if (pixels > maxPixels)
        {
            throw new ImageCodecException(
                $"目标像素过多（{width}×{height} = {pixels:N0}，上限 {maxPixels:N0}）。");
        }

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var info = new SKImageInfo(width, height, source.ColorType, source.AlphaType);
            var sampling = new SKSamplingOptions(SKCubicResampler.Mitchell);
            var resized = source.Resize(info, sampling);
            cancellationToken.ThrowIfCancellationRequested();

            if (resized is null)
            {
                throw new ImageCodecException($"图片缩放失败（{source.Width}×{source.Height} → {width}×{height}）。");
            }

            return resized;
        }
        catch (ImageCodecException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            throw new ImageCodecException($"图片缩放失败：{ex.Message}", ex);
        }
    }

    /// <summary>
    /// 提取 RGBA8888 字节（像素顺序 R,G,B,A，alpha 反预乘）。
    /// 返回的数组可安全交给 LUT / 锐化等纯 CPU 处理。
    /// </summary>
    public static byte[] ToRgbaBytes(SKBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        int width = bitmap.Width;
        int height = bitmap.Height;
        if (width <= 0 || height <= 0)
        {
            throw new ImageCodecException("位图为空或尺寸非法。");
        }

        long byteCount = (long)width * height * 4;
        if (byteCount > Array.MaxLength)
        {
            throw new ImageCodecException($"位图过大，无法转换为字节缓冲（{byteCount:N0} 字节）。");
        }

        if (bitmap.ColorType != SKColorType.Rgba8888)
        {
            // 交给 Skia 做色彩类型转换，避免自行处理各种像素格式
            using var converted = new SKBitmap(
                new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(converted))
            using (var paint = new SKPaint())
            {
                // 仅做色彩类型转换，像素尺寸不变，使用最近邻避免重采样
                canvas.DrawBitmap(bitmap, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest), paint);
            }

            return ToRgbaBytes(converted);
        }

        var result = new byte[byteCount];
        var pixels = bitmap.GetPixelSpan();
        int rowBytes = bitmap.RowBytes;
        int rowSize = width * 4;

        if (rowBytes < rowSize)
        {
            throw new ImageCodecException($"位图行跨度异常（RowBytes={rowBytes}，需要 {rowSize}）。");
        }

        for (int y = 0; y < height; y++)
        {
            pixels.Slice(y * rowBytes, rowSize).CopyTo(result.AsSpan(y * rowSize, rowSize));
        }

        // Skia 解码默认预乘 alpha；LUT 需要在直通颜色空间工作，这里反预乘
        if (bitmap.AlphaType == SKAlphaType.Premul)
        {
            Unpremultiply(result, width * height);
        }

        return result;
    }

    /// <summary>由 RGBA8888 字节创建位图（alpha 按直通颜色处理）。</summary>
    public static SKBitmap FromRgbaBytes(ReadOnlySpan<byte> rgba, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "图像宽高必须为正数。");
        }

        if (width > MaxDimension || height > MaxDimension)
        {
            throw new ImageCodecException($"图像尺寸过大（{width}×{height}，单边上限 {MaxDimension}）。");
        }

        long expected = (long)width * height * 4;
        if (rgba.Length < expected)
        {
            throw new ArgumentException($"RGBA 缓冲区过小：需要 {expected} 字节，实际 {rgba.Length} 字节。", nameof(rgba));
        }

        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var bitmap = new SKBitmap(info);
        try
        {
            var pixels = bitmap.GetPixelSpan();
            int rowBytes = bitmap.RowBytes;
            int rowSize = width * 4;
            for (int y = 0; y < height; y++)
            {
                rgba.Slice(y * rowSize, rowSize).CopyTo(pixels.Slice(y * rowBytes, rowSize));
            }

            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    /// <summary>按扩展名推断格式；未知返回 null。</summary>
    public static ImageFileFormat? InferFormat(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => ImageFileFormat.Png,
            ".jpg" or ".jpeg" => ImageFileFormat.Jpeg,
            ".webp" => ImageFileFormat.Webp,
            ".bmp" => ImageFileFormat.Bmp,
            ".tif" or ".tiff" => ImageFileFormat.Tiff,
            _ => null
        };
    }

    /// <summary>把 Core 格式转换为扩展名（用于生成输出文件名）。</summary>
    public static string GetExtension(ImageFileFormat format) => format switch
    {
        ImageFileFormat.Png => ".png",
        ImageFileFormat.Jpeg => ".jpg",
        ImageFileFormat.Webp => ".webp",
        ImageFileFormat.Bmp => ".bmp",
        ImageFileFormat.Tiff => ".tiff",
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    private static SKEncodedImageFormat ToSkFormat(ImageFileFormat format) => format switch
    {
        ImageFileFormat.Png => SKEncodedImageFormat.Png,
        ImageFileFormat.Jpeg => SKEncodedImageFormat.Jpeg,
        ImageFileFormat.Webp => SKEncodedImageFormat.Webp,
        ImageFileFormat.Bmp => SKEncodedImageFormat.Bmp,
        ImageFileFormat.Tiff => throw new ImageCodecException("Skia 不支持 TIFF 编码。"),
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    private static SKBitmap ApplyOrientation(SKBitmap source, SKEncodedOrigin origin)
    {
        if (origin == SKEncodedOrigin.TopLeft)
        {
            return source;
        }

        int width = source.Width;
        int height = source.Height;
        bool swapDimensions = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

        int destWidth = swapDimensions ? height : width;
        int destHeight = swapDimensions ? width : height;
        var info = new SKImageInfo(destWidth, destHeight, source.ColorType, source.AlphaType);
        var dest = new SKBitmap(info);

        try
        {
            using var canvas = new SKCanvas(dest);
            // SKMatrix 参数顺序：(scaleX, skewX, transX, skewY, scaleY, transY, ...)
            SKMatrix matrix = origin switch
            {
                SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, width, 0, 1, 0, 0, 0, 1),
                SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, width, 0, -1, height, 0, 0, 1),
                SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, height, 0, 0, 1),
                SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
                SKEncodedOrigin.RightTop => new SKMatrix(0, -1, height, 1, 0, 0, 0, 0, 1),
                SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, height, -1, 0, width, 0, 0, 1),
                SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, width, 0, 0, 1),
                _ => SKMatrix.Identity
            };

            canvas.SetMatrix(matrix);
            using var paint = new SKPaint();
            // 方向变换为轴对齐翻转/旋转，最近邻采样保证像素不被模糊
            canvas.DrawBitmap(source, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest), paint);
            canvas.Flush();
            return dest;
        }
        catch
        {
            dest.Dispose();
            throw;
        }
    }

    private static void Unpremultiply(byte[] rgba, int pixelCount)
    {
        for (int i = 0; i < pixelCount; i++)
        {
            int offset = i * 4;
            byte alpha = rgba[offset + 3];
            if (alpha == 255)
            {
                continue;
            }

            if (alpha == 0)
            {
                rgba[offset] = 0;
                rgba[offset + 1] = 0;
                rgba[offset + 2] = 0;
                continue;
            }

            rgba[offset] = UnpremultiplyChannel(rgba[offset], alpha);
            rgba[offset + 1] = UnpremultiplyChannel(rgba[offset + 1], alpha);
            rgba[offset + 2] = UnpremultiplyChannel(rgba[offset + 2], alpha);
        }
    }

    private static byte UnpremultiplyChannel(byte value, byte alpha)
    {
        int result = (value * 255 + alpha / 2) / alpha;
        return (byte)Math.Min(255, result);
    }

    private static string DescribeCodecResult(SKCodecResult result, string path) => result switch
    {
        SKCodecResult.IncompleteInput => $"图片数据不完整（文件可能被截断）：{path}",
        SKCodecResult.InvalidInput => $"图片数据无效：{path}",
        SKCodecResult.InvalidConversion => $"图片像素格式无法转换：{path}",
        SKCodecResult.InvalidScale => $"图片缩放参数无效：{path}",
        SKCodecResult.InvalidParameters => $"图片解码参数无效：{path}",
        SKCodecResult.CouldNotRewind => $"无法回退图片数据流：{path}",
        SKCodecResult.Unimplemented => $"当前图片格式或操作不受支持：{path}",
        SKCodecResult.ErrorInInput => $"图片解码发生错误：{path}",
        SKCodecResult.InternalError => $"图片解码器内部错误：{path}",
        _ => $"图片解码失败（{result}）：{path}"
    };

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时文件清理失败不应影响主流程；目标文件已经原子替换
        }
    }
}
