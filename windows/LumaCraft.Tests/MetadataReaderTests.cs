using LumaCraft.Core.Imaging;
using SkiaSharp;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>EXIF / LC_META 解析与缺失/损坏降级测试。</summary>
public sealed class MetadataReaderTests
{
    private const string SampleLcMeta =
        "LC_META:{\"version\":1,\"capturedAt\":1764547200000,\"device\":\"HUAWEI Mate 80 Pro\"," +
        "\"lens\":\"wide\",\"iso\":320,\"shutterNs\":8333333,\"aperture\":1.8,\"focalLengthMm\":5.4," +
        "\"zoomRatio\":1.0,\"whiteBalanceKelvin\":5200,\"exposureCompensation\":0.0,\"flash\":false," +
        "\"focusDistance\":2.3,\"width\":4080,\"height\":3060,\"orientation\":90," +
        "\"gps\":{\"lat\":30.2741,\"lon\":120.1551},\"lut\":\"film-kodak-gold\",\"flatProfile\":false," +
        "\"gyroCsv\":\"IMG_20261201_183000.gyro.csv\",\"app\":\"LumaCamera 1.0\"}";

    private static string CreatePng(TempDirectory temp, string name, int width = 8, int height = 4)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(20, 40, 60, 255));
        }

        string path = Path.Combine(temp.Path, name);
        SkiaImageCodec.Save(bitmap, path, ImageFileFormat.Png);
        return path;
    }

    [Fact]
    public void ParseCaptureMetadata_ValidJson_MapsAllFields()
    {
        CaptureMetadata? capture = MetadataReader.ParseCaptureMetadata(SampleLcMeta, out string? warning);

        Assert.Null(warning);
        Assert.NotNull(capture);
        Assert.Equal(1, capture.Version);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1764547200000), capture.CapturedAt);
        Assert.Equal("HUAWEI Mate 80 Pro", capture.Device);
        Assert.Equal("wide", capture.Lens);
        Assert.Equal(320, capture.Iso);
        Assert.Equal(8333333L, capture.ShutterNs);
        Assert.Equal(1.8, capture.Aperture!.Value, 3);
        Assert.Equal(5.4, capture.FocalLengthMm!.Value, 3);
        Assert.Equal(5200, capture.WhiteBalanceKelvin);
        Assert.False(capture.Flash!.Value);
        Assert.Equal(30.2741, capture.GpsLatitude!.Value, 4);
        Assert.Equal(120.1551, capture.GpsLongitude!.Value, 4);
        Assert.Equal("film-kodak-gold", capture.Lut);
        Assert.False(capture.FlatProfile!.Value);
        Assert.Equal("LumaCamera 1.0", capture.App);
    }

    [Fact]
    public void ParseCaptureMetadata_AsciiAndUnicodePrefixes_AreStripped()
    {
        string ascii = "ASCII\0\0\0" + SampleLcMeta;
        string unicode = "UNICODE\0" + SampleLcMeta;

        Assert.NotNull(MetadataReader.ParseCaptureMetadata(ascii, out _));
        Assert.NotNull(MetadataReader.ParseCaptureMetadata(unicode, out _));
        Assert.Equal(SampleLcMeta, MetadataReader.NormalizeUserComment(ascii));
    }

    [Fact]
    public void ParseCaptureMetadata_CorruptJson_ReturnsNullWithWarning()
    {
        CaptureMetadata? capture = MetadataReader.ParseCaptureMetadata("LC_META:{ broken json", out string? warning);

        Assert.Null(capture);
        Assert.Contains("损坏", warning);
    }

    [Fact]
    public void ParseCaptureMetadata_UnknownVersion_ReturnsNull()
    {
        CaptureMetadata? capture = MetadataReader.ParseCaptureMetadata(
            """LC_META:{"version":999,"iso":100}""", out string? warning);

        Assert.Null(capture);
        Assert.Contains("版本", warning);
    }

    [Fact]
    public void ParseCaptureMetadata_MissingOrPlainComment_ReturnsNullWithoutWarning()
    {
        Assert.Null(MetadataReader.ParseCaptureMetadata(null, out string? warning1));
        Assert.Null(warning1);

        Assert.Null(MetadataReader.ParseCaptureMetadata("普通的用户注释", out string? warning2));
        Assert.Null(warning2);
    }

    [Fact]
    public void ParseCaptureMetadata_InvalidGpsValues_AreIgnored()
    {
        CaptureMetadata? capture = MetadataReader.ParseCaptureMetadata(
            """LC_META:{"version":1,"gps":{"lat":100.0,"lon":200.0},"iso":200}""", out _);

        Assert.NotNull(capture);
        Assert.Null(capture.GpsLatitude);
        Assert.Null(capture.GpsLongitude);
        Assert.Equal(200, capture.Iso);
    }

    [Fact]
    public void Read_PngWithoutExif_ReturnsDimensionsAndNoWarning()
    {
        using var temp = new TempDirectory();
        string png = CreatePng(temp, "plain.png", 11, 7);

        ImageMetadataResult result = new MetadataReader().Read(png);

        Assert.True(result.Exists);
        Assert.Equal(11, result.Width);
        Assert.Equal(7, result.Height);
        Assert.Contains("Png", result.Format ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.False(result.HasExif);
        Assert.Null(result.Capture);
        Assert.Null(result.Warning);
    }

    [Fact]
    public void Read_CorruptFile_DegradesWithoutThrowing()
    {
        using var temp = new TempDirectory();
        string broken = temp.WriteFile("broken.jpg", "this is definitely not a jpeg");

        ImageMetadataResult result = new MetadataReader().Read(broken);

        Assert.True(result.Exists);
        Assert.NotNull(result.Warning);
        Assert.True(result.Width == 0 && result.Height == 0);
    }

    [Fact]
    public void Read_MissingFile_ReturnsNotExists()
    {
        using var temp = new TempDirectory();

        ImageMetadataResult result = new MetadataReader().Read(Path.Combine(temp.Path, "missing.png"));

        Assert.False(result.Exists);
        Assert.Contains("不存在", result.Warning ?? string.Empty);
    }

    [Fact]
    public void Read_EmptyPathOrInvalidPath_DoesNotThrow()
    {
        var reader = new MetadataReader();

        Assert.False(reader.Read(string.Empty).Exists);
        Assert.False(reader.Read("C:\\a\0b.png").Exists);
    }
}
