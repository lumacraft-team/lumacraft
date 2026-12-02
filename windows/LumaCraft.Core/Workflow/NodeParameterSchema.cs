using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LumaCraft.Core.Workflow;

/// <summary>节点参数类型（与 UI 控件自动生成规则一一对应）。</summary>
public enum NodeParameterType
{
    Float,
    Int,
    Bool,
    Enum,
    String,
    File,
    Lut,
    Color
}

/// <summary>
/// 单个节点参数的 schema：类型、范围/步进/默认值/单位/分组/高级标记/校验。
/// UI 可按该描述自动生成滑杆/数值/下拉/开关/文件选择控件。
/// </summary>
public sealed class NodeParameterDefinition
{
    private static readonly Regex ColorPattern = new(
        "^#(?:[0-9A-Fa-f]{3}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private NodeParameterDefinition(string key, string displayName, NodeParameterType type)
    {
        Key = key;
        DisplayName = displayName;
        Type = type;
    }

    public string Key { get; }

    public string DisplayName { get; }

    public NodeParameterType Type { get; }

    public double Min { get; private init; }

    public double Max { get; private init; }

    public double Step { get; private init; }

    public string Unit { get; private init; } = string.Empty;

    public string Group { get; private init; } = "基础";

    public bool Advanced { get; private init; }

    public bool Required { get; private init; }

    public int MaxLength { get; private init; } = 4096;

    public IReadOnlyList<string> Options { get; private init; } = [];

    public string Description { get; private init; } = string.Empty;

    public JsonElement DefaultValue { get; private init; }

    public static NodeParameterDefinition Float(
        string key,
        string displayName,
        double min,
        double max,
        double defaultValue,
        double step = 0,
        string unit = "",
        string group = "基础",
        bool advanced = false,
        string description = "",
        bool required = false)
    {
        ValidateRange(min, max, defaultValue, step);
        return new NodeParameterDefinition(key, displayName, NodeParameterType.Float)
        {
            Min = min,
            Max = max,
            Step = step,
            Unit = unit,
            Group = group,
            Advanced = advanced,
            Description = description,
            Required = required,
            DefaultValue = JsonSerializer.SerializeToElement(defaultValue)
        };
    }

    public static NodeParameterDefinition Int(
        string key,
        string displayName,
        int min,
        int max,
        int defaultValue,
        int step = 0,
        string unit = "",
        string group = "基础",
        bool advanced = false,
        string description = "",
        bool required = false)
    {
        if (min > max || defaultValue < min || defaultValue > max || step < 0)
        {
            throw new ArgumentException($"整数参数“{key}”范围/默认值/步进非法。");
        }

        return new NodeParameterDefinition(key, displayName, NodeParameterType.Int)
        {
            Min = min,
            Max = max,
            Step = step,
            Unit = unit,
            Group = group,
            Advanced = advanced,
            Description = description,
            Required = required,
            DefaultValue = JsonSerializer.SerializeToElement(defaultValue)
        };
    }

    public static NodeParameterDefinition Bool(
        string key,
        string displayName,
        bool defaultValue,
        string group = "基础",
        bool advanced = false,
        string description = "")
    {
        return new NodeParameterDefinition(key, displayName, NodeParameterType.Bool)
        {
            Group = group,
            Advanced = advanced,
            Description = description,
            DefaultValue = JsonSerializer.SerializeToElement(defaultValue)
        };
    }

    public static NodeParameterDefinition Enum(
        string key,
        string displayName,
        IReadOnlyList<string> options,
        string defaultValue,
        string group = "基础",
        bool advanced = false,
        string description = "")
    {
        if (options is null || options.Count == 0)
        {
            throw new ArgumentException($"枚举参数“{key}”至少需要一个选项。");
        }

        string? matched = options.FirstOrDefault(option =>
            string.Equals(option, defaultValue, StringComparison.OrdinalIgnoreCase));
        if (matched is null)
        {
            throw new ArgumentException($"枚举参数“{key}”的默认值“{defaultValue}”不在选项内。");
        }

        return new NodeParameterDefinition(key, displayName, NodeParameterType.Enum)
        {
            Options = options,
            Group = group,
            Advanced = advanced,
            Description = description,
            DefaultValue = JsonSerializer.SerializeToElement(matched)
        };
    }

    public static NodeParameterDefinition String(
        string key,
        string displayName,
        string defaultValue = "",
        int maxLength = 4096,
        string group = "基础",
        bool advanced = false,
        string description = "",
        bool required = false)
    {
        if (maxLength <= 0)
        {
            throw new ArgumentException($"字符串参数“{key}”的 maxLength 必须为正数。");
        }

        if (defaultValue.Length > maxLength)
        {
            throw new ArgumentException($"字符串参数“{key}”的默认值超过长度上限。");
        }

        return new NodeParameterDefinition(key, displayName, NodeParameterType.String)
        {
            MaxLength = maxLength,
            Group = group,
            Advanced = advanced,
            Description = description,
            Required = required,
            DefaultValue = JsonSerializer.SerializeToElement(defaultValue)
        };
    }

    public static NodeParameterDefinition File(
        string key,
        string displayName,
        string defaultValue = "",
        string group = "基础",
        bool advanced = false,
        string description = "",
        bool required = false)
    {
        return new NodeParameterDefinition(key, displayName, NodeParameterType.File)
        {
            Group = group,
            Advanced = advanced,
            Description = description,
            Required = required,
            DefaultValue = JsonSerializer.SerializeToElement(defaultValue)
        };
    }

    public static NodeParameterDefinition Lut(
        string key,
        string displayName,
        string defaultValue = "",
        string group = "基础",
        bool advanced = false,
        string description = "",
        bool required = false)
    {
        return new NodeParameterDefinition(key, displayName, NodeParameterType.Lut)
        {
            Group = group,
            Advanced = advanced,
            Description = description,
            Required = required,
            DefaultValue = JsonSerializer.SerializeToElement(defaultValue)
        };
    }

    public static NodeParameterDefinition Color(
        string key,
        string displayName,
        string defaultValue = "#FFFFFF",
        string group = "基础",
        bool advanced = false,
        string description = "")
    {
        if (!ColorPattern.IsMatch(defaultValue))
        {
            throw new ArgumentException($"颜色参数“{key}”的默认值必须是 #RGB/#RRGGBB/#AARRGGBB。");
        }

        return new NodeParameterDefinition(key, displayName, NodeParameterType.Color)
        {
            Group = group,
            Advanced = advanced,
            Description = description,
            DefaultValue = JsonSerializer.SerializeToElement(defaultValue)
        };
    }

    /// <summary>读取默认值（类型化对象）。</summary>
    public object? GetDefaultValue()
    {
        return Type switch
        {
            NodeParameterType.Float => DefaultValue.GetDouble(),
            NodeParameterType.Int => DefaultValue.GetInt32(),
            NodeParameterType.Bool => DefaultValue.GetBoolean(),
            NodeParameterType.Enum or NodeParameterType.String or NodeParameterType.File
                or NodeParameterType.Lut or NodeParameterType.Color => DefaultValue.GetString(),
            _ => null
        };
    }

    /// <summary>校验单个值；失败抛 <see cref="NodeParameterException"/>。</summary>
    public void Validate(JsonElement value)
    {
        switch (Type)
        {
            case NodeParameterType.Float:
                ValidateFloat(value);
                break;
            case NodeParameterType.Int:
                ValidateInt(value);
                break;
            case NodeParameterType.Bool:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new NodeParameterException($"参数“{Key}”必须是布尔值。");
                }

                break;
            case NodeParameterType.Enum:
                ValidateEnum(value);
                break;
            case NodeParameterType.String:
            case NodeParameterType.File:
            case NodeParameterType.Lut:
                ValidateString(value);
                break;
            case NodeParameterType.Color:
                ValidateColor(value);
                break;
            default:
                throw new NodeParameterException($"参数“{Key}”类型未知。");
        }
    }

    private void ValidateFloat(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number ||
            !value.TryGetDouble(out double number) ||
            !double.IsFinite(number))
        {
            throw new NodeParameterException($"参数“{Key}”必须是有限数字。");
        }

        if (number < Min || number > Max)
        {
            throw new NodeParameterException($"参数“{Key}”超出范围 {Min}..{Max}：{number}");
        }

        if (Step > 0 && !IsOnStep(number - Min, Step))
        {
            throw new NodeParameterException($"参数“{Key}”必须按步进 {Step} 取值：{number}");
        }
    }

    private void ValidateInt(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int number))
        {
            throw new NodeParameterException($"参数“{Key}”必须是整数。");
        }

        if (number < Min || number > Max)
        {
            throw new NodeParameterException($"参数“{Key}”超出范围 {Min}..{Max}：{number}");
        }

        if (Step > 0 && (long)(number - Min) % (long)Step != 0)
        {
            throw new NodeParameterException($"参数“{Key}”必须按步进 {Step} 取值：{number}");
        }
    }

    private void ValidateEnum(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            throw new NodeParameterException($"参数“{Key}”必须是字符串枚举值。");
        }

        string text = value.GetString() ?? string.Empty;
        if (!Options.Any(option => string.Equals(option, text, StringComparison.OrdinalIgnoreCase)))
        {
            throw new NodeParameterException(
                $"参数“{Key}”取值“{text}”不在枚举内，可选：{string.Join('、', Options)}。");
        }
    }

    private void ValidateString(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            throw new NodeParameterException($"参数“{Key}”必须是字符串。");
        }

        string text = value.GetString() ?? string.Empty;
        if (text.Length > MaxLength)
        {
            throw new NodeParameterException($"参数“{Key}”过长（{text.Length}，上限 {MaxLength}）。");
        }

        if (Type is NodeParameterType.File or NodeParameterType.Lut)
        {
            if (text.Trim().Length == 0)
            {
                throw new NodeParameterException($"参数“{Key}”不能为空。");
            }

            if (text.Contains('\0'))
            {
                throw new NodeParameterException($"参数“{Key}”包含非法 NUL 字符。");
            }
        }
    }

    private void ValidateColor(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String ||
            value.GetString() is not string text ||
            !ColorPattern.IsMatch(text))
        {
            throw new NodeParameterException(
                $"参数“{Key}”必须是 #RGB/#RRGGBB/#AARRGGBB 颜色：{value.GetRawText()}");
        }
    }

    private static bool IsOnStep(double offset, double step)
    {
        double quotient = offset / step;
        return Math.Abs(quotient - Math.Round(quotient, MidpointRounding.AwayFromZero)) < 1e-4;
    }

    private static void ValidateRange(double min, double max, double defaultValue, double step)
    {
        if (!double.IsFinite(min) || !double.IsFinite(max) || min > max)
        {
            throw new ArgumentException("浮点参数范围非法。");
        }

        if (!double.IsFinite(defaultValue) || defaultValue < min || defaultValue > max)
        {
            throw new ArgumentException("浮点参数默认值超出范围。");
        }

        if (!double.IsFinite(step) || step < 0)
        {
            throw new ArgumentException("浮点参数步进非法。");
        }
    }
}

/// <summary>参数校验结果：Values 含默认值补齐后的可执行参数，UnknownKeys 为保留的未知键。</summary>
public sealed record NodeParameterValidationResult(
    IReadOnlyDictionary<string, JsonElement> Values,
    IReadOnlyList<string> UnknownKeys);

/// <summary>
/// 节点参数 schema 集合。校验规则：
/// - 已声明参数按类型/范围/步进/枚举/路径/颜色校验；
/// - 缺失参数使用默认值（Required=true 时缺失报错）；
/// - 未知参数默认拒绝（防止拼写错误被静默忽略），也可选择保留以兼容新版本。
/// </summary>
public sealed class NodeParameterSchema
{
    private readonly IReadOnlyDictionary<string, NodeParameterDefinition> _byKey;

    public NodeParameterSchema(IEnumerable<NodeParameterDefinition> parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var list = new List<NodeParameterDefinition>();
        var byKey = new Dictionary<string, NodeParameterDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (NodeParameterDefinition parameter in parameters)
        {
            ArgumentNullException.ThrowIfNull(parameter);
            if (!byKey.TryAdd(parameter.Key, parameter))
            {
                throw new ArgumentException($"参数 key 重复（大小写不敏感）：{parameter.Key}");
            }

            list.Add(parameter);
        }

        Parameters = list;
        _byKey = byKey;
    }

    public static NodeParameterSchema Empty { get; } = new([]);

    public IReadOnlyList<NodeParameterDefinition> Parameters { get; }

    public NodeParameterDefinition? Find(string key)
    {
        return !string.IsNullOrWhiteSpace(key) && _byKey.TryGetValue(key.Trim(), out NodeParameterDefinition? parameter)
            ? parameter
            : null;
    }

    public NodeParameterValidationResult Validate(
        IReadOnlyDictionary<string, JsonElement> parameters,
        bool rejectUnknown = true)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        var unknown = new List<string>();

        foreach (NodeParameterDefinition definition in Parameters)
        {
            if (TryGetValue(parameters, definition.Key, out JsonElement element))
            {
                definition.Validate(element);
                values[definition.Key] = element;
            }
            else if (definition.Required)
            {
                throw new NodeParameterException($"缺少必填参数“{definition.Key}”。");
            }
            else
            {
                values[definition.Key] = definition.DefaultValue;
            }
        }

        foreach (string key in parameters.Keys)
        {
            if (!_byKey.ContainsKey(key))
            {
                unknown.Add(key);
            }
        }

        if (rejectUnknown && unknown.Count > 0)
        {
            string available = Parameters.Count == 0
                ? "该节点不接受参数"
                : $"可用参数：{string.Join('、', Parameters.Select(static p => p.Key))}";
            throw new NodeParameterException(
                $"不支持的参数：{string.Join('、', unknown)}（{available}）。");
        }

        return new NodeParameterValidationResult(values, unknown);
    }

    private static bool TryGetValue(
        IReadOnlyDictionary<string, JsonElement> parameters,
        string key,
        out JsonElement value)
    {
        if (parameters.TryGetValue(key, out value))
        {
            return true;
        }

        foreach (KeyValuePair<string, JsonElement> pair in parameters)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}

/// <summary>
/// 节点类型 → 参数 schema 的注册表。工作流 UI 可按类型自动生成参数控件；
/// 节点执行时也可复用同一 schema 做校验，避免 UI 与引擎规则漂移。
/// </summary>
public static class NodeSchemaRegistry
{
    private static readonly ConcurrentDictionary<string, NodeParameterSchema> Schemas =
        new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyCollection<string> RegisteredTypes => Schemas.Keys.ToArray();

    public static void Register(string nodeType, NodeParameterSchema schema)
    {
        if (string.IsNullOrWhiteSpace(nodeType))
        {
            throw new ArgumentException("节点类型不能为空。", nameof(nodeType));
        }

        ArgumentNullException.ThrowIfNull(schema);
        if (!Schemas.TryAdd(nodeType.Trim(), schema))
        {
            throw new InvalidOperationException($"节点类型“{nodeType}”的 schema 已注册。");
        }
    }

    /// <summary>注册或替换（内置节点重复创建注册表时使用，避免重复注册异常）。</summary>
    public static void RegisterOrReplace(string nodeType, NodeParameterSchema schema)
    {
        if (string.IsNullOrWhiteSpace(nodeType))
        {
            throw new ArgumentException("节点类型不能为空。", nameof(nodeType));
        }

        ArgumentNullException.ThrowIfNull(schema);
        Schemas[nodeType.Trim()] = schema;
    }

    public static NodeParameterSchema? Find(string nodeType)
    {
        return !string.IsNullOrWhiteSpace(nodeType) && Schemas.TryGetValue(nodeType.Trim(), out NodeParameterSchema? schema)
            ? schema
            : null;
    }

    public static NodeParameterSchema? FindByInstance(NodeInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        return Find(instance.Type);
    }

    public static void Clear() => Schemas.Clear();
}
