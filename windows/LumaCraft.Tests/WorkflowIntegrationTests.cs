using System.Text.Json;
using LumaCraft.Core.Imaging;
using LumaCraft.Core.Workflow;
using SkiaSharp;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>使用真实节点（不含 ONNX 推理）跑通工作流链路，验证节点、引擎与编解码协作。</summary>
public sealed class WorkflowIntegrationTests
{
    private static string CreateInputPng(TempDirectory temp, int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(120, 80, 40, 255));
        }

        string path = Path.Combine(temp.Path, "input.png");
        SkiaImageCodec.Save(bitmap, path);
        return path;
    }

    [Fact]
    public async Task FilmLookChain_LoadLutSave_ProducesRealFile()
    {
        using var temp = new TempDirectory();
        string inputPath = CreateInputPng(temp, 4, 4);

        string json = ("""
            {
              "name": "胶片集成测试",
              "nodes": [
                {"id":"load","type":"load","params":{"path":__INPUT_JSON__}},
                {"id":"lut","type":"lut","params":{"lut":"film","strength":0.8}},
                {"id":"save","type":"save","params":{"format":"png","suffix":"_film","overwrite":true,"directory":__DIR_JSON__}}
              ],
              "edges": [["load","lut"],["lut","save"]]
            }
            """)
            .Replace("__INPUT_JSON__", JsonSerializer.Serialize(inputPath), StringComparison.Ordinal)
            .Replace("__DIR_JSON__", JsonSerializer.Serialize(temp.Path), StringComparison.Ordinal);

        NodeRegistry registry = NodeRegistry.CreateDefault();
        WorkflowGraph graph = WorkflowGraph.FromJson(json, registry);
        var engine = new WorkflowEngine(registry);

        using WorkflowExecutionResult result = await engine.ExecuteAsync(graph);

        Assert.Single(result.SavedFiles);
        Assert.True(File.Exists(result.SavedFiles[0]));
        Assert.EndsWith("input_film.png", result.SavedFiles[0], StringComparison.OrdinalIgnoreCase);

        using SKBitmap output = SkiaImageCodec.DecodeFile(result.SavedFiles[0]);
        Assert.Equal(4, output.Width);
        Assert.Equal(4, output.Height);
        Assert.Equal(255, output.GetPixel(0, 0).Alpha);
    }

    [Fact]
    public async Task ModelAi_LargeImageDownscalesTo1KAndForcesLosslessPng()
    {
        using var temp = new TempDirectory();
        string inputPath = CreateInputPng(temp, 2048, 1024);

        string json = ("""
            {
              "name": "AI 降采样大图测试",
              "nodes": [
                {"id":"load","type":"load","params":{"path":__INPUT_JSON__}},
                {"id":"prep","type":"modelAi","params":{"maxEdge":1024,"lossless":true}},
                {"id":"save","type":"save","params":{"format":"jpeg","suffix":"_model","overwrite":true,"directory":__DIR_JSON__}}
              ],
              "edges": [["load","prep"],["prep","save"]]
            }
            """)
            .Replace("__INPUT_JSON__", JsonSerializer.Serialize(inputPath), StringComparison.Ordinal)
            .Replace("__DIR_JSON__", JsonSerializer.Serialize(temp.Path), StringComparison.Ordinal);

        NodeRegistry registry = NodeRegistry.CreateDefault();
        WorkflowGraph graph = WorkflowGraph.FromJson(json, registry);
        var engine = new WorkflowEngine(registry);
        using WorkflowExecutionResult result = await engine.ExecuteAsync(graph);

        Assert.Single(result.SavedFiles);
        Assert.EndsWith("input_model.png", result.SavedFiles[0], StringComparison.OrdinalIgnoreCase);
        using SKBitmap output = SkiaImageCodec.DecodeFile(result.SavedFiles[0]);
        Assert.Equal(1024, output.Width);
        Assert.Equal(512, output.Height);
    }

    [Fact]
    public async Task ModelAi_SmallImageSkipsResize()
    {
        using var temp = new TempDirectory();
        string inputPath = CreateInputPng(temp, 640, 480);

        string json = ("""
            {
              "name": "AI 降采样小图测试",
              "nodes": [
                {"id":"load","type":"load","params":{"path":__INPUT_JSON__}},
                {"id":"prep","type":"modelAi","params":{"maxEdge":1024,"lossless":true}},
                {"id":"save","type":"save","params":{"format":"png","suffix":"_skip","overwrite":true,"directory":__DIR_JSON__}}
              ],
              "edges": [["load","prep"],["prep","save"]]
            }
            """)
            .Replace("__INPUT_JSON__", JsonSerializer.Serialize(inputPath), StringComparison.Ordinal)
            .Replace("__DIR_JSON__", JsonSerializer.Serialize(temp.Path), StringComparison.Ordinal);

        NodeRegistry registry = NodeRegistry.CreateDefault();
        WorkflowGraph graph = WorkflowGraph.FromJson(json, registry);
        var engine = new WorkflowEngine(registry);
        using WorkflowExecutionResult result = await engine.ExecuteAsync(graph);

        Assert.Single(result.SavedFiles);
        using SKBitmap output = SkiaImageCodec.DecodeFile(result.SavedFiles[0]);
        Assert.Equal(640, output.Width);
        Assert.Equal(480, output.Height);
        Assert.Contains(result.Logs, static entry => entry.Message.Contains("跳过缩放", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ModelAi_ResolutionInputControlsOutputSize()
    {
        using var temp = new TempDirectory();
        string inputPath = CreateInputPng(temp, 3000, 1500);

        static async Task<(int Width, int Height)> RunAsync(
            string resolution,
            string suffix,
            string directory,
            string input)
        {
            string json = ("""
                {
                  "name": "AI 降采样分辨率测试",
                  "nodes": [
                    {"id":"load","type":"load","params":{"path":__INPUT_JSON__}},
                    {"id":"prep","type":"modelAi","params":{"resolution":__RES__,"lossless":false}},
                    {"id":"save","type":"save","params":{"format":"png","suffix":"___SUFFIX__","overwrite":true,"directory":__DIR_JSON__}}
                  ],
                  "edges": [["load","prep"],["prep","save"]]
                }
                """)
                .Replace("__INPUT_JSON__", JsonSerializer.Serialize(input), StringComparison.Ordinal)
                .Replace("__DIR_JSON__", JsonSerializer.Serialize(directory), StringComparison.Ordinal)
                .Replace("__RES__", resolution, StringComparison.Ordinal)
                .Replace("__SUFFIX__", suffix, StringComparison.Ordinal);

            NodeRegistry registry = NodeRegistry.CreateDefault();
            WorkflowGraph graph = WorkflowGraph.FromJson(json, registry);
            var engine = new WorkflowEngine(registry);
            using WorkflowExecutionResult result = await engine.ExecuteAsync(graph);
            using SKBitmap output = SkiaImageCodec.DecodeFile(Assert.Single(result.SavedFiles));
            return (output.Width, output.Height);
        }

        Assert.Equal((1440, 720), await RunAsync("\"720p\"", "_720p", temp.Path, inputPath));
        Assert.Equal((1024, 512), await RunAsync("\"1K\"", "_1k", temp.Path, inputPath));
        Assert.Equal((2048, 1024), await RunAsync("\"2K\"", "_2k", temp.Path, inputPath));
        Assert.Equal((1200, 600), await RunAsync("\"1200\"", "_1200", temp.Path, inputPath));
    }

    [Fact]
    public async Task ModelAi_WorksMidChain()
    {
        using var temp = new TempDirectory();
        string inputPath = CreateInputPng(temp, 2048, 1024);

        // AI 降采样位于 LUT 与锐化之间，仍然只降采样一次并继续后续节点。
        string json = ("""
            {
              "name": "AI 降采样链中插入测试",
              "nodes": [
                {"id":"load","type":"load","params":{"path":__INPUT_JSON__}},
                {"id":"lut","type":"lut","params":{"lut":"film","strength":0.5}},
                {"id":"prep","type":"modelAi","params":{"maxEdge":1024,"lossless":true}},
                {"id":"sharpen","type":"sharpen","params":{"amount":0.5}},
                {"id":"save","type":"save","params":{"format":"jpeg","quality":80,"suffix":"_mid","overwrite":true,"directory":__DIR_JSON__}}
              ],
              "edges": [["load","lut"],["lut","prep"],["prep","sharpen"],["sharpen","save"]]
            }
            """)
            .Replace("__INPUT_JSON__", JsonSerializer.Serialize(inputPath), StringComparison.Ordinal)
            .Replace("__DIR_JSON__", JsonSerializer.Serialize(temp.Path), StringComparison.Ordinal);

        NodeRegistry registry = NodeRegistry.CreateDefault();
        WorkflowGraph graph = WorkflowGraph.FromJson(json, registry);
        var engine = new WorkflowEngine(registry);
        using WorkflowExecutionResult result = await engine.ExecuteAsync(graph);

        Assert.Single(result.SavedFiles);
        Assert.EndsWith("input_mid.png", result.SavedFiles[0], StringComparison.OrdinalIgnoreCase);
        using SKBitmap output = SkiaImageCodec.DecodeFile(result.SavedFiles[0]);
        Assert.Equal(1024, output.Width);
        Assert.Equal(512, output.Height);
    }

    [Fact]
    public async Task LosslessCompress_ForcesFinalPngWithoutColorLoss()
    {
        using var temp = new TempDirectory();
        string inputPath = CreateInputPng(temp, 4, 4);

        string json = ("""
            {
              "name": "无损压缩测试",
              "nodes": [
                {"id":"load","type":"load","params":{"path":__INPUT_JSON__}},
                {"id":"compress","type":"compress","params":{"format":"jpeg","quality":60,"lossless":true}},
                {"id":"save","type":"save","params":{"format":"jpeg","quality":60,"suffix":"_lossless","overwrite":true,"directory":__DIR_JSON__}}
              ],
              "edges": [["load","compress"],["compress","save"]]
            }
            """)
            .Replace("__INPUT_JSON__", JsonSerializer.Serialize(inputPath), StringComparison.Ordinal)
            .Replace("__DIR_JSON__", JsonSerializer.Serialize(temp.Path), StringComparison.Ordinal);

        NodeRegistry registry = NodeRegistry.CreateDefault();
        WorkflowGraph graph = WorkflowGraph.FromJson(json, registry);
        var engine = new WorkflowEngine(registry);

        using WorkflowExecutionResult result = await engine.ExecuteAsync(graph);

        Assert.Single(result.SavedFiles);
        Assert.EndsWith("input_lossless.png", result.SavedFiles[0], StringComparison.OrdinalIgnoreCase);
        using SKBitmap output = SkiaImageCodec.DecodeFile(result.SavedFiles[0]);
        SKColor pixel = output.GetPixel(0, 0);
        Assert.Equal(120, pixel.Red);
        Assert.Equal(80, pixel.Green);
        Assert.Equal(40, pixel.Blue);
        Assert.Equal(255, pixel.Alpha);
    }

    [Fact]
    public async Task CropNode_CropsImageByFractions()
    {
        using var temp = new TempDirectory();
        string inputPath = CreateInputPng(temp, 4, 4);

        string json = ("""
            {
              "name": "裁切测试",
              "nodes": [
                {"id":"load","type":"load","params":{"path":__INPUT_JSON__}},
                {"id":"crop","type":"crop","params":{"x":0.5,"y":0.5,"width":0.5,"height":0.5}},
                {"id":"save","type":"save","params":{"format":"png","suffix":"_crop","overwrite":true,"directory":__DIR_JSON__}}
              ],
              "edges": [["load","crop"],["crop","save"]]
            }
            """)
            .Replace("__INPUT_JSON__", JsonSerializer.Serialize(inputPath), StringComparison.Ordinal)
            .Replace("__DIR_JSON__", JsonSerializer.Serialize(temp.Path), StringComparison.Ordinal);

        NodeRegistry registry = NodeRegistry.CreateDefault();
        WorkflowGraph graph = WorkflowGraph.FromJson(json, registry);
        var engine = new WorkflowEngine(registry);
        using WorkflowExecutionResult result = await engine.ExecuteAsync(graph);

        using SKBitmap output = SkiaImageCodec.DecodeFile(Assert.Single(result.SavedFiles));
        Assert.Equal(2, output.Width);
        Assert.Equal(2, output.Height);
    }

    [Fact]
    public async Task ResizeSharpenChain_AdjustsDimensionsAndSaves()
    {
        using var temp = new TempDirectory();
        string inputPath = CreateInputPng(temp, 4, 4);

        string json = ("""
            {
              "name": "缩放锐化集成测试",
              "nodes": [
                {"id":"load","type":"load","params":{"path":__INPUT_JSON__}},
                {"id":"resize","type":"resize","params":{"width":8,"height":8}},
                {"id":"sharpen","type":"sharpen","params":{"amount":1.0}},
                {"id":"save","type":"save","params":{"format":"png","suffix":"_large","overwrite":true,"directory":__DIR_JSON__}}
              ],
              "edges": [["load","resize"],["resize","sharpen"],["sharpen","save"]]
            }
            """)
            .Replace("__INPUT_JSON__", JsonSerializer.Serialize(inputPath), StringComparison.Ordinal)
            .Replace("__DIR_JSON__", JsonSerializer.Serialize(temp.Path), StringComparison.Ordinal);

        NodeRegistry registry = NodeRegistry.CreateDefault();
        WorkflowGraph graph = WorkflowGraph.FromJson(json, registry);
        var engine = new WorkflowEngine(registry);

        using WorkflowExecutionResult result = await engine.ExecuteAsync(graph);

        Assert.Single(result.SavedFiles);
        using SKBitmap output = SkiaImageCodec.DecodeFile(result.SavedFiles[0]);
        Assert.Equal(8, output.Width);
        Assert.Equal(8, output.Height);
    }

    [Fact]
    public async Task LoadNode_MissingPath_ReportsReadableError()
    {
        string json = """
            {
              "name": "缺少输入路径",
              "nodes": [
                {"id":"load","type":"load","params":{}},
                {"id":"save","type":"save","params":{"format":"png"}}
              ],
              "edges": [["load","save"]]
            }
            """;

        NodeRegistry registry = NodeRegistry.CreateDefault();
        WorkflowGraph graph = WorkflowGraph.FromJson(json, registry);
        var engine = new WorkflowEngine(registry);

        WorkflowNodeException ex = await Assert.ThrowsAsync<WorkflowNodeException>(
            () => engine.ExecuteAsync(graph));

        Assert.Equal("load", ex.NodeId);
        Assert.Contains("path", ex.Message);
    }
}
