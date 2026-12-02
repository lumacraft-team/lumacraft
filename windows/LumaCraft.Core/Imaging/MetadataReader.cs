using System.Globalization;
using System.IO;
using System.Text.Json;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Xmp;
using MetadataDirectory = MetadataExtractor.Directory;
using SkiaSharp;

namespace LumaCraft.Core.Imaging;

/// <summary>
/// 相机写入 EXIF UserComment 的 LC_META 结构（与 mobile CaptureMetadata 对齐）。
/// 所有字段可空：缺失字段由标准 EXIF 或默认值补足。
/// </summary>
public sealed record CaptureMetadata(
    int Version,
    DateTimeOffset? CapturedAt,
    string? Device,
    string? Lens,
    int? Iso,
    long? ShutterNs,
    double? Aperture,
    double? FocalLengthMm,
    double? ZoomRatio,
    int? WhiteBalanceKelvin,
    double? ExposureCompensation,
    bool? Flash,
    double? FocusDistance,
    int? Width,
    int? Height,
    int? Orientation,
    double? GpsLatitude,
    double? GpsLongitude,
    string? Lut,
    bool? FlatProfile,
    string? GyroCsv,
    string? App);

/// <summary>
/// 图片元数据快照。读取失败不会抛异常：文件缺失/损坏时 <see cref="Exists"/> 为 false，
/// <see cref="Warning"/> 给出原因，调用方（信息面板 / CSV 导出）继续工作。
/// </summary>
public sealed record ImageMetadataResult
{
    public required string FilePath { get; init; }

    /// <summary>文件是否存在（路径非法或不存在时为 false）。</summary>
    public bool Exists { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    /// <summary>Skia 识别出的容器格式（如 JPEG / PNG）；未知为 null。</summary>
    public string? Format { get; init; }

    /// <summary>是否读到任何 EXIF/XMP 目录。</summary>
    public bool HasExif { get; init; }

    /// <summary>拍摄时间（EXIF 本地时间；LC_META 时间戳转换为本地时间）。</summary>
    public DateTime? CapturedAt { get; init; }

    public double? GpsLatitude { get; init; }

    public double? GpsLongitude { get; init; }

    public string? Make { get; init; }

    public string? Model { get; init; }

    public string? Lens { get; init; }

    public int? Iso { get; init; }

    public double? ExposureSeconds { get; init; }

    public double? FNumber { get; init; }

    public double? FocalLengthMm { get; init; }

    public int? Orientation { get; init; }

    /// <summary>原始 UserComment（已去除编码前缀，可能包含非 LC_META 文本）。</summary>
    public string? UserComment { get; init; }

    /// <summary>解析成功的 LC_META；缺失或损坏时为 null。</summary>
    public CaptureMetadata? Capture { get; init; }

    /// <summary>降级/解析警告；正常时为 null。</summary>
    public string? Warning { get; init; }
}

/// <summary>
/// 元数据读取器：MetadataExtractor（Apache-2.0）读 EXIF / GPS / XMP / UserComment，
/// 解析相机写入的 <c>LC_META:{...}</c> 紧凑 JSON；任何损坏都降级为标准 EXIF 或空结果。
/// </summary>
public sealed class MetadataReader
{
    /// <summary>LC_META 前缀（与 Android / HarmonyOS 写入端一致）。</summary>
    public const string LcMetaPrefix = "LC_META:";

    /// <summary>单个文件读取的兜底超时提示阈值（仅用于批量时的诊断文案，不强制中断）。</summary>
    public const int MaxWarningLength = 500;

    /// <summary>读取图片元数据（同步、无 UI 依赖；批量场景应在线程池调用）。</summary>
    public ImageMetadataResult Read(string path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new ImageMetadataResult { FilePath = path ?? string.Empty, Exists = false, Warning = "图片路径为空。" };
        }

        cancellationToken.ThrowIfCancellationRequested();

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new ImageMetadataResult
            {
                FilePath = path,
                Exists = false,
                Warning = $"图片路径非法：{ex.Message}"
            };
        }

        FileInfo info;
        try
        {
            info = new FileInfo(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                                       or IOException or UnauthorizedAccessException)
        {
            return new ImageMetadataResult
            {
                FilePath = fullPath,
                Exists = false,
                Warning = $"无法读取图片文件信息：{ex.Message}"
            };
        }

        if (!info.Exists)
        {
            return new ImageMetadataResult { FilePath = fullPath, Exists = false, Warning = "图片文件不存在。" };
        }

        long length;
        try
        {
            length = info.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ImageMetadataResult
            {
                FilePath = fullPath,
                Exists = true,
                Warning = $"无法读取图片大小：{ex.Message}"
            };
        }

        if (length <= 0)
        {
            return new ImageMetadataResult { FilePath = fullPath, Exists = true, Warning = "图片文件为空。" };
        }

        var warnings = new List<string>();
        CodecHeader header = ReadCodecHeader(fullPath, warnings);

        // 相机文件可能没有 EXIF（截图、导出图），仍然返回尺寸信息
        var builder = new ImageMetadataBuilder(fullPath, header);
        ReadExif(fullPath, builder, warnings, cancellationToken);

        string? warning = warnings.Count == 0 ? null : string.Join("；", warnings);
        if (warning is { Length: > MaxWarningLength })
        {
            warning = warning[..MaxWarningLength] + "…";
        }

        return builder.Build(warning);
    }

    /// <summary>异步包装：元数据解析可能涉及磁盘 IO，放到线程池执行。</summary>
    public Task<ImageMetadataResult> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => Read(path, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// 从 UserComment 文本中提取 LC_META JSON 并解析。
    /// 文本缺失 / 不含 LC_META / JSON 损坏时返回 null，并通过 <paramref name="warning"/> 说明（缺失不视为错误）。
    /// </summary>
    public static CaptureMetadata? ParseCaptureMetadata(string? userComment, out string? warning)
    {
        warning = null;
        string? normalized = NormalizeUserComment(userComment);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        int markerIndex = normalized.IndexOf(LcMetaPrefix, StringComparison.OrdinalIgnoreCase);
        if (markerIndex < 0)
        {
            // 普通 UserComment（非 LumaCraft 写入），属于正常情况
            return null;
        }

        string json = normalized[(markerIndex + LcMetaPrefix.Length)..].Trim().Trim('\0');
        if (json.Length == 0)
        {
            warning = "LC_META 为空。";
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 32
            });

            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                warning = "LC_META 根节点不是对象。";
                return null;
            }

            int version = GetInt32(root, "version") ?? 1;
            if (version != 1)
            {
                // 当前只理解 v1；未知版本回退标准 EXIF，避免误读字段语义
                warning = $"LC_META 版本不支持：{version}。";
                return null;
            }

            double? latitude = null;
            double? longitude = null;
            if (TryGetProperty(root, "gps", out JsonElement gps) && gps.ValueKind == JsonValueKind.Object)
            {
                latitude = GetDouble(gps, "lat");
                longitude = GetDouble(gps, "lon");
                if (latitude is < -90 or > 90)
                {
                    latitude = null;
                }

                if (longitude is < -180 or > 180)
                {
                    longitude = null;
                }
            }

            long? capturedMs = GetInt64(root, "capturedAt");
            DateTimeOffset? capturedAt = null;
            if (capturedMs is long ms)
            {
                try
                {
                    capturedAt = DateTimeOffset.FromUnixTimeMilliseconds(ms);
                }
                catch (ArgumentOutOfRangeException)
                {
                    // 时间戳越界时忽略，不影响其余字段
                }
            }

            return new CaptureMetadata(
                version,
                capturedAt,
                GetString(root, "device"),
                GetString(root, "lens"),
                GetInt32(root, "iso"),
                GetInt64(root, "shutterNs"),
                GetDouble(root, "aperture"),
                GetDouble(root, "focalLengthMm"),
                GetDouble(root, "zoomRatio"),
                GetInt32(root, "whiteBalanceKelvin"),
                GetDouble(root, "exposureCompensation"),
                GetBoolean(root, "flash"),
                GetDouble(root, "focusDistance"),
                GetInt32(root, "width"),
                GetInt32(root, "height"),
                GetInt32(root, "orientation"),
                latitude,
                longitude,
                GetString(root, "lut"),
                GetBoolean(root, "flatProfile"),
                GetString(root, "gyroCsv"),
                GetString(root, "app"));
        }
        catch (JsonException ex)
        {
            warning = $"LC_META JSON 损坏：{ex.Message}";
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warning = $"LC_META 解析失败：{ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// 去除 EXIF UserComment 的 8 字节编码前缀（ASCII / UNICODE / JIS / 未定义）与首尾 NUL。
    /// </summary>
    public static string? NormalizeUserComment(string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        string value = raw.Trim('\0', ' ', '\r', '\n', '\t');
        if (value.Length == 0)
        {
            return null;
        }

        string[] prefixes = ["ASCII\0\0\0", "UNICODE\0", "JIS\0\0\0\0\0"];
        foreach (string prefix in prefixes)
        {
            if (value.StartsWith(prefix, StringComparison.Ordinal))
            {
                value = value[prefix.Length..];
                break;
            }
        }

        // 某些写入端不带可见前缀，而是 8 个 NUL
        value = value.TrimStart('\0').TrimEnd('\0');
        return value.Length == 0 ? null : value;
    }

    private static CodecHeader ReadCodecHeader(string path, List<string> warnings)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16,
                FileOptions.SequentialScan);
            using SKCodec? codec = SKCodec.Create(stream);
            if (codec is null)
            {
                warnings.Add("无法识别图片格式或文件已损坏。");
                return new CodecHeader(0, 0, null, null);
            }

            SKImageInfo info = codec.Info;
            int? origin = codec.EncodedOrigin == SKEncodedOrigin.TopLeft
                ? null
                : (int)codec.EncodedOrigin;
            return new CodecHeader(info.Width, info.Height, codec.EncodedFormat.ToString(), origin);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Skia 对畸形文件可能抛出多种异常；元数据读取绝不能导致崩溃
            warnings.Add($"读取图片头失败：{ex.Message}");
            return new CodecHeader(0, 0, null, null);
        }
    }

    private static void ReadExif(
        string path,
        ImageMetadataBuilder builder,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<MetadataDirectory> directories;
        try
        {
            directories = ImageMetadataReader.ReadMetadata(path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // MetadataExtractor 对损坏文件会抛多种异常；统一降级，绝不让元数据读取拖垮批量任务
            warnings.Add($"EXIF/XMP 读取失败：{ex.Message}");
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (directories.Count == 0)
        {
            return;
        }

        // 只有真正的 EXIF/GPS/XMP 目录才算 HasExif；PNG/JPEG 容器目录不算
        builder.HasExif = directories.Any(static d =>
            d is ExifIfd0Directory or ExifSubIfdDirectory or GpsDirectory or XmpDirectory);

        ExifIfd0Directory? ifd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
        ExifSubIfdDirectory? subIfd = directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();
        GpsDirectory? gps = directories.OfType<GpsDirectory>().FirstOrDefault();

        if (ifd0 is not null)
        {
            builder.Make ??= SafeString(ifd0, ExifDirectoryBase.TagMake);
            builder.Model ??= SafeString(ifd0, ExifDirectoryBase.TagModel);
            builder.Orientation ??= SafeInt32(ifd0, ExifDirectoryBase.TagOrientation);
            if (SafeTimestamp(ifd0, ExifDirectoryBase.TagDateTimeOriginal) is DateTime dt0)
            {
                builder.CapturedAt ??= dt0;
            }
            else if (SafeTimestamp(ifd0, ExifDirectoryBase.TagDateTime) is DateTime dt1)
            {
                builder.CapturedAt ??= dt1;
            }
        }

        if (subIfd is not null)
        {
            builder.Lens ??= SafeString(subIfd, ExifDirectoryBase.TagLensModel);
            builder.Iso ??= SafeInt32(subIfd, ExifDirectoryBase.TagIsoEquivalent)
                            ?? SafeInt32(subIfd, ExifDirectoryBase.TagIsoSpeed);
            builder.ExposureSeconds ??= SafeRational(subIfd, ExifDirectoryBase.TagExposureTime);
            builder.FNumber ??= SafeRational(subIfd, ExifDirectoryBase.TagFNumber);
            builder.FocalLengthMm ??= SafeRational(subIfd, ExifDirectoryBase.TagFocalLength);
            if (SafeTimestamp(subIfd, ExifDirectoryBase.TagDateTimeOriginal) is DateTime dt)
            {
                builder.CapturedAt ??= dt;
            }
        }

        if (gps is not null)
        {
            try
            {
                if (gps.GetGeoLocation() is { IsZero: false } geo)
                {
                    builder.GpsLatitude ??= geo.Latitude;
                    builder.GpsLongitude ??= geo.Longitude;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add($"GPS 解析失败：{ex.Message}");
            }
        }

        // UserComment 可能位于 ExifSubIfd，也可能在其它 EXIF 目录；遍历所有目录兜底
        foreach (MetadataDirectory directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!directory.ContainsTag(ExifDirectoryBase.TagUserComment))
            {
                continue;
            }

            try
            {
                string? comment = directory.GetString(ExifDirectoryBase.TagUserComment);
                string? normalized = NormalizeUserComment(comment);
                if (!string.IsNullOrWhiteSpace(normalized))
                {
                    builder.UserComment = normalized;
                    builder.HasExif = true;
                    break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 单个目录读取失败继续尝试下一个
            }
        }

        // XMP 作为 EXIF 的后备（部分相机/手机只写 XMP）
        ReadXmp(directories, builder, warnings, cancellationToken);

        if (builder.UserComment is not null)
        {
            builder.Capture = ParseCaptureMetadata(builder.UserComment, out string? lcWarning);
            if (lcWarning is not null)
            {
                warnings.Add(lcWarning);
            }
        }

        // LC_META 与标准 EXIF 互补：EXIF 缺失时采用相机写入的紧凑元数据
        if (builder.Capture is { } capture)
        {
            builder.CapturedAt ??= capture.CapturedAt?.LocalDateTime;
            builder.Lens ??= capture.Lens;
            builder.Iso ??= capture.Iso;
            builder.FocalLengthMm ??= capture.FocalLengthMm;
            builder.GpsLatitude ??= capture.GpsLatitude;
            builder.GpsLongitude ??= capture.GpsLongitude;
            builder.Orientation ??= capture.Orientation;
        }
    }

    private static void ReadXmp(
        IReadOnlyList<MetadataDirectory> directories,
        ImageMetadataBuilder builder,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        XmpDirectory? xmpDirectory = directories.OfType<XmpDirectory>().FirstOrDefault();
        if (xmpDirectory?.XmpMeta is not { } xmp)
        {
            return;
        }

        try
        {
            foreach (var property in xmp.Properties)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? path = property.Path;
                string? value = property.Value;
                if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                if (path.EndsWith("DateTimeOriginal", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith("CreateDate", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith("DateCreated", StringComparison.OrdinalIgnoreCase))
                {
                    if (builder.CapturedAt is null &&
                        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out DateTime parsed))
                    {
                        builder.CapturedAt = parsed;
                    }
                }
                else if (path.EndsWith("LensModel", StringComparison.OrdinalIgnoreCase) ||
                         path.EndsWith("Lens", StringComparison.OrdinalIgnoreCase))
                {
                    builder.Lens ??= value;
                }
                else if (path.EndsWith("Model", StringComparison.OrdinalIgnoreCase))
                {
                    builder.Model ??= value;
                }
                else if (path.EndsWith("Make", StringComparison.OrdinalIgnoreCase))
                {
                    builder.Make ??= value;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add($"XMP 解析失败：{ex.Message}");
        }
    }

    private static string? SafeString(MetadataDirectory directory, int tag)
    {
        try
        {
            return directory.ContainsTag(tag) ? directory.GetString(tag)?.Trim() : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static int? SafeInt32(MetadataDirectory directory, int tag)
    {
        try
        {
            return directory.ContainsTag(tag) ? directory.GetInt32(tag) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static double? SafeRational(MetadataDirectory directory, int tag)
    {
        try
        {
            if (!directory.ContainsTag(tag))
            {
                return null;
            }

            double value = directory.GetRational(tag).ToDouble();
            return double.IsFinite(value) ? value : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static DateTime? SafeTimestamp(MetadataDirectory directory, int tag)
    {
        try
        {
            return directory.ContainsTag(tag) && directory.TryGetDateTime(tag, out DateTime value) ? value : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()?.Trim(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private static int? GetInt32(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
        {
            return number;
        }

        return null;
    }

    private static long? GetInt64(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number))
        {
            return number;
        }

        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
        {
            return number;
        }

        return null;
    }

    private static double? GetDouble(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out JsonElement value))
        {
            return null;
        }

        double number;
        if (value.ValueKind == JsonValueKind.Number)
        {
            return value.TryGetDouble(out number) && double.IsFinite(number) ? number : null;
        }

        if (value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number) &&
            double.IsFinite(number))
        {
            return number;
        }

        return null;
    }

    private static bool? GetBoolean(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out bool parsed) => parsed,
            _ => null
        };
    }

    private readonly record struct CodecHeader(int Width, int Height, string? Format, int? Orientation);

    private sealed class ImageMetadataBuilder
    {
        private readonly string _path;
        private readonly CodecHeader _header;

        public ImageMetadataBuilder(string path, CodecHeader header)
        {
            _path = path;
            _header = header;
        }

        public bool HasExif { get; set; }
        public DateTime? CapturedAt { get; set; }
        public string? Make { get; set; }
        public string? Model { get; set; }
        public string? Lens { get; set; }
        public int? Iso { get; set; }
        public double? ExposureSeconds { get; set; }
        public double? FNumber { get; set; }
        public double? FocalLengthMm { get; set; }
        public int? Orientation { get; set; }
        public double? GpsLatitude { get; set; }
        public double? GpsLongitude { get; set; }
        public string? UserComment { get; set; }
        public CaptureMetadata? Capture { get; set; }

        public ImageMetadataResult Build(string? warning)
        {
            return new ImageMetadataResult
            {
                FilePath = _path,
                Exists = true,
                Width = _header.Width,
                Height = _header.Height,
                Format = _header.Format,
                HasExif = HasExif,
                CapturedAt = CapturedAt,
                GpsLatitude = GpsLatitude,
                GpsLongitude = GpsLongitude,
                Make = Make,
                Model = Model,
                Lens = Lens,
                Iso = Iso,
                ExposureSeconds = ExposureSeconds,
                FNumber = FNumber,
                FocalLengthMm = FocalLengthMm,
                Orientation = Orientation ?? _header.Orientation,
                UserComment = UserComment,
                Capture = Capture,
                Warning = warning
            };
        }
    }
}
