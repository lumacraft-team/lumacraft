using System.Globalization;
using System.IO;
using System.Text;
using LumaCraft.Core.Config;

namespace LumaCraft.Core.Ffmpeg;

/// <summary>抽帧输出格式（需求仅 PNG/JPG）。</summary>
public enum FrameImageFormat
{
    Png,
    Jpeg
}

/// <summary>视频转码容器。</summary>
public enum VideoContainer
{
    Mp4,
    Mkv,
    Avi,
    Webm
}

/// <summary>视频编码器。WebM 容器固定使用 VP9（H.264/H.265 不适合 WebM）。</summary>
public enum VideoCodec
{
    H264,
    H265
}

/// <summary>视频 → 帧序列参数。</summary>
public sealed class FfmpegFrameOptions
{
    /// <summary>输入视频（必须存在）。</summary>
    public string InputPath { get; init; } = string.Empty;

    /// <summary>输出目录（不存在时由服务创建）。</summary>
    public string OutputDirectory { get; init; } = string.Empty;

    /// <summary>文件名模板；不含 %d 时自动补 <c>_%06d</c>，例如 frame_%06d。</summary>
    public string FileNamePattern { get; init; } = "frame_%06d";

    public FrameImageFormat Format { get; init; } = FrameImageFormat.Png;

    /// <summary>输出帧率（0.01–240）；null 表示保持源帧率。</summary>
    public double? Fps { get; init; }

    /// <summary>起始时间（秒，≥0）。</summary>
    public double? StartSeconds { get; init; }

    /// <summary>持续时长（秒，>0）。</summary>
    public double? DurationSeconds { get; init; }

    /// <summary>输出宽度（2–32768）；与 Height 配合，缺省一侧时按比例自动计算。</summary>
    public int? Width { get; init; }

    /// <summary>输出高度（2–32768）。</summary>
    public int? Height { get; init; }

    /// <summary>JPEG 质量（2–31，数值越小质量越高；对应 -q:v）。</summary>
    public int JpegQuality { get; init; } = 2;

    /// <summary>起始序号（默认 0）。</summary>
    public int? StartNumber { get; init; }

    /// <summary>是否允许覆盖已存在的帧文件；默认 false（-n）。</summary>
    public bool OverwriteExisting { get; init; }
}

/// <summary>视频转码参数。</summary>
public sealed class FfmpegTranscodeOptions
{
    public string InputPath { get; init; } = string.Empty;

    public string OutputPath { get; init; } = string.Empty;

    public VideoContainer Container { get; init; } = VideoContainer.Mp4;

    public VideoCodec Codec { get; init; } = VideoCodec.H264;

    /// <summary>质量因子（H.264/H.265 为 0–51，WebM/VP9 为 0–63）。</summary>
    public int Crf { get; init; } = 23;

    /// <summary>x264/x265 预设：ultrafast … veryslow。</summary>
    public string Preset { get; init; } = "medium";

    public double? StartSeconds { get; init; }

    public double? DurationSeconds { get; init; }

    public bool OverwriteExisting { get; init; }
}

/// <summary>单张图片格式转换参数（用于 Skia 不支持的 TIFF 等格式）。</summary>
public sealed class FfmpegImageConvertOptions
{
    public string InputPath { get; init; } = string.Empty;

    public string OutputPath { get; init; } = string.Empty;

    /// <summary>目标宽高；两者都为空表示保持原尺寸。</summary>
    public int? Width { get; init; }

    public int? Height { get; init; }

    public bool OverwriteExisting { get; init; }
}

/// <summary>图片序列（PNG/JPG）→ 视频编码参数，用于视频补帧输出。</summary>
public sealed class FfmpegImageSequenceOptions
{
    /// <summary>帧文件所在目录（必须是已存在的绝对路径）。</summary>
    public string InputDirectory { get; init; } = string.Empty;

    /// <summary>图片序列模板，必须包含 %d 序号，例如 frame_%06d.png。</summary>
    public string FileNamePattern { get; init; } = "frame_%06d.png";

    /// <summary>输出视频绝对路径。</summary>
    public string OutputPath { get; init; } = string.Empty;

    /// <summary>输入序列帧率（等于源视频帧率 × 补帧倍数）。</summary>
    public double InputFrameRate { get; init; } = 30;

    /// <summary>
    /// 可选的原视频路径：用于把音轨复制/转码到输出视频。
    /// 为空时只生成纯画面视频。
    /// </summary>
    public string? AudioSourcePath { get; init; }

    public VideoContainer Container { get; init; } = VideoContainer.Mp4;

    public VideoCodec Codec { get; init; } = VideoCodec.H264;

    public int Crf { get; init; } = 20;

    public string Preset { get; init; } = "medium";

    public bool OverwriteExisting { get; init; }
}

/// <summary>
/// 构建 FFmpeg 参数列表。只返回列表，调用方必须通过 <see cref="System.Diagnostics.ProcessStartInfo.ArgumentList"/>
/// 传入，禁止拼接成 shell 命令行，避免中文/空格路径被解释。
/// </summary>
public static class FfmpegArgumentBuilder
{
    private static readonly string[] AllowedPresets =
    [
        "ultrafast", "superfast", "veryfast", "faster", "fast",
        "medium", "slow", "slower", "veryslow"
    ];

    /// <summary>构建视频 → 帧序列参数。</summary>
    public static IReadOnlyList<string> BuildFrameExtraction(FfmpegFrameOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        string input = NormalizeExistingFile(options.InputPath, "输入视频");
        string outputDirectory = NormalizeDirectoryPath(options.OutputDirectory, "输出目录");

        string pattern = NormalizePattern(options.FileNamePattern, options.Format);
        string extension = options.Format == FrameImageFormat.Png ? ".png" : ".jpg";
        string outputPattern = Path.GetFullPath(Path.Combine(outputDirectory, pattern + extension));
        if (AppPaths.PathsEqual(input, outputPattern))
        {
            throw new FfmpegException("输出帧路径不能与输入视频相同，拒绝覆盖源文件。");
        }

        if (options.Fps is double fps && (fps < 0.01 || fps > 240 || !double.IsFinite(fps)))
        {
            throw new FfmpegException($"帧率非法：{fps}（允许 0.01–240）。");
        }

        ValidateSegment(options.StartSeconds, options.DurationSeconds);
        ValidateDimension(options.Width, "宽度");
        ValidateDimension(options.Height, "高度");

        if (options.JpegQuality is < 2 or > 31)
        {
            throw new FfmpegException($"JPEG 质量非法：{options.JpegQuality}（允许 2–31）。");
        }

        if (options.StartNumber is < 0 or > 10_000_000)
        {
            throw new FfmpegException($"起始序号非法：{options.StartNumber}。");
        }

        var args = BeginCommon(options.OverwriteExisting);
        AppendSeekAndInput(args, input, options.StartSeconds, options.DurationSeconds);

        var filters = new List<string>(2);
        if (options.Fps is double fpsValue)
        {
            filters.Add("fps=" + fpsValue.ToString("0.###", CultureInfo.InvariantCulture));
        }

        string? scale = BuildScale(options.Width, options.Height);
        if (scale is not null)
        {
            filters.Add(scale);
        }

        if (filters.Count > 0)
        {
            args.Add("-vf");
            args.Add(string.Join(',', filters));
        }

        if (options.Format == FrameImageFormat.Png)
        {
            args.Add("-c:v");
            args.Add("png");
        }
        else
        {
            args.Add("-q:v");
            args.Add(options.JpegQuality.ToString(CultureInfo.InvariantCulture));
        }

        if (options.StartNumber is int startNumber)
        {
            args.Add("-start_number");
            args.Add(startNumber.ToString(CultureInfo.InvariantCulture));
        }

        AddProgressArgs(args);
        args.Add(outputPattern);
        return args;
    }

    /// <summary>构建视频转码参数。</summary>
    public static IReadOnlyList<string> BuildTranscode(FfmpegTranscodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        string input = NormalizeExistingFile(options.InputPath, "输入视频");
        string output = NormalizeOutputFilePath(options.OutputPath, "输出视频");
        if (AppPaths.PathsEqual(input, output))
        {
            throw new FfmpegException("输出视频不能与输入视频相同，拒绝覆盖源文件。");
        }

        ValidateOutputExtension(options.Container, output);
        ValidateCrfAndPreset(options.Container, options.Crf, options.Preset);
        ValidateSegment(options.StartSeconds, options.DurationSeconds);

        var args = BeginCommon(options.OverwriteExisting);
        AppendSeekAndInput(args, input, options.StartSeconds, options.DurationSeconds);
        AppendVideoEncodingArgs(args, options.Container, options.Codec, options.Crf, options.Preset);

        AddProgressArgs(args);
        args.Add(output);
        return args;
    }

    /// <summary>
    /// 构建“图片序列 → 视频”参数（视频补帧编码阶段）。
    /// 帧率来自 源帧率 × 补帧倍数，输出编码参数与普通转码保持一致。
    /// </summary>
    public static IReadOnlyList<string> BuildImageSequenceToVideo(FfmpegImageSequenceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        string directory = NormalizeDirectoryPath(options.InputDirectory, "帧序列目录");
        if (!Directory.Exists(directory))
        {
            throw new FfmpegException($"帧序列目录不存在：{directory}");
        }

        string pattern = NormalizeImageSequencePattern(options.FileNamePattern);
        string inputPattern = Path.GetFullPath(Path.Combine(directory, pattern));

        string output = NormalizeOutputFilePath(options.OutputPath, "输出视频");
        ValidateOutputExtension(options.Container, output);
        ValidateCrfAndPreset(options.Container, options.Crf, options.Preset);

        double fps = options.InputFrameRate;
        if (!double.IsFinite(fps) || fps < 0.01 || fps > 240)
        {
            throw new FfmpegException($"序列帧率非法：{fps}（允许 0.01–240）。");
        }

        var args = BeginCommon(options.OverwriteExisting);
        // 图片序列必须显式指定 image2 解复用器与输入帧率
        args.Add("-f");
        args.Add("image2");
        args.Add("-framerate");
        args.Add(fps.ToString("0.###", CultureInfo.InvariantCulture));
        args.Add("-i");
        args.Add(inputPattern);

        bool hasAudio = false;
        if (!string.IsNullOrWhiteSpace(options.AudioSourcePath))
        {
            string audio = NormalizeExistingFile(options.AudioSourcePath, "音频源视频");
            args.Add("-i");
            args.Add(audio);
            args.Add("-map");
            args.Add("0:v:0");
            args.Add("-map");
            args.Add("1:a:0?");
            hasAudio = true;
        }

        AppendVideoEncodingArgs(args, options.Container, options.Codec, options.Crf, options.Preset);
        if (hasAudio)
        {
            args.Add("-shortest");
        }

        AddProgressArgs(args);
        args.Add(output);
        return args;
    }

    /// <summary>构建单张图片转换参数（TIFF 等 Skia 不支持的格式走 FFmpeg）。</summary>
    public static IReadOnlyList<string> BuildImageConversion(FfmpegImageConvertOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        string input = NormalizeExistingFile(options.InputPath, "输入图片");
        string output = NormalizeOutputFilePath(options.OutputPath, "输出图片");
        if (AppPaths.PathsEqual(input, output))
        {
            throw new FfmpegException("输出图片不能与输入图片相同，拒绝覆盖源文件。");
        }

        ValidateDimension(options.Width, "宽度");
        ValidateDimension(options.Height, "高度");

        var args = BeginCommon(options.OverwriteExisting);
        args.Add("-i");
        args.Add(input);

        string? scale = BuildScale(options.Width, options.Height);
        if (scale is not null)
        {
            args.Add("-vf");
            args.Add(scale);
        }

        // 图片输入可能被当作视频循环读取，显式限制只输出一帧
        args.Add("-frames:v");
        args.Add("1");
        AddProgressArgs(args);
        args.Add(output);
        return args;
    }

    /// <summary>生成用于日志展示的安全字符串（仅展示用途，绝不复用为命令行）。</summary>
    public static string FormatForLog(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var builder = new StringBuilder();
        foreach (string argument in arguments)
        {
            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            if (argument.Length == 0 || argument.Contains(' ') || argument.Contains('"'))
            {
                builder.Append('"').Append(argument.Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
            }
            else
            {
                builder.Append(argument);
            }
        }

        return builder.ToString();
    }

    private static List<string> BeginCommon(bool overwrite)
    {
        return
        [
            "-hide_banner",
            "-nostdin",
            overwrite ? "-y" : "-n"
        ];
    }

    private static void AppendVideoEncodingArgs(
        List<string> args,
        VideoContainer container,
        VideoCodec codec,
        int crf,
        string? preset)
    {
        if (container == VideoContainer.Webm)
        {
            // WebM 只接纳 VP9/Opus；显式忽略 H.264/H.265 选项避免产出不兼容文件
            args.Add("-c:v");
            args.Add("libvpx-vp9");
            args.Add("-crf");
            args.Add(crf.ToString(CultureInfo.InvariantCulture));
            args.Add("-b:v");
            args.Add("0");
            args.Add("-c:a");
            args.Add("libopus");
            args.Add("-b:a");
            args.Add("128k");
            return;
        }

        bool h265 = codec == VideoCodec.H265;
        string normalizedPreset = (preset ?? string.Empty).Trim().ToLowerInvariant();
        args.Add("-c:v");
        args.Add(h265 ? "libx265" : "libx264");
        args.Add("-crf");
        args.Add(crf.ToString(CultureInfo.InvariantCulture));
        args.Add("-preset");
        args.Add(normalizedPreset);
        args.Add("-pix_fmt");
        args.Add("yuv420p");

        if (container == VideoContainer.Avi)
        {
            args.Add("-c:a");
            args.Add("mp3");
        }
        else
        {
            args.Add("-c:a");
            args.Add("aac");
            args.Add("-b:a");
            args.Add("192k");
        }

        if (container == VideoContainer.Mp4)
        {
            args.Add("-movflags");
            args.Add("+faststart");
            if (h265)
            {
                // 便于 QuickTime / Windows 识别 HEVC
                args.Add("-tag:v");
                args.Add("hvc1");
            }
        }
    }

    private static void ValidateOutputExtension(VideoContainer container, string output)
    {
        string expectedExtension = container switch
        {
            VideoContainer.Mp4 => ".mp4",
            VideoContainer.Mkv => ".mkv",
            VideoContainer.Avi => ".avi",
            VideoContainer.Webm => ".webm",
            _ => throw new FfmpegException($"未知容器：{container}")
        };

        string actualExtension = Path.GetExtension(output);
        if (!string.Equals(actualExtension, expectedExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw new FfmpegException(
                $"输出扩展名“{actualExtension}”与容器“{container}”不一致，应为 {expectedExtension}。");
        }
    }

    private static void ValidateCrfAndPreset(VideoContainer container, int crf, string? preset)
    {
        int maxCrf = container == VideoContainer.Webm ? 63 : 51;
        if (crf < 0 || crf > maxCrf)
        {
            throw new FfmpegException($"CRF 非法：{crf}（允许 0–{maxCrf}）。");
        }

        string normalizedPreset = (preset ?? string.Empty).Trim().ToLowerInvariant();
        if (!AllowedPresets.Contains(normalizedPreset, StringComparer.Ordinal))
        {
            throw new FfmpegException($"预设非法：{preset}。可选：{string.Join('/', AllowedPresets)}。");
        }
    }

    private static string NormalizeImageSequencePattern(string? pattern)
    {
        string value = string.IsNullOrWhiteSpace(pattern) ? "frame_%06d.png" : pattern.Trim();
        if (value.Contains('/') || value.Contains('\\') || value.Contains(':'))
        {
            throw new FfmpegException("图片序列模板只能是文件名，不能包含目录分隔符或盘符。");
        }

        foreach (char c in Path.GetInvalidFileNameChars())
        {
            if (value.Contains(c))
            {
                throw new FfmpegException($"图片序列模板含非法字符“{c}”：{value}");
            }
        }

        if (!value.Contains('%'))
        {
            throw new FfmpegException($"图片序列模板必须包含序号占位符（如 %06d）：{value}");
        }

        string extension = Path.GetExtension(value);
        if (!extension.Equals(".png", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".bmp", StringComparison.OrdinalIgnoreCase))
        {
            throw new FfmpegException($"图片序列模板扩展名必须是 png/jpg/jpeg/bmp：{value}");
        }

        return value;
    }

    private static void AppendSeekAndInput(
        List<string> args,
        string input,
        double? startSeconds,
        double? durationSeconds)
    {
        if (startSeconds is double start && start > 0)
        {
            args.Add("-ss");
            args.Add(start.ToString("0.###", CultureInfo.InvariantCulture));
        }

        args.Add("-i");
        args.Add(input);

        if (durationSeconds is double duration && duration > 0)
        {
            args.Add("-t");
            args.Add(duration.ToString("0.###", CultureInfo.InvariantCulture));
        }
    }

    private static void AddProgressArgs(List<string> args)
    {
        args.Add("-progress");
        args.Add("pipe:1");
        args.Add("-nostats");
    }

    private static string? BuildScale(int? width, int? height)
    {
        if (width is null && height is null)
        {
            return null;
        }

        // 缺省一侧用 -2 保持比例并保证偶数，避免编码器要求 yuv420 偶数尺寸
        string widthText = width?.ToString(CultureInfo.InvariantCulture) ?? "-2";
        string heightText = height?.ToString(CultureInfo.InvariantCulture) ?? "-2";
        return $"scale={widthText}:{heightText}";
    }

    private static string NormalizePattern(string? pattern, FrameImageFormat format)
    {
        string value = string.IsNullOrWhiteSpace(pattern) ? "frame_%06d" : pattern.Trim();

        if (value.Contains('/') || value.Contains('\\') || value.Contains(':'))
        {
            throw new FfmpegException("帧文件名模板只能是文件名，不能包含目录分隔符或盘符。");
        }

        foreach (char c in Path.GetInvalidFileNameChars())
        {
            if (value.Contains(c))
            {
                throw new FfmpegException($"帧文件名模板含非法字符“{c}”：{value}");
            }
        }

        string extension = Path.GetExtension(value);
        string expected = format == FrameImageFormat.Png ? ".png" : ".jpg";
        if (extension.Length > 0)
        {
            if (!string.Equals(extension, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new FfmpegException($"帧扩展名“{extension}”与格式 {format} 不一致（应为 {expected}）。");
            }

            value = value[..^extension.Length];
        }

        if (!value.Contains('%'))
        {
            value += "_%06d";
        }

        return value;
    }

    private static string NormalizeExistingFile(string? path, string label)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new FfmpegException($"{label}路径不能为空。");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FfmpegException($"{label}路径非法：{path}（{ex.Message}）", ex);
        }

        if (!File.Exists(fullPath))
        {
            throw new FfmpegException($"{label}不存在：{fullPath}");
        }

        return fullPath;
    }

    private static string NormalizeDirectoryPath(string? path, string label)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new FfmpegException($"{label}路径不能为空。");
        }

        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                throw new FfmpegException($"{label}必须是绝对路径：{path}");
            }

            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (FfmpegException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FfmpegException($"{label}路径非法：{path}（{ex.Message}）", ex);
        }
    }

    private static string NormalizeOutputFilePath(string? path, string label)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new FfmpegException($"{label}路径不能为空。");
        }

        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                throw new FfmpegException($"{label}必须是绝对路径：{path}");
            }

            string fullPath = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrEmpty(directory))
            {
                throw new FfmpegException($"无法确定{label}所在目录：{path}");
            }

            return fullPath;
        }
        catch (FfmpegException)
        {
            throw;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FfmpegException($"{label}路径非法：{path}（{ex.Message}）", ex);
        }
    }

    private static void ValidateSegment(double? startSeconds, double? durationSeconds)
    {
        if (startSeconds is double start && (!double.IsFinite(start) || start < 0 || start > 10 * 24 * 3600))
        {
            throw new FfmpegException($"起始时间非法：{startSeconds}（允许 0–10 天）。");
        }

        if (durationSeconds is double duration && (!double.IsFinite(duration) || duration <= 0 || duration > 10 * 24 * 3600))
        {
            throw new FfmpegException($"持续时长非法：{durationSeconds}（允许 0–10 天）。");
        }
    }

    private static void ValidateDimension(int? value, string label)
    {
        if (value is int dimension && (dimension < 2 || dimension > 32768))
        {
            throw new FfmpegException($"{label}非法：{dimension}（允许 2–32768）。");
        }
    }
}
