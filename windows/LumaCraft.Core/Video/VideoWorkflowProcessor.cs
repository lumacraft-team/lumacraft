using System.Collections.Concurrent;
using System.Diagnostics;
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

        IReadOnlyList<WorkflowNodeDefinition> chain = BuildChain(graph);
        var stopwatch = Stopwatch.StartNew();
        VideoSourceInfo source = await VideoProbe
            .ProbeAsync(_ffmpeg.ExecutablePath, inputFull, cancellationToken)
            .ConfigureAwait(false);

        double fps = NormalizeFps(options.Fps ?? source.Fps);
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

            var processable = chain
                .Where(node => IsProcessable(node, options))
                .ToArray();
            int nodeIndex = 0;

            foreach (WorkflowNodeDefinition node in chain)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsProcessable(node, options))
                {
                    if (!IsEndpoint(node.Type) && !IsSkipped(node, options) &&
                        (node.Enabled == false || node.Strength <= 0))
                    {
                        log?.Invoke($"节点 {node.Id} 已禁用/强度为 0，跳过。");
                    }

                    continue;
                }

                nodeIndex++;
                string outputDir = Path.Combine(tempRoot, $"frames-{nodeIndex:000}");
                Directory.CreateDirectory(outputDir);
                double stageBase = 0.1 + (nodeIndex - 1.0) / Math.Max(1, processable.Length) * 0.75;
                double stageSpan = 0.75 / Math.Max(1, processable.Length);
                log?.Invoke(
                    $"节点 {nodeIndex}/{processable.Length}：{node.Type}（{node.Id}），" +
                    $"{frames.Length} 帧并行 {Math.Clamp(options.MaxParallelFrames, 1, 16)} 路。");
                Report(
                    progress,
                    VideoProcessingPhase.ProcessingNodes,
                    node.Type,
                    stageBase,
                    0,
                    frameCount);

                await ProcessStageAsync(
                    node,
                    frames,
                    outputDir,
                    services,
                    options,
                    (completed, total) => Report(
                        progress,
                        VideoProcessingPhase.ProcessingNodes,
                        node.Type,
                        stageBase + (double)completed / Math.Max(1, total) * stageSpan,
                        completed,
                        total),
                    log,
                    cancellationToken).ConfigureAwait(false);

                frames = Directory
                    .GetFiles(outputDir, "*.png", SearchOption.TopDirectoryOnly)
                    .OrderBy(static file => file, StringComparer.Ordinal)
                    .ToArray();
                if (frames.Length == 0)
                {
                    throw new VideoProcessingException($"节点“{node.Id}”没有输出帧。");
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
                    InputFrameRate = fps,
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
                outputFull, frameCount, fps, processable.Length, stopwatch.Elapsed);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private async Task ProcessStageAsync(
        WorkflowNodeDefinition node,
        IReadOnlyList<string> frames,
        string outputDir,
        WorkflowServices services,
        VideoProcessingOptions options,
        Action<int, int> reportFrame,
        Action<string>? log,
        CancellationToken cancellationToken)
    {
        int lanes = Math.Clamp(options.MaxParallelFrames, 1, 16);
        var pool = new ConcurrentBag<IWorkflowNode>();
        for (int i = 0; i < lanes; i++)
        {
            pool.Add(_registry.Create(node.Type));
        }

        int completed = 0;
        int reportedPercent = -1;
        int loggedLines = 0;

        try
        {
            await Parallel.ForEachAsync(
                frames,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = lanes,
                    CancellationToken = cancellationToken
                },
                async (file, token) =>
                {
                    IWorkflowNode runner = pool.TryTake(out IWorkflowNode? pooled)
                        ? pooled
                        : _registry.Create(node.Type);
                    SKBitmap? input = null;
                    SKBitmap? output = null;
                    try
                    {
                        input = SkiaImageCodec.DecodeFile(file);
                        var parameters = new NodeParameters(node.Id, node.Parameters);
                        var state = new Dictionary<string, object?>(StringComparer.Ordinal);
                        var request = new NodeExecutionRequest(
                            node.Id,
                            parameters,
                            input,
                            services,
                            state,
                            null,
                            message =>
                            {
                                if (log is not null && Interlocked.Increment(ref loggedLines) <= 12)
                                {
                                    log($"[{node.Type}] {message}");
                                }
                            });

                        output = await runner.ExecuteAsync(request, token).ConfigureAwait(false);
                        string target = Path.Combine(outputDir, Path.GetFileName(file));
                        SkiaImageCodec.Save(output, target, ImageFileFormat.Png, cancellationToken: token);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (WorkflowNodeException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        throw new WorkflowNodeException(node.Id, node.Type, ex.Message, ex);
                    }
                    finally
                    {
                        if (output is not null && !ReferenceEquals(output, input))
                        {
                            output.Dispose();
                        }

                        input?.Dispose();
                        pool.Add(runner);
                    }

                    int done = Interlocked.Increment(ref completed);
                    int percent = (int)(done * 100L / Math.Max(1, frames.Count));
                    if (done == frames.Count ||
                        Interlocked.Exchange(ref reportedPercent, percent) != percent)
                    {
                        reportFrame(done, frames.Count);
                    }
                }).ConfigureAwait(false);
        }
        catch (WorkflowNodeException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new WorkflowNodeException(node.Id, node.Type, ex.Message, ex);
        }
    }

    private static bool IsProcessable(WorkflowNodeDefinition node, VideoProcessingOptions options)
    {
        return !IsEndpoint(node.Type) && node.Enabled && node.Strength > 0 && !IsSkipped(node, options);
    }

    private static bool IsSkipped(WorkflowNodeDefinition node, VideoProcessingOptions options)
    {
        return options.SkipNodeTypes is { Count: > 0 } skip &&
               skip.Contains(node.Type);
    }

    private static bool IsEndpoint(string type) =>
        type.Equals("load", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("save", StringComparison.OrdinalIgnoreCase);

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
