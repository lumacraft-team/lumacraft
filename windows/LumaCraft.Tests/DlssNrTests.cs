using LumaCraft.Core.Experimental;
using LumaCraft.Core.Imaging;
using LumaCraft.Core.Workflow;
using LumaCraft.Core.Workflow.Nodes;
using SkiaSharp;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>实验性 DLSS NR：外部进程参数/超时/取消/stderr/退出码/输出校验，以及节点 3 层上限。</summary>
public sealed class DlssNrTests
{
    private static string CreateFakeExecutable(TempDirectory temp)
    {
        string path = Path.Combine(temp.Path, DlssNrExternalTool.ExecutableName);
        File.WriteAllText(path, "fake-exe");
        return path;
    }

    private static string CreateInputImage(TempDirectory temp, string name = "照片 输入.png")
    {
        string path = Path.Combine(temp.Path, name);
        using SKBitmap bitmap = TestData.CreateTinyBitmap(4, 4);
        SkiaImageCodec.Save(bitmap, path, ImageFileFormat.Png);
        return path;
    }

    private static DlssNrImageRequest CreateImageRequest(TempDirectory temp, string inputPath)
    {
        return new DlssNrImageRequest
        {
            InputPath = inputPath,
            OutputDirectory = Path.Combine(temp.Path, "输出 目录"),
            Scale = 2,
            OverwriteExisting = true
        };
    }

    [Fact]
    public void BuildArguments_ChineseAndSpacePaths_StaySingleElements()
    {
        const string input = @"D:\素材 目录\照片 输入.png";
        const string output = @"D:\输出 目录";

        IReadOnlyList<string> arguments = DlssNrExternalTool.BuildArguments(
            input, output, scale: 2, keepOriginal: true, produceDiff: true);

        Assert.Equal("--nr-run", arguments[0]);
        Assert.Equal("--in", arguments[1]);
        Assert.Equal(input, arguments[2]);
        Assert.Equal("--out", arguments[3]);
        Assert.Equal(output, arguments[4]);
        Assert.Contains("--nr-scale", arguments);
        Assert.Contains("2", arguments);
        Assert.Contains("--nr-orig", arguments);
        Assert.Contains("--nr-diff", arguments);

        string display = DlssNrExternalTool.FormatArgumentsForLog(arguments);
        Assert.Contains("\"" + input + "\"", display);
        Assert.Contains("\"" + output + "\"", display);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void BuildArguments_InvalidScale_Throws(int scale)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            DlssNrExternalTool.BuildArguments("in.png", "out", scale, false, false));
    }

    [Fact]
    public async Task RunImageFilterAsync_NotConfigured_ReturnsFailureWithGuidance()
    {
        using var temp = new TempDirectory();
        var tool = new DlssNrExternalTool(null);

        DlssNrResult result = await tool.RunImageFilterAsync(
            CreateImageRequest(temp, Path.Combine(temp.Path, "missing.png")));

        Assert.False(result.Success);
        Assert.True(result.FallbackToOriginal);
        Assert.Contains("video2dlssnr", result.Error);
        Assert.Contains("不打包", result.Error);
    }

    [Fact]
    public async Task RunImageFilterAsync_ExecutableMissing_ReturnsFailure()
    {
        using var temp = new TempDirectory();
        var tool = new DlssNrExternalTool(Path.Combine(temp.Path, "missing-video2dlssnr.exe"));

        DlssNrResult result = await tool.RunImageFilterAsync(
            CreateImageRequest(temp, Path.Combine(temp.Path, "missing.png")));

        Assert.False(result.Success);
        Assert.Contains("不存在", result.Error);
    }

    [Fact]
    public async Task RunImageFilterAsync_Success_MovesExpectedOutputAndCleansTemp()
    {
        using var temp = new TempDirectory();
        string executable = CreateFakeExecutable(temp);
        string input = CreateInputImage(temp);
        var options = new DlssNrToolOptions
        {
            Timeout = TimeSpan.FromSeconds(30),
            ProcessRunner = (invocation, _, _) =>
            {
                Directory.CreateDirectory(invocation.TemporaryOutputDirectory);
                string output = Path.Combine(
                    invocation.TemporaryOutputDirectory, invocation.ExpectedOutputFileName);
                using SKBitmap bitmap = TestData.CreateTinyBitmap(8, 8);
                SkiaImageCodec.Save(bitmap, output, ImageFileFormat.Png);
                return Task.FromResult(new DlssNrProcessOutcome(0, "ok", string.Empty));
            }
        };
        var tool = new DlssNrExternalTool(executable, options);

        DlssNrResult result = await tool.RunImageFilterAsync(CreateImageRequest(temp, input));

        Assert.True(result.Success, result.Error);
        Assert.NotNull(result.OutputPath);
        Assert.Equal("照片 输入_nr.png", Path.GetFileName(result.OutputPath));
        Assert.True(File.Exists(result.OutputPath));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(result.OutputPath)!, ".dlssnr-*"));
    }

    [Fact]
    public async Task RunImageFilterAsync_NonZeroExit_ReportsStderrTail()
    {
        using var temp = new TempDirectory();
        string executable = CreateFakeExecutable(temp);
        string input = CreateInputImage(temp);
        var options = new DlssNrToolOptions
        {
            Timeout = TimeSpan.FromSeconds(30),
            ProcessRunner = (_, _, _) => Task.FromResult(
                new DlssNrProcessOutcome(2, string.Empty, "NGX driver 616.56 required\nfailed"))
        };
        var tool = new DlssNrExternalTool(executable, options);

        DlssNrResult result = await tool.RunImageFilterAsync(CreateImageRequest(temp, input));

        Assert.False(result.Success);
        Assert.Equal(2, result.ExitCode);
        Assert.Contains("退出码 2", result.Error);
        Assert.Contains("616.56", result.Error);
        Assert.Contains(result.StderrTail, static line => line.Contains("NGX", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunImageFilterAsync_MissingOutput_ReturnsFailure()
    {
        using var temp = new TempDirectory();
        string executable = CreateFakeExecutable(temp);
        string input = CreateInputImage(temp);
        var options = new DlssNrToolOptions
        {
            Timeout = TimeSpan.FromSeconds(30),
            ProcessRunner = (_, _, _) => Task.FromResult(
                new DlssNrProcessOutcome(0, string.Empty, string.Empty))
        };
        var tool = new DlssNrExternalTool(executable, options);

        DlssNrResult result = await tool.RunImageFilterAsync(CreateImageRequest(temp, input));

        Assert.False(result.Success);
        Assert.Contains("未生成预期输出文件", result.Error);
    }

    [Fact]
    public async Task RunImageFilterAsync_CorruptedOutput_ReturnsFailure()
    {
        using var temp = new TempDirectory();
        string executable = CreateFakeExecutable(temp);
        string input = CreateInputImage(temp);
        var options = new DlssNrToolOptions
        {
            Timeout = TimeSpan.FromSeconds(30),
            ProcessRunner = (invocation, _, _) =>
            {
                Directory.CreateDirectory(invocation.TemporaryOutputDirectory);
                File.WriteAllText(
                    Path.Combine(invocation.TemporaryOutputDirectory, invocation.ExpectedOutputFileName),
                    "not-a-png");
                return Task.FromResult(new DlssNrProcessOutcome(0, string.Empty, string.Empty));
            }
        };
        var tool = new DlssNrExternalTool(executable, options);

        DlssNrResult result = await tool.RunImageFilterAsync(CreateImageRequest(temp, input));

        Assert.False(result.Success);
        Assert.Contains("损坏", result.Error);
    }

    [Fact]
    public async Task RunImageFilterAsync_PreexistingOutputWithoutOverwrite_ReturnsFailure()
    {
        using var temp = new TempDirectory();
        string executable = CreateFakeExecutable(temp);
        string input = CreateInputImage(temp);
        string outputDirectory = Path.Combine(temp.Path, "输出 目录");
        Directory.CreateDirectory(outputDirectory);
        string existing = Path.Combine(outputDirectory, "照片 输入_nr.png");
        File.WriteAllBytes(existing, [1, 2, 3]);

        bool runnerCalled = false;
        var options = new DlssNrToolOptions
        {
            Timeout = TimeSpan.FromSeconds(30),
            ProcessRunner = (_, _, _) =>
            {
                runnerCalled = true;
                return Task.FromResult(new DlssNrProcessOutcome(0, string.Empty, string.Empty));
            }
        };
        var tool = new DlssNrExternalTool(executable, options);

        var request = CreateImageRequest(temp, input);
        request = new DlssNrImageRequest
        {
            InputPath = request.InputPath,
            OutputDirectory = request.OutputDirectory,
            Scale = request.Scale,
            OverwriteExisting = false
        };

        DlssNrResult result = await tool.RunImageFilterAsync(request);

        Assert.False(result.Success);
        Assert.Contains("已存在", result.Error);
        Assert.False(runnerCalled);
    }

    [Fact]
    public async Task RunImageFilterAsync_Timeout_ReturnsTimedOutFallback()
    {
        using var temp = new TempDirectory();
        string executable = CreateFakeExecutable(temp);
        string input = CreateInputImage(temp);
        var options = new DlssNrToolOptions
        {
            Timeout = TimeSpan.FromSeconds(1),
            ProcessRunner = async (_, _, cancellationToken) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new DlssNrProcessOutcome(0, string.Empty, string.Empty);
            }
        };
        var tool = new DlssNrExternalTool(executable, options);

        DlssNrResult result = await tool.RunImageFilterAsync(CreateImageRequest(temp, input));

        Assert.False(result.Success);
        Assert.True(result.TimedOut);
        Assert.Contains("超时", result.Error);
        Assert.Empty(Directory.GetDirectories(
            Path.Combine(temp.Path, "输出 目录"), ".dlssnr-*"));
    }

    [Fact]
    public async Task RunImageFilterAsync_UserCancellation_ThrowsAndCleansTemp()
    {
        using var temp = new TempDirectory();
        string executable = CreateFakeExecutable(temp);
        string input = CreateInputImage(temp);
        var options = new DlssNrToolOptions
        {
            Timeout = TimeSpan.FromSeconds(30),
            ProcessRunner = async (_, _, cancellationToken) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new DlssNrProcessOutcome(0, string.Empty, string.Empty);
            }
        };
        var tool = new DlssNrExternalTool(executable, options);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            tool.RunImageFilterAsync(
                CreateImageRequest(temp, input),
                cancellationToken: cancellation.Token));

        Assert.Empty(Directory.GetDirectories(
            Path.Combine(temp.Path, "输出 目录"), ".dlssnr-*"));
    }

    [Fact]
    public void ParseLayersJson_AcceptsThreeLayersAndMapsFields()
    {
        const string json = """
            [
              {"style":"cinematic","intensity":1.5,"scale":2,"strength":0.8,"enabled":true},
              {"style":"natural","skin":-0.5,"uiCorrection":true},
              {"style":"Default","detail":0.3,"enabled":false}
            ]
            """;

        IReadOnlyList<DlssNrLayerSettings> layers = DlssNrNode.ParseLayersJson(json);

        Assert.Equal(DlssNrNode.MaxLayers, layers.Count);
        Assert.Equal("Cinematic", layers[0].Style);
        Assert.Equal(1.5, layers[0].Intensity, 5);
        Assert.Equal(2, layers[0].Scale);
        Assert.Equal(0.8, layers[0].Strength, 5);
        Assert.Equal("Natural", layers[1].Style);
        Assert.Equal(-0.5, layers[1].Skin, 5);
        Assert.True(layers[1].UiCorrection);
        Assert.False(layers[2].Enabled);
    }

    [Fact]
    public void ParseLayersJson_MoreThanThreeLayers_IsRejected()
    {
        const string json = """[{"style":"Default"},{"style":"Natural"},{"style":"Cinematic"},{"style":"Default"}]""";

        NodeParameterException ex = Assert.Throws<NodeParameterException>(
            () => DlssNrNode.ParseLayersJson(json));

        Assert.Contains("最多 3 层", ex.Message);
        Assert.Contains("4 层", ex.Message);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[{\"unknownKey\":1}]")]
    [InlineData("[{\"intensity\":3}]")]
    [InlineData("[{\"scale\":9}]")]
    [InlineData("not-json")]
    [InlineData("{}")]
    public void ParseLayersJson_InvalidPayload_ThrowsReadableError(string json)
    {
        Assert.Throws<NodeParameterException>(() => DlssNrNode.ParseLayersJson(json));
    }

    [Fact]
    public async Task DlssNrNode_WithoutTool_FallsBackToInputWithLog()
    {
        using SKBitmap input = TestData.CreateTinyBitmap(8, 8);
        var registry = new NodeRegistry();
        registry.Register("source", () => new BitmapSourceNode());
        registry.Register("dlssNr", static () => new DlssNrNode());

        const string graphJson = """
            {
              "name": "dlssnr-fallback",
              "nodes": [
                {"id":"load","type":"source","params":{}},
                {"id":"nr","type":"dlssNr","params":{"layers":"[{\"scale\":1}]"}}
              ],
              "edges": [["load","nr"]]
            }
            """;

        WorkflowGraph graph = WorkflowGraph.FromJson(graphJson, registry);
        var engine = new WorkflowEngine(registry);
        using WorkflowExecutionResult result = await engine.ExecuteAsync(
            graph, new WorkflowServices());

        SKBitmap output = result.Outputs["nr"];
        Assert.Equal(8, output.Width);
        Assert.Contains(result.Logs, static log =>
            log.Message.Contains("回退原图", StringComparison.Ordinal));
        Assert.Contains(result.Logs, static log =>
            log.Message.Contains("video2dlssnr", StringComparison.Ordinal));
    }

    private sealed class BitmapSourceNode : IWorkflowNode
    {
        public string Type => "source";

        public Task<SKBitmap> ExecuteAsync(
            NodeExecutionRequest request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(TestData.CreateTinyBitmap(8, 8));
        }
    }
}
