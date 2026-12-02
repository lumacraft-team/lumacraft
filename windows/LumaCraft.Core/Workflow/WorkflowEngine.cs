using System.Diagnostics;
using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Workflow;

/// <summary>工作流执行失败（非取消）时抛出。</summary>
public class WorkflowExecutionException : Exception
{
    public WorkflowExecutionException(string message) : base(message) { }

    public WorkflowExecutionException(string message, Exception? innerException) : base(message, innerException) { }
}

/// <summary>某个节点执行失败；消息包含节点 id 与类型，方便定位。</summary>
public sealed class WorkflowNodeException : WorkflowExecutionException
{
    public WorkflowNodeException(string nodeId, string nodeType, string message, Exception? innerException = null)
        : base($"节点“{nodeId}”（{nodeType}）执行失败：{message}", innerException)
    {
        NodeId = nodeId;
        NodeType = nodeType;
    }

    public string NodeId { get; }

    public string NodeType { get; }
}

/// <summary>单个节点执行超时。</summary>
public sealed class WorkflowNodeTimeoutException : WorkflowExecutionException
{
    public WorkflowNodeTimeoutException(string nodeId, string nodeType, TimeSpan timeout)
        : base($"节点“{nodeId}”（{nodeType}）执行超时（上限 {timeout}）。")
    {
        NodeId = nodeId;
        NodeType = nodeType;
    }

    public string NodeId { get; }

    public string NodeType { get; }
}

/// <summary>整个工作流总执行超时。</summary>
public sealed class WorkflowTimeoutException : WorkflowExecutionException
{
    public WorkflowTimeoutException(string message) : base(message) { }
}

/// <summary>工作流引擎配置。</summary>
public sealed record WorkflowEngineOptions
{
    /// <summary>单节点超时；null 表示不限制。节点内部应尊重 CancellationToken。</summary>
    public TimeSpan? NodeTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>整个工作流总超时；null 表示不限制。</summary>
    public TimeSpan? TotalTimeout { get; init; }

    /// <summary>允许执行的最大节点数。</summary>
    public int MaxNodes { get; init; } = WorkflowGraph.MaxNodes;
}

/// <summary>
/// 动态工作流执行引擎。
///
/// 设计：
/// - 执行前重新校验图（类型注册、边、环），按 Kahn 拓扑排序并保持声明顺序稳定；
/// - 节点顺序执行（单 GPU / 单流水线，避免显存争用）；
/// - 位图采用引用计数管理：直通节点（如 save 返回输入）与多分支共享同一位图时不会提前释放，
///   中间结果在最后一个消费者完成后立即释放，控制峰值内存；
/// - 支持节点级 / 全局超时与用户取消；失败路径统一清理所有中间位图；
/// - 日志与进度均通过安全回调上报，UI 回调异常不会破坏引擎状态。
/// </summary>
public sealed class WorkflowEngine
{
    private const int MaxLogEntries = 5000;

    private readonly NodeRegistry _registry;
    private readonly WorkflowEngineOptions _options;

    public WorkflowEngine(NodeRegistry registry, WorkflowEngineOptions? options = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _options = options ?? new WorkflowEngineOptions();
        ValidateOptions(_options);
    }

    /// <summary>节点注册表。</summary>
    public NodeRegistry Registry => _registry;

    /// <summary>引擎配置。</summary>
    public WorkflowEngineOptions Options => _options;

    /// <summary>同步执行入口（内部使用 <see cref="ExecuteAsync"/>）。</summary>
    public WorkflowExecutionResult Execute(
        WorkflowGraph graph,
        WorkflowServices? services = null,
        IProgress<WorkflowProgress>? progress = null,
        IProgress<WorkflowLogEntry>? logProgress = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(graph, services, progress, logProgress, cancellationToken)
            .GetAwaiter()
            .GetResult();
    }

    /// <summary>
    /// 异步执行工作流。用户取消时抛出 <see cref="OperationCanceledException"/>；
    /// 节点失败抛出 <see cref="WorkflowNodeException"/>；超时抛出超时异常。
    /// </summary>
    public async Task<WorkflowExecutionResult> ExecuteAsync(
        WorkflowGraph graph,
        WorkflowServices? services = null,
        IProgress<WorkflowProgress>? progress = null,
        IProgress<WorkflowLogEntry>? logProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        cancellationToken.ThrowIfCancellationRequested();

        // 执行前再校验一次：防止调用方持有被修改过的图或使用不同的注册表
        graph.Validate(_registry);

        int totalNodes = graph.Nodes.Count;
        if (totalNodes > _options.MaxNodes)
        {
            throw new WorkflowExecutionException(
                $"工作流节点数量 {totalNodes} 超过引擎上限 {_options.MaxNodes}。");
        }

        WorkflowServices runtimeServices = services ?? new WorkflowServices();
        GraphLayout layout = BuildLayout(graph);

        var logs = new List<WorkflowLogEntry>();
        var outputs = new Dictionary<string, SKBitmap>(StringComparer.OrdinalIgnoreCase);
        var refCounts = new Dictionary<SKBitmap, int>(ReferenceEqualityComparer.Instance);
        var state = new Dictionary<string, object?>(StringComparer.Ordinal);
        var stopwatch = Stopwatch.StartNew();
        int nodesCompleted = 0;

        using var totalCts = _options.TotalTimeout is TimeSpan totalTimeout
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        if (totalCts is not null && _options.TotalTimeout is TimeSpan limit)
        {
            totalCts.CancelAfter(limit);
        }

        CancellationToken effectiveToken = totalCts?.Token ?? cancellationToken;

        AddLog(logs, logProgress, WorkflowLogLevel.Info, null,
            $"开始执行工作流“{graph.Name}”，共 {totalNodes} 个节点。");
        SafeProgress(progress, new WorkflowProgress(
            WorkflowProgressPhase.Started, null, 0, totalNodes, 0, graph.Name));

        try
        {
            for (int index = 0; index < layout.Order.Count; index++)
            {
                effectiveToken.ThrowIfCancellationRequested();

                WorkflowNodeDefinition definition = layout.Order[index];
                int nodeIndex = index + 1;
                double basePercent = Percent(nodesCompleted, totalNodes);

                SafeProgress(progress, new WorkflowProgress(
                    WorkflowProgressPhase.NodeStarted, definition.Id, nodeIndex, totalNodes, basePercent, definition.Type));
                AddLog(logs, logProgress, WorkflowLogLevel.Info, definition.Id,
                    $"开始执行（类型 {definition.Type}）。");

                SKBitmap? input = null;
                string? parentId = layout.Parents.GetValueOrDefault(definition.Id);
                if (parentId is not null)
                {
                    if (!outputs.TryGetValue(parentId, out SKBitmap? parentBitmap))
                    {
                        throw new WorkflowExecutionException(
                            $"内部错误：上游节点“{parentId}”没有可用输出。");
                    }

                    input = parentBitmap;
                }

                SKBitmap result;
                var nodeWatch = Stopwatch.StartNew();

                if (!definition.Enabled || (definition.Strength <= 0 && input is not null))
                {
                    // 禁用或强度为 0：不创建节点，直接把上游输出透传给下游
                    if (input is null)
                    {
                        throw new WorkflowNodeException(
                            definition.Id, definition.Type, "节点已禁用或强度为 0，但没有可透传的输入。");
                    }

                    result = input;
                    string reason = definition.Enabled ? "节点强度为 0" : "节点已禁用";
                    AddLog(logs, logProgress, WorkflowLogLevel.Info, definition.Id,
                        $"{reason}，透传上游输出。");
                }
                else
                {
                    IWorkflowNode node;
                    try
                    {
                        node = _registry.Create(definition.Type);
                    }
                    catch (Exception ex) when (ex is NodeTypeNotRegisteredException or NodeExecutionException)
                    {
                        throw new WorkflowNodeException(definition.Id, definition.Type, ex.Message, ex);
                    }

                    using var nodeCts = CancellationTokenSource.CreateLinkedTokenSource(effectiveToken);
                    if (_options.NodeTimeout is TimeSpan nodeTimeout)
                    {
                        nodeCts.CancelAfter(nodeTimeout);
                    }

                    try
                    {
                        var parameters = new NodeParameters(definition.Id, definition.Parameters);
                        var relay = new NodeProgressRelay(value =>
                        {
                            double overall = ((double)nodesCompleted + Math.Clamp(value, 0, 1)) / totalNodes * 100;
                            SafeProgress(progress, new WorkflowProgress(
                                WorkflowProgressPhase.NodeProgress, definition.Id, nodeIndex, totalNodes, overall, null));
                        });

                        var request = new NodeExecutionRequest(
                            definition.Id,
                            parameters,
                            input,
                            runtimeServices,
                            state,
                            relay,
                            message => AddLog(logs, logProgress, WorkflowLogLevel.Info, definition.Id, message));

                        result = await node.ExecuteAsync(request, nodeCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (effectiveToken.IsCancellationRequested)
                    {
                        // 用户取消或全局超时：交给外层统一处理
                        throw;
                    }
                    catch (OperationCanceledException) when (nodeCts.IsCancellationRequested && _options.NodeTimeout is not null)
                    {
                        string message = $"节点“{definition.Id}”（{definition.Type}）执行超时" +
                                         $"（上限 {_options.NodeTimeout.Value}）。";
                        AddLog(logs, logProgress, WorkflowLogLevel.Error, definition.Id, message);
                        throw new WorkflowNodeTimeoutException(
                            definition.Id, definition.Type, _options.NodeTimeout.Value);
                    }
                    catch (OperationCanceledException ex)
                    {
                        // 节点自行取消但并非用户请求：按节点失败处理，避免被误报为全局超时
                        throw new WorkflowNodeException(
                            definition.Id, definition.Type, "节点执行被取消（非用户请求）。", ex);
                    }
                    catch (NodeParameterException ex)
                    {
                        throw new WorkflowNodeException(definition.Id, definition.Type, ex.Message, ex);
                    }
                    catch (NodeExecutionException ex)
                    {
                        throw new WorkflowNodeException(definition.Id, definition.Type, ex.Message, ex);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        throw new WorkflowNodeException(definition.Id, definition.Type, ex.Message, ex);
                    }
                    finally
                    {
                        node.DisposeIfPossible();
                    }

                    if (result is null || result.Width <= 0 || result.Height <= 0)
                    {
                        throw new WorkflowNodeException(
                            definition.Id, definition.Type, "节点返回了空位图。");
                    }

                    if (input is not null && definition.Strength < 1.0 - 1e-9)
                    {
                        // 部分强度：按像素与上游输入混合；尺寸变化节点（如超分）无法混合，保留完整输出并记录
                        if (result.Width != input.Width || result.Height != input.Height)
                        {
                            AddLog(logs, logProgress, WorkflowLogLevel.Warning, definition.Id,
                                $"节点输出尺寸 {result.Width}×{result.Height} 与输入 " +
                                $"{input.Width}×{input.Height} 不同，忽略节点强度 {definition.Strength:F2}。");
                        }
                        else
                        {
                            result = BlendWithInput(result, input, (float)definition.Strength, effectiveToken);
                            AddLog(logs, logProgress, WorkflowLogLevel.Info, definition.Id,
                                $"按节点强度 {definition.Strength:F2} 与输入混合。");
                        }
                    }
                }

                outputs[definition.Id] = result;
                AddRef(refCounts, result);
                nodesCompleted++;

                // 所有消费者完成后释放上游位图；若当前输出与输入是同一对象，
                // 引用计数保证它仍然存活（直通节点安全）。
                if (parentId is not null && input is not null)
                {
                    layout.PendingConsumers[parentId]--;
                    if (layout.PendingConsumers[parentId] <= 0)
                    {
                        ReleaseRef(refCounts, input);
                    }
                }

                nodeWatch.Stop();
                SafeProgress(progress, new WorkflowProgress(
                    WorkflowProgressPhase.NodeCompleted,
                    definition.Id,
                    nodeIndex,
                    totalNodes,
                    Percent(nodesCompleted, totalNodes),
                    null));
                AddLog(logs, logProgress, WorkflowLogLevel.Info, definition.Id,
                    $"完成，耗时 {nodeWatch.ElapsedMilliseconds} ms。");
            }

            if (nodesCompleted != totalNodes)
            {
                throw new WorkflowExecutionException(
                    $"内部错误：仅执行了 {nodesCompleted}/{totalNodes} 个节点。");
            }

            var resultOutputs = new Dictionary<string, SKBitmap>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, SKBitmap> pair in outputs)
            {
                if (layout.OutDegree[pair.Key] == 0)
                {
                    resultOutputs[pair.Key] = pair.Value;
                }
            }

            if (resultOutputs.Count == 0)
            {
                throw new WorkflowExecutionException("工作流没有汇节点输出。");
            }

            // 正常情况下此时只剩汇节点引用；保险起见释放任何残留中间位图
            var sinkBitmaps = new HashSet<SKBitmap>(resultOutputs.Values, ReferenceEqualityComparer.Instance);
            foreach (SKBitmap bitmap in refCounts.Keys)
            {
                if (!sinkBitmaps.Contains(bitmap))
                {
                    bitmap.Dispose();
                }
            }

            refCounts.Clear();

            var savedFiles = state.TryGetValue(WorkflowStateKeys.SavedFiles, out object? saved) &&
                             saved is List<string> savedList
                ? savedList.ToArray()
                : Array.Empty<string>();

            stopwatch.Stop();
            AddLog(logs, logProgress, WorkflowLogLevel.Info, null,
                $"工作流完成，共 {totalNodes} 个节点，耗时 {stopwatch.ElapsedMilliseconds} ms。");
            SafeProgress(progress, new WorkflowProgress(
                WorkflowProgressPhase.Completed, null, totalNodes, totalNodes, 100, null));

            return new WorkflowExecutionResult(resultOutputs, savedFiles, logs.ToArray(), stopwatch.Elapsed);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            AddLog(logs, logProgress, WorkflowLogLevel.Warning, null, "工作流已取消。");
            SafeProgress(progress, new WorkflowProgress(
                WorkflowProgressPhase.Canceled, null, nodesCompleted, totalNodes,
                Percent(nodesCompleted, totalNodes), "已取消"));
            DisposeAll(refCounts);
            throw;
        }
        catch (OperationCanceledException) when (_options.TotalTimeout is not null)
        {
            string message = $"工作流总执行超时（上限 {_options.TotalTimeout.Value}）。";
            AddLog(logs, logProgress, WorkflowLogLevel.Error, null, message);
            SafeProgress(progress, new WorkflowProgress(
                WorkflowProgressPhase.Failed, null, nodesCompleted, totalNodes,
                Percent(nodesCompleted, totalNodes), message));
            DisposeAll(refCounts);
            throw new WorkflowTimeoutException(message);
        }
        catch (WorkflowExecutionException ex)
        {
            string? nodeId = ex is WorkflowNodeException nodeError ? nodeError.NodeId : null;
            AddLog(logs, logProgress, WorkflowLogLevel.Error, nodeId, ex.Message);
            SafeProgress(progress, new WorkflowProgress(
                WorkflowProgressPhase.Failed, nodeId, nodesCompleted, totalNodes,
                Percent(nodesCompleted, totalNodes), ex.Message));
            DisposeAll(refCounts);
            throw;
        }
        catch (Exception ex)
        {
            AddLog(logs, logProgress, WorkflowLogLevel.Error, null, $"工作流执行失败：{ex.Message}");
            SafeProgress(progress, new WorkflowProgress(
                WorkflowProgressPhase.Failed, null, nodesCompleted, totalNodes,
                Percent(nodesCompleted, totalNodes), ex.Message));
            DisposeAll(refCounts);
            throw;
        }
    }

    private static SKBitmap BlendWithInput(
        SKBitmap result,
        SKBitmap input,
        float strength,
        CancellationToken cancellationToken)
    {
        if (ReferenceEquals(result, input) || strength >= 1f)
        {
            return result;
        }

        if (result.Width != input.Width || result.Height != input.Height)
        {
            return result;
        }

        float blend = Math.Clamp(strength, 0f, 1f);
        if (result.ColorType != SKColorType.Rgba8888 || input.ColorType != SKColorType.Rgba8888)
        {
            return BlendViaBuffers(result, input, blend, cancellationToken);
        }

        int width = result.Width;
        int height = result.Height;
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        SKBitmap? blended = null;
        try
        {
            var target = new SKBitmap(info);
            blended = target;
            int inputRow = input.RowBytes;
            int resultRow = result.RowBytes;
            int outputRow = target.RowBytes;
            SKAlphaType inputAlphaType = input.AlphaType;
            SKAlphaType resultAlphaType = result.AlphaType;

            var options = new ParallelOptions { CancellationToken = cancellationToken };
            Parallel.For(0, height, options, y =>
            {
                // Span 是 ref struct，不能跨线程捕获；在每行内部重新获取即可（仅一次调用开销）
                ReadOnlySpan<byte> inputSpan = input.GetPixelSpan();
                ReadOnlySpan<byte> resultSpan = result.GetPixelSpan();
                Span<byte> outputSpan = target.GetPixelSpan();
                int inputOffset = y * inputRow;
                int resultOffset = y * resultRow;
                int outputOffset = y * outputRow;
                for (int x = 0; x < width; x++)
                {
                    int i = inputOffset + x * 4;
                    int r = resultOffset + x * 4;
                    int o = outputOffset + x * 4;

                    float inputAlpha = inputSpan[i + 3] / 255f;
                    float resultAlpha = resultSpan[r + 3] / 255f;
                    float outputAlpha = inputAlpha + (resultAlpha - inputAlpha) * blend;
                    outputSpan[o + 3] = ColorMath.ToByte(outputAlpha);

                    for (int channel = 0; channel < 3; channel++)
                    {
                        float inputValue = Unpremultiply(
                            inputSpan[i + channel], inputSpan[i + 3], inputAlphaType);
                        float resultValue = Unpremultiply(
                            resultSpan[r + channel], resultSpan[r + 3], resultAlphaType);
                        outputSpan[o + channel] = ColorMath.ToByte(
                            inputValue + (resultValue - inputValue) * blend);
                    }
                }
            });

            return target;
        }
        catch
        {
            blended?.Dispose();
            throw;
        }
        finally
        {
            result.Dispose();
        }
    }

    /// <summary>非 RGBA8888 位图的兜底混合：先转 RGBA 字节再混合（内存峰值更高）。</summary>
    private static SKBitmap BlendViaBuffers(
        SKBitmap result,
        SKBitmap input,
        float blend,
        CancellationToken cancellationToken)
    {
        int width = result.Width;
        int height = result.Height;
        byte[] resultBytes;
        byte[] inputBytes;
        try
        {
            resultBytes = SkiaImageCodec.ToRgbaBytes(result);
            inputBytes = SkiaImageCodec.ToRgbaBytes(input);
        }
        catch
        {
            result.Dispose();
            throw;
        }

        var output = new byte[resultBytes.Length];
        SKBitmap? blended = null;
        try
        {
            var options = new ParallelOptions { CancellationToken = cancellationToken };
            Parallel.For(0, height, options, y =>
            {
                int rowOffset = y * width * 4;
                for (int x = 0; x < width * 4; x++)
                {
                    int index = rowOffset + x;
                    float value = inputBytes[index] + (resultBytes[index] - inputBytes[index]) * blend;
                    output[index] = (byte)Math.Clamp(
                        (int)MathF.Round(value, MidpointRounding.AwayFromZero), 0, 255);
                }
            });

            SKBitmap target = SkiaImageCodec.FromRgbaBytes(output, width, height);
            blended = target;
            return target;
        }
        catch
        {
            blended?.Dispose();
            throw;
        }
        finally
        {
            result.Dispose();
        }
    }

    private static float Unpremultiply(byte channel, byte alpha, SKAlphaType alphaType)
    {
        if (alphaType != SKAlphaType.Premul || alpha == 255)
        {
            return channel / 255f;
        }

        return alpha == 0 ? 0f : Math.Min(1f, channel / (float)alpha);
    }

    private static GraphLayout BuildLayout(WorkflowGraph graph)
    {
        var nodes = graph.Nodes;
        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var byId = new Dictionary<string, WorkflowNodeDefinition>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < nodes.Count; i++)
        {
            indexById[nodes[i].Id] = i;
            byId[nodes[i].Id] = nodes[i];
        }

        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var outDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var children = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var parents = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (WorkflowNodeDefinition node in nodes)
        {
            inDegree[node.Id] = 0;
            outDegree[node.Id] = 0;
            children[node.Id] = [];
            parents[node.Id] = null;
        }

        foreach (WorkflowEdge edge in graph.Edges)
        {
            string from = byId[edge.From].Id;
            string to = byId[edge.To].Id;
            inDegree[to]++;
            outDegree[from]++;
            children[from].Add(to);
            parents[to] = from;
        }

        foreach (KeyValuePair<string, int> pair in inDegree)
        {
            if (pair.Value > 1)
            {
                throw new WorkflowFormatException(
                    $"节点“{pair.Key}”存在多条输入边，首版仅支持单输入节点。");
            }
        }

        // 声明顺序作为就绪节点的优先级，保证拓扑结果稳定、可测试
        var ready = new SortedSet<int>();
        for (int i = 0; i < nodes.Count; i++)
        {
            if (inDegree[nodes[i].Id] == 0)
            {
                ready.Add(i);
            }
        }

        var order = new List<WorkflowNodeDefinition>(nodes.Count);
        var remaining = new Dictionary<string, int>(inDegree, StringComparer.OrdinalIgnoreCase);

        while (ready.Count > 0)
        {
            int index = ready.Min;
            ready.Remove(index);
            WorkflowNodeDefinition node = nodes[index];
            order.Add(node);

            foreach (string childId in children[node.Id])
            {
                remaining[childId]--;
                if (remaining[childId] == 0)
                {
                    ready.Add(indexById[childId]);
                }
            }
        }

        if (order.Count != nodes.Count)
        {
            var remainingNodes = nodes
                .Where(n => remaining[n.Id] > 0)
                .Select(static n => n.Id)
                .Take(16);
            throw new WorkflowFormatException(
                $"工作流存在环，涉及节点：{string.Join('、', remainingNodes)}。");
        }

        return new GraphLayout(
            order,
            parents,
            outDegree,
            new Dictionary<string, int>(outDegree, StringComparer.OrdinalIgnoreCase));
    }

    private static void AddRef(Dictionary<SKBitmap, int> refCounts, SKBitmap bitmap)
    {
        refCounts.TryGetValue(bitmap, out int count);
        refCounts[bitmap] = count + 1;
    }

    private static void ReleaseRef(Dictionary<SKBitmap, int> refCounts, SKBitmap bitmap)
    {
        if (!refCounts.TryGetValue(bitmap, out int count))
        {
            return;
        }

        if (count <= 1)
        {
            refCounts.Remove(bitmap);
            bitmap.Dispose();
        }
        else
        {
            refCounts[bitmap] = count - 1;
        }
    }

    private static void DisposeAll(Dictionary<SKBitmap, int> refCounts)
    {
        foreach (SKBitmap bitmap in refCounts.Keys)
        {
            try
            {
                bitmap.Dispose();
            }
            catch
            {
                // 清理路径不得掩盖原始异常
            }
        }

        refCounts.Clear();
    }

    private static void AddLog(
        List<WorkflowLogEntry> logs,
        IProgress<WorkflowLogEntry>? sink,
        WorkflowLogLevel level,
        string? nodeId,
        string message)
    {
        if (logs.Count >= MaxLogEntries)
        {
            return;
        }

        var entry = new WorkflowLogEntry(DateTimeOffset.Now, level, nodeId, message);
        logs.Add(entry);
        try
        {
            sink?.Report(entry);
        }
        catch
        {
            // 日志回调异常不得中断执行
        }
    }

    private static void SafeProgress(IProgress<WorkflowProgress>? progress, WorkflowProgress value)
    {
        try
        {
            progress?.Report(value);
        }
        catch
        {
            // UI 进度回调异常不得中断执行
        }
    }

    private static double Percent(int completed, int total)
    {
        return total <= 0 ? 0 : Math.Clamp((double)completed / total * 100, 0, 100);
    }

    private static void ValidateOptions(WorkflowEngineOptions options)
    {
        if (options.NodeTimeout is { } nodeTimeout &&
            (nodeTimeout <= TimeSpan.Zero || nodeTimeout > TimeSpan.FromDays(7)))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "NodeTimeout 必须位于 0..7 天。");
        }

        if (options.TotalTimeout is { } totalTimeout &&
            (totalTimeout <= TimeSpan.Zero || totalTimeout > TimeSpan.FromDays(30)))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "TotalTimeout 必须位于 0..30 天。");
        }

        if (options.MaxNodes is < 1 or > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxNodes 必须位于 1..1000。");
        }
    }

    private sealed record GraphLayout(
        List<WorkflowNodeDefinition> Order,
        Dictionary<string, string?> Parents,
        Dictionary<string, int> OutDegree,
        Dictionary<string, int> PendingConsumers);

    private sealed class NodeProgressRelay : IProgress<double>
    {
        private readonly Action<double> _callback;

        public NodeProgressRelay(Action<double> callback)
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
                // 进度回调异常不得中断节点
            }
        }
    }
}
