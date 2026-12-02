using System.Text.Json;
using LumaCraft.Core.Workflow;
using SkiaSharp;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>节点参数 schema、NodeInstance 扩展与引擎强度/旁路语义。</summary>
public sealed class NodeSchemaTests
{
    private static readonly NodeParameterSchema SampleSchema = new(
    [
        NodeParameterDefinition.Float("amount", "强度", 0, 1, 0.5, step: 0.1),
        NodeParameterDefinition.Int("count", "数量", 1, 10, 3, step: 1),
        NodeParameterDefinition.Enum("mode", "模式", ["soft", "hard"], "soft"),
        NodeParameterDefinition.Bool("enabledFlag", "开关", true),
        NodeParameterDefinition.String("label", "名称", "默认", maxLength: 16),
        NodeParameterDefinition.File("file", "文件", required: true),
        NodeParameterDefinition.Lut("lut", "LUT"),
        NodeParameterDefinition.Color("color", "颜色", "#FF8800")
    ]);

    private static Dictionary<string, JsonElement> Params(params (string Key, object Value)[] values)
    {
        var dictionary = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach ((string key, object value) in values)
        {
            dictionary[key] = JsonSerializer.SerializeToElement(value);
        }

        return dictionary;
    }

    [Fact]
    public void Schema_Validation_AcceptsValidAndFillsDefaults()
    {
        var values = Params(("amount", 0.8), ("mode", "HARD"), ("file", "D:/models/x.onnx"));
        NodeParameterValidationResult result = SampleSchema.Validate(values);

        Assert.Equal(0.8, result.Values["amount"].GetDouble(), 5);
        Assert.Equal(3, result.Values["count"].GetInt32());
        Assert.Equal("HARD", result.Values["mode"].GetString());
        Assert.Empty(result.UnknownKeys);
    }

    [Fact]
    public void Schema_Validation_RejectsOutOfRangeAndWrongTypes()
    {
        Assert.Throws<NodeParameterException>(() => SampleSchema.Validate(Params(("amount", 2.0), ("file", "x.onnx"))));
        Assert.Throws<NodeParameterException>(() => SampleSchema.Validate(Params(("amount", 0.52), ("file", "x.onnx"))));
        Assert.Throws<NodeParameterException>(() => SampleSchema.Validate(Params(("count", 2.5), ("file", "x.onnx"))));
        Assert.Throws<NodeParameterException>(() => SampleSchema.Validate(Params(("count", 11), ("file", "x.onnx"))));
        Assert.Throws<NodeParameterException>(() => SampleSchema.Validate(Params(("mode", "medium"), ("file", "x.onnx"))));
        Assert.Throws<NodeParameterException>(() => SampleSchema.Validate(Params(("enabledFlag", "yes"), ("file", "x.onnx"))));
        Assert.Throws<NodeParameterException>(() => SampleSchema.Validate(Params(("amount", 0.5))));
    }

    [Fact]
    public void Schema_Validation_FileLutAndColorRules()
    {
        Assert.Throws<NodeParameterException>(() => SampleSchema.Validate(Params(("file", "  "), ("color", "#123456"))));
        Assert.Throws<NodeParameterException>(() => SampleSchema.Validate(Params(("file", "x"), ("color", "red"))));
        Assert.Throws<NodeParameterException>(() => SampleSchema.Validate(Params(("file", "x"), ("lut", ""))));

        var ok = SampleSchema.Validate(Params(
            ("file", "D:/a b/x.onnx"), ("lut", "film"), ("color", "#AABBCC")));
        Assert.Equal("#AABBCC", ok.Values["color"].GetString());
    }

    [Fact]
    public void Schema_UnknownParameter_RejectedByDefault_ButPreservedWhenAllowed()
    {
        NodeParameterException ex = Assert.Throws<NodeParameterException>(
            () => SampleSchema.Validate(Params(("file", "x"), ("typo", 1))));
        Assert.Contains("typo", ex.Message);

        NodeParameterValidationResult lenient = SampleSchema.Validate(
            Params(("file", "x"), ("typo", 1)), rejectUnknown: false);
        Assert.Contains("typo", lenient.UnknownKeys);
    }

    [Fact]
    public void WorkflowGraph_ParsesNameStrengthEnabledAndPreservesUnknownParams()
    {
        const string json = """
            {
              "name": "schema-test",
              "nodes": [
                {"id":"load","type":"load","name":"加载","strength":0.5,"enabled":false,
                 "params":{"futureKey":123,"nested":{"a":1}}}
              ],
              "edges": []
            }
            """;

        WorkflowGraph graph = WorkflowGraph.FromJson(json);
        WorkflowNodeDefinition node = graph.Nodes[0];

        Assert.Equal("加载", node.Name);
        Assert.Equal(0.5, node.Strength, 5);
        Assert.False(node.Enabled);
        Assert.True(node.HasParameter("futureKey"));
        Assert.Equal(123, node.Params["futureKey"].GetInt32());
        Assert.Equal(1, node.Params["nested"].GetProperty("a").GetInt32());

        string roundTripJson = graph.ToJson();
        WorkflowGraph roundTripped = WorkflowGraph.FromJson(roundTripJson);
        WorkflowNodeDefinition roundTrippedNode = roundTripped.Nodes[0];
        Assert.Equal("加载", roundTrippedNode.Name);
        Assert.Equal(0.5, roundTrippedNode.Strength, 5);
        Assert.False(roundTrippedNode.Enabled);
        Assert.Equal(123, roundTrippedNode.Params["futureKey"].GetInt32());
    }

    [Fact]
    public void WorkflowGraph_BypassAliasAndInvalidStrength()
    {
        WorkflowGraph bypass = WorkflowGraph.FromJson(
            """{"nodes":[{"id":"a","type":"fake","bypass":true}],"edges":[]}""");
        Assert.False(bypass.Nodes[0].Enabled);

        Assert.Throws<WorkflowFormatException>(() => WorkflowGraph.FromJson(
            """{"nodes":[{"id":"a","type":"fake","strength":1.5}],"edges":[]}"""));
        Assert.Throws<WorkflowFormatException>(() => WorkflowGraph.FromJson(
            """{"nodes":[{"id":"a","type":"fake","enabled":"yes"}],"edges":[]}"""));
    }

    [Fact]
    public async Task Engine_NodeStrength_BlendsOutputWithInput()
    {
        var executed = 0;
        NodeRegistry registry = CreateRegistry(
            () => CreateBitmap(new SKColor(255, 255, 255, 255)),
            () =>
            {
                executed++;
                return CreateBitmap(new SKColor(0, 0, 0, 255));
            });

        WorkflowGraph graph = WorkflowGraph.FromJson(
            """{"nodes":[{"id":"load","type":"load"},{"id":"fx","type":"fx","strength":0.5}],"edges":[["load","fx"]]}""",
            registry);
        var engine = new WorkflowEngine(registry);
        using WorkflowExecutionResult result = await engine.ExecuteAsync(graph);

        Assert.Equal(1, executed);
        SKBitmap output = result.FirstOutput!;
        Assert.Equal(new SKColor(128, 128, 128, 255), output.GetPixel(0, 0));
    }

    [Fact]
    public async Task Engine_StrengthOne_UsesFullOutput_StrengthZeroAndDisabled_Bypass()
    {
        int executed = 0;
        NodeRegistry registry = CreateRegistry(
            () => CreateBitmap(new SKColor(255, 255, 255, 255)),
            () =>
            {
                executed++;
                return CreateBitmap(new SKColor(0, 0, 0, 255));
            });
        var engine = new WorkflowEngine(registry);

        WorkflowGraph full = WorkflowGraph.FromJson(
            """{"nodes":[{"id":"load","type":"load"},{"id":"fx","type":"fx","strength":1.0}],"edges":[["load","fx"]]}""",
            registry);
        using (WorkflowExecutionResult result = await engine.ExecuteAsync(full))
        {
            Assert.Equal(new SKColor(0, 0, 0, 255), result.FirstOutput!.GetPixel(0, 0));
        }

        executed = 0;
        WorkflowGraph zero = WorkflowGraph.FromJson(
            """{"nodes":[{"id":"load","type":"load"},{"id":"fx","type":"fx","strength":0.0}],"edges":[["load","fx"]]}""",
            registry);
        using (WorkflowExecutionResult result = await engine.ExecuteAsync(zero))
        {
            Assert.Equal(0, executed);
            Assert.Equal(new SKColor(255, 255, 255, 255), result.FirstOutput!.GetPixel(0, 0));
        }

        executed = 0;
        WorkflowGraph disabled = WorkflowGraph.FromJson(
            """{"nodes":[{"id":"load","type":"load"},{"id":"fx","type":"fx","enabled":false}],"edges":[["load","fx"]]}""",
            registry);
        using (WorkflowExecutionResult result = await engine.ExecuteAsync(disabled))
        {
            Assert.Equal(0, executed);
            Assert.Equal(new SKColor(255, 255, 255, 255), result.FirstOutput!.GetPixel(0, 0));
        }
    }

    private static SKBitmap CreateBitmap(SKColor color)
    {
        var bitmap = new SKBitmap(new SKImageInfo(2, 2, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bitmap.SetPixel(0, 0, color);
        bitmap.SetPixel(1, 0, color);
        bitmap.SetPixel(0, 1, color);
        bitmap.SetPixel(1, 1, color);
        return bitmap;
    }

    private static NodeRegistry CreateRegistry(Func<SKBitmap> load, Func<SKBitmap> effect)
    {
        var registry = new NodeRegistry();
        registry.Register("load", () => new DelegateNode("load", _ => Task.FromResult(load())));
        registry.Register("fx", () => new DelegateNode("fx", _ => Task.FromResult(effect())));
        return registry;
    }

    private sealed class DelegateNode : IWorkflowNode
    {
        private readonly Func<CancellationToken, Task<SKBitmap>> _executor;

        public DelegateNode(string type, Func<CancellationToken, Task<SKBitmap>> executor)
        {
            Type = type;
            _executor = executor;
        }

        public string Type { get; }

        public Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
            => _executor(cancellationToken);
    }
}
