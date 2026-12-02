using LumaCraft.Core.Workflow;
using SkiaSharp;
using Xunit;

namespace LumaCraft.Tests;

public sealed class WorkflowGraphTests
{
    private static WorkflowGraph ParseGraph(
        string nodesJson,
        string edgesJson = "",
        NodeRegistry? registry = null)
    {
        string json = $$"""
            {
              "name": "测试工作流",
              "description": "workflow graph tests",
              "nodes": [{{nodesJson}}],
              "edges": [{{edgesJson}}]
            }
            """;
        return WorkflowGraph.FromJson(json, registry);
    }

    private static string NodeJson(string id, string type, string paramsJson = "{}")
    {
        return $$"""{"id":"{{id}}","type":"{{type}}","params":{{paramsJson}}}""";
    }

    private static NodeRegistry StubRegistry()
    {
        var registry = new NodeRegistry();
        registry.Register("load", static () => new StubNode("load"));
        registry.Register("fake", static () => new StubNode("fake"));
        registry.Register("save", static () => new StubNode("save"));
        return registry;
    }

    private static NodeRegistry DefaultRegistry() => NodeRegistry.CreateDefault();

    [Fact]
    public void FromJson_ValidChain_ParsesNodesEdgesAndParameters()
    {
        WorkflowGraph graph = ParseGraph(
            string.Join(",",
                NodeJson("load", "load"),
                NodeJson("save", "save", """{"format":"png","suffix":"_x"}""")),
            """["load","save"]""",
            DefaultRegistry());

        Assert.Equal("测试工作流", graph.Name);
        Assert.Equal(2, graph.Nodes.Count);
        Assert.Single(graph.Edges);
        Assert.Equal("load", graph.Edges[0].From);
        Assert.Equal("save", graph.Edges[0].To);
        Assert.Equal("png", graph.Nodes[1].Parameters["format"].GetString());
        Assert.True(graph.Nodes[1].HasParameter("SUFFIX"));
    }

    [Fact]
    public void FromJson_DuplicateNodeIds_Throws()
    {
        string nodes = string.Join(",", NodeJson("a", "fake"), NodeJson("A", "fake"));
        var ex = Assert.Throws<WorkflowFormatException>(() => ParseGraph(nodes));
        Assert.Contains("节点 id 重复", ex.Message);
    }

    [Fact]
    public void FromJson_UnknownEdgeEndpoint_Throws()
    {
        string nodes = NodeJson("load", "load");
        var ex = Assert.Throws<WorkflowFormatException>(() => ParseGraph(nodes, """["load","missing"]"""));
        Assert.Contains("不存在的节点", ex.Message);
    }

    [Fact]
    public void FromJson_SelfLoop_Throws()
    {
        string nodes = NodeJson("a", "fake");
        var ex = Assert.Throws<WorkflowFormatException>(() => ParseGraph(nodes, """["a","a"]"""));
        Assert.Contains("自环", ex.Message);
    }

    [Fact]
    public void FromJson_Cycle_Throws()
    {
        string nodes = string.Join(",", NodeJson("a", "fake"), NodeJson("b", "fake"), NodeJson("c", "fake"));
        string edges = string.Join(",", """["a","b"]""", """["b","c"]""", """["c","a"]""");
        var ex = Assert.Throws<WorkflowFormatException>(() => ParseGraph(nodes, edges));
        Assert.Contains("环", ex.Message);
    }

    [Fact]
    public void FromJson_DuplicateEdge_Throws()
    {
        string nodes = string.Join(",", NodeJson("a", "fake"), NodeJson("b", "fake"));
        var ex = Assert.Throws<WorkflowFormatException>(
            () => ParseGraph(nodes, string.Join(",", """["a","b"]""", """["a","b"]""")));
        Assert.Contains("重复边", ex.Message);
    }

    [Fact]
    public void FromJson_MultipleInputEdges_Throws()
    {
        string nodes = string.Join(",", NodeJson("a", "fake"), NodeJson("b", "fake"), NodeJson("c", "fake"));
        string edges = string.Join(",", """["a","c"]""", """["b","c"]""");
        var ex = Assert.Throws<WorkflowFormatException>(() => ParseGraph(nodes, edges));
        Assert.Contains("多条输入边", ex.Message);
    }

    [Fact]
    public void FromJson_UnknownNodeType_WithRegistry_Throws()
    {
        string nodes = NodeJson("mystery", "mystery");
        var ex = Assert.Throws<WorkflowFormatException>(() => ParseGraph(nodes, string.Empty, StubRegistry()));
        Assert.Contains("未注册", ex.Message);
    }

    [Fact]
    public void FromJson_UnknownNodeType_WithoutRegistry_Parses()
    {
        WorkflowGraph graph = ParseGraph(NodeJson("mystery", "mystery"));
        Assert.Single(graph.Nodes);
        Assert.Throws<WorkflowFormatException>(() => graph.Validate(StubRegistry()));
    }

    [Fact]
    public void FromJson_InvalidJson_Throws()
    {
        var ex = Assert.Throws<WorkflowFormatException>(() => WorkflowGraph.FromJson("{ this is not json"));
        Assert.Contains("JSON 解析失败", ex.Message);
    }

    [Fact]
    public void FromJson_EmptyNodes_Throws()
    {
        var ex = Assert.Throws<WorkflowFormatException>(() => ParseGraph(string.Empty));
        Assert.Contains("至少需要一个节点", ex.Message);
    }

    [Fact]
    public void FromJson_IllegalNodeId_Throws()
    {
        string nodes = NodeJson("bad id", "fake");
        var ex = Assert.Throws<WorkflowFormatException>(() => ParseGraph(nodes));
        Assert.Contains("非法字符", ex.Message);
    }

    [Fact]
    public void FromJson_DuplicateParameterCaseInsensitive_Throws()
    {
        string nodes = NodeJson("a", "fake", """{"strength":0.5,"STRENGTH":0.6}""");
        var ex = Assert.Throws<WorkflowFormatException>(() => ParseGraph(nodes));
        Assert.Contains("参数名重复", ex.Message);
    }

    [Fact]
    public void FromJson_EdgeObjectForm_Works()
    {
        string nodes = string.Join(",", NodeJson("a", "fake"), NodeJson("b", "fake"));
        WorkflowGraph graph = ParseGraph(nodes, """{"from":"a","to":"b"}""");
        Assert.Single(graph.Edges);
        Assert.Equal("a", graph.Edges[0].From);
        Assert.Equal("b", graph.Edges[0].To);
    }

    [Fact]
    public void ToJson_RoundTrip_PreservesNameNodesEdgesAndParameters()
    {
        WorkflowGraph original = ParseGraph(
            string.Join(",",
                NodeJson("load", "load"),
                NodeJson("lut", "lut", """{"lut":"film","strength":0.85}""")),
            """["load","lut"]""",
            DefaultRegistry());

        string json = original.ToJson();
        WorkflowGraph roundTripped = WorkflowGraph.FromJson(json, DefaultRegistry());

        Assert.Equal(original.Name, roundTripped.Name);
        Assert.Equal(original.Description, roundTripped.Description);
        Assert.Equal(original.Nodes.Count, roundTripped.Nodes.Count);
        Assert.Equal(original.Edges.Count, roundTripped.Edges.Count);
        Assert.Equal("film", roundTripped.Nodes[1].Parameters["lut"].GetString());
        Assert.Equal(0.85, roundTripped.Nodes[1].Parameters["strength"].GetDouble(), 5);
    }

    private sealed class StubNode : IWorkflowNode
    {
        public StubNode(string type)
        {
            Type = type;
        }

        public string Type { get; }

        public Task<SKBitmap> ExecuteAsync(
            NodeExecutionRequest request,
            CancellationToken cancellationToken)
        {
            throw new NotSupportedException("该图测试不执行节点。");
        }
    }
}
