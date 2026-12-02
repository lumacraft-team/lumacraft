using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using LumaCraft.Core.Config;
using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Ffmpeg;

/// <summary>CV 工具箱操作失败（用户输入非法、目录不可用等）时抛出。</summary>
public sealed class CvToolboxException : Exception
{
    public CvToolboxException(string message) : base(message) { }

    public CvToolboxException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>批量任务进度（已完成文件数 / 总数）。</summary>
public sealed record ImageBatchProgress(int Completed, int Total, string CurrentFile, double Fraction);

/// <summary>单张图片处理结果。</summary>
public sealed record ImageBatchItemResult(string InputPath, string? OutputPath, bool Success, string? Error);

/// <summary>批量处理汇总；取消时已完成项保持有效。</summary>
public sealed class ImageBatchResult
{
    public ImageBatchResult(IReadOnlyList<ImageBatchItemResult> items, bool cancelled)
    {
        Items = items;
        Cancelled = cancelled;
    }

    public IReadOnlyList<ImageBatchItemResult> Items { get; }

    public bool Cancelled { get; }

    public int SuccessCount => Items.Count(static i => i.Success);

    public int FailedCount => Items.Count(static i => !i.Success);

    public bool Success => !Cancelled && FailedCount == 0;
}

/// <summary>数据集注释骨架类型。</summary>
public enum DatasetAnnotationFormat
{
    None,
    Yolo,
    Coco,
    Both
}

/// <summary>图片批量转换 / 缩放参数。</summary>
public sealed class ImageBatchOptions
{
    public IReadOnlyList<string> InputFiles { get; init; } = [];

    public string? SourceDirectory { get; init; }

    public bool Recursive { get; init; }

    public bool SkipHiddenAndSystem { get; init; } = true;

    public string OutputDirectory { get; init; } = string.Empty;

    /// <summary>目标格式；TIFF 通过 FFmpeg 编码，其余使用 Skia。</summary>
    public ImageFileFormat Format { get; init; } = ImageFileFormat.Png;

    /// <summary>长边上限（0/null 表示不缩放）。</summary>
    public int? MaxLongSide { get; init; }

    /// <summary>JPEG/WebP 质量（1–100）。</summary>
    public int Quality { get; init; } = 90;

    /// <summary>输出文件名后缀，默认 _converted；为空时若与原文件同目录同格式会拒绝覆盖。</summary>
    public string Suffix { get; init; } = "_converted";

    public bool OverwriteExisting { get; init; }

    /// <summary>输入文件数量上限，防止误选超大目录。</summary>
    public int MaxFiles { get; init; } = 10000;
}

/// <summary>数据集目录生成参数。</summary>
public sealed class DatasetOptions
{
    public string SourceDirectory { get; init; } = string.Empty;

    public string OutputDirectory { get; init; } = string.Empty;

    public DatasetAnnotationFormat AnnotationFormat { get; init; } = DatasetAnnotationFormat.Both;

    /// <summary>是否把图片复制到输出目录的 images/（默认复制）。</summary>
    public bool CopyImages { get; init; } = true;

    public bool Recursive { get; init; } = true;

    public bool OverwriteExisting { get; init; }

    /// <summary>类别名（YOLO classes.txt / data.yaml）；为空使用 object。</summary>
    public string? ClassName { get; init; }

    public int MaxFiles { get; init; } = 10000;
}

/// <summary>数据集目录生成结果。</summary>
public sealed record DatasetResult(
    string OutputDirectory,
    int CopiedImages,
    string MetadataCsvPath,
    IReadOnlyList<string> CreatedDirectories,
    bool Cancelled);

/// <summary>元数据 CSV 导出结果。</summary>
public sealed record MetadataCsvResult(string CsvPath, int RowCount, bool Cancelled);

/// <summary>
/// FFmpeg 计算机视觉工具箱：视频抽帧/转码委托给 <see cref="FfmpegService"/>，
/// 图片批量转换/缩放使用 Skia（TIFF 走 FFmpeg），元数据 CSV 使用 <see cref="MetadataReader"/>，
/// 数据集目录生成 images/ + metadata.csv 并预留 YOLO/COCO 骨架。
/// </summary>
public sealed class CvToolbox
{
    private static readonly string[] SupportedImageExtensions =
        [".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff"];

    private readonly FfmpegService? _ffmpeg;
    private readonly MetadataReader _metadataReader;

    public CvToolbox(FfmpegService? ffmpeg = null, MetadataReader? metadataReader = null)
    {
        _ffmpeg = ffmpeg;
        _metadataReader = metadataReader ?? new MetadataReader();
    }

    /// <summary>视频 → 帧序列（需要 FFmpeg）。</summary>
    public Task<FfmpegResult> ExtractFramesAsync(
        FfmpegFrameOptions options,
        IProgress<FfmpegProgressSnapshot>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return RequireFfmpeg().ExtractFramesAsync(options, progress, cancellationToken);
    }

    /// <summary>视频转码（需要 FFmpeg）。</summary>
    public Task<FfmpegResult> TranscodeAsync(
        FfmpegTranscodeOptions options,
        IProgress<FfmpegProgressSnapshot>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return RequireFfmpeg().TranscodeAsync(options, progress, cancellationToken);
    }

    /// <summary>批量图片格式转换 / 缩放（后台线程执行，单张失败不中断整批）。</summary>
    public Task<ImageBatchResult> ConvertImagesAsync(
        ImageBatchOptions options,
        IProgress<ImageBatchProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Task.Run(() => ConvertImagesCoreAsync(options, progress, cancellationToken), cancellationToken);
    }

    /// <summary>导出目录内图片的元数据 CSV（UTF-8 BOM，Excel 中文兼容）。</summary>
    public Task<MetadataCsvResult> ExportMetadataCsvAsync(
        string sourceDirectory,
        string csvPath,
        bool recursive = true,
        IProgress<ImageBatchProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(
            () => ExportMetadataCsvCoreAsync(sourceDirectory, csvPath, recursive, progress, cancellationToken),
            cancellationToken);
    }

    /// <summary>生成数据集目录（images/ + metadata.csv + 可选 YOLO/COCO 骨架）。</summary>
    public Task<DatasetResult> CreateDatasetAsync(
        DatasetOptions options,
        IProgress<ImageBatchProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Task.Run(() => CreateDatasetCoreAsync(options, progress, cancellationToken), cancellationToken);
    }

    /// <summary>枚举受支持的图片文件（确定性排序；跳过分页/隐藏/符号链接）。</summary>
    public static IReadOnlyList<string> EnumerateImages(
        string directory,
        bool recursive,
        bool skipHiddenAndSystem = true,
        int maxFiles = 10000)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return [];
        }

        if (maxFiles <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFiles), "文件数量上限必须为正数。");
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
            AttributesToSkip = skipHiddenAndSystem
                ? FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
                : FileAttributes.ReparsePoint
        };

        var files = new List<string>();
        foreach (string file in Directory.EnumerateFiles(directory, "*", options))
        {
            if (!SupportedImageExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            files.Add(Path.GetFullPath(file));
            if (files.Count > maxFiles)
            {
                throw new CvToolboxException($"图片数量超过上限（{maxFiles}），请缩小范围或分批处理。");
            }
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    private async Task<ImageBatchResult> ConvertImagesCoreAsync(
        ImageBatchOptions options,
        IProgress<ImageBatchProgress>? progress,
        CancellationToken cancellationToken)
    {
        var items = new List<ImageBatchItemResult>();
        bool cancelled = false;

        try
        {
            string outputDirectory = NormalizeOutputDirectory(options.OutputDirectory);
            if (options.Quality is < 1 or > 100)
            {
                throw new CvToolboxException($"图片质量非法：{options.Quality}（允许 1–100）。");
            }

            if (options.MaxLongSide is <= 0)
            {
                throw new CvToolboxException($"长边上限非法：{options.MaxLongSide}（必须为正数或留空）。");
            }

            if (options.Format == ImageFileFormat.Tiff && _ffmpeg is null)
            {
                throw new CvToolboxException("TIFF 转换需要 FFmpeg；请先安装 FFmpeg 或在设置中指定路径。");
            }

            var sources = ResolveBatchSources(options);
            if (sources.Count == 0)
            {
                return new ImageBatchResult(items, cancelled);
            }

            Directory.CreateDirectory(outputDirectory);
            var usedOutputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int total = sources.Count;

            for (int index = 0; index < sources.Count; index++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                (string inputPath, string relativeDirectory) = sources[index];
                string? outputPath = null;
                try
                {
                    string stem = Path.GetFileNameWithoutExtension(inputPath);
                    string extension = SkiaImageCodec.GetExtension(options.Format);
                    string suffix = options.Suffix ?? string.Empty;
                    string targetDirectory = string.IsNullOrEmpty(relativeDirectory)
                        ? outputDirectory
                        : Path.GetFullPath(Path.Combine(outputDirectory, relativeDirectory));
                    if (!AppPaths.IsPathWithin(targetDirectory, outputDirectory))
                    {
                        throw new CvToolboxException("输出路径越过目标目录，已拒绝。");
                    }

                    Directory.CreateDirectory(targetDirectory);
                    outputPath = MakeUniquePath(
                        Path.Combine(targetDirectory, stem + suffix + extension), usedOutputs);

                    if (AppPaths.PathsEqual(inputPath, outputPath))
                    {
                        throw new CvToolboxException("输出路径与输入相同，拒绝覆盖源文件。");
                    }

                    if (File.Exists(outputPath) && !options.OverwriteExisting)
                    {
                        throw new CvToolboxException($"输出文件已存在且未允许覆盖：{outputPath}");
                    }

                    if (options.Format == ImageFileFormat.Tiff)
                    {
                        await ConvertToTiffAsync(inputPath, outputPath, options, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        ConvertWithSkia(inputPath, outputPath, options, cancellationToken);
                    }

                    items.Add(new ImageBatchItemResult(inputPath, outputPath, true, null));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex) when (ex is ImageCodecException or FfmpegException or IOException
                                               or UnauthorizedAccessException or CvToolboxException
                                               or ArgumentException or NotSupportedException)
                {
                    items.Add(new ImageBatchItemResult(inputPath, outputPath, false, ex.Message));
                }

                Report(progress, index + 1, total, inputPath);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CvToolboxException
                                       or ArgumentException or NotSupportedException)
        {
            if (items.Count == 0)
            {
                throw;
            }

            items.Add(new ImageBatchItemResult(string.Empty, null, false, ex.Message));
        }

        return new ImageBatchResult(items, cancelled);
    }

    private static void ConvertWithSkia(
        string inputPath,
        string outputPath,
        ImageBatchOptions options,
        CancellationToken cancellationToken)
    {
        using SKBitmap decoded = SkiaImageCodec.DecodeFile(inputPath, cancellationToken: cancellationToken);
        using SKBitmap? resized = ResizeIfNeeded(decoded, options.MaxLongSide, cancellationToken);
        SkiaImageCodec.Save(
            resized ?? decoded,
            outputPath,
            options.Format,
            options.Quality,
            options.OverwriteExisting,
            cancellationToken);
    }

    private async Task ConvertToTiffAsync(
        string inputPath,
        string outputPath,
        ImageBatchOptions options,
        CancellationToken cancellationToken)
    {
        FfmpegService ffmpeg = _ffmpeg
            ?? throw new CvToolboxException("TIFF 转换需要 FFmpeg。");

        int? width = null;
        int? height = null;
        if (options.MaxLongSide is int maxLongSide && maxLongSide > 0)
        {
            using SKBitmap bitmap = SkiaImageCodec.DecodeFile(inputPath, cancellationToken: cancellationToken);
            ComputeResize(bitmap.Width, bitmap.Height, maxLongSide, out int targetWidth, out int targetHeight);
            if (targetWidth != bitmap.Width || targetHeight != bitmap.Height)
            {
                width = targetWidth;
                height = targetHeight;
            }
        }

        string directory = Path.GetDirectoryName(outputPath) ?? ".";
        string tempPath = Path.Combine(
            directory, $".{Path.GetFileNameWithoutExtension(outputPath)}.{Guid.NewGuid():N}.tmp.tiff");
        try
        {
            await ffmpeg.ConvertImageAsync(new FfmpegImageConvertOptions
            {
                InputPath = inputPath,
                OutputPath = tempPath,
                Width = width,
                Height = height,
                OverwriteExisting = true
            }, cancellationToken: cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, outputPath, options.OverwriteExisting);
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    private async Task<MetadataCsvResult> ExportMetadataCsvCoreAsync(
        string sourceDirectory,
        string csvPath,
        bool recursive,
        IProgress<ImageBatchProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
        {
            throw new CvToolboxException($"元数据源目录不存在：{sourceDirectory}");
        }

        if (string.IsNullOrWhiteSpace(csvPath))
        {
            throw new CvToolboxException("CSV 输出路径不能为空。");
        }

        string fullCsvPath;
        try
        {
            fullCsvPath = Path.GetFullPath(csvPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new CvToolboxException($"CSV 输出路径非法：{ex.Message}", ex);
        }

        string sourceFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory));
        if (AppPaths.PathsEqual(fullCsvPath, sourceFull))
        {
            throw new CvToolboxException("CSV 输出路径不能是源目录本身。");
        }

        string? parent = Path.GetDirectoryName(fullCsvPath);
        if (string.IsNullOrEmpty(parent))
        {
            throw new CvToolboxException($"无法确定 CSV 输出目录：{fullCsvPath}");
        }

        Directory.CreateDirectory(parent);
        IReadOnlyList<string> images = EnumerateImages(sourceFull, recursive, maxFiles: 100000);
        string tempPath = Path.Combine(parent, $".{Path.GetFileName(fullCsvPath)}.{Guid.NewGuid():N}.tmp");
        int rowCount = 0;

        try
        {
            await using (var stream = new FileStream(
                             tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            await using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)))
            {
                writer.NewLine = "\r\n";
                await writer.WriteLineAsync(
                    "relative_path,file_name,width,height,format,captured_at,gps_lat,gps_lon," +
                    "make,model,lens,iso,exposure_seconds,f_number,focal_length_mm,orientation," +
                    "has_lc_meta,warning").ConfigureAwait(false);

                for (int index = 0; index < images.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string image = images[index];
                    string relative = Path.GetRelativePath(sourceFull, image);

                    string warning;
                    ImageMetadataResult metadata;
                    try
                    {
                        metadata = _metadataReader.Read(image, cancellationToken);
                        warning = metadata.Warning ?? string.Empty;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        metadata = new ImageMetadataResult
                        {
                            FilePath = image,
                            Exists = true,
                            Warning = $"读取失败：{ex.Message}"
                        };
                        warning = metadata.Warning!;
                    }

                    await writer.WriteLineAsync(BuildCsvRow(relative, image, metadata, warning))
                        .ConfigureAwait(false);
                    rowCount++;
                    Report(progress, index + 1, images.Count, image);
                }

                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, fullCsvPath, overwrite: true);
            return new MetadataCsvResult(fullCsvPath, rowCount, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDelete(tempPath);
            return new MetadataCsvResult(fullCsvPath, rowCount, true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    private async Task<DatasetResult> CreateDatasetCoreAsync(
        DatasetOptions options,
        IProgress<ImageBatchProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.SourceDirectory) || !Directory.Exists(options.SourceDirectory))
        {
            throw new CvToolboxException($"数据集源目录不存在：{options.SourceDirectory}");
        }

        string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.SourceDirectory));
        string output = NormalizeOutputDirectory(options.OutputDirectory);
        if (AppPaths.IsPathWithin(output, source) || AppPaths.IsPathWithin(source, output))
        {
            throw new CvToolboxException("数据集输出目录不能与源目录互相包含，请选择独立目录。");
        }

        Directory.CreateDirectory(output);
        string imagesDirectory = Path.Combine(output, "images");
        Directory.CreateDirectory(imagesDirectory);

        IReadOnlyList<string> images = EnumerateImages(source, options.Recursive, maxFiles: options.MaxFiles);
        int copied = 0;
        bool cancelled = false;

        if (options.CopyImages)
        {
            for (int index = 0; index < images.Count; index++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                string image = images[index];
                string relative = Path.GetRelativePath(source, image);
                string target = Path.GetFullPath(Path.Combine(imagesDirectory, relative));
                if (!AppPaths.IsPathWithin(target, imagesDirectory))
                {
                    continue;
                }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    if (File.Exists(target) && !options.OverwriteExisting)
                    {
                        continue;
                    }

                    await CopyFileAsync(image, target, cancellationToken).ConfigureAwait(false);
                    copied++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // 单张复制失败不中断数据集骨架生成
                }

                Report(progress, index + 1, images.Count, image);
            }
        }
        else
        {
            // 仅预留结构，不复制文件
            copied = 0;
        }

        var createdDirectories = new List<string> { "images" };

        if (options.AnnotationFormat is DatasetAnnotationFormat.Yolo or DatasetAnnotationFormat.Both)
        {
            CreateDirectory(output, "labels", createdDirectories);
            CreateDirectory(output, Path.Combine("labels", "train"), createdDirectories);
            CreateDirectory(output, Path.Combine("labels", "val"), createdDirectories);

            string className = string.IsNullOrWhiteSpace(options.ClassName) ? "object" : options.ClassName.Trim();
            File.WriteAllText(Path.Combine(output, "classes.txt"), className + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            string yamlName = className.Replace("'", "''", StringComparison.Ordinal);
            File.WriteAllText(
                Path.Combine(output, "data.yaml"),
                "# LumaCraft YOLO 数据集骨架：请把标注写入 labels/，并按需调整 train/val 路径\n" +
                "train: images\n" +
                "val: images\n" +
                "nc: 1\n" +
                $"names: ['{yamlName}']\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        if (options.AnnotationFormat is DatasetAnnotationFormat.Coco or DatasetAnnotationFormat.Both)
        {
            CreateDirectory(output, "annotations", createdDirectories);
            string cocoPath = Path.Combine(output, "annotations", "instances.json");
            if (!File.Exists(cocoPath) || options.OverwriteExisting)
            {
                var skeleton = new
                {
                    info = new
                    {
                        description = "LumaCraft COCO 数据集骨架",
                        version = "1.0",
                        date_created = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)
                    },
                    licenses = Array.Empty<object>(),
                    images = Array.Empty<object>(),
                    annotations = Array.Empty<object>(),
                    categories = Array.Empty<object>()
                };
                File.WriteAllText(cocoPath, JsonSerializer.Serialize(skeleton, new JsonSerializerOptions
                {
                    WriteIndented = true
                }), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
        }

        string metadataSource = options.CopyImages ? imagesDirectory : source;
        string metadataPath = Path.Combine(output, "metadata.csv");
        MetadataCsvResult metadata = await ExportMetadataCsvCoreAsync(
            metadataSource, metadataPath, recursive: options.Recursive, progress: null, cancellationToken)
            .ConfigureAwait(false);

        File.WriteAllText(
            Path.Combine(output, "README.txt"),
            "LumaCraft 数据集目录（自动生成）\n" +
            "- images/：图片文件（可选择不复制，仅预留结构）\n" +
            "- metadata.csv：文件尺寸 / EXIF / GPS / LC_META 元数据\n" +
            "- labels/、classes.txt、data.yaml：YOLO 标注骨架（未生成标注内容）\n" +
            "- annotations/instances.json：COCO 标注骨架（未生成标注内容）\n" +
            "注意：本工具只生成目录与元数据，不自动标注；训练前请人工/工具完成标注。\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        return new DatasetResult(output, copied, metadata.CsvPath, createdDirectories,
            cancelled || metadata.Cancelled);
    }

    private List<(string Input, string RelativeDirectory)> ResolveBatchSources(ImageBatchOptions options)
    {
        var entries = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? sourceRoot = null;
        if (!string.IsNullOrWhiteSpace(options.SourceDirectory))
        {
            sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.SourceDirectory));
            if (!Directory.Exists(sourceRoot))
            {
                throw new CvToolboxException($"输入目录不存在：{sourceRoot}");
            }
        }

        if (sourceRoot is not null && Directory.Exists(sourceRoot))
        {
            foreach (string image in EnumerateImages(
                         sourceRoot, options.Recursive, options.SkipHiddenAndSystem, options.MaxFiles))
            {
                if (seen.Add(image))
                {
                    string relative = Path.GetRelativePath(sourceRoot, image);
                    string? relativeDirectory = Path.GetDirectoryName(relative);
                    entries.Add((image, relativeDirectory ?? string.Empty));
                }
            }
        }

        foreach (string raw in options.InputFiles)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            string full;
            try
            {
                full = Path.GetFullPath(raw);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (!File.Exists(full) || seen.Contains(full))
            {
                continue;
            }

            string relativeDirectory = string.Empty;
            if (sourceRoot is not null && AppPaths.IsPathWithin(full, sourceRoot))
            {
                string relative = Path.GetRelativePath(sourceRoot, full);
                relativeDirectory = Path.GetDirectoryName(relative) ?? string.Empty;
            }

            seen.Add(full);
            entries.Add((full, relativeDirectory));
        }

        if (entries.Count > options.MaxFiles)
        {
            throw new CvToolboxException($"图片数量超过上限（{options.MaxFiles}）。");
        }

        return entries;
    }

    private static string BuildCsvRow(
        string relativePath,
        string fileName,
        ImageMetadataResult metadata,
        string warning)
    {
        string captured = metadata.CapturedAt?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                          ?? string.Empty;

        return string.Join(',',
            Csv(relativePath),
            Csv(Path.GetFileName(fileName)),
            metadata.Width.ToString(CultureInfo.InvariantCulture),
            metadata.Height.ToString(CultureInfo.InvariantCulture),
            Csv(metadata.Format ?? string.Empty),
            Csv(captured),
            Number(metadata.GpsLatitude, "0.######"),
            Number(metadata.GpsLongitude, "0.######"),
            Csv(metadata.Make ?? string.Empty),
            Csv(metadata.Model ?? string.Empty),
            Csv(metadata.Lens ?? string.Empty),
            metadata.Iso?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            Number(metadata.ExposureSeconds, "0.######"),
            Number(metadata.FNumber, "0.###"),
            Number(metadata.FocalLengthMm, "0.###"),
            metadata.Orientation?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            metadata.Capture is not null ? "1" : "0",
            Csv(warning));
    }

    private static string Csv(string value)
    {
        if (value.Length == 0)
        {
            return string.Empty;
        }

        bool quote = value.Contains(',') || value.Contains('"') || value.Contains('\r') ||
                     value.Contains('\n') || value.StartsWith(' ') || value.EndsWith(' ');
        if (!quote)
        {
            return value;
        }

        return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    private static string Number(double? value, string format)
    {
        return value is double number && double.IsFinite(number)
            ? number.ToString(format, CultureInfo.InvariantCulture)
            : string.Empty;
    }

    private static SKBitmap? ResizeIfNeeded(SKBitmap source, int? maxLongSide, CancellationToken cancellationToken)
    {
        if (maxLongSide is not int limit || limit <= 0)
        {
            return null;
        }

        ComputeResize(source.Width, source.Height, limit, out int width, out int height);
        if (width == source.Width && height == source.Height)
        {
            return null;
        }

        return SkiaImageCodec.Resize(source, width, height, cancellationToken: cancellationToken);
    }

    private static void ComputeResize(int sourceWidth, int sourceHeight, int maxLongSide, out int width, out int height)
    {
        int longSide = Math.Max(sourceWidth, sourceHeight);
        if (longSide <= maxLongSide || longSide <= 0)
        {
            width = sourceWidth;
            height = sourceHeight;
            return;
        }

        double scale = (double)maxLongSide / longSide;
        width = Math.Max(1, (int)Math.Round(sourceWidth * scale, MidpointRounding.AwayFromZero));
        height = Math.Max(1, (int)Math.Round(sourceHeight * scale, MidpointRounding.AwayFromZero));
    }

    private static string NormalizeOutputDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new CvToolboxException("输出目录不能为空。");
        }

        if (!AppPaths.TryNormalizeDirectory(path, out string? fullPath, out string? error))
        {
            throw new CvToolboxException($"输出目录非法：{error}");
        }

        DirectoryCheckResult check = AppPaths.CheckDirectory(fullPath, createIfMissing: true);
        if (!check.IsUsable)
        {
            throw new CvToolboxException($"输出目录不可用：{check.Error}");
        }

        return fullPath!;
    }

    private static string MakeUniquePath(string desiredPath, HashSet<string> used)
    {
        if (used.Add(desiredPath))
        {
            return desiredPath;
        }

        string directory = Path.GetDirectoryName(desiredPath) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(desiredPath);
        string extension = Path.GetExtension(desiredPath);
        for (int index = 1; index < 10000; index++)
        {
            string candidate = Path.Combine(directory, $"{stem}_{index}{extension}");
            if (used.Add(candidate))
            {
                return candidate;
            }
        }

        throw new CvToolboxException($"无法生成唯一输出文件名：{desiredPath}");
    }

    private static void CreateDirectory(string root, string relative, List<string> created)
    {
        string path = Path.Combine(root, relative);
        Directory.CreateDirectory(path);
        created.Add(relative.Replace('\\', '/'));
    }

    private static async Task CopyFileAsync(string source, string target, CancellationToken cancellationToken)
    {
        await using var input = new FileStream(
            source, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        await using var output = new FileStream(
            target, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);
        await input.CopyToAsync(output, 128 * 1024, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void Report(
        IProgress<ImageBatchProgress>? progress,
        int completed,
        int total,
        string currentFile)
    {
        try
        {
            progress?.Report(new ImageBatchProgress(
                completed, total, currentFile, total > 0 ? Math.Clamp((double)completed / total, 0, 1) : 1));
        }
        catch
        {
            // UI 进度回调异常不得中断批处理
        }
    }

    private FfmpegService RequireFfmpeg()
    {
        return _ffmpeg
               ?? throw new CvToolboxException("该操作需要 FFmpeg；请先安装并在设置中指定路径。");
    }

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
            // 临时文件清理失败不影响结果
        }
    }
}
