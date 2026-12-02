using LumaCraft.Core.Imaging;
using SkiaSharp;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>Skia 编解码与张量转换的往返测试（依赖 SkiaSharp 原生库，随包自动复制）。</summary>
public sealed class ImagingTests
{
    [Fact]
    public void Tensor_RoundTrip_PreservesSimplePixels()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(2, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bitmap.SetPixel(0, 0, new SKColor(255, 0, 0, 255));
        bitmap.SetPixel(1, 0, new SKColor(0, 0, 255, 255));

        var tensor = TensorUtils.ToTensor(bitmap);
        Assert.Equal(new[] { 1, 3, 1, 2 }, tensor.Dimensions.ToArray());

        var buffer = tensor.Buffer.Span;
        Assert.Equal(1f, buffer[0], 5); // R 像素 0
        Assert.Equal(0f, buffer[1], 5); // R 像素 1
        Assert.Equal(0f, buffer[2], 5); // G 像素 0
        Assert.Equal(0f, buffer[3], 5); // G 像素 1
        Assert.Equal(0f, buffer[4], 5); // B 像素 0
        Assert.Equal(1f, buffer[5], 5); // B 像素 1

        using var roundTripped = TensorUtils.ToBitmap(tensor);
        Assert.Equal(new SKColor(255, 0, 0, 255), roundTripped.GetPixel(0, 0));
        Assert.Equal(new SKColor(0, 0, 255, 255), roundTripped.GetPixel(1, 0));
    }

    [Fact]
    public void Tensor_MinusOneToOne_RoundTrip_PreservesSimplePixels()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(2, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bitmap.SetPixel(0, 0, new SKColor(255, 0, 0, 255));
        bitmap.SetPixel(1, 0, new SKColor(0, 0, 255, 255));

        var tensor = TensorUtils.ToTensor(bitmap, minusOneToOne: true);
        var buffer = tensor.Buffer.Span;
        Assert.Equal(1f, buffer[0], 5);   // R 255 → 1
        Assert.Equal(-1f, buffer[1], 5);  // R 0 → -1
        Assert.Equal(-1f, buffer[2], 5);  // G 0 → -1
        Assert.Equal(-1f, buffer[3], 5);
        Assert.Equal(-1f, buffer[4], 5);  // B 0 → -1
        Assert.Equal(1f, buffer[5], 5);   // B 255 → 1

        using var roundTripped = TensorUtils.ToBitmap(tensor, minusOneToOne: true);
        Assert.Equal(new SKColor(255, 0, 0, 255), roundTripped.GetPixel(0, 0));
        Assert.Equal(new SKColor(0, 0, 255, 255), roundTripped.GetPixel(1, 0));
    }

    [Fact]
    public void SaveAndDecode_Png_RoundTripsPixels()
    {
        using var temp = new TempDirectory();
        using var bitmap = new SKBitmap(new SKImageInfo(2, 2, SKColorType.Rgba8888, SKAlphaType.Premul));
        var color = new SKColor(12, 34, 56, 255);
        bitmap.SetPixel(0, 0, color);
        bitmap.SetPixel(1, 0, color);
        bitmap.SetPixel(0, 1, color);
        bitmap.SetPixel(1, 1, color);

        string path = Path.Combine(temp.Path, "out.png");
        SkiaImageCodec.Save(bitmap, path, ImageFileFormat.Png);

        using SKBitmap decoded = SkiaImageCodec.DecodeFile(path);
        Assert.Equal(2, decoded.Width);
        Assert.Equal(2, decoded.Height);

        byte[] rgba = SkiaImageCodec.ToRgbaBytes(decoded);
        Assert.Equal(12, rgba[0]);
        Assert.Equal(34, rgba[1]);
        Assert.Equal(56, rgba[2]);
        Assert.Equal(255, rgba[3]);
    }

    [Fact]
    public void Save_WithoutOverwrite_ThrowsSpecificException()
    {
        using var temp = new TempDirectory();
        using var bitmap = new SKBitmap(new SKImageInfo(1, 1, SKColorType.Rgba8888, SKAlphaType.Premul));
        string path = Path.Combine(temp.Path, "duplicate.png");

        SkiaImageCodec.Save(bitmap, path);
        Assert.Throws<ImageFileExistsException>(
            () => SkiaImageCodec.Save(bitmap, path, ImageFileFormat.Png, overwrite: false));
    }

    [Fact]
    public void Decode_CorruptFile_ThrowsImageCodecException()
    {
        using var temp = new TempDirectory();
        string path = temp.WriteFile("broken.png", "this is not a png");

        var ex = Assert.Throws<ImageCodecException>(() => SkiaImageCodec.DecodeFile(path));
        Assert.Contains("图片", ex.Message);
    }

    [Fact]
    public void Decode_MissingFile_Throws()
    {
        using var temp = new TempDirectory();
        Assert.Throws<ImageCodecException>(
            () => SkiaImageCodec.DecodeFile(Path.Combine(temp.Path, "missing.png")));
    }

    [Fact]
    public void Resize_ProducesRequestedDimensions()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(2, 2, SKColorType.Rgba8888, SKAlphaType.Premul));
        using SKBitmap resized = SkiaImageCodec.Resize(bitmap, 4, 4);
        Assert.Equal(4, resized.Width);
        Assert.Equal(4, resized.Height);
    }
}
