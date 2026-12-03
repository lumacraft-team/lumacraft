using System.Text.Json;
using LumaCraft.Core.Grading;
using LumaCraft.Core.Workflow;
using LumaCraft.Core.Workflow.Nodes;
using SkiaSharp;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>曲线节点、调色状态 → 工作流映射与预览渲染管线。</summary>
public sealed class GradeWorkflowTests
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

    private static async Task<WorkflowExecutionResult> RunCurvesAsync(
        string paramsJson,
        Func<SKBitmap> inputFactory)
    {
        var registry = new NodeRegistry();
        registry.Register("load", () => new DelegateNode("load", inputFactory));
        registry.Register("curves", static () => new CurvesNode());

        string json = $$$"""
            {
              "name": "curves-test",
              "nodes": [
                {"id":"load","type":"load","params":{}},
                {"id":"curves","type":"curves","params":{{{paramsJson}}}}
              ],
              "edges": [["load","curves"]]
            }
            """;
        WorkflowGraph graph = WorkflowGraph.FromJson(json, registry);
        var engine = new WorkflowEngine(registry);
        return await engine.ExecuteAsync(graph, new WorkflowServices());
    }

    [Fact]
    public async Task CurvesNode_NoParameters_IsIdentityAndPreservesPixels()
    {
        using SKBitmap input = SolidBitmap(4, 4, new SKColor(64, 96, 128, 200));
        using WorkflowExecutionResult result = await RunCurvesAsync("{}", () => input.Copy());

        SKColor pixel = result.Outputs["curves"].GetPixel(1, 1);
        Assert.Equal(new SKColor(64, 96, 128, 200), pixel);
        Assert.Contains(result.Logs, static entry => entry.Message.Contains("恒等", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CurvesNode_LumaCurve_BrightensMidtonesAndKeepsAlpha()
    {
        using SKBitmap input = SolidBitmap(4, 4, new SKColor(64, 64, 64, 200));
        using WorkflowExecutionResult result = await RunCurvesAsync(
            """{"luma":"0,0;0.5,0.75;1,1"}""",
            () => input.Copy());

        SKColor pixel = result.Outputs["curves"].GetPixel(0, 0);
        Assert.True(pixel.Red > 64, $"亮度曲线应提亮中间调，实际 {pixel.Red}");
        Assert.Equal(pixel.Red, pixel.Green);
        Assert.Equal(pixel.Green, pixel.Blue);
        Assert.Equal(200, pixel.Alpha);

        using WorkflowExecutionResult identity = await RunCurvesAsync(
            """{"luma":"0,0;1,1"}""",
            () => input.Copy());
        Assert.Equal(new SKColor(64, 64, 64, 200), identity.Outputs["curves"].GetPixel(0, 0));
    }

    [Fact]
    public async Task CurvesNode_InvalidCurveText_ReportsReadableError()
    {
        using SKBitmap input = SolidBitmap(2, 2, new SKColor(10, 20, 30, 255));
        WorkflowNodeException error = await Assert.ThrowsAsync<WorkflowNodeException>(
            () => RunCurvesAsync("""{"luma":"0,0;0,0.5;1,1"}""", () => input.Copy()));

        Assert.Contains("曲线", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CurvesNode_UnknownParameter_IsRejected()
    {
        using SKBitmap input = SolidBitmap(2, 2, new SKColor(10, 20, 30, 255));
        WorkflowNodeException error = await Assert.ThrowsAsync<WorkflowNodeException>(
            () => RunCurvesAsync("""{"typo":1}""", () => input.Copy()));

        Assert.Contains("typo", error.Message, StringComparison.Ordinal);
    }

    private static async Task<WorkflowExecutionResult> RunHslCurvesAsync(
        string paramsJson,
        Func<SKBitmap> inputFactory)
    {
        var registry = new NodeRegistry();
        registry.Register("load", () => new DelegateNode("load", inputFactory));
        registry.Register("hslCurves", static () => new HslCurvesNode());

        string json = $$$"""
            {
              "name": "hsl-curves-test",
              "nodes": [
                {"id":"load","type":"load","params":{}},
                {"id":"hsl","type":"hslCurves","params":{{{paramsJson}}}}
              ],
              "edges": [["load","hsl"]]
            }
            """;
        WorkflowGraph graph = WorkflowGraph.FromJson(json, registry);
        var engine = new WorkflowEngine(registry);
        return await engine.ExecuteAsync(graph, new WorkflowServices());
    }

    [Fact]
    public async Task HslCurvesNode_HueVsSat_DesaturatesRedAndKeepsAlpha()
    {
        using SKBitmap input = SolidBitmap(4, 4, new SKColor(255, 0, 0, 200));
        using WorkflowExecutionResult result = await RunHslCurvesAsync(
            """{"hueVsSat":"0,0;1,0.5"}""",
            () => input.Copy());

        SKColor pixel = result.Outputs["hsl"].GetPixel(1, 1);
        Assert.Equal(pixel.Red, pixel.Green);
        Assert.Equal(pixel.Green, pixel.Blue);
        Assert.Equal(200, pixel.Alpha);
    }

    [Fact]
    public void DefaultRegistry_RegistersHslCurvesNodeAndSchema()
    {
        NodeRegistry registry = NodeRegistry.CreateDefault();
        Assert.True(registry.IsRegistered("hslCurves"));
        Assert.NotNull(NodeSchemaRegistry.Find("hslCurves"));
    }

    [Fact]
    public void DefaultRegistry_RegistersCurvesNodeAndSchema()
    {
        NodeRegistry registry = NodeRegistry.CreateDefault();
        Assert.True(registry.IsRegistered("curves"));
        Assert.NotNull(NodeSchemaRegistry.Find("curves"));
    }

    [Fact]
    public void DefaultRegistry_RegistersColorAdjustNodeAndStrengthParameters()
    {
        NodeRegistry registry = NodeRegistry.CreateDefault();
        Assert.True(registry.IsRegistered("colorAdjust"));
        NodeParameterSchema? adjustSchema = NodeSchemaRegistry.Find("colorAdjust");
        Assert.NotNull(adjustSchema);
        Assert.Contains(adjustSchema!.Parameters, static parameter => parameter.Key == "strength");

        NodeParameterSchema? denoiseSchema = NodeSchemaRegistry.Find("denoise");
        Assert.NotNull(denoiseSchema);
        Assert.Contains(denoiseSchema!.Parameters, static parameter => parameter.Key == "strength");
    }

    [Fact]
    public async Task ColorAdjustNode_Neutral_IsIdentityAndPreservesPixels()
    {
        using SKBitmap input = SolidBitmap(4, 4, new SKColor(64, 96, 128, 200));
        using WorkflowExecutionResult result = await RunColorAdjustAsync("{}", () => input.Copy());

        Assert.Equal(
            new SKColor(64, 96, 128, 200),
            result.Outputs["colorAdjust"].GetPixel(1, 1));
        Assert.Contains(result.Logs, static entry => entry.Message.Contains("中性", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ColorAdjustNode_HighlightsAndStrength_ChangePixels()
    {
        using SKBitmap input = SolidBitmap(4, 4, new SKColor(180, 180, 180, 255));
        using WorkflowExecutionResult full = await RunColorAdjustAsync(
            """{"highlights":0.8,"strength":1}""",
            () => input.Copy());
        using WorkflowExecutionResult half = await RunColorAdjustAsync(
            """{"highlights":0.8,"strength":0.5}""",
            () => input.Copy());

        int fullValue = full.Outputs["colorAdjust"].GetPixel(0, 0).Red;
        int halfValue = half.Outputs["colorAdjust"].GetPixel(0, 0).Red;
        Assert.True(fullValue > halfValue, $"强度 1 应比强度 0.5 更亮：{fullValue} / {halfValue}");
        Assert.True(halfValue > 180, $"强度 0.5 应仍提亮高光，实际 {halfValue}");
    }

    [Fact]
    public void Builder_Adjustments_IncludeColorAdjustStageWithStrength()
    {
        var state = new GradeState
        {
            Adjustments = new ColorAdjustments
            {
                Highlights = -0.4f,
                Shadows = 0.2f,
                Vibrance = 0.3f,
                Clarity = 0.1f,
                Vignette = -0.25f,
                Grain = 0.05f
            },
            GlobalStrength = 0.6
        };

        GradeWorkflowPlan plan = GradeWorkflowBuilder.Build(state, "x.png");
        Assert.Equal(
            new[] { "load", "colorAdjust", "save" },
            plan.Stages.Select(static stage => stage.Type));

        GradeWorkflowStage adjust = plan.Stages[1];
        Assert.Equal(-0.4, adjust.GetDouble("highlights"), 5);
        Assert.Equal(0.2, adjust.GetDouble("shadows"), 5);
        Assert.Equal(0.3, adjust.GetDouble("vibrance"), 5);
        Assert.Equal(0.6, adjust.GetDouble("strength"), 5);
    }

    [Fact]
    public void Builder_HslCurves_IncludeStageAfterRgbCurves()
    {
        var state = new GradeState
        {
            RedCurve = "0,0;0.5,0.6;1,1",
            Hsl = new HslCurves
            {
                HueVsHue = "0,0.1;1,1",
                HueVsSat = "0,0;1,0.5"
            }
        };

        GradeWorkflowPlan plan = GradeWorkflowBuilder.Build(state, "x.png");
        Assert.Equal(
            new[] { "load", "curves", "hslCurves", "save" },
            plan.Stages.Select(static stage => stage.Type));

        GradeWorkflowStage hsl = plan.Stages[2];
        Assert.Equal("0,0.1;1,1", hsl.GetString("hueVsHue"));
        Assert.Equal("0,0;1,0.5", hsl.GetString("hueVsSat"));
        Assert.Equal(HslCurves.FactorNeutralText, hsl.GetString("hueVsLum"));
    }

    [Fact]
    public void Builder_GlobalStrength_ScalesColorAndAiStrengths()
    {
        var state = new GradeState
        {
            Primaries = new Primaries { Exposure = 1f },
            Lut = "film",
            LutStrength = 0.8,
            DenoiseEnabled = true,
            DenoiseStrength = 0.5,
            Sharpen = 2,
            UpscaleEnabled = true,
            UpscaleStrength = 0.4,
            GlobalStrength = 0.5
        };

        GradeWorkflowPlan plan = GradeWorkflowBuilder.Build(state, "x.png");
        Assert.Equal(0.5, plan.Stages.First(static s => s.Type == "colorWheels").GetDouble("exposure"), 5);
        Assert.Equal(0.4, plan.Stages.First(static s => s.Type == "lut").GetDouble("strength"), 5);
        Assert.Equal(0.25, plan.Stages.First(static s => s.Type == "denoise").GetDouble("strength"), 5);
        Assert.Equal(1.0, plan.Stages.First(static s => s.Type == "sharpen").GetDouble("amount"), 5);
        Assert.Equal(0.2, plan.Stages.First(static s => s.Type == "upscale").GetDouble("strength"), 5);
    }

    private static async Task<WorkflowExecutionResult> RunColorAdjustAsync(
        string paramsJson,
        Func<SKBitmap> inputFactory)
    {
        var registry = new NodeRegistry();
        registry.Register("load", () => new DelegateNode("load", inputFactory));
        registry.Register("colorAdjust", static () => new ColorAdjustNode());

        string json = $$$"""
            {
              "name": "color-adjust-test",
              "nodes": [
                {"id":"load","type":"load","params":{}},
                {"id":"colorAdjust","type":"colorAdjust","params":{{{paramsJson}}}}
              ],
              "edges": [["load","colorAdjust"]]
            }
            """;
        WorkflowGraph graph = WorkflowGraph.FromJson(json, registry);
        var engine = new WorkflowEngine(registry);
        return await engine.ExecuteAsync(graph, new WorkflowServices());
    }

    [Fact]
    public void Builder_NeutralState_ProducesLoadAndSaveOnly_WithDefaultName()
    {
        GradeWorkflowPlan plan = GradeWorkflowBuilder.Build(new GradeState(), @"D:\photos\DSC001.JPG");

        Assert.Equal("手动调色 · DSC001", plan.Name);
        Assert.Equal(new[] { "load", "save" }, plan.Stages.Select(static stage => stage.Type));
        GradeWorkflowStage save = plan.Stages[^1];
        Assert.Equal("jpeg", save.GetString("format"));
        Assert.Equal("_graded", save.GetString("suffix"));
        Assert.Equal(string.Empty, save.GetString("directory"));
    }

    [Fact]
    public void Builder_NonNeutralState_MapsStagesInContractOrder()
    {
        var state = new GradeState
        {
            Primaries = new Primaries
            {
                Exposure = 0.7f,
                Contrast = -0.2f,
                Pivot = 0.45f,
                Temperature = 0.3f,
                Tint = -0.1f,
                Saturation = 0.2f,
                HueDegrees = 12f
            },
            Wheels = new ColorWheels
            {
                Lift = new ColorWheelValue(0.2f, -0.1f, 0.05f, 0.1f)
            },
            LumaCurve = "0,0;0.5,0.6;1,1",
            Lut = "film",
            LutStrength = 0.6,
            DenoiseEnabled = true,
            Sharpen = 1.5,
            UpscaleEnabled = true,
            UpscaleScale = 2
        };

        GradeWorkflowPlan plan = GradeWorkflowBuilder.Build(state, "portrait.png");
        Assert.Equal(
            new[] { "load", "colorWheels", "curves", "lut", "denoise", "sharpen", "upscale", "save" },
            plan.Stages.Select(static stage => stage.Type));

        GradeWorkflowStage wheels = plan.Stages[1];
        Assert.Equal(0.7, wheels.GetDouble("exposure"), 5);
        Assert.Equal(-0.2, wheels.GetDouble("contrast"), 5);
        Assert.Equal(0.45, wheels.GetDouble("pivot"), 5);
        Assert.Equal(0.2, wheels.GetDouble("liftR"), 5);
        Assert.Equal(-0.1, wheels.GetDouble("liftG"), 5);
        Assert.Equal(0.05, wheels.GetDouble("liftB"), 5);
        Assert.Equal(12, wheels.GetDouble("hue"), 5);

        GradeWorkflowStage curves = plan.Stages[2];
        Assert.Equal("0,0;0.5,0.6;1,1", curves.GetString("luma"));
        Assert.Equal(CurveText.IdentityText, curves.GetString("red"));

        GradeWorkflowStage lut = plan.Stages[3];
        Assert.Equal("film", lut.GetString("lut"));
        Assert.Equal(0.6, lut.GetDouble("strength"), 5);

        GradeWorkflowStage denoise = plan.Stages[4];
        Assert.Equal("nafnet-denoise-sidd-w64", denoise.GetString("model"));

        GradeWorkflowStage sharpen = plan.Stages[5];
        Assert.Equal(1.5, sharpen.GetDouble("amount"), 5);

        GradeWorkflowStage upscale = plan.Stages[6];
        Assert.Equal("heart-4x-otf-gan-fp32", upscale.GetString("model"));
        Assert.Equal(2, upscale.GetDouble("scale"), 5);
        Assert.True(upscale.Parameters["preferCuda"].GetBoolean());
    }

    [Fact]
    public void Builder_OmitsNeutralStages()
    {
        var state = new GradeState
        {
            Lut = "film",
            LutStrength = 0,
            Sharpen = 0,
            DenoiseEnabled = false,
            UpscaleEnabled = false,
            LumaCurve = CurveText.IdentityText,
            RedCurve = CurveText.IdentityText,
            GreenCurve = CurveText.IdentityText,
            BlueCurve = CurveText.IdentityText
        };

        GradeWorkflowPlan plan = GradeWorkflowBuilder.Build(state, "x.png");
        Assert.Equal(new[] { "load", "save" }, plan.Stages.Select(static stage => stage.Type));
    }

    [Fact]
    public void Builder_RedCurveOnly_IncludesCurvesStage()
    {
        var state = new GradeState { RedCurve = "0,0;1,0.8" };
        GradeWorkflowPlan plan = GradeWorkflowBuilder.Build(state, "x.png");

        Assert.Contains(plan.Stages, static stage => stage.Type == "curves");
        GradeWorkflowStage curves = plan.Stages.First(static stage => stage.Type == "curves");
        Assert.Equal("0,0;1,0.8", curves.GetString("red"));
        Assert.Equal(CurveText.IdentityText, curves.GetString("luma"));
    }

    [Fact]
    public void Builder_NameFromPathAndFallback()
    {
        Assert.Equal("手动调色 · 未命名", GradeWorkflowBuilder.BuildName(null));
        Assert.Equal("手动调色 · 未命名", GradeWorkflowBuilder.BuildName("   "));
        Assert.Equal("手动调色 · 假期", GradeWorkflowBuilder.BuildName(@"C:\a\b\假期.jpeg"));

        string longName = GradeWorkflowBuilder.BuildName(new string('a', 200) + ".png");
        Assert.True(longName.Length <= 120);
    }

    [Fact]
    public void PreviewRenderer_GlobalStrengthZero_ReturnsOriginal()
    {
        byte[] original =
        [
            10, 20, 30, 255,
            40, 50, 60, 128,
            70, 80, 90, 0,
            100, 110, 120, 255
        ];
        var state = new GradeState
        {
            Primaries = new Primaries { Exposure = 2f, Saturation = 0.5f },
            GlobalStrength = 0
        };

        byte[] rendered = GradePreviewRenderer.Render(original, 2, 2, state);
        Assert.Equal(original, rendered);
    }

    [Fact]
    public void PreviewRenderer_Exposure_BrightensAndKeepsAlpha()
    {
        byte[] original = new byte[4 * 4 * 4];
        for (int i = 0; i < 4 * 4; i++)
        {
            int offset = i * 4;
            original[offset] = 64;
            original[offset + 1] = 64;
            original[offset + 2] = 64;
            original[offset + 3] = 200;
        }

        byte[] rendered = GradePreviewRenderer.Render(
            original, 4, 4, new GradeState { Primaries = new Primaries { Exposure = 1f } });

        Assert.True(rendered[0] > 64);
        Assert.Equal(200, rendered[3]);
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
