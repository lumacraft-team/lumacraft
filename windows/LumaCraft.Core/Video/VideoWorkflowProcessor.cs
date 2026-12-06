using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using LumaCraft.Core.Config;
using LumaCraft.Core.Ffmpeg;
using LumaCraft.Core.Imaging;
using LumaCraft.Core.Workflow;
using SkiaSharp;

namespace LumaCraft.Core.Video;

/// <summary>视频处理失败（非取消）时抛出。</summary>
public sealed class VideoProcessingException : Exception
{
    public VideoProcessingException(string message) : base(message) { }
    public VideoProcessingException(string message, Exception innerException) : base(message, innerException) { }
}

public enum VideoProcessingPhase
{
    Extracting,
    ProcessingNodes,
    Encoding,
    Completed
}

/// <summary>视频处理进度；Stage 为 load/节点类型/encode。</summary>
public sealed record VideoProcessingProgress(
    VideoProcessingPhase Phase,
    string Stage,
    double Percent,
    int FrameIndex,
    int FrameCount);

public sealed record VideoProcessingResult(
    string OutputPath,
    int FrameCount,
    double Fps,
    int ProcessedNodes,
    TimeSpan Elapsed);

/// <summary>视频处理选项。</summary>
public sealed record VideoProcessingOptions
{
    /// <summary>输出帧率；null 使用源视频帧率（无法探测时 30）。</summary>
    public double? Fps { get; init; }

    /// <summary>输出宽度/高度；null 保持源尺寸。只给一侧时保持比例。</summary>
    public int? Width { get; init; }

    public int? Height { get; init; }

    /// <summary>只处理前 N 秒；null 处理完整视频。</summary>
    public double? DurationSeconds { get; init; }

    /// <summary>同时处理的帧数；默认 2。AI 模型会话会复用，不会每帧重新加载。</summary>
    public int MaxParallelFrames { get; init; } = 2;

    /// <summary>是否把原视频音轨带到输出。</summary>
    public bool PreserveAudio { get; init; } = true;

    public VideoContainer Container { get; init; } = VideoContainer.Mp4;

    public VideoCodec Codec { get; init; } = VideoCodec.H264;

    public int Crf { get; init; } = 20;

    public string Preset { get; init; } = "medium";

    /// <summary>临时帧目录根；null 使用系统临时目录。</summary>
    public string? TempRoot { get; init; }

    /// <summary>预览时跳过的节点类型（例如超分/降噪），保持播放流畅。</summary>
    public IReadOnlySet<string>? SkipNodeTypes { get; init; }
}

/// <summary>
/// 视频工作流处理器：抽帧 → 按节点顺序处理全部帧 → 编码。
///
/// 关键优化：
/// - 节点实例按并行路数创建并复用；ONNX 会话由 <see cref="Inference.OnnxRunner"/>
///   进程内缓存，因此同一模型只加载一次，不会每帧重新加载；
/// - 所有帧并行处理，默认 2 路，避免显存争用同时提升吞吐；
/// - 节点顺序执行（先跑完一个节点所有帧，再跑下一个），符合“模型加载一次”的目标；
/// - 可选跳过 AI 节点用于快速调色预览。
/// </summary>
public sealed class VideoWorkflowProcessor
{
    private readonly NodeRegistry _registry;
    private readonly FfmpegService _ffmpeg;
    private readonly string _framePattern = "frame_%06d.png";

    public VideoWorkflowProcessor(NodeRegistry registry, FfmpegService ffmpeg)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _ffmpeg = ffmpeg ?? throw new ArgumentNullException(nameof(ffmpeg));
    }

    public async Task<VideoProcessingResult> ProcessAsync(
        WorkflowGraph graph,
        string inputPath,
        string outputPath,
        WorkflowServices services,
        VideoProcessingOptions? options = null,
        IProgress<VideoProcessingProgress>? progress = null,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(services);
        options ??= new VideoProcessingOptions();

        string inputFull = RequireFile(inputPath, "输入视频");
        string outputFull = RequireOutput(outputPath);
        if (AppPaths.PathsEqual(inputFull, outputFull))
        {
            throw new VideoProcessingException("输出视频不能与输入视频相同。");
        }

        if (!_registry.IsRegistered("load"))
        {
            throw new VideoProcessingException("节点注册表缺少 load 节点。");
        }

        IReadOnlyList<WorkflowNodeDefinition> chain = ApplyVideoUpscalePolicy(
            BuildChain(graph), services, log);
        var stopwatch = Stopwatch.StartNew();
        VideoSourceInfo source = await VideoProbe
            .ProbeAsync(_ffmpeg.ExecutablePath, inputFull, cancellationToken)
            .ConfigureAwait(false);

        double fps = NormalizeFps(options.Fps ?? source.Fps);
        // 补帧节点会按倍数增加帧数，编码帧率同步放大，保证成片时长不变。
        double outputFps = fps;
        double? duration = options.DurationSeconds ?? (source.DurationSeconds > 0
            ? source.DurationSeconds
            : null);
        if (duration is double value && (value <= 0 || !double.IsFinite(value)))
        {
            duration = null;
        }

        string tempRoot = options.TempRoot ?? Path.Combine(
            Path.GetTempPath(), "LumaCraft", "video-jobs", Guid.NewGuid().ToString("N"));
        string currentDir = Path.Combine(tempRoot, "frames-000");
        Directory.CreateDirectory(currentDir);

        try
        {
            Report(progress, VideoProcessingPhase.Extracting, "extract", 0, 0, 0);
            log?.Invoke($"抽帧：{Path.GetFileName(inputFull)}，{fps:0.###} fps" +
                        (duration is null ? string.Empty : $"，{duration:0.##} 秒"));

            var extractProgress = new Progress<FfmpegProgressSnapshot>(snapshot =>
                Report(
                    progress,
                    VideoProcessingPhase.Extracting,
                    "extract",
                    Math.Clamp(snapshot.Percent ?? 0, 0, 1) * 0.1,
                    0,
                    0));

            await _ffmpeg.ExtractFramesAsync(
                new FfmpegFrameOptions
                {
                    InputPath = inputFull,
                    OutputDirectory = currentDir,
                    FileNamePattern = "frame_%06d",
                    Format = FrameImageFormat.Png,
                    Fps = fps,
                    Width = options.Width,
                    Height = options.Height,
                    DurationSeconds = duration,
                    OverwriteExisting = true
                },
                extractProgress,
                cancellationToken).ConfigureAwait(false);

            string[] frames = Directory
                .GetFiles(currentDir, "*.png", SearchOption.TopDirectoryOnly)
                .OrderBy(static file => file, StringComparer.Ordinal)
                .ToArray();
            if (frames.Length == 0)
            {
                throw new VideoProcessingException("抽帧结果为空，请检查视频格式与时间范围。");
            }

            int frameCount = frames.Length;
            log?.Invoke($"抽帧完成：{frameCount} 帧。");

            // 连续的纯 CPU 调色节点合并成一级：每帧只解码/编码一次，
            // 中间结果留在内存里，避免逐节点落盘 PNG 造成大量磁盘 I/O。
            var stages = new List<List<WorkflowNodeDefinition>>();
            foreach (WorkflowNodeDefinition node in chain)
            {
                if (!IsProcessable(node, options))
                {
                    if (!IsEndpoint(node.Type) && !IsSkipped(node, options) &&
                        (node.Enabled == false || node.Strength <= 0))
                    {
                        log?.Invoke($"节点 {node.Id} 已禁用/强度为 0，跳过。");
                    }
                    else if (VideoSkippedNodeTypes.Contains(node.Type))
                    {
                        log?.Invoke(
                            $"节点 {node.Id}（{node.Type}）在视频处理中跳过：成片由 FFmpeg 编码。");
                    }

                    continue;
                }

                // 所有逐帧节点合并成一整段：每帧在内存中依次跑完全部节点，只落盘一次。
                // 多条 lane 会自然分布在不同节点上（例如一条在 CPU 美颜、一条在 GPU 超分），
                // 形成跨节点并发；补帧是序列级操作，单独成段并在前后切分。
                if (stages.Count == 0 ||
                    IsFrameInterp(stages[^1][^1].Type) ||
                    IsFrameInterp(node.Type))
                {
                    stages.Add([node]);
                }
                else
                {
                    stages[^1].Add(node);
                }
            }

            int processableCount = stages.Sum(static stage => stage.Count);
            int stageIndex = 0;
            bool hasUpscale = chain.Any(static node =>
                node.Type.Equals("upscale", StringComparison.OrdinalIgnoreCase));

            foreach (List<WorkflowNodeDefinition> stage in stages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                stageIndex++;
                string outputDir = Path.Combine(tempRoot, $"frames-{stageIndex:000}");
                Directory.CreateDirectory(outputDir);
                double stageBase = 0.1 + (stageIndex - 1.0) / Math.Max(1, stages.Count) * 0.75;
                double stageSpan = 0.75 / Math.Max(1, stages.Count);
                string label = stage.Count == 1
                    ? stage[0].Type
                    : $"逐帧链（{stage.Count} 节点）";
                if (stage.Count > 1)
                {
                    log?.Invoke(
                        $"逐帧链顺序：{string.Join(" → ", stage.Select(static node => node.Type))}");
                }

                // 补帧是序列级操作（会改变帧数），不能按单帧并行处理。
                if (stage.Count == 1 && IsFrameInterp(stage[0].Type))
                {
                    int multiplier = ParseInterpMultiplier(stage[0]);
                    log?.Invoke(
                        $"节点 {stageIndex}/{stages.Count}：{label}（RIFE 补帧 {multiplier}x），" +
                        $"{frames.Length} 帧 → 约 {(frames.Length - 1) * multiplier + 1} 帧。");
                    Report(
                        progress,
                        VideoProcessingPhase.ProcessingNodes,
                        label,
                        stageBase,
                        0,
                        frameCount);

                    bool processed = await ProcessFrameInterpStageAsync(
                        stage[0],
                        frames,
                        outputDir,
                        services,
                        multiplier,
                        (completed, total) => Report(
                            progress,
                            VideoProcessingPhase.ProcessingNodes,
                            label,
                            stageBase + (double)completed / Math.Max(1, total) * stageSpan,
                            completed,
                            total),
                        log,
                        cancellationToken).ConfigureAwait(false);
                    if (!processed)
                    {
                        TryDeleteDirectory(outputDir);
                        continue;
                    }

                    frames = Directory
                        .GetFiles(outputDir, "*.png", SearchOption.TopDirectoryOnly)
                        .OrderBy(static file => file, StringComparer.Ordinal)
                        .ToArray();
                    if (frames.Length == 0)
                    {
                        throw new VideoProcessingException("补帧节点没有输出帧。");
                    }

                    frameCount = frames.Length;
                    outputFps *= multiplier;
                    TryDeleteDirectory(currentDir);
                    currentDir = outputDir;
                    continue;
                }

                bool colorOnly = stage.TrueForAll(static node => IsColorNode(node.Type));
                int lanes = colorOnly
                    ? ResolveColorLanes(source, options, hasUpscale)
                    : Math.Clamp(options.MaxParallelFrames, 1, 16);
                log?.Invoke(
                    $"节点 {stageIndex}/{stages.Count}：{label}（{stage.Count} 个节点），" +
                    $"{frames.Length} 帧 {lanes} 路并行，边解码边处理。");
                Report(
                    progress,
                    VideoProcessingPhase.ProcessingNodes,
                    label,
                    stageBase,
                    0,
                    frameCount);

                int lastLoggedTenth = -1;
                await ProcessStageAsync(
                    stage,
                    frames,
                    outputDir,
                    services,
                    lanes,
                    ResolvePrefetchCapacity(source, options, hasUpscale, lanes, colorOnly),
                    (completed, total) =>
                    {
                        Report(
                            progress,
                            VideoProcessingPhase.ProcessingNodes,
                            label,
                            stageBase + (double)completed / Math.Max(1, total) * stageSpan,
                            completed,
                            total);
                        if (log is not null && total > 0)
                        {
                            int tenth = completed * 10 / total;
                            if (tenth != lastLoggedTenth)
                            {
                                lastLoggedTenth = tenth;
                                log($"{label}：{completed}/{total} 帧");
                            }
                        }
                    },
                    log,
                    cancellationToken).ConfigureAwait(false);

                frames = Directory
                    .GetFiles(outputDir, "*.png", SearchOption.TopDirectoryOnly)
                    .OrderBy(static file => file, StringComparer.Ordinal)
                    .ToArray();
                if (frames.Length == 0)
                {
                    throw new VideoProcessingException($"节点“{stage[0].Id}”没有输出帧。");
                }

                TryDeleteDirectory(currentDir);
                currentDir = outputDir;
            }

            Report(progress, VideoProcessingPhase.Encoding, "encode", 0.85, 0, frames.Length);
            log?.Invoke($"编码：{frames.Length} 帧 → {Path.GetFileName(outputFull)}");

            var encodeProgress = new Progress<FfmpegProgressSnapshot>(snapshot =>
                Report(
                    progress,
                    VideoProcessingPhase.Encoding,
                    "encode",
                    0.85 + Math.Clamp(snapshot.Percent ?? 0, 0, 1) * 0.15,
                    frameCount,
                    frameCount));

            await _ffmpeg.EncodeImageSequenceAsync(
                new FfmpegImageSequenceOptions
                {
                    InputDirectory = currentDir,
                    FileNamePattern = _framePattern,
                    OutputPath = outputFull,
                    InputFrameRate = outputFps,
                    AudioSourcePath = options.PreserveAudio && source.HasAudio ? inputFull : null,
                    Container = options.Container,
                    Codec = options.Codec,
                    Crf = options.Crf,
                    Preset = options.Preset,
                    OverwriteExisting = true
                },
                encodeProgress,
                cancellationToken).ConfigureAwait(false);

            stopwatch.Stop();
            Report(progress, VideoProcessingPhase.Completed, "done", 1, frameCount, frameCount);
            return new VideoProcessingResult(
                outputFull, frameCount, outputFps, processableCount, stopwatch.Elapsed);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private async Task ProcessStageAsync(
        IReadOnlyList<WorkflowNodeDefinition> stage,
        IReadOnlyList<string> frames,
        string outputDir,
        WorkflowServices services,
        int lanes,
        int prefetchCapacity,
        Action<int, int> reportFrame,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        if (stage.Count == 0)
        {
            return;
        }

        int completed = 0;
        int reportedPercent = -1;
        int loggedLines = 0;
        Exception? failure = null;

        // 预加载缓存：容量由像素预算控制，任何阶段都不会把大量高分辨率帧同时读进内存。
        var channel = Channel.CreateBounded<DecodedFrame>(
            new BoundedChannelOptions(Math.Max(2, prefetchCapacity))
            {
                SingleWriter = true,
                SingleReader = false,
                FullMode = BoundedChannelFullMode.Wait
            });

        // 写出流水线：处理线程把结果交给独立写线程编码 PNG，
        // 避免 8K 帧的 PNG 编码期间 GPU 空转（显存/内存只多常驻一帧）。
        var outputChannel = Channel.CreateBounded<OutputFrame>(
            new BoundedChannelOptions(Math.Max(1, lanes))
            {
                SingleWriter = false,
                SingleReader = true,
                FullMode = BoundedChannelFullMode.Wait
            });

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken token = linked.Token;

        Task writer = Task.Run(async () =>
        {
            try
            {
                await foreach (OutputFrame item in outputChannel.Reader.ReadAllAsync(token))
                {
                    try
                    {
                        SkiaImageCodec.Save(
                            item.Bitmap, item.Path, ImageFileFormat.Png, cancellationToken: token);
                    }
                    finally
                    {
                        item.Bitmap.Dispose();
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 用户取消
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref failure, ex, null);
                outputChannel.Writer.TryComplete(ex);
                linked.Cancel();
                throw;
            }
        }, token);

        // 预加载：解码线程跑在处理线程前面，处理节点时不必等待读盘/解码。
        Task producer = Task.Run(async () =>
        {
            try
            {
                foreach (string file in frames)
                {
                    token.ThrowIfCancellationRequested();
                    SKBitmap bitmap = SkiaImageCodec.DecodeFile(file);
                    try
                    {
                        await channel.Writer
                            .WriteAsync(new DecodedFrame(file, bitmap), token)
                            .ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        bitmap.Dispose();
                        throw;
                    }
                }

                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
        }, token);

        var consumers = new List<Task>(lanes);
        for (int laneIndex = 0; laneIndex < lanes; laneIndex++)
        {
            consumers.Add(Task.Run(async () =>
            {
                // 每条 lane 持有一组节点实例，跨帧复用（模型会话也因此只加载一次）。
                var runners = new IWorkflowNode[stage.Count];
                for (int i = 0; i < stage.Count; i++)
                {
                    runners[i] = _registry.Create(stage[i].Type);
                }

                try
                {
                    await foreach (DecodedFrame item in channel.Reader.ReadAllAsync(token))
                    {
                        SKBitmap input = item.Bitmap;
                        SKBitmap current = input;
                        bool writerOwnsCurrent = false;
                        try
                        {
                            for (int i = 0; i < stage.Count; i++)
                            {
                                WorkflowNodeDefinition node = stage[i];
                                var parameters = new NodeParameters(node.Id, node.Parameters);
                                var state = new Dictionary<string, object?>(StringComparer.Ordinal);
                                var request = new NodeExecutionRequest(
                                    node.Id,
                                    parameters,
                                    current,
                                    services,
                                    state,
                                    null,
                                    message =>
                                    {
                                        if (log is not null &&
                                            Interlocked.Increment(ref loggedLines) <= 12)
                                        {
                                            log($"[{node.Type}] {message}");
                                        }
                                    });

                                SKBitmap next = await runners[i]
                                    .ExecuteAsync(request, token)
                                    .ConfigureAwait(false);
                                if (!ReferenceEquals(next, current))
                                {
                                    current.Dispose();
                                }

                                current = next;
                            }

                            string target = Path.Combine(outputDir, Path.GetFileName(item.File));
                            // 节点原样返回输入时复制一份交给写线程，原输入仍在 finally 释放。
                            SKBitmap toWrite = ReferenceEquals(current, input)
                                ? input.Copy()
                                : current;
                            try
                            {
                                await outputChannel.Writer
                                    .WriteAsync(new OutputFrame(target, toWrite), token)
                                    .ConfigureAwait(false);
                                if (ReferenceEquals(toWrite, current))
                                {
                                    writerOwnsCurrent = true;
                                }
                            }
                            catch (Exception)
                            {
                                if (!ReferenceEquals(toWrite, input))
                                {
                                    toWrite.Dispose();
                                    if (ReferenceEquals(toWrite, current))
                                    {
                                        current = input;
                                    }
                                }

                                throw;
                            }
                        }
                        finally
                        {
                            if (!ReferenceEquals(current, input) && !writerOwnsCurrent)
                            {
                                current.Dispose();
                            }

                            input.Dispose();
                        }

                        int done = Interlocked.Increment(ref completed);
                        int percent = (int)(done * 100L / Math.Max(1, frames.Count));
                        if (done == frames.Count ||
                            Interlocked.Exchange(ref reportedPercent, percent) != percent)
                        {
                            reportFrame(done, frames.Count);
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref failure, ex, null);
                    linked.Cancel();
                    throw;
                }
            }, token));
        }

        try
        {
            await Task.WhenAll(consumers).ConfigureAwait(false);
            outputChannel.Writer.TryComplete();
            await writer.ConfigureAwait(false);
            await producer.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            Exception? root = Volatile.Read(ref failure);
            if (root is WorkflowNodeException nodeFailure)
            {
                throw nodeFailure;
            }

            if (root is not null)
            {
                throw new WorkflowNodeException(stage[0].Id, stage[0].Type, root.Message, root);
            }

            throw;
        }
        finally
        {
            linked.Cancel();
            outputChannel.Writer.TryComplete(
                Volatile.Read(ref failure) ?? new OperationCanceledException(token));
            try
            {
                await writer.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 写线程失败已在上面处理
            }

            while (outputChannel.Reader.TryRead(out OutputFrame pendingWrite))
            {
                pendingWrite.Bitmap.Dispose();
            }

            try
            {
                await producer.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 已在上面处理
            }

            while (channel.Reader.TryRead(out DecodedFrame leftover))
            {
                leftover.Bitmap.Dispose();
            }
        }
    }

    /// <summary>已解码的待处理帧（用于流水线预加载）。</summary>
    private readonly record struct DecodedFrame(string File, SKBitmap Bitmap);

    /// <summary>等待写盘的输出帧；写入成功后由写线程释放位图。</summary>
    private readonly record struct OutputFrame(string Path, SKBitmap Bitmap);

    /// <summary>纯调色/尺寸节点（无 AI 推理），可以按 CPU 核数提高并发。</summary>
    private static readonly HashSet<string> ColorNodeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "colorWheels", "colorAdjust", "curves", "hslCurves", "lut", "sharpen"
    };

    /// <summary>视频处理中无意义的节点：最终由 FFmpeg 编码，不需要逐帧 JPEG/PNG 压缩。</summary>
    private static readonly HashSet<string> VideoSkippedNodeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "compress"
    };

    private static bool IsProcessable(WorkflowNodeDefinition node, VideoProcessingOptions options)
    {
        return !IsEndpoint(node.Type) &&
               node.Enabled &&
               node.Strength > 0 &&
               !IsSkipped(node, options) &&
               !VideoSkippedNodeTypes.Contains(node.Type);
    }

    private static bool IsFrameInterp(string type) =>
        type.Equals("frameInterp", StringComparison.OrdinalIgnoreCase);

    private static int ParseInterpMultiplier(WorkflowNodeDefinition node)
    {
        if (!node.Parameters.TryGetValue("multiplier", out JsonElement value))
        {
            return 2;
        }

        int multiplier = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)
            ? number
            : int.TryParse(
                value.GetString(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int parsed)
                ? parsed
                : 2;
        return multiplier is 2 or 4 ? multiplier : 2;
    }

    /// <summary>
    /// 序列级 RIFE 补帧：读取相邻两帧，生成 multiplier-1 张中间帧，
    /// 输出 (N-1)*multiplier+1 帧并交给后续节点/编码。
    /// </summary>
    private static async Task<bool> ProcessFrameInterpStageAsync(
        WorkflowNodeDefinition node,
        IReadOnlyList<string> frames,
        string outputDir,
        WorkflowServices services,
        int multiplier,
        Action<int, int> reportFrame,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        if (frames.Count < 2)
        {
            log?.Invoke("补帧：输入不足 2 帧，跳过该节点。");
            return false;
        }

        string modelId = node.Parameters.TryGetValue("model", out JsonElement modelElement)
            ? modelElement.GetString() ?? "rife-v425-lite"
            : "rife-v425-lite";
        string? modelPath = services.ModelPathResolver?.Invoke(modelId);
        if (string.IsNullOrWhiteSpace(modelPath) || !File.Exists(modelPath))
        {
            log?.Invoke($"补帧：RIFE 模型未安装（{modelId}），跳过该节点。");
            return false;
        }

        bool preferCuda = true;
        if (node.Parameters.TryGetValue("preferCuda", out JsonElement cudaElement))
        {
            preferCuda = cudaElement.ValueKind switch
            {
                JsonValueKind.False => false,
                JsonValueKind.String => !string.Equals(
                    cudaElement.GetString(), "false", StringComparison.OrdinalIgnoreCase),
                _ => true
            };
        }

        try
        {
            var factory = new RifeOnnxFrameGeneratorFactory();
            using IRifeFrameGenerator generator = factory.Create(modelPath, preferCuda);
            int expected = (frames.Count - 1) * multiplier + 1;
            int written = 0;

            SKBitmap? previous = SkiaImageCodec.DecodeFile(
                frames[0], cancellationToken: cancellationToken);
            try
            {
                SaveInterpFrame(previous, outputDir, written++, cancellationToken);
                for (int i = 1; i < frames.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    SKBitmap? current = SkiaImageCodec.DecodeFile(
                        frames[i], cancellationToken: cancellationToken);
                    try
                    {
                        for (int step = 1; step < multiplier; step++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            double timestep = (double)step / multiplier;
                            using SKBitmap intermediate = await generator
                                .GenerateAsync(previous, current, timestep, cancellationToken)
                                .ConfigureAwait(false);
                            SaveInterpFrame(intermediate, outputDir, written++, cancellationToken);
                        }

                        SaveInterpFrame(current, outputDir, written++, cancellationToken);
                        previous.Dispose();
                        previous = current;
                        current = null;
                    }
                    finally
                    {
                        current?.Dispose();
                    }

                    reportFrame(written, Math.Max(written, expected));
                }
            }
            finally
            {
                previous?.Dispose();
            }

            if (generator.CudaActive)
            {
                log?.Invoke($"补帧完成：{written} 帧，CUDA 推理。");
            }
            else
            {
                log?.Invoke($"补帧完成：{written} 帧，CPU 推理。");
                if (!string.IsNullOrWhiteSpace(generator.FallbackReason))
                {
                    log?.Invoke($"补帧 CUDA 回退原因：{generator.FallbackReason}");
                }
            }

            reportFrame(written, written);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new VideoProcessingException($"补帧失败（{modelId}）：{ex.Message}", ex);
        }
    }

    private static void SaveInterpFrame(
        SKBitmap bitmap,
        string outputDir,
        int index,
        CancellationToken cancellationToken)
    {
        string path = Path.Combine(outputDir, $"frame_{index + 1:000000}.png");
        SkiaImageCodec.Save(bitmap, path, ImageFileFormat.Png, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// 纯调色阶段的并行路数：按帧像素量限内存，避免多张大图同时驻留；
    /// 工作流包含超分时不加路数（超分后帧会按倍率变大）。
    /// </summary>
    private static int ResolveColorLanes(
        VideoSourceInfo source,
        VideoProcessingOptions options,
        bool hasUpscale)
    {
        long width = options.Width ?? source.Width;
        long height = options.Height ?? source.Height;
        long pixels = width > 0 && height > 0 ? width * height : 2_000_000;
        int memoryCap = pixels switch
        {
            > 12_000_000 => 1, // 6K/8K
            > 6_000_000 => 2,  // 4K
            > 3_000_000 => 3,  // 1440p
            _ => 4
        };
        if (hasUpscale)
        {
            memoryCap = Math.Min(memoryCap, 2);
        }

        return Math.Clamp(Math.Min(Environment.ProcessorCount - 1, memoryCap), 1, 8);
    }

    /// <summary>
    /// 解码预载容量：所有节点阶段共用同一套流水线，按帧字节数限制总缓存，
    /// 避免“预载更多帧”变成内存爆增；含超分时压到 2~3 帧。
    /// </summary>
    private static int ResolvePrefetchCapacity(
        VideoSourceInfo source,
        VideoProcessingOptions options,
        bool hasUpscale,
        int lanes,
        bool colorOnly)
    {
        const long MemoryBudgetBytes = 192L * 1024 * 1024;
        long width = options.Width ?? source.Width;
        long height = options.Height ?? source.Height;
        long pixels = width > 0 && height > 0 ? width * height : 2_000_000;
        long frameBytes = Math.Max(4, pixels * 4);
        int byMemory = (int)Math.Clamp(MemoryBudgetBytes / frameBytes, 1, 8);
        int desired = colorOnly ? lanes + 2 : lanes + 4;
        int capacity = Math.Clamp(Math.Min(desired, byMemory), 2, 8);
        if (hasUpscale)
        {
            capacity = Math.Min(capacity, 3);
        }

        return capacity;
    }

    private static bool IsColorNode(string type) => ColorNodeTypes.Contains(type);

    private static bool IsSkipped(WorkflowNodeDefinition node, VideoProcessingOptions options)
    {
        return options.SkipNodeTypes is { Count: > 0 } skip &&
               skip.Contains(node.Type);
    }

    private static bool IsEndpoint(string type) =>
        type.Equals("load", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("save", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 视频专用超分：如果视频专用模型已安装，把所有 upscale 节点替换为
    /// 2x 模型 + 512 分块；未安装时保留用户选择的模型（不阻断处理）。
    /// </summary>
    private static IReadOnlyList<WorkflowNodeDefinition> ApplyVideoUpscalePolicy(
        IReadOnlyList<WorkflowNodeDefinition> chain,
        WorkflowServices services,
        Action<string>? log)
    {
        if (!chain.Any(static node =>
                node.Type.Equals("upscale", StringComparison.OrdinalIgnoreCase)))
        {
            return chain;
        }

        string? videoModelPath = services.ModelPathResolver?.Invoke(VideoUpscalePolicy.ModelId);
        if (string.IsNullOrWhiteSpace(videoModelPath))
        {
            log?.Invoke(
                $"视频超分：未安装 {VideoUpscalePolicy.ModelId}，沿用工作流中选择的超分模型。");
            return chain;
        }

        var result = new List<WorkflowNodeDefinition>(chain.Count);
        foreach (WorkflowNodeDefinition node in chain)
        {
            if (!node.Type.Equals("upscale", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(node);
                continue;
            }

            string previous = node.Parameters.TryGetValue("model", out JsonElement model)
                ? model.GetString() ?? string.Empty
                : string.Empty;
            var parameters = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, JsonElement> pair in node.Parameters)
            {
                parameters[pair.Key] = pair.Value;
            }

            parameters["model"] = JsonSerializer.SerializeToElement(VideoUpscalePolicy.ModelId);
            parameters["scale"] = JsonSerializer.SerializeToElement(VideoUpscalePolicy.Scale);
            parameters["tileSize"] = JsonSerializer.SerializeToElement(VideoUpscalePolicy.TileSize);
            parameters["tileOverlap"] = JsonSerializer.SerializeToElement(VideoUpscalePolicy.TileOverlap);
            result.Add(new WorkflowNodeDefinition(
                node.Id, node.Type, parameters, node.Name, node.Strength, node.Enabled));
            log?.Invoke(
                $"视频超分：自动使用 {VideoUpscalePolicy.ModelId}" +
                $"（{VideoUpscalePolicy.Scale}x，tile {VideoUpscalePolicy.TileSize}）" +
                (string.IsNullOrWhiteSpace(previous)
                    ? "，忽略工作流中的模型选择。"
                    : $"，替代工作流中的 {previous}。"));
        }

        return result;
    }

    private static IReadOnlyList<WorkflowNodeDefinition> BuildChain(WorkflowGraph graph)
    {
        var byId = new Dictionary<string, WorkflowNodeDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (WorkflowNodeDefinition node in graph.Nodes)
        {
            byId[node.Id] = node;
        }

        WorkflowNodeDefinition load = graph.Nodes.FirstOrDefault(static node =>
            node.Type.Equals("load", StringComparison.OrdinalIgnoreCase))
            ?? throw new VideoProcessingException("视频工作流缺少 load 节点。");

        var outgoing = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (WorkflowEdge edge in graph.Edges)
        {
            if (!outgoing.TryGetValue(edge.From, out List<string>? list))
            {
                list = [];
                outgoing[edge.From] = list;
            }

            list.Add(edge.To);
        }

        var chain = new List<WorkflowNodeDefinition> { load };
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { load.Id };
        WorkflowNodeDefinition current = load;
        while (true)
        {
            if (!outgoing.TryGetValue(current.Id, out List<string>? nextIds) || nextIds.Count == 0)
            {
                break;
            }

            if (nextIds.Count != 1)
            {
                throw new VideoProcessingException(
                    $"视频处理暂不支持分支节点“{current.Id}”，请使用单链工作流。");
            }

            if (!byId.TryGetValue(nextIds[0], out WorkflowNodeDefinition? next))
            {
                throw new VideoProcessingException($"工作流引用不存在的节点“{nextIds[0]}”。");
            }

            if (!visited.Add(next.Id))
            {
                throw new VideoProcessingException("视频工作流包含环。");
            }

            chain.Add(next);
            if (next.Type.Equals("save", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = next;
        }

        return chain;
    }

    private static double NormalizeFps(double fps)
    {
        if (!double.IsFinite(fps) || fps < 1 || fps > 240)
        {
            return 30;
        }

        return fps;
    }

    private static string RequireFile(string path, string label)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new VideoProcessingException($"{label}路径不能为空。");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new VideoProcessingException($"{label}路径非法：{ex.Message}", ex);
        }

        if (!File.Exists(fullPath))
        {
            throw new VideoProcessingException($"{label}不存在：{fullPath}");
        }

        return fullPath;
    }

    private static string RequireOutput(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new VideoProcessingException("输出视频路径不能为空。");
        }

        string fullPath = Path.GetFullPath(path);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? ".");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new VideoProcessingException($"无法创建输出目录：{ex.Message}", ex);
        }

        return fullPath;
    }

    private static void Report(
        IProgress<VideoProcessingProgress>? progress,
        VideoProcessingPhase phase,
        string stage,
        double percent,
        int frameIndex,
        int frameCount)
    {
        try
        {
            progress?.Report(new VideoProcessingProgress(
                phase, stage, Math.Clamp(percent, 0, 1), frameIndex, frameCount));
        }
        catch (Exception)
        {
            // UI 进度回调异常不得中断处理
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
}
