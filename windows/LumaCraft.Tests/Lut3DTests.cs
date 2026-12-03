using LumaCraft.Core.Lut;
using Xunit;

namespace LumaCraft.Tests;

public sealed class Lut3DTests
{
    [Theory]
    [InlineData(17)]
    [InlineData(33)]
    public void ParseCube_Identity_DoesNotChangeColors(int size)
    {
        Lut3D lut = Lut3D.ParseCube(CubeFactory.Identity(size));

        Assert.Equal(size, lut.Size);
        Assert.Equal(size * size * size * 3, lut.GetRawData().Length);

        var (r, g, b) = lut.Apply(0.3f, 0.6f, 0.9f, 1f);
        Assert.InRange(r, 0.3f - 1e-4f, 0.3f + 1e-4f);
        Assert.InRange(g, 0.6f - 1e-4f, 0.6f + 1e-4f);
        Assert.InRange(b, 0.9f - 1e-4f, 0.9f + 1e-4f);

        // 强度为 0 时必须完全保留输入
        var (zr, zg, zb) = lut.Apply(0.3f, 0.6f, 0.9f, 0f);
        Assert.Equal(0.3f, zr);
        Assert.Equal(0.6f, zg);
        Assert.Equal(0.9f, zb);
    }

    [Fact]
    public void ParseCube_DataOrder_RedVariesFastest()
    {
        const int size = 17;
        Lut3D lut = Lut3D.ParseCube(CubeFactory.Build(
            size,
            (r, g, b) => (r / 16f, g / 16f, b / 16f)));

        ReadOnlySpan<float> data = lut.GetRawData();
        Assert.Equal(1f / 16f, data[3], 5);          // r=1 的第一项（红最快）
        Assert.Equal(1f / 16f, data[52], 5);         // g=1（蓝最慢、绿次之）
        Assert.Equal(1f / 16f, data[(size * size) * 3 + 2], 5); // b=1
    }

    [Fact]
    public void Apply_ConstantLut_BlendsByStrength()
    {
        Lut3D red = Lut3D.ParseCube(CubeFactory.Constant(17, 1f, 0f, 0f));

        var full = red.Apply(0.2f, 0.4f, 0.6f, 1f);
        Assert.Equal(1f, full.R);
        Assert.Equal(0f, full.G);
        Assert.Equal(0f, full.B);

        var half = red.Apply(0.2f, 0.4f, 0.6f, 0.5f);
        Assert.InRange(half.R, 0.6f - 1e-4f, 0.6f + 1e-4f);
        Assert.InRange(half.G, 0.2f - 1e-4f, 0.2f + 1e-4f);
        Assert.InRange(half.B, 0.3f - 1e-4f, 0.3f + 1e-4f);
    }

    [Fact]
    public void ApplyToRgbaBytes_PreservesAlphaAndRespectsStrength()
    {
        Lut3D red = Lut3D.ParseCube(CubeFactory.Constant(17, 1f, 0f, 0f));
        var pixels = new byte[]
        {
            10, 20, 30, 40,
            200, 100, 50, 128
        };

        red.ApplyToRgbaBytes(pixels, width: 2, height: 1, strength: 1f);

        Assert.Equal(255, pixels[0]);
        Assert.Equal(0, pixels[1]);
        Assert.Equal(0, pixels[2]);
        Assert.Equal(40, pixels[3]);

        Assert.Equal(255, pixels[4]);
        Assert.Equal(0, pixels[5]);
        Assert.Equal(0, pixels[6]);
        Assert.Equal(128, pixels[7]);

        // 强度 0 完全不动
        var untouched = new byte[] { 1, 2, 3, 4 };
        red.ApplyToRgbaBytes(untouched, width: 1, height: 1, strength: 0f);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, untouched);
    }

    [Fact]
    public void ParseCube_DomainMinMax_MapsInputRange()
    {
        string cube = CubeFactory.Build(
            17,
            (r, g, b) => (r / 16f, g / 16f, b / 16f),
            header: "DOMAIN_MIN 0 0 0\nDOMAIN_MAX 2 2 2");

        Lut3D lut = Lut3D.ParseCube(cube);
        Assert.Equal(2f, lut.DomainMax[0], 5);

        var (r, g, b) = lut.Apply(1f, 1f, 1f, 1f);
        Assert.InRange(r, 0.5f - 1e-4f, 0.5f + 1e-4f);
        Assert.InRange(g, 0.5f - 1e-4f, 0.5f + 1e-4f);
        Assert.InRange(b, 0.5f - 1e-4f, 0.5f + 1e-4f);
    }

    [Fact]
    public void ParseCube_MissingSize_Throws()
    {
        string cube = "0.0 0.0 0.0\n1.0 1.0 1.0\n";
        var ex = Assert.Throws<LutFormatException>(() => Lut3D.ParseCube(cube));
        Assert.Contains("LUT_3D_SIZE", ex.Message);
    }

    [Fact]
    public void ParseCube_UnsupportedSize_Throws()
    {
        string cube = CubeFactory.Identity(17).Replace("LUT_3D_SIZE 17", "LUT_3D_SIZE 10");
        var ex = Assert.Throws<LutFormatException>(() => Lut3D.ParseCube(cube));
        Assert.Contains("不支持的 LUT 尺寸", ex.Message);
    }

    [Fact]
    public void ParseCube_DataCountMismatch_Throws()
    {
        string cube = "LUT_3D_SIZE 17\n0.0 0.0 0.0\n";
        var ex = Assert.Throws<LutFormatException>(() => Lut3D.ParseCube(cube));
        Assert.Contains("数量不匹配", ex.Message);
    }

    [Fact]
    public void ParseCube_NonFiniteValue_Throws()
    {
        // 1e999 在 float 解析中溢出为 Infinity，用于验证有限性检查
        string cube = CubeFactory.Identity(17).Replace("0.000000 0.000000 0.000000", "1e999 0.0 0.0");
        var ex = Assert.Throws<LutFormatException>(() => Lut3D.ParseCube(cube));
        Assert.Contains("不是有限浮点数", ex.Message);
    }

    [Fact]
    public void ParseCube_UnknownDirective_Throws()
    {
        string cube = "LUT_3D_SIZE 17\nFOO_BAR 1\n" + CubeFactory.Identity(17);
        var ex = Assert.Throws<LutFormatException>(() => Lut3D.ParseCube(cube));
        Assert.Contains("未知指令", ex.Message);
    }

    [Fact]
    public void ParseCube_DuplicateSize_Throws()
    {
        string cube = "LUT_3D_SIZE 17\nLUT_3D_SIZE 17\n";
        var ex = Assert.Throws<LutFormatException>(() => Lut3D.ParseCube(cube));
        Assert.Contains("重复", ex.Message);
    }

    [Fact]
    public void ParseCube_InvalidStrength_Throws()
    {
        Lut3D lut = Lut3D.ParseCube(CubeFactory.Identity(17));
        Assert.Throws<ArgumentOutOfRangeException>(() => lut.Apply(0.5f, 0.5f, 0.5f, -0.1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => lut.Apply(0.5f, 0.5f, 0.5f, 1.1f));
    }

    [Fact]
    public void Presets_AllCreateAndStayInRange()
    {
        foreach (string name in LutPresets.Names)
        {
            Lut3D lut = LutPresets.Create(name);
            Assert.Equal(LutPresets.PresetSize, lut.Size);

            var (r, g, b) = lut.Apply(0.25f, 0.5f, 0.75f, 1f);
            Assert.InRange(r, 0f, 1f);
            Assert.InRange(g, 0f, 1f);
            Assert.InRange(b, 0f, 1f);
        }

        Lut3D identity = LutPresets.Create("identity");
        var identityColor = identity.Apply(0.25f, 0.5f, 0.75f, 1f);
        Assert.InRange(identityColor.R, 0.25f - 1e-4f, 0.25f + 1e-4f);
        Assert.False(LutPresets.TryCreate("not-a-preset", out _));
    }

    [Fact]
    public void AiLookPresets_HaveChineseNamesAndResolveAliases()
    {
        Assert.Equal("AI 自然", LutPresets.DisplayName("ai-natural"));
        Assert.True(LutPresets.IsAiLook("AI 人像"));
        Assert.True(LutPresets.IsAiLook("ai-cinematic"));

        foreach (string name in new[]
                 {
                     "ai-natural", "ai-portrait", "ai-landscape", "ai-cinematic",
                     "ai-film", "ai-vivid", "ai-night"
                 })
        {
            Lut3D lut = LutPresets.Create(name);
            Assert.Equal(LutPresets.PresetSize, lut.Size);
        }

        Lut3D byId = LutPresets.Create("ai-natural");
        Lut3D byDisplay = LutPresets.Create("AI 自然");
        var idColor = byId.Apply(0.2f, 0.5f, 0.8f, 1f);
        var displayColor = byDisplay.Apply(0.2f, 0.5f, 0.8f, 1f);
        Assert.Equal(idColor.R, displayColor.R, 4);
        Assert.Equal(idColor.G, displayColor.G, 4);
        Assert.Equal(idColor.B, displayColor.B, 4);
    }

    [Fact]
    public void LoadFile_ReadsCubeAndReportsMissingFile()
    {
        using var temp = new TempDirectory();
        string path = temp.WriteFile("test.cube", CubeFactory.Identity(17));

        Lut3D lut = Lut3D.LoadFile(path);
        Assert.Equal(17, lut.Size);

        Assert.Throws<LutFormatException>(() => Lut3D.LoadFile(Path.Combine(temp.Path, "missing.cube")));
    }
}
