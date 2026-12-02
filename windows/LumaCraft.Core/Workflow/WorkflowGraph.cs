using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace LumaCraft.Core.Workflow;

/// <summary>工作流 JSON 结构 / 拓扑不合法时抛出。</summary>
public sealed class WorkflowFormatException : Exception
{
    public WorkflowFormatException(string message) : base(message) { }

    public WorkflowFormatException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// 工作流中的一个节点定义（id、类型、参数、显示名、强度、启用状态）。
/// 继承 <see cref="NodeInstance"/>，参数保留未知键以兼容新版本工作流。
/// </summary>
public sealed class WorkflowNodeDefinition : NodeInstance
{
    internal WorkflowNodeDefinition(
        string id,
        string type,
        IReadOnlyDictionary<string, JsonElement> parameters,
        string name = "",
        double strength = NodeInstance.DefaultStrength,
        bool enabled = true)
        : base(id, type, parameters, name, strength, enabled)
    {
    }
}

/// <summary>有向边：From 的输出作为 To 的输入。</summary>
public sealed record WorkflowEdge(string From, string To);

/// <summary>
/// 动态工作流图（JSON DAG）。
///
/// 校验规则（解析即校验，失败抛精确异常）：
/// - 节点 id / 类型非空、格式合法、id 唯一（大小写不敏感）；
/// - 边端点必须存在、禁止自环、禁止重复边；
/// - 首版每个节点最多一条输入边（无合并节点，避免静默丢弃输入）；
/// - 图必须无环（Kahn 拓扑排序）；
/// - 所有节点类型必须在注册表中（传入 registry 时检查）。
///
/// 限制：最多 256 个节点、1024 条边、JSON ≤ 1 MiB，防止恶意/损坏文件打爆内存。
/// </summary>
public sealed class WorkflowGraph
{
    public const int MaxJsonCharacters = 1024 * 1024;
    public const int MaxNodes = 256;
    public const int MaxEdges = 1024;
    public const int MaxIdLength = 64;
    public const int MaxNodeTypeLength = 64;
    public const int MaxNameLength = 120;
    public const int MaxDescriptionLength = 2000;
    public const int MaxParametersPerNode = 64;
    public const int MaxParameterNameLength = 64;

    private static readonly IReadOnlyDictionary<string, JsonElement> EmptyParameters =
        new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);

    private WorkflowGraph(
        string name,
        string description,
        IReadOnlyList<WorkflowNodeDefinition> nodes,
        IReadOnlyList<WorkflowEdge> edges)
    {
        Name = name;
        Description = description;
        Nodes = nodes;
        Edges = edges;
    }

    /// <summary>工作流名称。</summary>
    public string Name { get; }

    /// <summary>工作流描述。</summary>
    public string Description { get; }

    /// <summary>节点（声明顺序）。</summary>
    public IReadOnlyList<WorkflowNodeDefinition> Nodes { get; }

    /// <summary>边（声明顺序）。</summary>
    public IReadOnlyList<WorkflowEdge> Edges { get; }

    /// <summary>
    /// 从 JSON 文本解析并校验。边支持 <c>["a","b"]</c> 或 <c>{"from":"a","to":"b"}</c> 两种写法。
    /// </summary>
    public static WorkflowGraph FromJson(string json, NodeRegistry? registry = null)
    {
        if (json is null)
        {
            throw new ArgumentNullException(nameof(json));
        }

        if (json.Length > MaxJsonCharacters)
        {
            throw new WorkflowFormatException(
                $"工作流 JSON 过大（{json.Length:N0} 字符，上限 {MaxJsonCharacters:N0}）。");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 32
            });
        }
        catch (JsonException ex)
        {
            throw new WorkflowFormatException($"工作流 JSON 解析失败：{ex.Message}", ex);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new WorkflowFormatException("工作流根节点必须是 JSON 对象。");
            }

            string name = ReadOptionalString(root, "name", MaxNameLength)?.Trim() ?? string.Empty;
            if (name.Length == 0)
            {
                name = "未命名工作流";
            }

            string description = ReadOptionalString(root, "description", MaxDescriptionLength)?.Trim() ?? string.Empty;

            if (!TryGetPropertyIgnoreCase(root, "nodes", out JsonElement nodesElement) ||
                nodesElement.ValueKind != JsonValueKind.Array)
            {
                throw new WorkflowFormatException("工作流必须包含 nodes 数组。");
            }

            int nodeCount = nodesElement.GetArrayLength();
            if (nodeCount == 0)
            {
                throw new WorkflowFormatException("工作流至少需要一个节点。");
            }

            if (nodeCount > MaxNodes)
            {
                throw new WorkflowFormatException($"节点数量过多（{nodeCount}，上限 {MaxNodes}）。");
            }

            var nodes = new List<WorkflowNodeDefinition>(nodeCount);
            int nodeIndex = 0;
            foreach (JsonElement item in nodesElement.EnumerateArray())
            {
                nodeIndex++;
                try
                {
                    nodes.Add(ParseNode(item));
                }
                catch (WorkflowFormatException ex)
                {
                    throw new WorkflowFormatException($"第 {nodeIndex} 个节点无效：{ex.Message}", ex);
                }
            }

            var edges = new List<WorkflowEdge>();
            if (TryGetPropertyIgnoreCase(root, "edges", out JsonElement edgesElement) &&
                edgesElement.ValueKind != JsonValueKind.Null)
            {
                if (edgesElement.ValueKind != JsonValueKind.Array)
                {
                    throw new WorkflowFormatException("工作流的 edges 必须是数组。");
                }

                int edgeCount = edgesElement.GetArrayLength();
                if (edgeCount > MaxEdges)
                {
                    throw new WorkflowFormatException($"边数量过多（{edgeCount}，上限 {MaxEdges}）。");
                }

                int edgeIndex = 0;
                foreach (JsonElement item in edgesElement.EnumerateArray())
                {
                    edgeIndex++;
                    try
                    {
                        edges.Add(ParseEdge(item));
                    }
                    catch (WorkflowFormatException ex)
                    {
                        throw new WorkflowFormatException($"第 {edgeIndex} 条边无效：{ex.Message}", ex);
                    }
                }
            }

            var graph = new WorkflowGraph(name, description, nodes, edges);
            graph.Validate(registry);
            return graph;
        }
    }

    /// <summary>从磁盘加载工作流 JSON。</summary>
    public static WorkflowGraph LoadFile(string path, NodeRegistry? registry = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new WorkflowFormatException("工作流文件路径不能为空。");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new WorkflowFormatException($"工作流路径非法：{path}（{ex.Message}）", ex);
        }

        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                throw new WorkflowFormatException($"工作流文件不存在：{fullPath}");
            }

            if (info.Length <= 0)
            {
                throw new WorkflowFormatException($"工作流文件为空：{fullPath}");
            }

            // UTF-8 最多 4 字节/码元，先用字节数做粗过滤
            if (info.Length > (long)MaxJsonCharacters * 4)
            {
                throw new WorkflowFormatException(
                    $"工作流文件过大（{info.Length:N0} 字节，上限约 {MaxJsonCharacters:N0} 字符）：{fullPath}");
            }

            string text;
            using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            {
                text = reader.ReadToEnd();
            }

            try
            {
                return FromJson(text, registry);
            }
            catch (WorkflowFormatException ex)
            {
                throw new WorkflowFormatException($"工作流文件“{fullPath}”无效：{ex.Message}", ex);
            }
        }
        catch (WorkflowFormatException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new WorkflowFormatException($"无法读取工作流文件“{fullPath}”：{ex.Message}", ex);
        }
    }

    /// <summary>重新执行全部结构与拓扑校验（引擎执行前调用）。</summary>
    public void Validate(NodeRegistry? registry = null)
    {
        if (Nodes.Count == 0)
        {
            throw new WorkflowFormatException("工作流至少需要一个节点。");
        }

        if (Nodes.Count > MaxNodes)
        {
            throw new WorkflowFormatException($"节点数量过多（{Nodes.Count}，上限 {MaxNodes}）。");
        }

        if (Edges.Count > MaxEdges)
        {
            throw new WorkflowFormatException($"边数量过多（{Edges.Count}，上限 {MaxEdges}）。");
        }

        var byId = new Dictionary<string, WorkflowNodeDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (WorkflowNodeDefinition node in Nodes)
        {
            ValidateNodeId(node.Id, "节点 id");
            ValidateNodeType(node.Type, registry);

            if (!byId.TryAdd(node.Id, node))
            {
                throw new WorkflowFormatException($"节点 id 重复：{node.Id}");
            }
        }

        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var outDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var adjacency = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (WorkflowNodeDefinition node in Nodes)
        {
            inDegree[node.Id] = 0;
            outDegree[node.Id] = 0;
            adjacency[node.Id] = [];
        }

        var seenEdges = new HashSet<WorkflowEdge>(EdgeComparer.Instance);
        foreach (WorkflowEdge edge in Edges)
        {
            if (string.IsNullOrWhiteSpace(edge.From) || string.IsNullOrWhiteSpace(edge.To))
            {
                throw new WorkflowFormatException("边的两端不能为空。");
            }

            if (!byId.ContainsKey(edge.From))
            {
                throw new WorkflowFormatException($"边引用了不存在的节点：{edge.From}");
            }

            if (!byId.ContainsKey(edge.To))
            {
                throw new WorkflowFormatException($"边引用了不存在的节点：{edge.To}");
            }

            if (string.Equals(edge.From, edge.To, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkflowFormatException($"不允许自环：节点“{edge.From}”连接到自己。");
            }

            if (!seenEdges.Add(edge))
            {
                throw new WorkflowFormatException($"重复边：{edge.From} → {edge.To}");
            }

            inDegree[edge.To]++;
            if (inDegree[edge.To] > 1)
            {
                throw new WorkflowFormatException(
                    $"节点“{edge.To}”存在多条输入边；首版节点只有一个图像输入，请拆分为线性链路。");
            }

            outDegree[edge.From]++;
            adjacency[edge.From].Add(edge.To);
        }

        // Kahn 拓扑排序检测环；未处理的节点即处于环中或环的下游
        var remainingInDegree = new Dictionary<string, int>(inDegree, StringComparer.OrdinalIgnoreCase);
        var ready = new Queue<string>();
        foreach (WorkflowNodeDefinition node in Nodes)
        {
            if (remainingInDegree[node.Id] == 0)
            {
                ready.Enqueue(node.Id);
            }
        }

        int processed = 0;
        while (ready.Count > 0)
        {
            string id = ready.Dequeue();
            processed++;
            foreach (string child in adjacency[id])
            {
                remainingInDegree[child]--;
                if (remainingInDegree[child] == 0)
                {
                    ready.Enqueue(child);
                }
            }
        }

        if (processed != Nodes.Count)
        {
            var cycleNodes = Nodes
                .Where(n => remainingInDegree[n.Id] > 0)
                .Select(static n => n.Id)
                .Take(16);
            throw new WorkflowFormatException(
                $"工作流存在环，涉及节点：{string.Join('、', cycleNodes)}。");
        }
    }

    /// <summary>序列化为 JSON（保持节点与参数的可读性，便于保存用户自定义工作流）。</summary>
    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            writer.WriteStartObject();
            writer.WriteString("name", Name);
            writer.WriteString("description", Description);

            writer.WriteStartArray("nodes");
            foreach (WorkflowNodeDefinition node in Nodes)
            {
                writer.WriteStartObject();
                writer.WriteString("id", node.Id);
                writer.WriteString("type", node.Type);
                if (node.Name.Length > 0)
                {
                    writer.WriteString("name", node.Name);
                }

                if (Math.Abs(node.Strength - NodeInstance.DefaultStrength) > 1e-9)
                {
                    writer.WriteNumber("strength", node.Strength);
                }

                if (!node.Enabled)
                {
                    writer.WriteBoolean("enabled", false);
                }

                writer.WriteStartObject("params");
                foreach (KeyValuePair<string, JsonElement> parameter in node.Parameters)
                {
                    writer.WritePropertyName(parameter.Key);
                    parameter.Value.WriteTo(writer);
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            writer.WriteStartArray("edges");
            foreach (WorkflowEdge edge in Edges)
            {
                writer.WriteStartArray();
                writer.WriteStringValue(edge.From);
                writer.WriteStringValue(edge.To);
                writer.WriteEndArray();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static WorkflowNodeDefinition ParseNode(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw new WorkflowFormatException("节点必须是 JSON 对象。");
        }

        string id = ReadRequiredString(item, "id", "节点 id");
        string type = ReadRequiredString(item, "type", "节点类型");
        string name = ReadOptionalString(item, "name", MaxNameLength)?.Trim() ?? string.Empty;

        double strength = NodeInstance.DefaultStrength;
        if (TryGetPropertyIgnoreCase(item, "strength", out JsonElement strengthElement) &&
            strengthElement.ValueKind != JsonValueKind.Null)
        {
            if (strengthElement.ValueKind != JsonValueKind.Number ||
                !strengthElement.TryGetDouble(out double parsedStrength) ||
                !double.IsFinite(parsedStrength) ||
                parsedStrength < 0 || parsedStrength > 1)
            {
                throw new WorkflowFormatException("节点 strength 必须是 0..1 的有限数字。");
            }

            strength = parsedStrength;
        }

        bool enabled = true;
        if (TryGetPropertyIgnoreCase(item, "enabled", out JsonElement enabledElement) &&
            enabledElement.ValueKind != JsonValueKind.Null)
        {
            enabled = enabledElement.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new WorkflowFormatException("节点 enabled 必须是布尔值。")
            };
        }
        else if (TryGetPropertyIgnoreCase(item, "bypass", out JsonElement bypassElement) &&
                 bypassElement.ValueKind != JsonValueKind.Null)
        {
            enabled = bypassElement.ValueKind switch
            {
                JsonValueKind.True => false,
                JsonValueKind.False => true,
                _ => throw new WorkflowFormatException("节点 bypass 必须是布尔值。")
            };
        }

        IReadOnlyDictionary<string, JsonElement> parameters = EmptyParameters;
        JsonElement paramsElement;
        bool hasParams = TryGetPropertyIgnoreCase(item, "params", out paramsElement) ||
                         TryGetPropertyIgnoreCase(item, "parameters", out paramsElement);

        if (hasParams && paramsElement.ValueKind != JsonValueKind.Null)
        {
            if (paramsElement.ValueKind != JsonValueKind.Object)
            {
                throw new WorkflowFormatException("节点 params 必须是 JSON 对象。");
            }

            var parsed = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            int count = 0;
            foreach (JsonProperty property in paramsElement.EnumerateObject())
            {
                count++;
                if (count > MaxParametersPerNode)
                {
                    throw new WorkflowFormatException($"节点参数过多（上限 {MaxParametersPerNode}）。");
                }

                if (property.Name.Length == 0 || property.Name.Length > MaxParameterNameLength)
                {
                    throw new WorkflowFormatException(
                        $"参数名长度非法（{property.Name.Length}，上限 {MaxParameterNameLength}）。");
                }

                if (!parsed.TryAdd(property.Name, property.Value.Clone()))
                {
                    throw new WorkflowFormatException($"参数名重复（大小写不敏感）：{property.Name}");
                }
            }

            parameters = parsed;
        }

        return new WorkflowNodeDefinition(id, type, parameters, name, strength, enabled);
    }

    private static WorkflowEdge ParseEdge(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Array)
        {
            if (item.GetArrayLength() != 2)
            {
                throw new WorkflowFormatException("边数组必须恰好包含两个字符串 [from, to]。");
            }

            return new WorkflowEdge(
                ReadStringElement(item[0], "边起点"),
                ReadStringElement(item[1], "边终点"));
        }

        if (item.ValueKind == JsonValueKind.Object)
        {
            string from = ReadRequiredString(item, "from", "边起点");
            string to = ReadRequiredString(item, "to", "边终点");
            return new WorkflowEdge(from, to);
        }

        throw new WorkflowFormatException("边必须是 [from, to] 数组或 {from, to} 对象。");
    }

    private static string ReadStringElement(JsonElement element, string field)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            throw new WorkflowFormatException($"{field}必须是字符串。");
        }

        return element.GetString() ?? string.Empty;
    }

    private static string ReadRequiredString(JsonElement item, string name, string description)
    {
        if (!TryGetPropertyIgnoreCase(item, name, out JsonElement element))
        {
            throw new WorkflowFormatException($"缺少{description}（{name}）。");
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new WorkflowFormatException($"{description}（{name}）必须是字符串。");
        }

        return element.GetString() ?? string.Empty;
    }

    private static string? ReadOptionalString(JsonElement item, string name, int maxLength)
    {
        if (!TryGetPropertyIgnoreCase(item, name, out JsonElement element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new WorkflowFormatException($"字段 {name} 必须是字符串。");
        }

        string value = element.GetString() ?? string.Empty;
        if (value.Length > maxLength)
        {
            throw new WorkflowFormatException($"字段 {name} 过长（{value.Length}，上限 {maxLength}）。");
        }

        return value;
    }

    private static void ValidateNodeId(string id, string description)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new WorkflowFormatException($"{description}不能为空。");
        }

        if (id.Length > MaxIdLength)
        {
            throw new WorkflowFormatException($"{description}过长（{id.Length}，上限 {MaxIdLength}）：{id}");
        }

        if (id != id.Trim())
        {
            throw new WorkflowFormatException($"{description}首尾不能有空白：“{id}”");
        }

        foreach (char c in id)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.'))
            {
                throw new WorkflowFormatException($"{description}含非法字符“{c}”：{id}");
            }
        }
    }

    private static void ValidateNodeType(string type, NodeRegistry? registry)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            throw new WorkflowFormatException("节点类型不能为空。");
        }

        if (type.Length > MaxNodeTypeLength)
        {
            throw new WorkflowFormatException($"节点类型过长（{type.Length}，上限 {MaxNodeTypeLength}）：{type}");
        }

        if (type != type.Trim())
        {
            throw new WorkflowFormatException($"节点类型首尾不能有空白：“{type}”");
        }

        foreach (char c in type)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.'))
            {
                throw new WorkflowFormatException($"节点类型含非法字符“{c}”：{type}");
            }
        }

        if (registry is not null && !registry.IsRegistered(type))
        {
            string available = string.Join('、', registry.RegisteredTypes.OrderBy(static t => t));
            throw new WorkflowFormatException($"节点类型“{type}”未注册。可用类型：{available}");
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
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

    private sealed class EdgeComparer : IEqualityComparer<WorkflowEdge>
    {
        public static readonly EdgeComparer Instance = new();

        public bool Equals(WorkflowEdge? x, WorkflowEdge? y)
        {
            if (ReferenceEquals(x, y))
            {
                return true;
            }

            if (x is null || y is null)
            {
                return false;
            }

            return string.Equals(x.From, y.From, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(x.To, y.To, StringComparison.OrdinalIgnoreCase);
        }

        public int GetHashCode(WorkflowEdge obj)
        {
            return HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.From),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.To));
        }
    }
}
