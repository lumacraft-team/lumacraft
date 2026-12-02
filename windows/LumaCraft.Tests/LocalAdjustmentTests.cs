using LumaCraft.Core.Imaging;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>局部调色掩膜与按掩膜烘焙。</summary>
public sealed class LocalAdjustmentTests
{
    private static byte[] SolidRgba(int width, int height, byte r, byte g, byte b, byte a = 255)
    {
        var rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            int offset = i * 4;
            rgba[offset] = r;
            rgba[offset + 1] = g;
            rgba[offset + 2] = b;
            rgba[offset + 3] = a;
        }

        return rgba;
    }

    [Fact]
    public void RadialMask_SelectsCenter_NotCorner()
    {
        byte[] rgba = SolidRgba(64, 64, 128, 128, 128);
        var settings = new LocalAdjustmentSettings
        {
            MaskType = MaskType.Radial,
            CenterX = 0.5f,
            CenterY = 0.5f,
            RadiusX = 0.3f,
            RadiusY = 0.3f,
            Feather = 0f
        };

        float[] mask = LocalAdjustment.GenerateMask(rgba, 64, 64, settings);

        Assert.True(mask[32 * 64 + 32] > 0.99f, "中心应被选中");
        Assert.True(mask[0] < 0.01f, "角落不应被选中");
        Assert.True(mask[31 * 64 + 31] > 0.99f);
    }

    [Fact]
    public void LinearMask_ProgressesFromStartToEnd()
    {
        byte[] rgba = SolidRgba(32, 1, 128, 128, 128);
        var settings = new LocalAdjustmentSettings
        {
            MaskType = MaskType.Linear,
            StartX = 0f,
            StartY = 0.5f,
            EndX = 1f,
            EndY = 0.5f,
            Feather = 0.5f
        };

        float[] mask = LocalAdjustment.GenerateMask(rgba, 32, 1, settings);

        Assert.True(mask[0] < 0.2f);
        Assert.True(mask[^1] > 0.8f);
        Assert.True(mask[16] is > 0.2f and < 0.8f);
    }

    [Fact]
    public void LumaRangeMask_SelectsBright_NotDark()
    {
        byte[] rgba = SolidRgba(2, 1, 0, 0, 0);
        int white = 4;
        rgba[white] = 255;
        rgba[white + 1] = 255;
        rgba[white + 2] = 255;

        var settings = new LocalAdjustmentSettings
        {
            MaskType = MaskType.LumaRange,
            LumaMin = 0.5f,
            LumaMax = 1f,
            Feather = 0.2f
        };

        float[] mask = LocalAdjustment.GenerateMask(rgba, 2, 1, settings);
        Assert.True(mask[0] < 0.01f, $"黑像素不应选中，实际 {mask[0]}");
        Assert.True(mask[1] > 0.99f, $"白像素应选中，实际 {mask[1]}");
    }

    [Fact]
    public void ColorRangeMask_GreensSelectsGreen_NotRed()
    {
        byte[] rgba = SolidRgba(2, 1, 255, 0, 0);
        int green = 4;
        rgba[green] = 0;
        rgba[green + 1] = 200;
        rgba[green + 2] = 40;

        var settings = new LocalAdjustmentSettings
        {
            MaskType = MaskType.ColorRange,
            ColorTarget = ColorRangeTarget.Greens,
            Feather = 0.1f
        };

        float[] mask = LocalAdjustment.GenerateMask(rgba, 2, 1, settings);
        Assert.True(mask[0] < 0.05f, $"红色不应选中，实际 {mask[0]}");
        Assert.True(mask[1] > 0.5f, $"绿色应选中，实际 {mask[1]}");
    }

    [Fact]
    public void MaskInvert_SwapsSelection()
    {
        byte[] rgba = SolidRgba(16, 16, 128, 128, 128);
        var settings = new LocalAdjustmentSettings
        {
            MaskType = MaskType.Radial,
            RadiusX = 0.2f,
            RadiusY = 0.2f,
            Feather = 0f
        };

        float[] normal = LocalAdjustment.GenerateMask(rgba, 16, 16, settings);
        float[] inverted = LocalAdjustment.GenerateMask(rgba, 16, 16, settings with { Invert = true });

        for (int i = 0; i < normal.Length; i++)
        {
            Assert.Equal(1f, normal[i] + inverted[i], 4);
        }
    }

    [Fact]
    public void ApplyLocalExposure_OnlyChangesMaskedCenter_AndKeepsAlpha()
    {
        byte[] rgba = SolidRgba(32, 32, 100, 100, 100, 200);
        var settings = new LocalAdjustmentSettings
        {
            MaskType = MaskType.Radial,
            RadiusX = 0.2f,
            RadiusY = 0.2f,
            Feather = 0f,
            Strength = 1f,
            Exposure = 2f
        };

        LocalAdjustment.ApplyToRgbaBytes(rgba, 32, 32, settings);

        int center = (16 * 32 + 16) * 4;
        int corner = 0;
        Assert.True(rgba[center] > 100, $"中心应被提亮，实际 {rgba[center]}");
        Assert.Equal(100, rgba[corner]);
        Assert.Equal(200, rgba[center + 3]);
    }

    [Fact]
    public void ApplyWithPrecomputedMask_RespectsMaskOverride()
    {
        byte[] rgba = SolidRgba(2, 1, 100, 100, 100);
        var mask = new float[] { 1f, 0f };
        var settings = new LocalAdjustmentSettings
        {
            Exposure = 1f,
            Strength = 1f,
            Feather = 0f
        };

        LocalAdjustment.ApplyToRgbaBytes(rgba, 2, 1, settings, mask);

        Assert.True(rgba[0] > 100);
        Assert.Equal(100, rgba[4]);
    }

    [Fact]
    public void SubjectMaskGenerator_MissingModel_ThrowsReadableError()
    {
        using var bitmap = new SkiaSharp.SKBitmap(
            new SkiaSharp.SKImageInfo(2, 2, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul));

        var ex = Assert.Throws<SubjectMaskException>(
            () => SubjectMaskGenerator.Generate(bitmap, Path.Combine(Path.GetTempPath(), "no-subject-mask.onnx")));
        Assert.Contains("主体分割", ex.Message);
    }

    [Fact]
    public void MaskPreview_IsGrayscaleOpaque()
    {
        byte[] rgba = SolidRgba(2, 1, 0, 0, 0);
        var settings = new LocalAdjustmentSettings
        {
            MaskType = MaskType.Radial,
            Feather = 0f
        };

        byte[] preview = LocalAdjustment.GenerateMaskPreviewRgba(rgba, 2, 1, settings);
        Assert.Equal(2 * 1 * 4, preview.Length);
        Assert.Equal(preview[0], preview[1]);
        Assert.Equal(preview[1], preview[2]);
        Assert.Equal(255, preview[3]);
    }
}
