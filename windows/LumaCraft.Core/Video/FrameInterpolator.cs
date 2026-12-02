using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using LumaCraft.Core.Config;
using LumaCraft.Core.Ffmpeg;
using LumaCraft.Core.Gpu;
using LumaCraft.Core.Imaging;
using LumaCraft.Core.Inference;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace LumaCraft.Core.Video;

/// <summary>视频补帧管线失败（模型/帧序列/编码等）时抛出；调用方通常由 <see cref="FrameInterpolator"/> 兜底为结果。</summary>
public sealed class FrameInterpolationException : Exception
{
    public FrameInterpolationException(string message) : base(message) { }

    public FrameInterpolationException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>视频补帧阶段。</summary>
public enum FrameInterpolationStage
{
    Preparing,
    Extracting,
    Inferring,
    Encoding,
    Completed,
    Canceled,
    Failed
}

/// <summary>补帧进度快照（OverallFraction 为 0..1 总进度）。</summary>
public sealed record FrameInterpolationProgress(
    FrameInterpolationStage Stage,
    double OverallFraction,
    string Message,
    int? CurrentFrame = null,
    int? TotalFrames = null);

/// <summary>源视频信息（由 ffprobe 或调用方提供）。</summary>
public sealed record SourceVideoInfo(
    int Width,
    int Height,
    double Fps,
    double DurationSeconds,
    int? FrameCount);

/// <summary>抽帧请求。</summary>
public sealed record FrameExtractionRequest(
    string InputPath,
    string OutputDirectory,
    double? StartSeconds,
    double? DurationSeconds,
    double? SourceFps);

/// <summary>编码请求：图片序列 → 视频。</summary>
public sealed record FrameEncodeRequest(
    string FrameDirectory,
    string FileNamePattern,
    string OutputPath,
    double FrameRate,
    int FrameCount,
    double ExpectedDurationSeconds,
    VideoContainer Container,
    VideoCodec Codec,
    int Crf,
    string Preset);

/// <summary>视频抽帧接口（默认实现使用 FFmpeg；测试可替换为假实现）。</summary>
public interface IVideoFrameExtractor
{
    /// <summary>探测源视频宽高/帧率/时长；失败抛 <see cref="FrameInterpolationException"/>。</summary>
    Task<SourceVideoInfo> ProbeAsync(string inputPath, CancellationToken cancellationToken);

    /// <summary>抽取全部（或指定时间段）帧文件，按文件名升序返回；失败抛异常。</summary>
    Task<IReadOnlyList<string>> ExtractAsync(
        FrameExtractionRequest request,
        IProgress<double>? progress,
        CancellationToken cancellationToken);
}

/// <summary>视频编码接口（默认实现使用 FFmpeg；测试可替换为假实现）。</summary>
public interface IVideoFrameEncoder
{
    /// <summary>把图片序列编码为视频；失败抛异常。</summary>
    Task EncodeAsync(
        FrameEncodeRequest request,
        IProgress<double>? progress,
        CancellationToken cancellationToken);
}

/// <summary>RIFE 帧对推理接口（默认实现使用 ONNX Runtime）。</summary>
public interface IRifeFrameGenerator : IDisposable
{
    /// <summary>实际是否使用 CUDA（会话加载后才有意义）。</summary>
    bool CudaActive { get; }

    /// <summary>CUDA 回退原因；未回退时为 null。</summary>
    string? FallbackReason { get; }

    /// <summary>生成 first→second 之间 timestep（0..1）处的中间帧。返回位图所有权归调用方。</summary>
    Task<SKBitmap> GenerateAsync(
        SKBitmap first,
        SKBitmap second,
        double timestep,
        CancellationToken cancellationToken);
}

/// <summary>RIFE 生成器工厂（每次补帧任务创建一个，内部复用 ONNX 会话）。</summary>
public interface IRifeFrameGeneratorFactory
{
    /// <summary>创建生成器；模型缺失/损坏时抛 <see cref="FrameInterpolationException"/>。</summary>
    IRifeFrameGenerator Create(string modelPath, bool preferCuda);
}

/// <summary>视频补帧请求。</summary>
public sealed class FrameInterpolationRequest
{
    /// <summary>输入视频绝对/相对路径（必须存在）。</summary>
    public string InputPath { get; init; } = string.Empty;

    /// <summary>输出视频路径；不允许与输入相同。</summary>
    public string OutputPath { get; init; } = string.Empty;

    /// <summary>RIFE ONNX 模型路径（必须存在；不随仓库分发）。</summary>
    public string ModelPath { get; init; } = string.Empty;

    /// <summary>补帧倍数：2 或 4。</summary>
    public int Multiplier { get; init; } = 2;

    /// <summary>源帧率；为空时通过 ffprobe 探测。</summary>
    public double? SourceFps { get; init; }

    /// <summary>目标帧率；为空时自动取 源帧率 × 倍数。不得低于源帧率。</summary>
    public double? TargetFps { get; init; }

    /// <summary>起始时间（秒）。</summary>
    public double? StartSeconds { get; init; }

    /// <summary>处理时长（秒）。</summary>
    public double? DurationSeconds { get; init; }

    /// <summary>GPU 档位（来自 <see cref="GpuCapability"/>）；低于 40 系默认禁用。</summary>
    public GpuTier GpuTier { get; init; } = GpuTier.Unknown;

    /// <summary>低档位/未知档位是否允许手动尝试（默认 false，性能风险由用户确认）。</summary>
    public bool AllowUnsupportedGpu { get; init; }

    /// <summary>是否优先 CUDA（失败自动回退 CPU）。</summary>
    public bool PreferCuda { get; init; } = true;

    /// <summary>输出已存在时是否覆盖；默认 false。</summary>
    public bool OverwriteExisting { get; init; }

    /// <summary>失败/成功后是否保留抽帧与中间帧（默认清理）。</summary>
    public bool KeepTemporaryFiles { get; init; }

    /// <summary>临时目录；为空时使用 <see cref="FrameInterpolatorOptions.TempRootDirectory"/>。</summary>
    public string? TemporaryDirectory { get; init; }

    public VideoContainer Container { get; init; } = VideoContainer.Mp4;

    public VideoCodec Codec { get; init; } = VideoCodec.H264;

    /// <summary>编码质量（0–51；WebM 为 0–63）。</summary>
    public int Crf { get; init; } = 20;

    /// <summary>x264/x265 预设。</summary>
    public string Preset { get; init; } = "medium";

    /// <summary>输入帧数上限，防止超长视频耗尽磁盘/内存。</summary>
    public int MaxInputFrames { get; init; } = 100_000;

    /// <summary>单帧像素上限，防止 8K/超大视频在张量转换时耗尽内存。</summary>
    public int MaxFramePixels { get; init; } = 40_000_000;
}

/// <summary>
/// 补帧结果。失败时 <see cref="FallbackToOriginal"/> 为 true：调用方应继续使用原始视频，
/// <see cref="Error"/> 给出可操作原因；临时文件与未完成输出已在内部清理。
/// </summary>
public sealed record FrameInterpolationResult(
    bool Success,
    string InputPath,
    string? OutputPath,
    int OutputFrameCount,
    double SourceFps,
    double TargetFps,
    TimeSpan Elapsed,
    string? Error,
    bool TimedOut,
    IReadOnlyList<string> Logs)
{
    /// <summary>失败时回退原视频（不产生输出文件）。</summary>
    public bool FallbackToOriginal => !Success;
}

/// <summary>补帧管线配置。</summary>
public sealed record FrameInterpolatorOptions
{
    /// <summary>临时根目录（抽帧/中间帧）；默认 %LOCALAPPDATA%/LumaCraft/temp。</summary>
    public string TempRootDirectory { get; init; } = AppPaths.DefaultTempDirectory;

    /// <summary>整个补帧任务的总超时（含抽帧/推理/编码）；默认 12 小时。</summary>
    public TimeSpan OverallTimeout { get; init; } = TimeSpan.FromHours(12);

    /// <summary>单次 FFmpeg 调用超时；默认 6 小时。</summary>
    public TimeSpan FfmpegCallTimeout { get; init; } = TimeSpan.FromHours(6);

    /// <summary>结果中保留的日志条数上限。</summary>
    public int MaxLogEntries { get; init; } = 500;

    /// <summary>日志回调（后台线程调用，异常会被吞掉）。</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>
/// 视频补帧管线：FFmpeg 抽帧 → RIFE ONNX 相邻帧对推理（2x/4x）→ FFmpeg 按目标帧率编码。
///
/// 关键保证：
/// - 输入输出路径不同；输出先写同目录临时文件，成功后才替换目标，失败绝不留半成品；
/// - 帧尺寸按 64 倍数做边缘复制填充，推理后裁回原始尺寸；
/// - 每个阶段可取消；结束后清理临时帧（可通过 KeepTemporaryFiles 保留排查）；
/// - 模型缺失、GPU 档位不足、FFprobe 缺失、FFmpeg/推理失败都返回失败结果并标记回退原视频；
/// - 40 系以下默认禁用（AllowUnsupportedGpu 可手动放行），无 NVIDIA 时 CPU 不提供补帧。
///
/// 已知限制：ONNX Runtime 的 `Run` 是同步且不可中途取消的，取消只在帧对边界生效。
/// </summary>
public sealed class FrameInterpolator
{
    private const int PaddingMultiple = 64;

    private readonly IVideoFrameExtractor _extractor;
    private readonly IVideoFrameEncoder _encoder;
    private readonly IRifeFrameGeneratorFactory _generatorFactory;
    private readonly FrameInterpolatorOptions _options;

    public FrameInterpolator(
        IVideoFrameExtractor extractor,
        IVideoFrameEncoder encoder,
        IRifeFrameGeneratorFactory generatorFactory,
        FrameInterpolatorOptions? options = null)
    {
        _extractor = extractor ?? throw new ArgumentNullException(nameof(extractor));
        _encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
        _generatorFactory = generatorFactory ?? throw new ArgumentNullException(nameof(generatorFactory));
        _options = options ?? new FrameInterpolatorOptions();
        ValidateOptions(_options);
    }

    /// <summary>使用真实 FFmpeg + ONNX Runtime 创建默认管线。</summary>
    public static FrameInterpolator CreateDefault(string ffmpegPath, FrameInterpolatorOptions? options = null)
    {
        FrameInterpolatorOptions effective = options ?? new FrameInterpolatorOptions();
        var ffmpegOptions = new FfmpegOptions
        {
            Timeout = effective.FfmpegCallTimeout,
            Log = effective.Log
        };

        var service = new FfmpegService(ffmpegPath, ffmpegOptions);
        return new FrameInterpolator(
            new FfmpegVideoFrameExtractor(service),
            new FfmpegFrameSequenceEncoder(service),
            new RifeOnnxFrameGeneratorFactory(),
            effective);
    }

    /// <summary>
    /// 探测视频元数据（宽高/帧率/时长/帧数），供 UI 在运行前展示并校验参数。
    /// 复用补帧管线内部的 FFmpeg/ffprobe 实现，不引入第二套抽帧逻辑；
    /// 文件缺失、ffprobe 不可用等失败抛 <see cref="FrameInterpolationException"/>。
    /// </summary>
    public static async Task<SourceVideoInfo> ProbeAsync(
        string ffmpegPath,
        string inputPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            throw new ArgumentException("FFmpeg 路径不能为空。", nameof(ffmpegPath));
        }

        if (string.IsNullOrWhiteSpace(inputPath))
        {
            throw new ArgumentException("输入视频路径不能为空。", nameof(inputPath));
        }

        var service = new FfmpegService(ffmpegPath);
        var extractor = new FfmpegVideoFrameExtractor(service);
        return await extractor.ProbeAsync(inputPath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 执行补帧。用户取消抛 <see cref="OperationCanceledException"/>（临时文件已清理）；
    /// 其他失败返回 <see cref="FrameInterpolationResult.Success"/> = false 的结果。
    /// </summary>
    public async Task<FrameInterpolationResult> InterpolateAsync(
        FrameInterpolationRequest request,
        IProgress<FrameInterpolationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateRequest(request);

        var stopwatch = Stopwatch.StartNew();
        var logs = new List<string>();
        string inputPath = Path.GetFullPath(request.InputPath);
        string outputPath = Path.GetFullPath(request.OutputPath);
        string modelPath;
        try
        {
            modelPath = Path.GetFullPath(request.ModelPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"RIFE 模型路径非法：{request.ModelPath}", nameof(request), ex);
        }

        string? workDirectory = null;
        string? tempOutputPath = null;
        double sourceFps = request.SourceFps ?? 0;
        double targetFps = request.TargetFps ?? 0;
        int outputFrameCount = 0;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.OverallTimeout);
        CancellationToken token = timeoutCts.Token;

        try
        {
            Report(progress, FrameInterpolationStage.Preparing, 0, "准备补帧任务…");

            if (!File.Exists(inputPath))
            {
                return Failure($"输入视频不存在：{inputPath}");
            }

            if (!File.Exists(modelPath))
            {
                return Failure(
                    $"RIFE 模型不存在：{modelPath}。请先在模型管理器中下载 rife-v425-lite，" +
                    "或选择本机 ONNX 文件。");
            }

            if (request.GpuTier < GpuTier.Rtx40 && !request.AllowUnsupportedGpu)
            {
                return Failure(
                    $"视频补帧默认仅对 40 系及以上 NVIDIA 显卡启用（当前档位：" +
                    $"{request.GpuTier.GetDisplayName()}）。如确认可接受较慢速度，" +
                    "可手动允许低档位尝试；无 NVIDIA 时 CPU 不提供补帧。");
            }

            if (!request.OverwriteExisting && File.Exists(outputPath))
            {
                return Failure($"输出视频已存在且未允许覆盖：{outputPath}");
            }

            ValidateContainerExtension(request.Container, outputPath);
            string? outputDirectory = Path.GetDirectoryName(outputPath);
            if (string.IsNullOrEmpty(outputDirectory))
            {
                return Failure($"无法确定输出目录：{outputPath}");
            }

            try
            {
                Directory.CreateDirectory(outputDirectory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return Failure($"输出目录不可用：{outputDirectory}（{ex.Message}）");
            }

            string tempRoot = ResolveTempRoot(request.TemporaryDirectory);
            workDirectory = Path.Combine(tempRoot, "interpolate-" + Guid.NewGuid().ToString("N"));
            string framesDirectory = Path.Combine(workDirectory, "frames");
            string outputFramesDirectory = Path.Combine(workDirectory, "out");
            Directory.CreateDirectory(framesDirectory);
            Directory.CreateDirectory(outputFramesDirectory);

            tempOutputPath = BuildTempOutputPath(outputPath);

            if (sourceFps <= 0)
            {
                Report(progress, FrameInterpolationStage.Preparing, 0.01, "正在探测源视频帧率…");
                SourceVideoInfo info = await _extractor
                    .ProbeAsync(inputPath, token)
                    .ConfigureAwait(false);
                sourceFps = info.Fps;
                Log(logs, $"源视频 {info.Width}×{info.Height}，{sourceFps:0.###} fps，" +
                          $"时长 {info.DurationSeconds:0.###} 秒。");
            }

            ValidateFps(sourceFps, "源帧率");
            targetFps = request.TargetFps ?? sourceFps * request.Multiplier;
            ValidateFps(targetFps, "目标帧率");
            if (targetFps + 1e-6 < sourceFps)
            {
                return Failure($"目标帧率（{targetFps:0.###}）不能低于源帧率（{sourceFps:0.###}）。");
            }

            if (Math.Abs(targetFps - sourceFps * request.Multiplier) > 0.01)
            {
                Log(logs,
                    $"注意：目标帧率 {targetFps:0.###} 与 源帧率×倍数 " +
                    $"{sourceFps * request.Multiplier:0.###} 不一致，输出时长可能变化。");
            }

            Report(progress, FrameInterpolationStage.Extracting, 0.02,
                $"正在抽帧（源 {sourceFps:0.###} fps）…");
            var extractionProgress = new ProgressRelay(value =>
                Report(progress, FrameInterpolationStage.Extracting,
                    0.02 + Math.Clamp(value, 0, 1) * 0.23,
                    $"正在抽帧… {Math.Clamp(value, 0, 1) * 100:0}%"));

            IReadOnlyList<string> framePaths = await _extractor.ExtractAsync(
                    new FrameExtractionRequest(
                        inputPath,
                        framesDirectory,
                        request.StartSeconds,
                        request.DurationSeconds,
                        sourceFps),
                    extractionProgress,
                    token)
                .ConfigureAwait(false);

            if (framePaths.Count < 2)
            {
                return Failure($"抽帧结果不足 2 帧（{framePaths.Count}），无法补帧。请检查时间段/视频编码。");
            }

            if (framePaths.Count > request.MaxInputFrames)
            {
                return Failure(
                    $"输入帧数 {framePaths.Count:N0} 超过上限 {request.MaxInputFrames:N0}，" +
                    "请缩短时间段后重试。");
            }

            Log(logs, $"抽帧完成，共 {framePaths.Count} 帧。");

            Report(progress, FrameInterpolationStage.Inferring, 0.25, "正在加载 RIFE 模型…");
            using IRifeFrameGenerator generator = _generatorFactory.Create(modelPath, request.PreferCuda);

            int pairCount = framePaths.Count - 1;
            int written = 0;
            SKBitmap firstFrame = SkiaImageCodec.DecodeFile(framePaths[0], cancellationToken: token);
            int firstWidth = firstFrame.Width;
            int firstHeight = firstFrame.Height;
            long framePixels = (long)firstWidth * firstHeight;
            if (framePixels > request.MaxFramePixels)
            {
                firstFrame.Dispose();
                return Failure(
                    $"视频帧像素过多（{firstWidth}×{firstHeight} = {framePixels:N0}，" +
                    $"上限 {request.MaxFramePixels:N0}），请先降低分辨率后重试。");
            }

            SKBitmap? previous = firstFrame;
            try
            {
                SaveFrame(firstFrame!, outputFramesDirectory, written++, token);
                double inferenceBase = 0.25;
                double inferenceSpan = 0.55;

                for (int i = 1; i < framePaths.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    SKBitmap? current = SkiaImageCodec.DecodeFile(
                        framePaths[i], cancellationToken: token);
                    try
                    {
                        for (int step = 1; step < request.Multiplier; step++)
                        {
                            token.ThrowIfCancellationRequested();
                            double timestep = (double)step / request.Multiplier;
                            using SKBitmap intermediate = await generator
                                .GenerateAsync(previous, current, timestep, token)
                                .ConfigureAwait(false);
                            SaveFrame(intermediate, outputFramesDirectory, written++, token);
                        }

                        SaveFrame(current, outputFramesDirectory, written++, token);

                        // current 成为下一帧对的 previous；所有权随之转移
                        previous.Dispose();
                        previous = current;
                        current = null;
                    }
                    finally
                    {
                        current?.Dispose();
                    }

                    Report(progress, FrameInterpolationStage.Inferring,
                        inferenceBase + inferenceSpan * ((double)i / pairCount),
                        $"正在推理帧对 {i}/{pairCount}…",
                        i,
                        pairCount);
                }
            }
            finally
            {
                previous?.Dispose();
            }

            outputFrameCount = written;

            if (generator.CudaActive)
            {
                Log(logs, "RIFE 推理使用 CUDA。");
            }
            else if (!string.IsNullOrWhiteSpace(generator.FallbackReason))
            {
                string fallbackReason = generator.FallbackReason!;
                if (fallbackReason.Length > 400)
                {
                    fallbackReason = fallbackReason[..400] + "…";
                }

                Log(logs, $"RIFE 推理已回退 CPU：{fallbackReason}");
            }
            else
            {
                Log(logs, "RIFE 推理使用 CPU。");
            }

            Report(progress, FrameInterpolationStage.Encoding, 0.82,
                $"正在编码（{targetFps:0.###} fps，{written} 帧）…");
            var encodingProgress = new ProgressRelay(value =>
                Report(progress, FrameInterpolationStage.Encoding,
                    0.82 + Math.Clamp(value, 0, 1) * 0.17,
                    $"正在编码… {Math.Clamp(value, 0, 1) * 100:0}%"));

            await _encoder.EncodeAsync(
                    new FrameEncodeRequest(
                        outputFramesDirectory,
                        "frame_%06d.png",
                        tempOutputPath,
                        targetFps,
                        written,
                        written / targetFps,
                        request.Container,
                        request.Codec,
                        request.Crf,
                        request.Preset),
                    encodingProgress,
                    token)
                .ConfigureAwait(false);

            var outputInfo = new FileInfo(tempOutputPath);
            if (!outputInfo.Exists || outputInfo.Length <= 0)
            {
                return Failure("编码结束但未生成有效的输出视频。");
            }

            token.ThrowIfCancellationRequested();
            File.Move(tempOutputPath, outputPath, overwrite: true);
            tempOutputPath = null;
            stopwatch.Stop();

            Log(logs, $"补帧完成：{written} 帧，{targetFps:0.###} fps，输出 {outputPath}。");
            Report(progress, FrameInterpolationStage.Completed, 1,
                $"补帧完成：{outputPath}", written, written);

            return new FrameInterpolationResult(
                true,
                inputPath,
                outputPath,
                outputFrameCount,
                sourceFps,
                targetFps,
                stopwatch.Elapsed,
                null,
                false,
                logs.ToArray());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            Log(logs, "补帧已取消，临时文件已清理。");
            Report(progress, FrameInterpolationStage.Canceled, 0, "补帧已取消。");
            throw;
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            Report(progress, FrameInterpolationStage.Failed, 0, "补帧超时。");
            return Failure($"补帧超时（上限 {_options.OverallTimeout}），已回退原视频。", timedOut: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            stopwatch.Stop();
            Report(progress, FrameInterpolationStage.Failed, 0, ex.Message);
            return Failure($"{ex.Message}（已回退原视频，未覆盖原文件）");
        }
        finally
        {
            if (tempOutputPath is not null)
            {
                TryDeleteFile(tempOutputPath);
            }

            if (workDirectory is not null)
            {
                if (request.KeepTemporaryFiles)
                {
                    Log(logs, $"临时文件保留在：{workDirectory}");
                }
                else
                {
                    TryDeleteDirectory(workDirectory);
                }
            }
        }

        FrameInterpolationResult Failure(string message, bool timedOut = false)
        {
            return new FrameInterpolationResult(
                false,
                inputPath,
                null,
                outputFrameCount,
                sourceFps,
                targetFps,
                stopwatch.Elapsed,
                message,
                timedOut,
                logs.ToArray());
        }
    }

    /// <summary>
    /// 计算按 <paramref name="multiple"/> 向上取整的填充尺寸（用于 RIFE 的 64 倍数要求）。
    /// 例如 1920×1080 → 1920×1088。
    /// </summary>
    public static (int Width, int Height) ComputePaddedSize(int width, int height, int multiple = PaddingMultiple)
    {
        if (width <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "宽度必须为正数。");
        }

        if (height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(height), "高度必须为正数。");
        }

        if (multiple <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(multiple), "填充倍数必须为正数。");
        }

        long paddedWidth = ((long)width + multiple - 1) / multiple * multiple;
        long paddedHeight = ((long)height + multiple - 1) / multiple * multiple;
        if (paddedWidth > int.MaxValue || paddedHeight > int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "填充后尺寸超出支持范围。");
        }

        return ((int)paddedWidth, (int)paddedHeight);
    }

    private static void ValidateRequest(FrameInterpolationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.InputPath))
        {
            throw new ArgumentException("输入视频路径不能为空。", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.OutputPath))
        {
            throw new ArgumentException("输出视频路径不能为空。", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.ModelPath))
        {
            throw new ArgumentException("RIFE 模型路径不能为空。", nameof(request));
        }

        if (request.Multiplier is not (2 or 4))
        {
            throw new ArgumentOutOfRangeException(nameof(request), "补帧倍数仅支持 2 或 4。");
        }

        if (request.SourceFps is double sourceFps)
        {
            ValidateFps(sourceFps, "源帧率");
        }

        if (request.TargetFps is double targetFps)
        {
            ValidateFps(targetFps, "目标帧率");
        }

        if (request.StartSeconds is double start &&
            (!double.IsFinite(start) || start < 0 || start > 10 * 24 * 3600))
        {
            throw new ArgumentOutOfRangeException(nameof(request), "起始时间必须位于 0..10 天。");
        }

        if (request.DurationSeconds is double duration &&
            (!double.IsFinite(duration) || duration <= 0 || duration > 10 * 24 * 3600))
        {
            throw new ArgumentOutOfRangeException(nameof(request), "处理时长必须位于 0..10 天。");
        }

        if (request.MaxInputFrames < 2 || request.MaxInputFrames > 1_000_000)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "输入帧数上限必须位于 2..1,000,000。");
        }

        if (request.MaxFramePixels < 1_000_000 || request.MaxFramePixels > 400_000_000)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "单帧像素上限必须位于 100 万..4 亿。");
        }

        if (request.Crf < 0 || request.Crf > 63)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "CRF 必须位于 0..63。");
        }

        if (request.TemporaryDirectory is { Length: > 0 } tempDirectory)
        {
            try
            {
                if (!Path.IsPathFullyQualified(tempDirectory))
                {
                    throw new ArgumentException($"临时目录必须是绝对路径：{tempDirectory}", nameof(request));
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new ArgumentException($"临时目录路径非法：{tempDirectory}", nameof(request), ex);
            }
        }

        try
        {
            string input = Path.GetFullPath(request.InputPath);
            string output = Path.GetFullPath(request.OutputPath);
            if (AppPaths.PathsEqual(input, output))
            {
                throw new ArgumentException("输出视频不能与输入视频相同，拒绝覆盖源文件。", nameof(request));
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"输入/输出路径非法：{ex.Message}", nameof(request), ex);
        }
    }

    private static void ValidateFps(double fps, string label)
    {
        if (!double.IsFinite(fps) || fps < 0.01 || fps > 240)
        {
            throw new ArgumentOutOfRangeException(
                nameof(fps), $"{label}必须位于 0.01..240 fps：{fps}");
        }
    }

    private static void ValidateContainerExtension(VideoContainer container, string outputPath)
    {
        string expected = container switch
        {
            VideoContainer.Mp4 => ".mp4",
            VideoContainer.Mkv => ".mkv",
            VideoContainer.Avi => ".avi",
            VideoContainer.Webm => ".webm",
            _ => throw new ArgumentOutOfRangeException(nameof(container), $"未知容器：{container}")
        };

        string actual = Path.GetExtension(outputPath);
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"输出扩展名“{actual}”与容器“{container}”不一致，应为 {expected}。", nameof(outputPath));
        }
    }

    private static void ValidateOptions(FrameInterpolatorOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.TempRootDirectory))
        {
            throw new ArgumentException("临时根目录不能为空。", nameof(options));
        }

        try
        {
            if (!Path.IsPathFullyQualified(options.TempRootDirectory))
            {
                throw new ArgumentException("临时根目录必须是绝对路径。", nameof(options));
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"临时根目录路径非法：{options.TempRootDirectory}", nameof(options), ex);
        }

        if (options.OverallTimeout < TimeSpan.FromMilliseconds(100) ||
            options.OverallTimeout > TimeSpan.FromDays(7))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "补帧总超时必须位于 100 毫秒..7 天。");
        }

        if (options.FfmpegCallTimeout < TimeSpan.FromSeconds(1) ||
            options.FfmpegCallTimeout > TimeSpan.FromDays(7))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "FFmpeg 超时必须位于 1 秒..7 天。");
        }

        if (options.MaxLogEntries is < 10 or > 10_000)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "日志条数上限必须位于 10..10000。");
        }
    }

    private string ResolveTempRoot(string? requestTempDirectory)
    {
        string root = string.IsNullOrWhiteSpace(requestTempDirectory)
            ? _options.TempRootDirectory
            : requestTempDirectory;
        return Path.GetFullPath(root);
    }

    private static string BuildTempOutputPath(string outputPath)
    {
        string directory = Path.GetDirectoryName(outputPath)
            ?? throw new FrameInterpolationException($"无法确定输出目录：{outputPath}");
        string extension = Path.GetExtension(outputPath);
        string stem = Path.GetFileNameWithoutExtension(outputPath);
        return Path.Combine(directory, $".{stem}.{Guid.NewGuid():N}.part{extension}");
    }

    private static void SaveFrame(
        SKBitmap bitmap,
        string directory,
        int index,
        CancellationToken cancellationToken)
    {
        if (bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            throw new FrameInterpolationException("生成帧为空或尺寸非法。");
        }

        string path = Path.Combine(
            directory,
            "frame_" + index.ToString("D6", CultureInfo.InvariantCulture) + ".png");
        SkiaImageCodec.Save(
            bitmap,
            path,
            ImageFileFormat.Png,
            overwrite: false,
            cancellationToken: cancellationToken);
    }

    private void Report(
        IProgress<FrameInterpolationProgress>? progress,
        FrameInterpolationStage stage,
        double overallFraction,
        string message,
        int? currentFrame = null,
        int? totalFrames = null)
    {
        try
        {
            progress?.Report(new FrameInterpolationProgress(
                stage,
                Math.Clamp(overallFraction, 0, 1),
                message,
                currentFrame,
                totalFrames));
        }
        catch
        {
            // UI 进度回调异常不得中断补帧
        }
    }

    private void Log(List<string> logs, string message)
    {
        if (logs.Count >= _options.MaxLogEntries)
        {
            return;
        }

        logs.Add(message);
        try
        {
            _options.Log?.Invoke(message);
        }
        catch
        {
            // 日志回调异常不得中断补帧
        }
    }

    private static void TryDeleteFile(string path)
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
            // 清理失败不应掩盖原始错误
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时目录清理失败不影响结果
        }
    }

    private sealed class ProgressRelay : IProgress<double>
    {
        private readonly Action<double> _callback;

        public ProgressRelay(Action<double> callback)
        {
            _callback = callback;
        }

        public void Report(double value)
        {
            try
            {
                _callback(value);
            }
            catch
            {
                // 进度回调异常不得中断底层 FFmpeg
            }
        }
    }
}

/// <summary>把 FFmpeg 进度快照转换为 0..1 的简单进度（未知总时长时仅在完成时报告 1）。</summary>
internal sealed class FfmpegProgressAdapter : IProgress<FfmpegProgressSnapshot>
{
    private readonly IProgress<double> _target;

    public FfmpegProgressAdapter(IProgress<double> target)
    {
        _target = target;
    }

    public void Report(FfmpegProgressSnapshot value)
    {
        try
        {
            if (value.Percent is double percent && double.IsFinite(percent))
            {
                _target.Report(Math.Clamp(percent, 0, 1));
            }
            else if (value.IsCompleted)
            {
                _target.Report(1);
            }
        }
        catch
        {
            // UI 进度回调异常不得中断 FFmpeg
        }
    }
}

/// <summary>基于 FFmpeg/ffprobe 的抽帧实现。</summary>
internal sealed class FfmpegVideoFrameExtractor : IVideoFrameExtractor
{
    private readonly FfmpegService _ffmpeg;
    private readonly TimeSpan _probeTimeout = TimeSpan.FromSeconds(15);

    public FfmpegVideoFrameExtractor(FfmpegService ffmpeg)
    {
        _ffmpeg = ffmpeg;
    }

    public async Task<SourceVideoInfo> ProbeAsync(string inputPath, CancellationToken cancellationToken)
    {
        string ffprobe = FindFfprobe();
        IReadOnlyList<string> arguments =
        [
            "-v", "error",
            "-select_streams", "v:0",
            "-show_entries",
            "stream=width,height,avg_frame_rate,r_frame_rate,nb_frames,duration:format=duration",
            "-of", "json",
            Path.GetFullPath(inputPath)
        ];

        (int exitCode, string stdout, string stderr) = await RunProcessAsync(
                ffprobe, arguments, _probeTimeout, cancellationToken)
            .ConfigureAwait(false);

        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            string detail = string.IsNullOrWhiteSpace(stderr) ? "（无 stderr 输出）" : stderr.Trim();
            throw new FrameInterpolationException(
                $"无法读取源视频信息（ffprobe 退出码 {exitCode}）：{detail}");
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(stdout);
            JsonElement root = document.RootElement;
            JsonElement stream = default;
            if (root.TryGetProperty("streams", out JsonElement streams) &&
                streams.ValueKind == JsonValueKind.Array &&
                streams.GetArrayLength() > 0)
            {
                stream = streams[0];
            }

            if (stream.ValueKind != JsonValueKind.Object)
            {
                throw new FrameInterpolationException("ffprobe 输出中没有视频流，请确认文件是有效视频。");
            }

            int width = ReadInt(stream, "width");
            int height = ReadInt(stream, "height");
            if (width <= 0 || height <= 0)
            {
                throw new FrameInterpolationException("无法读取源视频宽高。");
            }

            double fps = ReadFrameRate(stream, "avg_frame_rate") ??
                          ReadFrameRate(stream, "r_frame_rate") ??
                          0;
            if (fps <= 0)
            {
                throw new FrameInterpolationException(
                    "无法读取源视频帧率；请在参数中显式设置 SourceFps 后重试。");
            }

            double duration = ReadDouble(stream, "duration") ?? 0;
            if (duration <= 0 &&
                root.TryGetProperty("format", out JsonElement format) &&
                format.ValueKind == JsonValueKind.Object)
            {
                duration = ReadDouble(format, "duration") ?? 0;
            }

            int? frameCount = ReadNullableInt(stream, "nb_frames");
            if (duration <= 0 && frameCount is int frames && frames > 0)
            {
                duration = frames / fps;
            }

            return new SourceVideoInfo(width, height, fps, Math.Max(0, duration), frameCount);
        }
        catch (FrameInterpolationException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw new FrameInterpolationException($"ffprobe 输出不是合法 JSON：{ex.Message}", ex);
        }
    }

    public async Task<IReadOnlyList<string>> ExtractAsync(
        FrameExtractionRequest request,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        string directory;
        try
        {
            directory = Path.GetFullPath(request.OutputDirectory);
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or ArgumentException or NotSupportedException)
        {
            throw new FrameInterpolationException($"无法创建抽帧目录“{request.OutputDirectory}”：{ex.Message}", ex);
        }

        var options = new FfmpegFrameOptions
        {
            InputPath = request.InputPath,
            OutputDirectory = directory,
            FileNamePattern = "frame_%06d",
            Format = FrameImageFormat.Png,
            StartSeconds = request.StartSeconds,
            DurationSeconds = request.DurationSeconds,
            StartNumber = 0
        };

        IProgress<FfmpegProgressSnapshot>? ffmpegProgress =
            progress is null ? null : new FfmpegProgressAdapter(progress);
        await _ffmpeg.ExtractFramesAsync(options, ffmpegProgress, cancellationToken).ConfigureAwait(false);

        try
        {
            var files = Directory
                .EnumerateFiles(directory, "frame_*.png", SearchOption.TopDirectoryOnly)
                .OrderBy(static path => path, StringComparer.Ordinal)
                .ToList();
            if (files.Count == 0)
            {
                throw new FrameInterpolationException("FFmpeg 未生成任何帧文件。");
            }

            return files;
        }
        catch (FrameInterpolationException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new FrameInterpolationException($"枚举抽帧结果失败：{ex.Message}", ex);
        }
    }

    private string FindFfprobe()
    {
        string? directory = Path.GetDirectoryName(_ffmpeg.ExecutablePath);
        if (!string.IsNullOrEmpty(directory))
        {
            string sibling = Path.Combine(directory, "ffprobe.exe");
            if (File.Exists(sibling))
            {
                return sibling;
            }
        }

        // 允许从 PATH 查找；找不到时进程启动会给出清晰错误
        return "ffprobe";
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        string executable,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new FrameInterpolationException($"无法启动 {executable}。");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                                       or IOException)
        {
            throw new FrameInterpolationException(
                $"未找到可用的 ffprobe（通常与 ffmpeg.exe 同目录，或位于 PATH）：{ex.Message}" +
                "。也可在参数中显式设置 SourceFps 跳过探测。", ex);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new FrameInterpolationException("ffprobe 探测超时，请检查视频文件或手动设置 SourceFps。");
        }
        finally
        {
            if (!process.HasExited)
            {
                TryKill(process);
            }
        }

        string stdout = await SafeReadAsync(stdoutTask).ConfigureAwait(false);
        string stderr = await SafeReadAsync(stderrTask).ConfigureAwait(false);
        return (process.ExitCode, stdout, stderr);
    }

    private static async Task<string> SafeReadAsync(Task<string> task)
    {
        try
        {
            return await task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return string.Empty;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException
                                       or System.ComponentModel.Win32Exception)
        {
            // 进程可能已退出
        }
    }

    private static int ReadInt(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value))
        {
            return 0;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out int number) => number,
            JsonValueKind.String when int.TryParse(
                value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) => parsed,
            _ => 0
        };
    }

    private static int? ReadNullableInt(JsonElement element, string name)
    {
        int value = ReadInt(element, name);
        return value > 0 ? value : null;
    }

    private static double? ReadDouble(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value))
        {
            return null;
        }

        string? text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
               double.IsFinite(parsed)
            ? parsed
            : null;
    }

    private static double? ReadFrameRate(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value) ||
            value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? text = value.GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string[] parts = text.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double numerator) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double denominator) &&
            denominator > 0 && numerator > 0)
        {
            double fps = numerator / denominator;
            return double.IsFinite(fps) && fps > 0 ? fps : null;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double direct) &&
               double.IsFinite(direct) && direct > 0
            ? direct
            : null;
    }
}

/// <summary>基于 FFmpeg 的图片序列编码实现。</summary>
internal sealed class FfmpegFrameSequenceEncoder : IVideoFrameEncoder
{
    private readonly FfmpegService _ffmpeg;

    public FfmpegFrameSequenceEncoder(FfmpegService ffmpeg)
    {
        _ffmpeg = ffmpeg;
    }

    public async Task EncodeAsync(
        FrameEncodeRequest request,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> arguments = FfmpegArgumentBuilder.BuildImageSequenceToVideo(
            new FfmpegImageSequenceOptions
            {
                InputDirectory = request.FrameDirectory,
                FileNamePattern = request.FileNamePattern,
                OutputPath = request.OutputPath,
                InputFrameRate = request.FrameRate,
                Container = request.Container,
                Codec = request.Codec,
                Crf = request.Crf,
                Preset = request.Preset,
                OverwriteExisting = true
            });

        IProgress<FfmpegProgressSnapshot>? ffmpegProgress =
            progress is null ? null : new FfmpegProgressAdapter(progress);
        await _ffmpeg.RunAsync(
                arguments,
                ffmpegProgress,
                request.ExpectedDurationSeconds > 0 ? request.ExpectedDurationSeconds : null,
                cancellationToken)
            .ConfigureAwait(false);

        var info = new FileInfo(request.OutputPath);
        if (!info.Exists || info.Length <= 0)
        {
            throw new FrameInterpolationException(
                $"FFmpeg 未生成有效的输出视频：{request.OutputPath}");
        }
    }
}

/// <summary>RIFE ONNX 生成器工厂。</summary>
internal sealed class RifeOnnxFrameGeneratorFactory : IRifeFrameGeneratorFactory
{
    public IRifeFrameGenerator Create(string modelPath, bool preferCuda)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            throw new FrameInterpolationException("RIFE 模型路径不能为空。");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(modelPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FrameInterpolationException($"RIFE 模型路径非法：{modelPath}", ex);
        }

        var info = new FileInfo(fullPath);
        if (!info.Exists || info.Length <= 0)
        {
            throw new FrameInterpolationException(
                $"RIFE 模型不存在或为空：{fullPath}。请先下载 rife-v425-lite 模型。");
        }

        return new RifeOnnxFrameGenerator(fullPath, preferCuda);
    }
}

/// <summary>
/// RIFE 4.25 lite ONNX 推理器。
/// 输入：img0/img1 [1,3,H,W]（RGB 0..1，H/W 为 64 倍数，边缘复制填充）、timestep [1,1,1,1]；
/// 输出：frame [1,3,H,W]；推理后裁回原始尺寸。
/// </summary>
internal sealed class RifeOnnxFrameGenerator : IRifeFrameGenerator
{
    private const int PaddingMultiple = 64;

    private readonly string _modelPath;
    private readonly bool _preferCuda;
    private readonly object _sync = new();

    private InferenceSession? _session;
    private RifeIo? _io;
    private bool _cudaActive;
    private string? _fallbackReason;
    private bool _disposed;

    public RifeOnnxFrameGenerator(string modelPath, bool preferCuda)
    {
        _modelPath = modelPath;
        _preferCuda = preferCuda;
    }

    public bool CudaActive
    {
        get
        {
            lock (_sync)
            {
                return _cudaActive;
            }
        }
    }

    public string? FallbackReason
    {
        get
        {
            lock (_sync)
            {
                return _fallbackReason;
            }
        }
    }

    public Task<SKBitmap> GenerateAsync(
        SKBitmap first,
        SKBitmap second,
        double timestep,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if (!double.IsFinite(timestep) || timestep <= 0 || timestep >= 1)
        {
            throw new FrameInterpolationException($"插帧时刻必须位于 0..1（不含端点）：{timestep}");
        }

        if (first.Width != second.Width || first.Height != second.Height)
        {
            throw new FrameInterpolationException(
                $"相邻帧尺寸不一致：{first.Width}×{first.Height} 与 {second.Width}×{second.Height}。");
        }

        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(
            () => Generate(first, second, timestep, cancellationToken),
            cancellationToken);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _session?.Dispose();
            _session = null;
            _io = null;
        }
    }

    private SKBitmap Generate(
        SKBitmap first,
        SKBitmap second,
        double timestep,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        (InferenceSession session, RifeIo io) = EnsureSession();

        int width = first.Width;
        int height = first.Height;
        (int paddedWidth, int paddedHeight) = FrameInterpolator.ComputePaddedSize(
            width, height, PaddingMultiple);

        DenseTensor<float> firstTensor = CreatePaddedTensor(
            first, paddedWidth, paddedHeight, cancellationToken);
        DenseTensor<float> secondTensor = CreatePaddedTensor(
            second, paddedWidth, paddedHeight, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();

        Tensor<float>? outputTensor = null;
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<NamedOnnxValue> inputs = CreateInputs(io, firstTensor, secondTensor, timestep);
            try
            {
                using IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results =
                    session.Run(inputs, new[] { io.OutputName });
                if (results.Count == 0)
                {
                    throw new FrameInterpolationException("RIFE 模型推理未返回任何输出。");
                }

                outputTensor = results[0].AsTensor<float>();
                break;
            }
            catch (FrameInterpolationException)
            {
                throw;
            }
            catch (OnnxRuntimeException ex)
            {
                // CUDA EP 可能在会话创建成功后才在首次 Conv/Kernel 执行时暴露
                // cuDNN/CUDA 运行库缺失；此时重建 CPU 会话并对同一帧对重试一次。
                if (attempt == 0 && _preferCuda && CudaActive)
                {
                    try
                    {
                        (session, io) = FallbackToCpu(ex);
                    }
                    catch (Exception fallbackEx) when (fallbackEx is not OutOfMemoryException
                                                           and not StackOverflowException)
                    {
                        throw new FrameInterpolationException(
                            $"RIFE 推理失败（{Path.GetFileName(_modelPath)}）：{ex.Message}。" +
                            $"CUDA 回退 CPU 也失败：{fallbackEx.Message}",
                            ex);
                    }

                    continue;
                }

                throw new FrameInterpolationException(
                    $"RIFE 推理失败（{Path.GetFileName(_modelPath)}）：{ex.Message}。" +
                    (CudaActive
                        ? "当前使用 CUDA；请检查显卡驱动与 CUDA/cuDNN 运行库，或在页面关闭“优先 CUDA”。"
                        : "当前使用 CPU；请检查模型文件与 ONNX Runtime 运行库。"),
                    ex);
            }
        }

        if (outputTensor is null)
        {
            throw new FrameInterpolationException("RIFE 输出无法转换为 float32 张量。");
        }

        cancellationToken.ThrowIfCancellationRequested();

        SKBitmap padded;
        try
        {
            padded = TensorUtils.ToBitmap(outputTensor);
        }
        catch (ArgumentException ex)
        {
            throw new FrameInterpolationException($"RIFE 输出张量形状非法：{ex.Message}", ex);
        }

        try
        {
            if (padded.Width < width || padded.Height < height)
            {
                throw new FrameInterpolationException(
                    $"RIFE 输出尺寸 {padded.Width}×{padded.Height} 小于输入 {width}×{height}。");
            }

            if (padded.Width == width && padded.Height == height)
            {
                SKBitmap exact = padded;
                padded = null!;
                return exact;
            }

            return CropBitmap(padded, width, height);
        }
        finally
        {
            padded?.Dispose();
        }
    }

    private static List<NamedOnnxValue> CreateInputs(
        RifeIo io,
        DenseTensor<float> firstTensor,
        DenseTensor<float> secondTensor,
        double timestep)
    {
        var inputs = new List<NamedOnnxValue>(3)
        {
            NamedOnnxValue.CreateFromTensor(io.Image0Name, firstTensor),
            NamedOnnxValue.CreateFromTensor(io.Image1Name, secondTensor)
        };

        if (io.HasTimestep)
        {
            var timestepTensor = new DenseTensor<float>(new[] { 1, 1, 1, 1 });
            timestepTensor[0, 0, 0, 0] = (float)timestep;
            inputs.Add(NamedOnnxValue.CreateFromTensor(io.TimestepName, timestepTensor));
        }
        else if (Math.Abs(timestep - 0.5) > 1e-6)
        {
            throw new FrameInterpolationException(
                "RIFE 模型没有 timestep 输入，仅支持 2x（0.5）插帧；请更换带 timestep 的模型。");
        }

        return inputs;
    }

    private (InferenceSession Session, RifeIo Io) FallbackToCpu(Exception cause)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            _session?.Dispose();
            _session = null;
            _io = null;
            _cudaActive = false;
            _fallbackReason = $"CUDA 推理失败，已回退 CPU：{cause.Message}";

            using var cpuOptions = CreateSessionOptions();
            var cpuSession = new InferenceSession(_modelPath, cpuOptions);
            try
            {
                RifeIo cpuIo = ResolveIo(cpuSession);
                _session = cpuSession;
                _io = cpuIo;
                return (cpuSession, cpuIo);
            }
            catch
            {
                cpuSession.Dispose();
                throw;
            }
        }
    }

    private (InferenceSession Session, RifeIo Io) EnsureSession()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_session is not null && _io is not null)
            {
                return (_session, _io);
            }

            Exception? cudaError = null;
            if (_preferCuda)
            {
                string? runtimeIssue = CudaRuntimeProbe.DetectIssue();
                if (runtimeIssue is not null)
                {
                    cudaError = new InvalidOperationException(runtimeIssue);
                }
                else
                {
                    try
                    {
                        using var cudaOptions = CreateSessionOptions();
                        cudaOptions.AppendExecutionProvider_CUDA(0);
                        var cudaSession = new InferenceSession(_modelPath, cudaOptions);
                        RifeIo cudaIo = ResolveIo(cudaSession);
                        _session = cudaSession;
                        _io = cudaIo;
                        _cudaActive = true;
                        _fallbackReason = null;
                        return (cudaSession, cudaIo);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                    {
                        // CUDA 不可用（驱动/运行库/显存）→ 回退 CPU
                        cudaError = ex;
                    }
                }
            }

            try
            {
                using var cpuOptions = CreateSessionOptions();
                var cpuSession = new InferenceSession(_modelPath, cpuOptions);
                RifeIo cpuIo = ResolveIo(cpuSession);
                _session = cpuSession;
                _io = cpuIo;
                _cudaActive = false;
                _fallbackReason = cudaError?.Message;
                return (cpuSession, cpuIo);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
                string cudaDetail = cudaError is null
                    ? string.Empty
                    : $" CUDA 尝试失败：{cudaError.Message}";
                throw new FrameInterpolationException(
                    $"无法加载 RIFE ONNX 模型“{Path.GetFileName(_modelPath)}”：{ex.Message}{cudaDetail}",
                    ex);
            }
        }
    }

    private static SessionOptions CreateSessionOptions()
    {
        return new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            EnableMemoryPattern = true,
            EnableCpuMemArena = true,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR
        };
    }

    private static RifeIo ResolveIo(InferenceSession session)
    {
        var floatInputs = session.InputMetadata
            .Where(static pair => pair.Value.IsTensor && pair.Value.ElementType == typeof(float))
            .Select(static pair => pair.Key)
            .ToList();
        if (floatInputs.Count < 2)
        {
            throw new FrameInterpolationException(
                "RIFE 模型至少需要 2 个 float32 图像输入（img0/img1）。");
        }

        string? image0 = FindName(floatInputs, "img0");
        string? image1 = FindName(floatInputs, "img1");
        string? timestep = FindName(floatInputs, "timestep");

        if (image0 is null)
        {
            image0 = floatInputs[0];
        }

        if (image1 is null)
        {
            image1 = floatInputs.FirstOrDefault(
                name => !string.Equals(name, image0, StringComparison.OrdinalIgnoreCase));
        }

        if (image1 is null)
        {
            throw new FrameInterpolationException("无法识别 RIFE 模型的 img0/img1 输入。");
        }

        if (timestep is null)
        {
            timestep = floatInputs.FirstOrDefault(name =>
                !string.Equals(name, image0, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(name, image1, StringComparison.OrdinalIgnoreCase));
        }

        string? outputName = session.OutputMetadata
            .Where(static pair => pair.Value.IsTensor && pair.Value.ElementType == typeof(float))
            .Select(static pair => pair.Key)
            .FirstOrDefault();
        if (outputName is null)
        {
            throw new FrameInterpolationException("RIFE 模型没有 float32 张量输出。");
        }

        string preferredOutput = FindName(session.OutputMetadata.Keys, "frame") ?? outputName;

        return new RifeIo(image0, image1, timestep, preferredOutput);
    }

    private static string? FindName(IEnumerable<string> names, string expected)
    {
        return names.FirstOrDefault(
            name => string.Equals(name, expected, StringComparison.OrdinalIgnoreCase));
    }

    private static DenseTensor<float> CreatePaddedTensor(
        SKBitmap bitmap,
        int paddedWidth,
        int paddedHeight,
        CancellationToken cancellationToken)
    {
        int width = bitmap.Width;
        int height = bitmap.Height;
        if (width <= 0 || height <= 0 || width > paddedWidth || height > paddedHeight)
        {
            throw new FrameInterpolationException("图像尺寸非法，无法填充到 RIFE 输入尺寸。");
        }

        byte[] rgba = SkiaImageCodec.ToRgbaBytes(bitmap);
        int area = checked(paddedWidth * paddedHeight);
        var data = new float[checked(area * 3)];
        const float Inv255 = 1f / 255f;

        for (int y = 0; y < paddedHeight; y++)
        {
            if ((y & 63) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            int sourceY = Math.Min(y, height - 1);
            int sourceRow = sourceY * width;
            int targetRow = y * paddedWidth;
            for (int x = 0; x < paddedWidth; x++)
            {
                int sourceX = Math.Min(x, width - 1);
                int source = (sourceRow + sourceX) * 4;
                int target = targetRow + x;
                data[target] = rgba[source] * Inv255;
                data[area + target] = rgba[source + 1] * Inv255;
                data[area * 2 + target] = rgba[source + 2] * Inv255;
            }
        }

        return new DenseTensor<float>(data, new[] { 1, 3, paddedHeight, paddedWidth });
    }

    private static SKBitmap CropBitmap(SKBitmap source, int width, int height)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var target = new SKBitmap(info);
        try
        {
            using var canvas = new SKCanvas(target);
            using var paint = new SKPaint();
            var sampling = new SKSamplingOptions(SKFilterMode.Nearest);
            canvas.DrawBitmap(
                source,
                new SKRect(0, 0, width, height),
                new SKRect(0, 0, width, height),
                sampling,
                paint);
            canvas.Flush();
            return target;
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private sealed record RifeIo(
        string Image0Name,
        string Image1Name,
        string? TimestepName,
        string OutputName)
    {
        public bool HasTimestep => !string.IsNullOrWhiteSpace(TimestepName);
    }
}
