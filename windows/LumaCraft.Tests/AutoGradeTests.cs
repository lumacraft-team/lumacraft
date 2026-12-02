using LumaCraft.Core.AutoGrade;
using LumaCraft.Core.Grading;
using LumaCraft.Core.Imaging;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>自动调色分析器、风格库与 EXIF 先验。</summary>
public sealed class AutoGradeTests
{
    private static byte[] SolidRgba(int width, int height, byte r, byte g, byte b)
    {
        var rgba = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            int offset = i * 4;
            rgba[offset] = r;
            rgba[offset + 1] = g;
            rgba[offset + 2] = b;
            rgba[offset + 3] = 255;
        }

        return rgba;
    }

    [Fact]
    public void StyleLibrary_HasAtLeastThirtyUniqueStylesAndCategories()
    {
        StyleLibrary library = StyleLibrary.Default;

        Assert.True(library.Styles.Count >= StyleLibrary.MinimumBuiltInStyles,
            $"内置风格应 ≥30，实际 {library.Styles.Count}");
        Assert.Equal(library.Styles.Count,
            library.Styles.Select(static s => s.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(library.Styles.Count,
            library.Styles.Select(static s => s.Name).Distinct(StringComparer.Ordinal).Count());
        Assert.True(library.Styles.Select(static s => s.Category).Distinct().Count() >= 8);

        foreach (StylePreset style in library.Styles)
        {
            Assert.InRange(style.Strength, 0f, 1f);
            Assert.NotNull(style.GetLut());
        }
    }

    [Fact]
    public void StyleLibrary_JsonExtension_AddsAndOverridesStyles()
    {
        const string json = """
            {
              "version": 1,
              "styles": [{
                "id": "my-look",
                "name": "我的风格",
                "category": "热门",
                "description": "单元测试风格",
                "popularity": 42,
                "strength": 0.7,
                "scoreProfile": "natural",
                "adjustments": { "exposure": 0.1, "contrast": 0.05 },
                "curves": { "luma": [[0,0],[0.5,0.55],[1,1]] },
                "lutRecipe": { "contrast": 0.1, "saturation": 0.05 }
              }]
            }
            """;

        IReadOnlyList<StylePreset> parsed = StyleLibrary.ParseJson(json);
        Assert.Single(parsed);
        Assert.Equal("my-look", parsed[0].Id);
        Assert.NotNull(parsed[0].GetLut());

        StyleLibrary merged = StyleLibrary.Default.WithJson(json);
        Assert.Equal(StyleLibrary.Default.Styles.Count + 1, merged.Styles.Count);
        Assert.NotNull(merged.Find("my-look"));

        Assert.Throws<ArgumentException>(() => StyleLibrary.ParseJson(
            """{"styles":[{"id":"bad id","name":"x","category":"热门"}]}"""));
    }

    [Fact]
    public void Analyzer_DarkImage_SuggestsNightStyleInTopThree()
    {
        byte[] rgba = SolidRgba(32, 32, 12, 12, 12);
        var analyzer = new Analyzer();
        ImageStatistics statistics = analyzer.ComputeStatistics(rgba, 32, 32);

        Assert.True(statistics.IsDark);
        Assert.InRange(statistics.MeanLuma, 0.03, 0.06);

        IReadOnlyList<StyleSuggestion> suggestions =
            analyzer.SuggestStyles(statistics, new MetadataPriors(), StyleLibrary.Default);

        Assert.Equal(3, suggestions.Count);
        Assert.Contains(suggestions, static s => s.StyleId == "night");
        Assert.All(suggestions, s =>
        {
            Assert.InRange(s.Score, 0, 1);
            Assert.NotEmpty(s.Reasons);
        });
    }

    [Fact]
    public void Analyzer_SkinToneImage_SuggestsPortraitStyle()
    {
        byte[] rgba = SolidRgba(32, 32, 224, 172, 140);
        var analyzer = new Analyzer();
        ImageStatistics statistics = analyzer.ComputeStatistics(rgba, 32, 32);

        Assert.True(statistics.SkinRatio > 0.9, $"肤色占比 {statistics.SkinRatio}");
        IReadOnlyList<StyleSuggestion> suggestions =
            analyzer.SuggestStyles(statistics, new MetadataPriors(), StyleLibrary.Default);
        Assert.Equal("portrait", suggestions[0].StyleId);
    }

    [Fact]
    public void Analyzer_BrightDocument_SuggestsDocumentStyle()
    {
        // 九成白色 + 一成黑色：高亮度、低饱和、有清晰边缘
        var rgba = new byte[32 * 32 * 4];
        for (int y = 0; y < 32; y++)
        {
            for (int x = 0; x < 32; x++)
            {
                int offset = (y * 32 + x) * 4;
                byte value = y < 3 ? (byte)0 : (byte)255;
                rgba[offset] = value;
                rgba[offset + 1] = value;
                rgba[offset + 2] = value;
                rgba[offset + 3] = 255;
            }
        }

        var analyzer = new Analyzer();
        ImageStatistics statistics = analyzer.ComputeStatistics(rgba, 32, 32);
        IReadOnlyList<StyleSuggestion> suggestions =
            analyzer.SuggestStyles(statistics, new MetadataPriors(), StyleLibrary.Default);
        Assert.Equal("document", suggestions[0].StyleId);
    }

    [Fact]
    public void Analyzer_GreenLandscape_SuggestsLandscapeInTopThree()
    {
        var rgba = new byte[32 * 32 * 4];
        for (int i = 0; i < 32 * 32; i++)
        {
            int offset = i * 4;
            bool upper = (i / 32) < 12;
            rgba[offset] = upper ? (byte)90 : (byte)30;
            rgba[offset + 1] = upper ? (byte)160 : (byte)120;
            rgba[offset + 2] = upper ? (byte)230 : (byte)40;
            rgba[offset + 3] = 255;
        }

        var analyzer = new Analyzer();
        ImageStatistics statistics = analyzer.ComputeStatistics(rgba, 32, 32);
        Assert.True(statistics.GreenBlueRatio > 0.7);

        IReadOnlyList<StyleSuggestion> suggestions =
            analyzer.SuggestStyles(statistics, new MetadataPriors(), StyleLibrary.Default);
        Assert.Contains(suggestions, static s => s.StyleId == "landscape");
    }

    [Fact]
    public void Analyzer_MetadataPriors_AdjustRecipeAndReasons()
    {
        byte[] rgba = SolidRgba(16, 16, 80, 80, 80);
        var analyzer = new Analyzer();
        ImageStatistics statistics = analyzer.ComputeStatistics(rgba, 16, 16);

        var capture = new CaptureMetadata(
            Version: 1,
            CapturedAt: null,
            Device: "LumaCam",
            Lens: "wide",
            Iso: 3200,
            ShutterNs: 100_000_000,
            Aperture: 1.8,
            FocalLengthMm: 5.4,
            ZoomRatio: 1.0,
            WhiteBalanceKelvin: 3200,
            ExposureCompensation: -1.0,
            Flash: false,
            FocusDistance: 1.2,
            Width: 16,
            Height: 16,
            Orientation: 1,
            GpsLatitude: null,
            GpsLongitude: null,
            Lut: "film",
            FlatProfile: true,
            GyroCsv: null,
            App: "LumaCamera 1.0");
        var metadata = new ImageMetadataResult
        {
            FilePath = "in-memory.jpg",
            Exists = true,
            HasExif = true,
            Capture = capture
        };

        MetadataPriors priors = MetadataPriors.FromMetadata(metadata);
        Assert.Equal(3200, priors.Iso);
        Assert.Equal(0.1, priors.ShutterSeconds!.Value, 5);

        StylePreset style = StyleLibrary.Default.Find("natural")!;
        GradeRecipe recipe = analyzer.BuildRecipe(style, statistics, priors);

        Assert.True(recipe.Adjustments.Clarity < style.Adjustments.Clarity,
            "高 ISO 应降低清晰度");
        Assert.True(recipe.Adjustments.Contrast > style.Adjustments.Contrast,
            "平化 Log 应补回对比");
        Assert.NotNull(recipe.Lut);

        IReadOnlyList<StyleSuggestion> suggestions =
            analyzer.SuggestStyles(statistics, priors, StyleLibrary.Default);
        Assert.Contains(suggestions.SelectMany(static s => s.Reasons), static reason => reason.Contains("ISO 3200"));
    }

    [Fact]
    public void Analyzer_Downsample_KeepsStatisticsStableForLargeBitmap()
    {
        using var bitmap = new SkiaSharp.SKBitmap(
            new SkiaSharp.SKImageInfo(600, 400, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul));
        using (var canvas = new SkiaSharp.SKCanvas(bitmap))
        {
            canvas.Clear(new SkiaSharp.SKColor(40, 120, 60, 255));
        }

        var analyzer = new Analyzer();
        AnalysisResult result = analyzer.Analyze(bitmap, maxDimension: 128);
        Assert.InRange(result.Statistics.Width, 1, 128);
        Assert.InRange(result.Statistics.Height, 1, 128);
        Assert.Equal(3, result.Suggestions.Count);
    }
}
