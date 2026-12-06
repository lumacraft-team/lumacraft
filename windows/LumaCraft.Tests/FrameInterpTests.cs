using LumaCraft.Core.Ffmpeg;
using LumaCraft.Core.Video;
using LumaCraft.Core.Workflow;
using LumaCraft.Core.Workflow.Nodes;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace LumaCraft.Tests;

public sealed class FrameInterpTests
{
    private readonly ITestOutputHelper _output;

    public FrameInterpTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task ImageInput_SkipsInterpolation()
    {
        var registry = new NodeRegistry();
        registry.Register("load", static () => new LoadStub());
        registry.Register("frameInterp", static () => new FrameInterpNode());
        const string json = """
            {
              "name": "skip-test",
              "nodes": [
                {"id":"load","type":"load","params":{}},
                {"id":"interp","type":"frameInterp","params":{"multiplier":"2"}}
              ],
              "edges": [["load","interp"]]
            }
            """;
        WorkflowGraph graph = WorkflowGraph.FromJson(json, registry);
        var engine = new WorkflowEngine(registry);
        using WorkflowExecutionResult result = await engine.ExecuteAsync(
            graph, new WorkflowServices());
        Assert.Contains(
            result.Logs,
            entry => entry.Message.Contains("跳过补帧", StringComparison.Ordinal));
        _output.WriteLine(string.Join("\n", result.Logs.Select(l => l.Message)));
    }

    [Fact]
    public async Task VideoInput_DoublesFrames()
    {
        string ffmpeg = @"D:\softwares\ffmpeg\bin\ffmpeg.exe";
        string input = @"D:\AI\ICT\.buildtools\test_video.mp4";
        string rife = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LumaCraft", "models", "rife-v425-lite", "rife_v425lite.onnx");
        if (!File.Exists(ffmpeg) || !File.Exists(input) || !File.Exists(rife))
        {
            return;
        }

        const string json = """
            {
              "name": "interp-video",
              "nodes": [
                {"id":"load","type":"load","params":{}},
                {"id":"interp","type":"frameInterp","params":{"multiplier":"2","preferCuda":true}},
                {"id":"save","type":"save","params":{}}
              ],
              "edges": [["load","interp"],["interp","save"]]
            }
            """;
        NodeRegistry registry = NodeRegistry.CreateDefault();
        WorkflowGraph graph = WorkflowGraph.FromJson(json, registry);
        using var temp = new TempDirectory();
        string output = Path.Combine(temp.Path, "out.mp4");
        var logs = new List<string>();
        var processor = new VideoWorkflowProcessor(registry, new FfmpegService(ffmpeg));
        VideoProcessingResult result = await processor.ProcessAsync(
            graph,
            input,
            output,
            new WorkflowServices { ModelPathResolver = id => id == "rife-v425-lite" ? rife : null },
            new VideoProcessingOptions
            {
                Fps = 5,
                Width = 320,
                DurationSeconds = 0.4,
                MaxParallelFrames = 2,
                Preset = "ultrafast",
                Crf = 28
            },
            log: m => logs.Add(m));

        VideoSourceInfo info = await VideoProbe.ProbeAsync(ffmpeg, output);
        _output.WriteLine(string.Join("\n", logs));
        _output.WriteLine($"frames={result.FrameCount} fps={result.Fps} out={info.Width}x{info.Height}@{info.Fps}");
        Assert.Equal(3, result.FrameCount);
        Assert.Equal(10, result.Fps, 1);
        Assert.Equal(320, info.Width);
        Assert.Equal(180, info.Height);
    }

    private sealed class LoadStub : IWorkflowNode
    {
        public string Type => "load";

        public Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
        {
            var bitmap = new SKBitmap(4, 4);
            using (var canvas = new SKCanvas(bitmap))
            {
                canvas.Clear(new SKColor(64, 96, 128, 255));
            }
            return Task.FromResult(bitmap);
        }
    }
}
