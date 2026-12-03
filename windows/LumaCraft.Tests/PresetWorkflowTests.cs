using LumaCraft.Core.Workflow;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>验证仓库内预设工作流可被真实节点注册表解析，避免 JSON 与节点参数漂移。</summary>
public sealed class PresetWorkflowTests
{
    [Theory]
    [InlineData("quick-enhance.json")]
    [InlineData("film-look.json")]
    [InlineData("print-4k.json")]
    [InlineData("portrait-enhance.json")]
    [InlineData("landscape-hdr.json")]
    [InlineData("document-ocr.json")]
    [InlineData("watermark-clean-2x.json")]
    public void Preset_LoadsAndValidatesAgainstDefaultRegistry(string fileName)
    {
        string path = Path.Combine(TestData.WorkflowsDirectory, fileName);
        Assert.True(File.Exists(path), $"缺少预设工作流：{path}");

        NodeRegistry registry = NodeRegistry.CreateDefault();
        WorkflowGraph graph = WorkflowGraph.LoadFile(path, registry);

        Assert.NotEmpty(graph.Name);
        Assert.True(graph.Nodes.Count >= 3, "预设至少包含 load + 处理 + save。");
        Assert.Equal(graph.Nodes.Count - 1, graph.Edges.Count);
        Assert.Contains(graph.Nodes, static n => n.Type == "load");
        Assert.Equal("save", graph.Nodes[^1].Type);
    }

    [Fact]
    public void QuickEnhance_UsesUpscale4xAndSharpen()
    {
        WorkflowGraph graph = WorkflowGraph.LoadFile(
            Path.Combine(TestData.WorkflowsDirectory, "quick-enhance.json"),
            NodeRegistry.CreateDefault());

        WorkflowNodeDefinition upscale = Assert.Single(graph.Nodes, static n => n.Type == "upscale");
        Assert.Equal(4, upscale.Parameters["scale"].GetInt32());
        Assert.Equal("realesrgan-x4plus-fp16", upscale.Parameters["model"].GetString());

        WorkflowNodeDefinition sharpen = Assert.Single(graph.Nodes, static n => n.Type == "sharpen");
        Assert.Equal(0.8, sharpen.Parameters["amount"].GetDouble(), 5);
    }

    [Fact]
    public void FilmLook_UsesFilmPresetAt85Percent()
    {
        WorkflowGraph graph = WorkflowGraph.LoadFile(
            Path.Combine(TestData.WorkflowsDirectory, "film-look.json"),
            NodeRegistry.CreateDefault());

        WorkflowNodeDefinition lut = Assert.Single(graph.Nodes, static n => n.Type == "lut");
        Assert.Equal("film", lut.Parameters["lut"].GetString());
        Assert.Equal(0.85, lut.Parameters["strength"].GetDouble(), 5);
    }

    [Fact]
    public void Print4k_UsesTealOrangeAt40PercentAfterUpscale()
    {
        WorkflowGraph graph = WorkflowGraph.LoadFile(
            Path.Combine(TestData.WorkflowsDirectory, "print-4k.json"),
            NodeRegistry.CreateDefault());

        WorkflowNodeDefinition lut = Assert.Single(graph.Nodes, static n => n.Type == "lut");
        Assert.Equal("teal-orange", lut.Parameters["lut"].GetString());
        Assert.Equal(0.4, lut.Parameters["strength"].GetDouble(), 5);
        Assert.Contains(graph.Edges, static e => e.From == "upscale" && e.To == "lut");
    }

    [Fact]
    public void Preset_ToJsonRoundTripRemainsValid()
    {
        WorkflowGraph graph = WorkflowGraph.LoadFile(
            Path.Combine(TestData.WorkflowsDirectory, "quick-enhance.json"),
            NodeRegistry.CreateDefault());

        WorkflowGraph roundTripped = WorkflowGraph.FromJson(graph.ToJson(), NodeRegistry.CreateDefault());
        Assert.Equal(graph.Nodes.Count, roundTripped.Nodes.Count);
        Assert.Equal(graph.Edges.Count, roundTripped.Edges.Count);
    }
}
