using LumaCraft.Core.Ffmpeg;
using LumaCraft.Core.Imaging;
using SkiaSharp;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>CV 工具箱：图片批量转换/缩放、元数据 CSV、数据集目录骨架（不依赖 FFmpeg 的可测路径）。</summary>
public sealed class CvToolboxTests
{
    private static string CreatePng(string directory, string relativeName, int width, int height)
    {
        string path = Path.Combine(directory, relativeName);
        string? parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor((byte)(width * 10), (byte)(height * 10), 128, 255));
        }

        SkiaImageCodec.Save(bitmap, path, ImageFileFormat.Png);
        return path;
    }

    [Fact]
    public async Task ConvertImages_ResizesToMaxLongSide_AndKeepsSource()
    {
        using var temp = new TempDirectory();
        string source = Path.Combine(temp.Path, "输入 图片");
        string output = Path.Combine(temp.Path, "输出 图片");
        CreatePng(source, "wide.png", 8, 4);
        CreatePng(source, "tall.png", 3, 6);

        var progress = new InlineProgress<ImageBatchProgress>();
        var toolbox = new CvToolbox();
        ImageBatchResult result = await toolbox.ConvertImagesAsync(new ImageBatchOptions
        {
            SourceDirectory = source,
            OutputDirectory = output,
            Format = ImageFileFormat.Jpeg,
            MaxLongSide = 4,
            Suffix = "_small",
            Quality = 85
        }, progress);

        Assert.True(result.Success);
        Assert.Equal(2, result.SuccessCount);
        Assert.NotEmpty(progress.Values);

        string[] files = Directory.GetFiles(output, "*.jpg", SearchOption.AllDirectories);
        Assert.Equal(2, files.Length);
        var dimensions = files.Select(path =>
        {
            using SKBitmap bitmap = SkiaImageCodec.DecodeFile(path);
            return (bitmap.Width, bitmap.Height);
        }).ToHashSet();

        Assert.Contains((4, 2), dimensions);
        Assert.Contains((2, 4), dimensions);
        Assert.True(File.Exists(Path.Combine(source, "wide.png")));
    }

    [Fact]
    public async Task ConvertImages_OutputSameAsInput_IsRejectedNotOverwritten()
    {
        using var temp = new TempDirectory();
        string source = Path.Combine(temp.Path, "same");
        CreatePng(source, "photo.png", 4, 4);
        byte[] original = File.ReadAllBytes(Path.Combine(source, "photo.png"));

        var toolbox = new CvToolbox();
        ImageBatchResult result = await toolbox.ConvertImagesAsync(new ImageBatchOptions
        {
            SourceDirectory = source,
            OutputDirectory = source,
            Format = ImageFileFormat.Png,
            Suffix = string.Empty
        });

        Assert.Equal(1, result.FailedCount);
        Assert.Contains("拒绝覆盖源文件", result.Items[0].Error ?? string.Empty);
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(source, "photo.png")));
    }

    [Fact]
    public async Task ConvertImages_TiffWithoutFfmpeg_ThrowsGuidance()
    {
        using var temp = new TempDirectory();
        string source = Path.Combine(temp.Path, "src");
        CreatePng(source, "a.png", 2, 2);

        var toolbox = new CvToolbox();
        await Assert.ThrowsAsync<CvToolboxException>(() => toolbox.ConvertImagesAsync(new ImageBatchOptions
        {
            SourceDirectory = source,
            OutputDirectory = Path.Combine(temp.Path, "out"),
            Format = ImageFileFormat.Tiff
        }));
    }

    [Fact]
    public async Task ExportMetadataCsv_WritesHeaderAndRows()
    {
        using var temp = new TempDirectory();
        string source = Path.Combine(temp.Path, "csv-source");
        CreatePng(source, "照片 1.png", 6, 2);
        CreatePng(source, Path.Combine("sub", "photo2.png"), 3, 5);
        string csvPath = Path.Combine(temp.Path, "meta.csv");

        MetadataCsvResult result = await new CvToolbox().ExportMetadataCsvAsync(source, csvPath);

        Assert.False(result.Cancelled);
        Assert.Equal(2, result.RowCount);
        Assert.True(File.Exists(csvPath));
        string[] lines = File.ReadAllLines(csvPath);
        Assert.StartsWith("relative_path,file_name,width,height", lines[0]);
        string all = string.Join('\n', lines);
        Assert.Contains("照片 1.png", all);
        Assert.Contains(",6,2,", all);
        Assert.Contains("photo2.png", all);
        Assert.Contains(",3,5,", all);
    }

    [Fact]
    public async Task CreateDataset_CreatesImagesMetadataAndSkeleton()
    {
        using var temp = new TempDirectory();
        string source = Path.Combine(temp.Path, "dataset-source");
        CreatePng(source, "a.png", 2, 3);
        CreatePng(source, Path.Combine("sub", "b.png"), 4, 2);
        string output = Path.Combine(temp.Path, "dataset-out");

        DatasetResult result = await new CvToolbox().CreateDatasetAsync(new DatasetOptions
        {
            SourceDirectory = source,
            OutputDirectory = output,
            AnnotationFormat = DatasetAnnotationFormat.Both,
            CopyImages = true
        });

        Assert.False(result.Cancelled);
        Assert.Equal(2, result.CopiedImages);
        Assert.True(File.Exists(Path.Combine(output, "images", "a.png")));
        Assert.True(File.Exists(Path.Combine(output, "images", "sub", "b.png")));
        Assert.True(File.Exists(Path.Combine(output, "metadata.csv")));
        Assert.True(Directory.Exists(Path.Combine(output, "labels", "train")));
        Assert.True(Directory.Exists(Path.Combine(output, "labels", "val")));
        Assert.True(File.Exists(Path.Combine(output, "classes.txt")));
        Assert.True(File.Exists(Path.Combine(output, "data.yaml")));
        Assert.True(File.Exists(Path.Combine(output, "annotations", "instances.json")));
        Assert.Contains("images", result.CreatedDirectories);
        Assert.Contains("labels", result.CreatedDirectories);
        Assert.Contains("annotations", result.CreatedDirectories);
        Assert.Contains("object", File.ReadAllText(Path.Combine(output, "classes.txt")));
    }

    [Fact]
    public void EnumerateImages_FiltersExtensionsAndSorts()
    {
        using var temp = new TempDirectory();
        CreatePng(temp.Path, "b.png", 2, 2);
        CreatePng(temp.Path, "a.png", 2, 2);
        File.WriteAllText(Path.Combine(temp.Path, "notes.txt"), "x");

        IReadOnlyList<string> files = CvToolbox.EnumerateImages(temp.Path, recursive: false);

        Assert.Equal(2, files.Count);
        Assert.EndsWith("a.png", files[0], StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("b.png", files[1], StringComparison.OrdinalIgnoreCase);
    }
}
