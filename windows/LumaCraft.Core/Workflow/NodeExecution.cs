using System.Text.Json;
using LumaCraft.Core.Inference;
using SkiaSharp;

namespace LumaCraft.Core.Workflow;

/// <summary>节点参数缺失 / 类型错误 / 越界 / 未知参数时抛出。</summary>
public sealed class NodeParameterException : Exception
{
    public NodeParameterException(string message) : base(message) { }
}

/// <summary>节点执行失败时抛出；引擎会包装为 <see cref="WorkflowNodeException"/> 并带上节点 id。</summary>
public sealed class NodeExecutionException : Exception
{
    public NodeExecutionException(string message) : base(message) { }

    public NodeExecutionException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// 节点参数访问器：提供类型安全与范围校验，未知参数会被显式拒绝。
/// 参数名大小写不敏感（工作流 JSON 通常小写，但用户编辑时容易写成 PascalCase）。
/// </summary>
public sealed class NodeParameters
{
    private readonly string _nodeId;
    private readonly IReadOnlyDictionary<string, JsonElement> _values;

    internal NodeParameters(string nodeId, IReadOnlyDictionary<string, JsonElement> values)
    {
        _nodeId = nodeId;
        _values = values;
    }

    /// <summary>参数名集合（保留工作流中的写法）。</summary>
    public IEnumerable<string> Names => _values.Keys;

    /// <summary>原始参数字典（只读）；供 schema 校验与未知键检测使用。</summary>
    public IReadOnlyDictionary<string, JsonElement> RawValues => _values;

    /// <summary>是否包含指定参数。</summary>
    public bool Contains(string name) => _values.ContainsKey(name);

    /// <summary>读取必填字符串；缺失或为空抛 <see cref="NodeParameterException"/>。</summary>
    public string GetRequiredString(string name, int maxLength = 4096)
    {
        if (!TryGetValue(name, out JsonElement element))
        {
            throw new NodeParameterException($"节点“{_nodeId}”缺少参数“{name}”。");
        }

        string value = ReadString(name, element, maxLength);
        if (value.Length == 0)
        {
            throw new NodeParameterException($"节点“{_nodeId}”的参数“{name}”不能为空。");
        }

        return value;
    }

    /// <summary>读取可选字符串；缺失返回 <paramref name="defaultValue"/>。</summary>
    public string GetString(string name, string defaultValue = "", int maxLength = 4096)
    {
        return TryGetValue(name, out JsonElement element)
            ? ReadString(name, element, maxLength)
            : defaultValue;
    }

    /// <summary>读取可选字符串；缺失返回 null。</summary>
    public string? GetOptionalString(string name, int maxLength = 4096)
    {
        return TryGetValue(name, out JsonElement element) ? ReadString(name, element, maxLength) : null;
    }

    /// <summary>读取整数；缺失返回默认值，越界抛异常。</summary>
    public int GetInt(string name, int defaultValue, int min, int max)
    {
        if (!TryGetValue(name, out JsonElement element))
        {
            return defaultValue;
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int value))
        {
            throw new NodeParameterException($"节点“{_nodeId}”的参数“{name}”必须是整数。");
        }

        if (value < min || value > max)
        {
            throw new NodeParameterException(
                $"节点“{_nodeId}”的参数“{name}”超出范围 {min}..{max}：{value}");
        }

        return value;
    }

    /// <summary>读取可选整数；缺失返回 null，越界抛异常。</summary>
    public int? GetOptionalInt(string name, int min, int max)
    {
        if (!TryGetValue(name, out JsonElement element))
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int value))
        {
            throw new NodeParameterException($"节点“{_nodeId}”的参数“{name}”必须是整数。");
        }

        if (value < min || value > max)
        {
            throw new NodeParameterException(
                $"节点“{_nodeId}”的参数“{name}”超出范围 {min}..{max}：{value}");
        }

        return value;
    }

    /// <summary>读取浮点数；缺失返回默认值，越界抛异常。</summary>
    public double GetDouble(string name, double defaultValue, double min, double max)
    {
        if (!TryGetValue(name, out JsonElement element))
        {
            return defaultValue;
        }

        if (element.ValueKind != JsonValueKind.Number ||
            !element.TryGetDouble(out double value) ||
            !double.IsFinite(value))
        {
            throw new NodeParameterException($"节点“{_nodeId}”的参数“{name}”必须是有限数字。");
        }

        if (value < min || value > max)
        {
            throw new NodeParameterException(
                $"节点“{_nodeId}”的参数“{name}”超出范围 {min}..{max}：{value}");
        }

        return value;
    }

    /// <summary>读取布尔值；缺失返回默认值。</summary>
    public bool GetBool(string name, bool defaultValue)
    {
        if (!TryGetValue(name, out JsonElement element))
        {
            return defaultValue;
        }

        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new NodeParameterException($"节点“{_nodeId}”的参数“{name}”必须是布尔值。")
        };
    }

    /// <summary>
    /// 拒绝未声明的参数，避免拼写错误被静默忽略（例如 strengthh 不生效）。
    /// 每个节点只声明自己支持的参数集合。
    /// </summary>
    public void EnsureNoUnknown(params string[] allowed)
    {
        var allowedSet = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
        foreach (string name in _values.Keys)
        {
            if (!allowedSet.Contains(name))
            {
                string expected = allowedSet.Count == 0
                    ? "该节点不接受参数"
                    : $"可用参数：{string.Join('、', allowedSet)}";
                throw new NodeParameterException(
                    $"节点“{_nodeId}”不支持参数“{name}”（{expected}）。");
            }
        }
    }

    private bool TryGetValue(string name, out JsonElement element)
    {
        if (_values.TryGetValue(name, out element))
        {
            return true;
        }

        // 大小写不敏感兜底（参数集合通常很小，线性扫描成本可忽略）
        foreach (KeyValuePair<string, JsonElement> pair in _values)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                element = pair.Value;
                return true;
            }
        }

        element = default;
        return false;
    }

    private string ReadString(string name, JsonElement element, int maxLength)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            throw new NodeParameterException($"节点“{_nodeId}”的参数“{name}”必须是字符串。");
        }

        string value = element.GetString()?.Trim() ?? string.Empty;
        if (value.Length > maxLength)
        {
            throw new NodeParameterException(
                $"节点“{_nodeId}”的参数“{name}”过长（{value.Length}，上限 {maxLength}）。");
        }

        return value;
    }
}

/// <summary>工作流运行时服务：输出目录、模型解析、LUT 搜索路径与推理默认参数。</summary>
public sealed class WorkflowServices
{
    /// <summary>保存节点的默认输出目录；为空时使用源图所在目录。</summary>
    public string? OutputDirectory { get; init; }

    /// <summary>模型 id → 已安装 ONNX 文件路径；返回 null 表示未安装。</summary>
    public Func<string, string?>? ModelPathResolver { get; init; }

    /// <summary>按文件名搜索 .cube 预设的目录列表（按顺序尝试）。</summary>
    public IReadOnlyList<string> LutDirectories { get; init; } = [];

    /// <summary>推理默认参数（节点可在其基础上覆盖分块与倍率）。</summary>
    public OnnxRunnerOptions? InferenceOptions { get; init; }

    /// <summary>
    /// 实验性外部工具 video2dlssnr.exe 路径；为空表示未配置。
    /// dlssNr 节点在缺失时回退原图并记录安装指引，不随仓库分发该二进制。
    /// </summary>
    public string? DlssNrExecutablePath { get; init; }

    /// <summary>OCR 服务；为空时 ocrDocument 节点会给出明确错误（例如非 Windows 宿主）。</summary>
    public LumaCraft.Core.Ocr.IOcrService? Ocr { get; init; }
}

/// <summary>工作流共享状态键。节点之间通过该字典传递源路径与保存结果。</summary>
public static class WorkflowStateKeys
{
    /// <summary>load 节点写入的源图片绝对路径（string）。</summary>
    public const string SourcePath = "workflow.sourcePath";

    /// <summary>save 节点追加的已保存文件列表（List&lt;string&gt;）。</summary>
    public const string SavedFiles = "workflow.savedFiles";

    /// <summary>compress 节点建议的最终输出格式（string：png/jpeg/webp）。</summary>
    public const string PreferredImageFormat = "workflow.preferredImageFormat";

    /// <summary>compress 节点建议的最终编码质量（int，1..100）。</summary>
    public const string PreferredImageQuality = "workflow.preferredImageQuality";

    /// <summary>compress 节点要求最终输出无损（bool）；save 默认路径强制 PNG。</summary>
    public const string ForceLosslessOutput = "workflow.forceLosslessOutput";
}

/// <summary>一次节点执行的上下文。输入位图由引擎持有，节点不得释放。</summary>
public sealed class NodeExecutionRequest
{
    internal NodeExecutionRequest(
        string nodeId,
        NodeParameters parameters,
        SKBitmap? input,
        WorkflowServices services,
        IDictionary<string, object?> state,
        IProgress<double>? progress,
        Action<string>? log)
    {
        NodeId = nodeId;
        Parameters = parameters;
        Input = input;
        Services = services;
        State = state;
        Progress = progress;
        Log = log;
    }

    /// <summary>节点 id（来自工作流定义）。</summary>
    public string NodeId { get; }

    /// <summary>参数访问器。</summary>
    public NodeParameters Parameters { get; }

    /// <summary>上游节点输出；源节点为 null。</summary>
    public SKBitmap? Input { get; }

    /// <summary>运行时服务。</summary>
    public WorkflowServices Services { get; }

    /// <summary>同一工作流内共享的状态字典（顺序执行，无需加锁）。</summary>
    public IDictionary<string, object?> State { get; }

    /// <summary>节点内部进度（0..1）。</summary>
    public IProgress<double>? Progress { get; }

    /// <summary>写日志回调（引擎会附带节点 id 与时间戳）。</summary>
    public Action<string>? Log { get; }

    /// <summary>安全地报告进度；回调异常不会中断节点。</summary>
    public void ReportProgress(double value)
    {
        try
        {
            Progress?.Report(Math.Clamp(value, 0, 1));
        }
        catch
        {
            // UI 进度回调异常不得影响处理
        }
    }

    /// <summary>写一条信息日志。</summary>
    public void LogInfo(string message) => Log?.Invoke(message);
}

/// <summary>
/// 工作流节点。ExecuteAsync 返回新的位图（或原样返回输入用于直通节点）。
/// 节点不得释放 <see cref="NodeExecutionRequest.Input"/>，也不得返回 null。
/// </summary>
public interface IWorkflowNode
{
    /// <summary>节点类型名（与注册表键一致）。</summary>
    string Type { get; }

    /// <summary>执行节点。取消时抛出 <see cref="OperationCanceledException"/>。</summary>
    Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken);
}

/// <summary>工作流日志级别。</summary>
public enum WorkflowLogLevel
{
    Debug,
    Info,
    Warning,
    Error
}

/// <summary>一条工作流日志。</summary>
public sealed record WorkflowLogEntry(
    DateTimeOffset Timestamp,
    WorkflowLogLevel Level,
    string? NodeId,
    string Message);

/// <summary>工作流整体进度阶段。</summary>
public enum WorkflowProgressPhase
{
    Started,
    NodeStarted,
    NodeProgress,
    NodeCompleted,
    Completed,
    Canceled,
    Failed
}

/// <summary>工作流进度（Percent 为 0..100）。</summary>
public sealed record WorkflowProgress(
    WorkflowProgressPhase Phase,
    string? NodeId,
    int NodeIndex,
    int TotalNodes,
    double Percent,
    string? Message);

/// <summary>
/// 执行结果。输出位图所有权归调用方：使用完毕后必须 Dispose，
/// 否则会泄漏 Skia 位图内存。
/// </summary>
public sealed class WorkflowExecutionResult : IDisposable
{
    private readonly IReadOnlyDictionary<string, SKBitmap> _outputs;
    private bool _disposed;

    internal WorkflowExecutionResult(
        IReadOnlyDictionary<string, SKBitmap> outputs,
        IReadOnlyList<string> savedFiles,
        IReadOnlyList<WorkflowLogEntry> logs,
        TimeSpan duration)
    {
        _outputs = outputs;
        SavedFiles = savedFiles;
        Logs = logs;
        Duration = duration;
    }

    /// <summary>汇节点 id → 输出位图。</summary>
    public IReadOnlyDictionary<string, SKBitmap> Outputs => _outputs;

    /// <summary>save 节点实际写出的文件路径（按写入顺序）。</summary>
    public IReadOnlyList<string> SavedFiles { get; }

    /// <summary>本次执行日志。</summary>
    public IReadOnlyList<WorkflowLogEntry> Logs { get; }

    /// <summary>执行耗时。</summary>
    public TimeSpan Duration { get; }

    /// <summary>第一个汇节点输出（常见单链工作流可直接使用）。</summary>
    public SKBitmap? FirstOutput => _outputs.Count == 0 ? null : _outputs.Values.First();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var disposed = new HashSet<SKBitmap>(ReferenceEqualityComparer.Instance);
        foreach (SKBitmap bitmap in _outputs.Values)
        {
            if (disposed.Add(bitmap))
            {
                bitmap.Dispose();
            }
        }
    }
}
