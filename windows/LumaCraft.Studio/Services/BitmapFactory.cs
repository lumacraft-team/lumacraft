using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Studio.Services;

/// <summary>待转换为 WPF 位图的 BGRA 像素帧。</summary>
public readonly record struct PreviewFrame(byte[] Bgra, int Width, int Height);

/// <summary>解码结果：预览帧 + 原图尺寸（原图尺寸用于信息展示与 1:1 缩放）。</summary>
public readonly record struct DecodedPreview(PreviewFrame Frame, int SourceWidth, int SourceHeight);

/// <summary>
/// SkiaSharp → WriteableBitmap 的桥接。
///
/// 线程约定：
/// - <see cref="LoadPreview"/> / <see cref="FromBitmap"/> 为纯 CPU 工作，可在线程池执行，
///   只产出 BGRA 字节；
/// - <see cref="ToWriteableBitmap"/> 必须在 UI 线程调用（WriteableBitmap 是 DispatcherObject），
///   写入后 Freeze，便于跨线程安全共享。
/// 所有 SKBitmap 都由调用方释放或在此方法内部释放，避免泄漏。
/// </summary>
public static class BitmapFactory
{
    /// <summary>把 SKBitmap 缩放（可选）并转换为 BGRA 预览帧。不释放传入的 source。</summary>
    public static PreviewFrame FromBitmap(SKBitmap source, int maxEdge)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (maxEdge < 32)
        {
            maxEdge = 32;
        }

        SKBitmap? resized = null;
        try
        {
            SKBitmap working = source;
            int longEdge = Math.Max(source.Width, source.Height);
            if (longEdge > maxEdge)
            {
                double scale = (double)maxEdge / longEdge;
                int width = Math.Max(1, (int)Math.Round(source.Width * scale));
                int height = Math.Max(1, (int)Math.Round(source.Height * scale));
                resized = SkiaImageCodec.Resize(source, width, height);
                working = resized;
            }

            // ToRgbaBytes 会反预乘 alpha，得到直通颜色，适合 WPF 合成
            byte[] rgba = SkiaImageCodec.ToRgbaBytes(working);

            // RGBA → BGRA：逐像素交换 R/B，避免额外分配
            for (int i = 0; i + 3 < rgba.Length; i += 4)
            {
                (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]);
            }

            return new PreviewFrame(rgba, working.Width, working.Height);
        }
        finally
        {
            resized?.Dispose();
        }
    }

    /// <summary>解码图片并生成不超过 maxEdge 的预览帧（线程池安全）。</summary>
    public static PreviewFrame LoadPreview(string path, int maxEdge, CancellationToken cancellationToken = default)
    {
        return LoadPreviewWithInfo(path, maxEdge, cancellationToken).Frame;
    }

    /// <summary>解码图片：返回预览帧与原图尺寸，供界面显示分辨率与计算 1:1 缩放。</summary>
    public static DecodedPreview LoadPreviewWithInfo(
        string path, int maxEdge, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("图片路径不能为空。", nameof(path));
        }

        using SKBitmap bitmap = SkiaImageCodec.DecodeFile(
            path, SkiaImageCodec.DefaultMaxPixels, cancellationToken);
        PreviewFrame frame = FromBitmap(bitmap, maxEdge);
        return new DecodedPreview(frame, bitmap.Width, bitmap.Height);
    }

    /// <summary>在 UI 线程创建 WriteableBitmap 并写入像素，随后 Freeze。</summary>
    public static WriteableBitmap ToWriteableBitmap(PreviewFrame frame)
    {
        if (frame.Width <= 0 || frame.Height <= 0)
        {
            throw new ArgumentException("预览帧尺寸非法。", nameof(frame));
        }

        int stride = checked(frame.Width * 4);
        if (frame.Bgra.Length < (long)stride * frame.Height)
        {
            throw new ArgumentException("预览帧像素数据不足。", nameof(frame));
        }

        var bitmap = new WriteableBitmap(
            frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null);
        bitmap.WritePixels(
            new Int32Rect(0, 0, frame.Width, frame.Height),
            frame.Bgra,
            stride,
            0);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>从磁盘创建缩略图（用于图片库卡片）。</summary>
    public static PreviewFrame LoadThumbnail(string path, CancellationToken cancellationToken = default)
    {
        return LoadPreview(path, 128, cancellationToken);
    }
}
