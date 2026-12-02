using System.Text.Json;

namespace LumaCraft.Core.Workflow;

/// <summary>
/// 工作流中的一个节点实例：类型、参数、显示名、强度与启用状态。
///
/// 为什么参数保留未知键：旧版本客户端打开新版本保存的工作流时，未知参数必须原样保留，
/// 再次保存不能丢字段；执行时节点可按 schema 决定拒绝或忽略未知键。
/// </summary>
public class NodeInstance
{
    public const double DefaultStrength = 1.0;
    public const int MaxNameLength = 120;

    protected NodeInstance(
        string id,
        string type,
        IReadOnlyDictionary<string, JsonElement> parameters,
        string name = "",
        double strength = DefaultStrength,
        bool enabled = true)
    {
        Id = id ?? string.Empty;
        Type = type ?? string.Empty;
        Parameters = parameters ?? new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        Name = (name ?? string.Empty).Trim();
        if (Name.Length > MaxNameLength)
        {
            throw new ArgumentOutOfRangeException(nameof(name), $"节点名称过长（上限 {MaxNameLength}）。");
        }

        if (!double.IsFinite(strength) || strength < 0 || strength > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(strength), "节点强度必须位于 0..1。");
        }

        Strength = strength;
        Enabled = enabled;
    }

    /// <summary>节点唯一 id。</summary>
    public string Id { get; }

    /// <summary>节点类型（对应 <see cref="NodeRegistry"/> 注册键）。</summary>
    public string Type { get; }

    /// <summary>显示名；为空时 UI 使用类型显示名。</summary>
    public string Name { get; }

    /// <summary>节点参数（保留未知键，便于版本兼容）。</summary>
    public IReadOnlyDictionary<string, JsonElement> Parameters { get; }

    /// <summary>Parameters 的简写别名（与工作流 JSON 的 params 字段对应）。</summary>
    public IReadOnlyDictionary<string, JsonElement> Params => Parameters;

    /// <summary>节点输出与输入混合强度：0 = 完全透传，1 = 完全采用节点输出。</summary>
    public double Strength { get; }

    /// <summary>false 时引擎直接透传输入，不创建/执行节点。</summary>
    public bool Enabled { get; }

    /// <summary>是否包含指定参数（大小写不敏感）。</summary>
    public bool HasParameter(string name)
    {
        if (Parameters.ContainsKey(name))
        {
            return true;
        }

        foreach (string key in Parameters.Keys)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>复制为可变构建器（供 UI 编辑）；参数字典做浅拷贝，JsonElement 本身不可变。</summary>
    public NodeInstanceBuilder ToBuilder()
    {
        return new NodeInstanceBuilder(Id, Type)
        {
            Name = Name,
            Strength = Strength,
            Enabled = Enabled,
            Parameters = new Dictionary<string, JsonElement>(Parameters, StringComparer.OrdinalIgnoreCase)
        };
    }
}

/// <summary>节点实例构建器；UI 编辑参数/强度/开关时使用，最后交由工作流文档生成 JSON。</summary>
public sealed class NodeInstanceBuilder
{
    public NodeInstanceBuilder(string id, string type)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Type = type ?? throw new ArgumentNullException(nameof(type));
    }

    public string Id { get; }

    public string Type { get; }

    public string Name { get; set; } = string.Empty;

    public double Strength { get; set; } = NodeInstance.DefaultStrength;

    public bool Enabled { get; set; } = true;

    public Dictionary<string, JsonElement> Parameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>生成不可变节点实例（参数保留未知键）。</summary>
    public NodeInstance Build()
    {
        return new BuiltNodeInstance(
            Id,
            Type,
            new Dictionary<string, JsonElement>(Parameters, StringComparer.OrdinalIgnoreCase),
            Name,
            Strength,
            Enabled);
    }

    private sealed class BuiltNodeInstance : NodeInstance
    {
        internal BuiltNodeInstance(
            string id,
            string type,
            IReadOnlyDictionary<string, JsonElement> parameters,
            string name,
            double strength,
            bool enabled)
            : base(id, type, parameters, name, strength, enabled)
        {
        }
    }
}
