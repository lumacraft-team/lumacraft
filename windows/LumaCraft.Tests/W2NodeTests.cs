using LumaCraft.Core.Workflow;
using LumaCraft.Core.Workflow.Nodes;
using SkiaSharp;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>W2 工作流节点：自动调色/美化/去模糊/主体分割/局部/色轮/限定器。</summary>
public sealed class W2NodeTests
{
    private static SKBitmap SolidBitmap(int width, int height, SKColor color)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bitmap.SetPixel(x, y, color);
            }
        }

        return bitmap;
    }

    private static IWorkflowNode CreateNode(string type)
    {
        return type switch
        {
            "autoGrade" => new AutoGradeNode(),
            "beautify" => new BeautifyNode(),
            "denoise" => new DenoiseNode(),
            "deblur" => new DeblurNode(),
            "faceRestore" => new FaceRestoreNode(),
            "segmentSubject" => new SegmentSubjectNode(),
            "localAdjust" => new LocalAdjustNode(),
            "colorWheels" => new ColorWheelsNode(),
            "qualifier" => new QualifierNode(),
            _ => throw new InvalidOperationException($"未知测试节点类型：{type}")
        };
    }

    private static async Task<WorkflowExecutionResult> RunAsync(
        string type,
        string paramsJson,
        Func<SKBitmap> inputFactory,
        WorkflowServices? services = null)
    {
        var registry = new NodeRegistry();
        registry.Register("load", () => new DelegateNode("load", () => inputFactory()));
        registry.Register(type, () => CreateNode(type));

        string json = $$$"""
            {
              "name": "w2-node-test",
              "nodes": [
                {"id":"load","type":"load","params":{}},
                {"id":"node","type":"{{{type}}}","params":{{{paramsJson}}}}
              ],
              "edges": [["load","node"]]
            }
            """;
        WorkflowGraph graph = WorkflowGraph.FromJson(json, registry);
        var engine = new WorkflowEngine(registry);
        return await engine.ExecuteAsync(graph, services ?? new WorkflowServices());
    }

    [Fact]
    public async Task AutoGradeNode_AutoMode_ProducesSameSizeAndLogsStyle()
    {
        using SKBitmap input = SolidBitmap(64, 64, new SKColor(40, 120, 60, 255));
        using WorkflowExecutionResult result = await RunAsync(
            "autoGrade", """{"style":"auto"}""", () => input.Copy());

        SKBitmap output = result.Outputs["node"];
        Assert.Equal(64, output.Width);
        Assert.Equal(64, output.Height);
        Assert.Contains(result.Logs, static l => l.Message.Contains("自动调色", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AutoGradeNode_UnknownStyle_ReportsReadableError()
    {
        using SKBitmap input = SolidBitmap(8, 8, new SKColor(100, 100, 100, 255));
        WorkflowNodeException ex = await Assert.ThrowsAsync<WorkflowNodeException>(
            () => RunAsync("autoGrade", """{"style":"not-a-style"}""", () => input.Copy()));

        Assert.Equal("node", ex.NodeId);
        Assert.Contains("未知风格", ex.Message);
    }

    [Fact]
    public async Task DenoiseNode_MissingModel_FallsBackToInputWithLog()
    {
        using SKBitmap input = SolidBitmap(8, 8, new SKColor(20, 30, 40, 255));
        using WorkflowExecutionResult result = await RunAsync(
            "denoise", "{}", () => input.Copy());

        SKBitmap output = result.Outputs["node"];
        Assert.Equal(8, output.Width);
        Assert.Contains(result.Logs, static l =>
            l.Message.Contains("nafnet-denoise-sidd-w64", StringComparison.Ordinal));
        Assert.Contains(result.Logs, static l => l.Message.Contains("回退原图", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeblurNode_MissingModel_FallsBackToInputWithLog()
    {
        using SKBitmap input = SolidBitmap(8, 8, new SKColor(20, 30, 40, 255));
        using WorkflowExecutionResult result = await RunAsync(
            "deblur", "{}", () => input.Copy());

        SKBitmap output = result.Outputs["node"];
        Assert.Equal(8, output.Width);
        Assert.Contains(result.Logs, static l =>
            l.Message.Contains("nafnet-deblur", StringComparison.Ordinal));
        Assert.Contains(result.Logs, static l => l.Message.Contains("回退原图", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SegmentSubjectNode_MissingModel_FallsBackToInput()
    {
        using SKBitmap input = SolidBitmap(8, 8, new SKColor(90, 60, 30, 255));
        using WorkflowExecutionResult result = await RunAsync(
            "segmentSubject", "{}", () => input.Copy());

        Assert.Equal(8, result.Outputs["node"].Width);
        Assert.Contains(result.Logs, static l =>
            l.Message.Contains("birefnet-lite-fp16", StringComparison.Ordinal));
        Assert.Contains(result.Logs, static l => l.Message.Contains("回退原图", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FaceRestoreNode_MissingModel_FallsBackToInput()
    {
        using SKBitmap input = SolidBitmap(8, 8, new SKColor(70, 70, 70, 255));
        using WorkflowExecutionResult result = await RunAsync(
            "faceRestore", "{}", () => input.Copy());

        Assert.Equal(8, result.Outputs["node"].Width);
        Assert.Contains(result.Logs, static l =>
            l.Message.Contains("restoreformerpp-512", StringComparison.Ordinal));
        Assert.Contains(result.Logs, static l => l.Message.Contains("回退原图", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocalAdjustNode_SubjectMaskMissing_FallsBackToRegularMask()
    {
        using SKBitmap input = SolidBitmap(16, 16, new SKColor(100, 100, 100, 255));
        using WorkflowExecutionResult result = await RunAsync(
            "localAdjust",
            """{"maskType":"radial","radiusX":0.2,"radiusY":0.2,"feather":0,"exposure":1,"subjectMask":true}""",
            () => input.Copy());

        Assert.Contains(result.Logs, static l => l.Message.Contains("回退常规掩膜", StringComparison.Ordinal));
        Assert.True(result.Outputs["node"].GetPixel(8, 8).Red > 100);
    }

    [Fact]
    public async Task LocalAdjustNode_RadialExposure_BrightensCenterOnly()
    {
        using SKBitmap input = SolidBitmap(32, 32, new SKColor(100, 100, 100, 255));
        using WorkflowExecutionResult result = await RunAsync(
            "localAdjust",
            """{"maskType":"radial","centerX":0.5,"centerY":0.5,"radiusX":0.2,"radiusY":0.2,"feather":0,"exposure":2}""",
            () => input.Copy());

        SKBitmap output = result.Outputs["node"];
        Assert.True(output.GetPixel(16, 16).Red > 200, $"中心应提亮，实际 {output.GetPixel(16, 16).Red}");
        Assert.Equal(100, output.GetPixel(0, 0).Red);
        Assert.Equal(255, output.GetPixel(0, 0).Alpha);
    }

    [Fact]
    public async Task LocalAdjustNode_PreviewMask_OutputsGrayscale()
    {
        using SKBitmap input = SolidBitmap(16, 16, new SKColor(128, 128, 128, 255));
        using WorkflowExecutionResult result = await RunAsync(
            "localAdjust",
            """{"maskType":"radial","previewMask":true}""",
            () => input.Copy());

        SKColor center = result.Outputs["node"].GetPixel(8, 8);
        Assert.Equal(center.Red, center.Green);
        Assert.Equal(center.Green, center.Blue);
        Assert.True(center.Red > 200);
    }

    [Fact]
    public async Task ColorWheelsNode_GammaMaster_BrightensMidGray()
    {
        using SKBitmap input = SolidBitmap(8, 8, new SKColor(128, 128, 128, 255));
        using WorkflowExecutionResult result = await RunAsync(
            "colorWheels", """{"gammaMaster":0.5}""", () => input.Copy());

        Assert.True(result.Outputs["node"].GetPixel(0, 0).Red > 128);
    }

    [Fact]
    public async Task QualifierNode_PreviewMask_SelectsRedArea()
    {
        using SKBitmap input = SolidBitmap(8, 8, new SKColor(255, 0, 0, 255));
        using WorkflowExecutionResult result = await RunAsync(
            "qualifier",
            """{"hueCenter":0,"hueRange":20,"hueFeather":10,"previewMask":true}""",
            () => input.Copy());

        SKColor pixel = result.Outputs["node"].GetPixel(4, 4);
        Assert.Equal(pixel.Red, pixel.Green);
        Assert.Equal(pixel.Green, pixel.Blue);
        Assert.True(pixel.Red > 200);
    }

    [Fact]
    public async Task QualifierNode_MaskedExposure_BrightensSelectedRedOnly()
    {
        var bitmap = new SKBitmap(new SKImageInfo(2, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bitmap.SetPixel(0, 0, new SKColor(150, 0, 0, 255));
        bitmap.SetPixel(1, 0, new SKColor(0, 0, 255, 255));

        using WorkflowExecutionResult result = await RunAsync(
            "qualifier",
            """{"hueCenter":0,"hueRange":20,"hueFeather":10,"exposure":1}""",
            () => bitmap);

        SKBitmap output = result.Outputs["node"];
        Assert.True(output.GetPixel(0, 0).Red > 150, $"红色区域应提亮，实际 {output.GetPixel(0, 0).Red}");
        Assert.Equal(new SKColor(0, 0, 255, 255), output.GetPixel(1, 0));
    }

    [Fact]
    public async Task BeautifyNode_SkinOnly_BrightensSkin_NotBlue()
    {
        var bitmap = new SKBitmap(new SKImageInfo(4, 2, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        for (int y = 0; y < 2; y++)
        {
            bitmap.SetPixel(0, y, new SKColor(224, 172, 140, 255));
            bitmap.SetPixel(1, y, new SKColor(224, 172, 140, 255));
            bitmap.SetPixel(2, y, new SKColor(0, 0, 255, 255));
            bitmap.SetPixel(3, y, new SKColor(0, 0, 255, 255));
        }

        using WorkflowExecutionResult result = await RunAsync(
            "beautify",
            """{"smooth":0,"brighten":1,"warm":0,"skinOnly":true}""",
            () => bitmap);

        SKBitmap output = result.Outputs["node"];
        Assert.True(output.GetPixel(0, 0).Green > 172, $"肤色应提亮，实际 {output.GetPixel(0, 0).Green}");
        Assert.Equal(new SKColor(0, 0, 255, 255), output.GetPixel(2, 0));
    }

    [Fact]
    public void DefaultRegistry_RegistersW2NodesAndSchemas()
    {
        NodeRegistry registry = NodeRegistry.CreateDefault();
        string[] types =
        [
            "autoGrade", "beautify", "denoise", "deblur", "faceRestore",
            "segmentSubject", "localAdjust", "colorWheels", "qualifier"
        ];

        foreach (string type in types)
        {
            Assert.True(registry.IsRegistered(type), $"节点 {type} 未注册");
            Assert.NotNull(NodeSchemaRegistry.Find(type));
        }
    }

    private sealed class DelegateNode : IWorkflowNode
    {
        private readonly Func<SKBitmap> _factory;

        public DelegateNode(string type, Func<SKBitmap> factory)
        {
            Type = type;
            _factory = factory;
        }

        public string Type { get; }

        public Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_factory());
        }
    }
}
