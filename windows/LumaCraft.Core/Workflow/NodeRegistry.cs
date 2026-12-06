using System.Collections.Concurrent;
using LumaCraft.Core.Workflow.Nodes;

namespace LumaCraft.Core.Workflow;

/// <summary>工作流引用了未注册节点类型时抛出。</summary>
public sealed class NodeTypeNotRegisteredException : Exception
{
    public NodeTypeNotRegisteredException(string message) : base(message) { }
}

/// <summary>
/// 节点类型注册表：类型名 → 工厂。每次执行创建新实例，避免节点跨执行残留状态。
/// 扩展方式：<c>registry.Register("denoise", () =&gt; new DenoiseNode())</c>。
/// 注册表线程安全（启动期写入、执行期并发读取）。
/// </summary>
public sealed class NodeRegistry
{
    public const int MaxTypeLength = 64;

    private readonly ConcurrentDictionary<string, Func<IWorkflowNode>> _factories =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>已注册类型（顺序不保证）。</summary>
    public IReadOnlyCollection<string> RegisteredTypes => _factories.Keys.ToArray();

    /// <summary>注册节点类型；重复注册抛 <see cref="InvalidOperationException"/>。</summary>
    public NodeRegistry Register(string type, Func<IWorkflowNode> factory)
    {
        ValidateTypeName(type);
        ArgumentNullException.ThrowIfNull(factory);

        if (!_factories.TryAdd(type, factory))
        {
            throw new InvalidOperationException($"节点类型“{type}”已注册，不能重复注册。");
        }

        return this;
    }

    /// <summary>类型是否已注册（大小写不敏感）。</summary>
    public bool IsRegistered(string? type)
    {
        return !string.IsNullOrWhiteSpace(type) && _factories.ContainsKey(type);
    }

    /// <summary>创建节点实例；未注册抛 <see cref="NodeTypeNotRegisteredException"/>。</summary>
    public IWorkflowNode Create(string type)
    {
        if (string.IsNullOrWhiteSpace(type) || !_factories.TryGetValue(type, out Func<IWorkflowNode>? factory))
        {
            string available = _factories.IsEmpty ? "（空）" : string.Join('、', _factories.Keys.OrderBy(static k => k));
            throw new NodeTypeNotRegisteredException($"节点类型“{type}”未注册。已注册类型：{available}");
        }

        IWorkflowNode node;
        try
        {
            node = factory();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            throw new NodeTypeNotRegisteredException($"创建节点类型“{type}”失败：{ex.Message}");
        }

        if (node is null)
        {
            throw new NodeExecutionException($"节点类型“{type}”的工厂返回 null。");
        }

        if (!string.Equals(node.Type, type, StringComparison.OrdinalIgnoreCase))
        {
            node.DisposeIfPossible();
            throw new NodeExecutionException(
                $"节点工厂返回的类型“{node.Type}”与注册类型“{type}”不一致。");
        }

        return node;
    }

    /// <summary>尝试创建节点实例（不抛异常）。</summary>
    public bool TryCreate(string type, out IWorkflowNode? node)
    {
        try
        {
            node = Create(type);
            return true;
        }
        catch (Exception ex) when (ex is NodeTypeNotRegisteredException or NodeExecutionException)
        {
            node = null;
            return false;
        }
    }

    /// <summary>
    /// 创建包含内置节点的默认注册表：
    /// load / resize / upscale / lut / sharpen / save +
    /// autoGrade / beautify / denoise / deblur / faceRestore / segmentSubject / localAdjust / colorWheels / colorAdjust / curves / qualifier +
    /// dlssNr（实验性外部工具，不内置二进制）。
    /// </summary>
    public static NodeRegistry CreateDefault()
    {
        var registry = new NodeRegistry();
        registry.Register("load", static () => new LoadNode());
        registry.Register("resize", static () => new ResizeNode());
        registry.Register("crop", static () => new CropNode());
        registry.Register("modelAi", static () => new ModelAiNode());
        registry.Register("upscale", static () => new UpscaleNode());
        registry.Register("lut", static () => new LutNode());
        registry.Register("compress", static () => new CompressNode());
        registry.Register("sharpen", static () => new SharpenNode());
        registry.Register("save", static () => new SaveNode());

        registry.Register("autoGrade", static () => new AutoGradeNode());
        registry.Register("beautify", static () => new BeautifyNode());
        registry.Register("denoise", static () => new DenoiseNode());
        registry.Register("deblur", static () => new DeblurNode());
        registry.Register("faceRestore", static () => new FaceRestoreNode());
        registry.Register("ocrDocument", static () => new OcrDocumentNode());
        registry.Register("watermarkRemoval", static () => new WatermarkRemovalNode());
        registry.Register("glareRemoval", static () => new GlareRemovalNode());
        registry.Register("segmentSubject", static () => new SegmentSubjectNode());
        registry.Register("localAdjust", static () => new LocalAdjustNode());
        registry.Register("colorWheels", static () => new ColorWheelsNode());
        registry.Register("colorAdjust", static () => new ColorAdjustNode());
        registry.Register("curves", static () => new CurvesNode());
        registry.Register("hslCurves", static () => new HslCurvesNode());
        registry.Register("qualifier", static () => new QualifierNode());
        registry.Register("dlssNr", static () => new DlssNrNode());
        registry.Register("frameInterp", static () => new FrameInterpNode());

        // 参数 schema 供 UI 自动生成控件；重复创建默认注册表时幂等覆盖
        NodeSchemaRegistry.RegisterOrReplace("autoGrade", AutoGradeNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("crop", CropNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("modelAi", ModelAiNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("beautify", BeautifyNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("denoise", DenoiseNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("deblur", DeblurNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("faceRestore", FaceRestoreNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("ocrDocument", OcrDocumentNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("watermarkRemoval", WatermarkRemovalNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("glareRemoval", GlareRemovalNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("compress", CompressNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("segmentSubject", SegmentSubjectNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("localAdjust", LocalAdjustNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("colorWheels", ColorWheelsNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("colorAdjust", ColorAdjustNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("curves", CurvesNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("hslCurves", HslCurvesNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("qualifier", QualifierNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("dlssNr", DlssNrNode.Schema);
        NodeSchemaRegistry.RegisterOrReplace("frameInterp", FrameInterpNode.Schema);
        return registry;
    }

    private static void ValidateTypeName(string type)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            throw new ArgumentException("节点类型不能为空。", nameof(type));
        }

        if (type.Length > MaxTypeLength)
        {
            throw new ArgumentException($"节点类型过长（{type.Length}，上限 {MaxTypeLength}）：{type}", nameof(type));
        }

        if (type != type.Trim())
        {
            throw new ArgumentException($"节点类型首尾不能有空白：{type}", nameof(type));
        }

        foreach (char c in type)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.'))
            {
                throw new ArgumentException($"节点类型含非法字符“{c}”：{type}", nameof(type));
            }
        }
    }
}

/// <summary>节点实例辅助扩展。</summary>
internal static class WorkflowNodeExtensions
{
    /// <summary>节点若实现 IDisposable 则释放；释放异常不应掩盖原始错误。</summary>
    public static void DisposeIfPossible(this IWorkflowNode node)
    {
        if (node is IDisposable disposable)
        {
            try
            {
                disposable.Dispose();
            }
            catch
            {
                // 节点释放失败不影响主流程
            }
        }
    }
}
