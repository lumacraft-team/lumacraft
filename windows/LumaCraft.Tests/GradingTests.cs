using LumaCraft.Core.Grading;
using LumaCraft.Core.Imaging;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>调色盘核心算法：色轮/主调色/曲线/限定器/示波器。</summary>
public sealed class GradingTests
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

    private static byte[] PatternRgba(int width, int height)
    {
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int offset = (y * width + x) * 4;
                rgba[offset] = (byte)(x * 255 / Math.Max(1, width - 1));
                rgba[offset + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
                rgba[offset + 2] = (byte)((x + y) * 255 / Math.Max(1, width + height - 2));
                rgba[offset + 3] = 255;
            }
        }

        return rgba;
    }

    [Fact]
    public void ColorWheels_IdentityAndZeroStrength_LeavePixelsUnchanged()
    {
        byte[] original = PatternRgba(16, 8);
        byte[] identity = (byte[])original.Clone();
        ColorWheels.ApplyToRgbaBytes(identity, 16, 8, ColorWheels.Neutral);

        byte[] zero = (byte[])original.Clone();
        var wheels = new ColorWheels
        {
            Lift = new ColorWheelValue(0.4f, -0.2f, 0.1f, 0.2f),
            Gamma = new ColorWheelValue(0.3f, 0.1f, -0.2f, 0.1f)
        };
        ColorWheels.ApplyToRgbaBytes(zero, 16, 8, wheels, strength: 0f);

        Assert.Equal(original, identity);
        Assert.Equal(original, zero);
    }

    [Fact]
    public void ColorWheels_ExtremeValues_ProduceValidBytes()
    {
        byte[] rgba = PatternRgba(32, 16);
        var wheels = new ColorWheels
        {
            Lift = new ColorWheelValue(1f, -1f, 1f, -1f),
            Gamma = new ColorWheelValue(-1f, 1f, -1f, 1f),
            Gain = new ColorWheelValue(1f, -1f, 1f, -1f),
            Offset = new ColorWheelValue(-1f, 1f, -1f, 1f)
        };

        ColorWheels.ApplyToRgbaBytes(rgba, 32, 16, wheels, 0.75f);

        for (int i = 0; i < rgba.Length; i += 4)
        {
            Assert.InRange(rgba[i], 0, 255);
            Assert.InRange(rgba[i + 1], 0, 255);
            Assert.InRange(rgba[i + 2], 0, 255);
            Assert.Equal(255, rgba[i + 3]);
        }
    }

    [Fact]
    public void ColorWheels_PositiveGamma_BrightensMidGray()
    {
        byte[] rgba = SolidRgba(1, 1, 128, 128, 128);
        var wheels = new ColorWheels
        {
            Gamma = new ColorWheelValue(0, 0, 0, 0.5f)
        };

        ColorWheels.ApplyToRgbaBytes(rgba, 1, 1, wheels);

        Assert.True(rgba[0] > 128, $"正 Gamma 应提亮中间调，实际 {rgba[0]}");
        Assert.Equal(rgba[0], rgba[1]);
        Assert.Equal(rgba[0], rgba[2]);
    }

    [Fact]
    public void Primaries_IdentityAndZeroStrength_LeavePixelsUnchanged()
    {
        byte[] original = PatternRgba(8, 8);
        byte[] identity = (byte[])original.Clone();
        Primaries.ApplyToRgbaBytes(identity, 8, 8, Primaries.Neutral);
        Assert.Equal(original, identity);

        byte[] zero = (byte[])original.Clone();
        var primaries = new Primaries { Exposure = 2f, Saturation = 0.5f, Temperature = 0.5f };
        Primaries.ApplyToRgbaBytes(zero, 8, 8, primaries, strength: 0f);
        Assert.Equal(original, zero);
    }

    [Fact]
    public void ColorAdjustments_ExposureAndStrength_BehaveAsExpected()
    {
        byte[] original = SolidRgba(4, 4, 100, 100, 100);
        byte[] zero = (byte[])original.Clone();
        ColorAdjustments.ApplyToRgbaBytes(
            zero, 4, 4, new ColorAdjustments { Exposure = 1f }, strength: 0f);
        Assert.Equal(original, zero);

        byte[] exposed = SolidRgba(4, 4, 100, 100, 100);
        ColorAdjustments.ApplyToRgbaBytes(exposed, 4, 4, new ColorAdjustments { Exposure = 1f });
        Assert.True(exposed[0] > 150, $"曝光 +1EV 应提亮，实际 {exposed[0]}");
    }

    [Fact]
    public void ColorAdjustments_WithCurves_PreservesAlpha()
    {
        byte[] rgba = SolidRgba(2, 2, 64, 64, 64, 200);
        var curves = new CurveSet
        {
            Luma = Curve.FromPairs((0f, 0f), (0.5f, 0.6f), (1f, 1f))
        };

        ColorAdjustments.ApplyToRgbaBytes(rgba, 2, 2, new ColorAdjustments(), curves);

        Assert.Equal(200, rgba[3]);
        Assert.True(rgba[0] > 64);
    }

    [Fact]
    public void Curve_IdentityAndMonotonicInterpolation()
    {
        Assert.True(Curve.Identity.IsIdentity());
        Assert.Equal(0.3f, Curve.Identity.Sample(0.3f), 4);

        Curve curve = Curve.FromPairs((0f, 0f), (0.25f, 0.20f), (0.75f, 0.85f), (1f, 1f));
        float previous = -1f;
        for (int i = 0; i <= 100; i++)
        {
            float value = curve.Sample(i / 100f);
            Assert.InRange(value, 0f, 1f);
            Assert.True(value >= previous - 1e-4f, "单调曲线不应回勾");
            previous = value;
        }

        Assert.Throws<ArgumentException>(() => Curve.Create(
            new CurvePoint(0f, 0f), new CurvePoint(0f, 1f)));
    }

    [Fact]
    public void Qualifier_SelectsRedButNotBlue_AndInvertSwaps()
    {
        byte[] rgba = SolidRgba(2, 1, 255, 0, 0);
        int blueOffset = 4;
        rgba[blueOffset] = 0;
        rgba[blueOffset + 1] = 0;
        rgba[blueOffset + 2] = 255;

        var qualifier = new Qualifier
        {
            HueCenter = 0,
            HueRange = 10,
            HueFeather = 5,
            SaturationFeather = 0,
            LumaFeather = 0
        };
        float[] mask = qualifier.BuildMask(rgba, 2, 1);

        Assert.True(mask[0] > 0.95f, $"红色应被选中，实际 {mask[0]}");
        Assert.True(mask[1] < 0.05f, $"蓝色不应被选中，实际 {mask[1]}");

        float[] inverted = (qualifier with { Invert = true }).BuildMask(rgba, 2, 1);
        Assert.True(inverted[0] < 0.05f);
        Assert.True(inverted[1] > 0.95f);
    }

    [Fact]
    public void Qualifier_FullRange_SelectsEverything()
    {
        byte[] rgba = SolidRgba(3, 3, 128, 128, 128);
        var qualifier = new Qualifier { HueRange = 180, SaturationMin = 0, SaturationMax = 1, LumaMin = 0, LumaMax = 1 };

        Assert.True(qualifier.IsFullRange());
        float[] mask = qualifier.BuildMask(rgba, 3, 3);
        Assert.All(mask, static value => Assert.True(value > 0.99f));
    }

    [Fact]
    public void SceneLookPresets_AllApplyAndKeepWheelsAndCurves()
    {
        Assert.Equal(7, SceneLookPresets.All.Count);
        var state = new GradeState
        {
            Wheels = new ColorWheels
            {
                Lift = new ColorWheelValue(0.1f, -0.1f, 0.2f, 0.1f)
            },
            LumaCurve = "0,0;0.5,0.6;1,1"
        };

        foreach (SceneLookPreset preset in SceneLookPresets.All)
        {
            GradeState applied = preset.Apply(state);
            Assert.Equal(state.Wheels, applied.Wheels);
            Assert.Equal(state.LumaCurve, applied.LumaCurve);
            Assert.Equal(preset.Lut, applied.Lut);
            Assert.Equal(preset.Exposure, applied.Primaries.Exposure, 5);
            Assert.Equal(preset.Shadows, applied.Adjustments.Shadows, 5);
        }

        Assert.NotNull(SceneLookPresets.Find("暖色美食"));
        Assert.NotNull(SceneLookPresets.Find("outdoor-cool"));
        Assert.Null(SceneLookPresets.Find("不存在"));
    }

    [Fact]
    public void HslCurves_Identity_LeavesPixelsUnchanged()
    {
        byte[] original = PatternRgba(12, 8);
        byte[] actual = (byte[])original.Clone();

        HslCurves.Neutral.ApplyToRgbaBytes(actual, 12, 8);

        Assert.Equal(original, actual);
    }

    [Fact]
    public void HueVsSat_ZeroAtRed_DesaturatesPureRed()
    {
        byte[] rgba = SolidRgba(2, 2, 255, 0, 0);
        var curves = new HslCurves { HueVsSat = "0,0;1,0.5" };

        curves.ApplyToRgbaBytes(rgba, 2, 2);

        Assert.Equal(rgba[0], rgba[1]);
        Assert.Equal(rgba[1], rgba[2]);
        Assert.True(rgba[0] > 250, $"红色饱和度归零后应接近白色，实际 R={rgba[0]}");
    }

    [Fact]
    public void HueVsHue_RedToGreen_ChangesHue()
    {
        byte[] rgba = SolidRgba(2, 2, 255, 0, 0);
        var curves = new HslCurves { HueVsHue = "0,0.333;1,1" };

        curves.ApplyToRgbaBytes(rgba, 2, 2);

        Assert.True(rgba[1] > rgba[0], $"色相应转向绿色，实际 R={rgba[0]} G={rgba[1]} B={rgba[2]}");
        Assert.True(rgba[1] > 200);
    }

    [Fact]
    public void HslCurves_StrengthZero_LeavesPixelsUnchanged()
    {
        byte[] original = PatternRgba(8, 8);
        byte[] actual = (byte[])original.Clone();
        var curves = new HslCurves
        {
            HueVsHue = "0,0.2;1,0.8",
            LumVsSat = "0,0;1,1"
        };

        curves.ApplyToRgbaBytes(actual, 8, 8, strength: 0f);

        Assert.Equal(original, actual);
    }

    [Fact]
    public void Scopes_HistogramCountsSumToSampleCount()
    {
        byte[] rgba = PatternRgba(16, 12);
        HistogramData histogram = Scopes.Histogram(rgba, 16, 12, maxDimension: 16);

        Assert.Equal(16 * 12, histogram.SampleCount);
        Assert.Equal(histogram.SampleCount, histogram.Luma.Sum());
        Assert.Equal(histogram.SampleCount, histogram.Red.Sum());
        Assert.Equal(histogram.SampleCount, histogram.Green.Sum());
        Assert.Equal(histogram.SampleCount, histogram.Blue.Sum());
        Assert.All(histogram.Luma, static value => Assert.True(value >= 0));
    }

    [Fact]
    public void Scopes_WaveformParadeAndVectorscope_HaveValidSizesAndCounts()
    {
        byte[] rgba = PatternRgba(20, 10);
        WaveformData waveform = Scopes.Waveform(rgba, 20, 10, columns: 32, bins: 16, sampleStep: 1);
        Assert.Equal(32, waveform.Width);
        Assert.Equal(16, waveform.Height);
        Assert.Equal(32 * 16, waveform.Bins.Length);
        Assert.Equal(20 * 10, waveform.Bins.Sum());
        Assert.True(waveform.MaxCount > 0);

        RgbParadeData parade = Scopes.RgbParade(rgba, 20, 10, columns: 16, bins: 8, sampleStep: 2);
        Assert.Equal(20 * 10 / 4, parade.Red.Sum());
        Assert.Equal(parade.Red.Sum(), parade.Green.Sum());
        Assert.Equal(parade.Blue.Sum(), parade.Red.Sum());

        VectorscopeData vectorscope = Scopes.Vectorscope(rgba, 20, 10, 32, 32, sampleStep: 2);
        Assert.Equal(20 * 10 / 4, vectorscope.Bins.Sum());
        Assert.True(vectorscope.MaxCount > 0);
    }
}
