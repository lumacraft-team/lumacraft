using LumaCraft.Core.Workflow;
using SkiaSharp;
using Xunit;

namespace LumaCraft.Tests;

public sealed class WorkflowEngineTests
{
    private static WorkflowGraph ParseGraph(
        NodeRegistry? registry,
        string nodesJson,
        string edgesJson = "")
    {
        string json = $$"""
            {"name":"engine-test","description":"","nodes":[{{nodesJson}}],"edges":[{{edgesJson}}]}
            """;
        return WorkflowGraph.FromJson(json, registry);
    }

    private static string NodeJson(string id, string type, string paramsJson = "{}")
    {
        return $$"""{"id":"{{id}}","type":"{{type}}","params":{{paramsJson}}}""";
    }

    private static NodeRegistry CreateRegistry(
        Dictionary<string, Func<NodeExecutionRequest, CancellationToken, Task<SKBitmap>>> handlers)
    {
        var registry = new NodeRegistry();
        foreach (KeyValuePair<string, Func<NodeExecutionRequest, CancellationToken, Task<SKBitmap>>> pair in handlers)
        {
            string type = pair.Key;
            Func<NodeExecutionRequest, CancellationToken, Task<SKBitmap>> handler = pair.Value;
            registry.Register(type, () => new DelegateNode(type, handler));
        }

        return registry;
    }

    [Fact]
    public async Task ExecuteAsync_Chain_RunsInTopologicalOrderAndReportsProgress()
    {
        var executed = new List<string>();

        Task<SKBitmap> Record(NodeExecutionRequest request)
        {
            executed.Add(request.NodeId);
            request.ReportProgress(0.5);
            return Task.FromResult(TestData.CreateTinyBitmap());
        }

        var registry = CreateRegistry(new Dictionary<string, Func<NodeExecutionRequest, CancellationToken, Task<SKBitmap>>>
        {
            ["load"] = (request, _) => Record(request),
            ["fake"] = (request, _) => Record(request),
            ["save"] = (request, _) =>
            {
                executed.Add(request.NodeId);
                return Task.FromResult(request.Input!);
            }
        });

        WorkflowGraph graph = ParseGraph(
            registry,
            string.Join(",",
                NodeJson("load", "load"),
                NodeJson("a", "fake"),
                NodeJson("b", "fake"),
                NodeJson("save", "save")),
            string.Join(",", """["load","a"]""", """["a","b"]""", """["b","save"]"""));

        var engine = new WorkflowEngine(registry);
        var progress = new InlineProgress<WorkflowProgress>();
        var logSink = new InlineProgress<WorkflowLogEntry>();

        using WorkflowExecutionResult result = await engine.ExecuteAsync(
            graph, new WorkflowServices(), progress, logSink);

        Assert.Equal(new[] { "load", "a", "b", "save" }, executed);
        Assert.Single(result.Outputs);
        Assert.True(result.Outputs.ContainsKey("save"));
        Assert.NotNull(result.FirstOutput);

        string[] startedNodes = progress.Values
            .Where(static p => p.Phase == WorkflowProgressPhase.NodeStarted)
            .Select(static p => p.NodeId!)
            .ToArray();
        Assert.Equal(new[] { "load", "a", "b", "save" }, startedNodes);
        Assert.Equal(WorkflowProgressPhase.Started, progress.Values[0].Phase);
        Assert.Equal(WorkflowProgressPhase.Completed, progress.Values[^1].Phase);
        Assert.Equal(100, progress.Values[^1].Percent, 5);
        Assert.NotEmpty(result.Logs);
        Assert.NotEmpty(logSink.Values);
        Assert.Contains(result.Logs, static l => l.Level == WorkflowLogLevel.Info);
    }

    [Fact]
    public async Task ExecuteAsync_BranchingGraph_KeepsSharedBitmapAliveForAllSinks()
    {
        SKBitmap? loaded = null;
        var registry = CreateRegistry(new Dictionary<string, Func<NodeExecutionRequest, CancellationToken, Task<SKBitmap>>>
        {
            ["load"] = (request, _) =>
            {
                loaded = TestData.CreateTinyBitmap();
                return Task.FromResult(loaded);
            },
            ["save"] = (request, _) => Task.FromResult(request.Input!)
        });

        WorkflowGraph graph = ParseGraph(
            registry,
            string.Join(",",
                NodeJson("load", "load"),
                NodeJson("saveA", "save"),
                NodeJson("saveB", "save")),
            string.Join(",", """["load","saveA"]""", """["load","saveB"]"""));

        var engine = new WorkflowEngine(registry);
        using WorkflowExecutionResult result = await engine.ExecuteAsync(graph);

        Assert.Equal(2, result.Outputs.Count);
        Assert.Same(result.Outputs["saveA"], result.Outputs["saveB"]);
        Assert.Same(loaded, result.Outputs["saveA"]);
    }

    [Fact]
    public async Task ExecuteAsync_UserCancellation_StopsRemainingNodes()
    {
        using var cts = new CancellationTokenSource();
        var executed = new List<string>();

        var registry = CreateRegistry(new Dictionary<string, Func<NodeExecutionRequest, CancellationToken, Task<SKBitmap>>>
        {
            ["load"] = (request, token) =>
            {
                executed.Add(request.NodeId);
                cts.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(TestData.CreateTinyBitmap());
            },
            ["fake"] = (request, _) =>
            {
                executed.Add(request.NodeId);
                return Task.FromResult(TestData.CreateTinyBitmap());
            }
        });

        WorkflowGraph graph = ParseGraph(
            registry,
            string.Join(",",
                NodeJson("load", "load"),
                NodeJson("a", "fake"),
                NodeJson("b", "fake")),
            string.Join(",", """["load","a"]""", """["a","b"]"""));

        var engine = new WorkflowEngine(registry);
        var progress = new InlineProgress<WorkflowProgress>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => engine.ExecuteAsync(graph, null, progress, null, cts.Token));

        Assert.Equal(new[] { "load" }, executed);
        Assert.Equal(WorkflowProgressPhase.Canceled, progress.Values[^1].Phase);
    }

    [Fact]
    public async Task ExecuteAsync_NodeException_IsWrappedWithNodeId()
    {
        var registry = CreateRegistry(new Dictionary<string, Func<NodeExecutionRequest, CancellationToken, Task<SKBitmap>>>
        {
            ["load"] = (_, _) => Task.FromResult(TestData.CreateTinyBitmap()),
            ["boom"] = (_, _) => throw new NodeExecutionException("节点爆炸")
        });

        WorkflowGraph graph = ParseGraph(
            registry,
            string.Join(",", NodeJson("load", "load"), NodeJson("boom", "boom")),
            """["load","boom"]""");

        var engine = new WorkflowEngine(registry);
        WorkflowNodeException ex = await Assert.ThrowsAsync<WorkflowNodeException>(
            () => engine.ExecuteAsync(graph));

        Assert.Equal("boom", ex.NodeId);
        Assert.Equal("boom", ex.NodeType);
        Assert.Contains("节点爆炸", ex.Message);
    }

    [Fact]
    public async Task ExecuteAsync_NodeParameterError_IsWrappedAsNodeFailure()
    {
        var registry = CreateRegistry(new Dictionary<string, Func<NodeExecutionRequest, CancellationToken, Task<SKBitmap>>>
        {
            ["load"] = (_, _) => Task.FromResult(TestData.CreateTinyBitmap()),
            ["fake"] = (request, _) =>
            {
                request.Parameters.GetRequiredString("missing");
                return Task.FromResult(TestData.CreateTinyBitmap());
            }
        });

        WorkflowGraph graph = ParseGraph(
            registry,
            string.Join(",", NodeJson("load", "load"), NodeJson("a", "fake")),
            """["load","a"]""");

        var engine = new WorkflowEngine(registry);
        WorkflowNodeException ex = await Assert.ThrowsAsync<WorkflowNodeException>(
            () => engine.ExecuteAsync(graph));

        Assert.Equal("a", ex.NodeId);
        Assert.Contains("缺少参数", ex.Message);
    }

    [Fact]
    public async Task ExecuteAsync_UnknownParameter_IsRejectedByNode()
    {
        var registry = CreateRegistry(new Dictionary<string, Func<NodeExecutionRequest, CancellationToken, Task<SKBitmap>>>
        {
            ["load"] = (_, _) => Task.FromResult(TestData.CreateTinyBitmap()),
            ["fake"] = (request, _) =>
            {
                request.Parameters.EnsureNoUnknown("allowed");
                return Task.FromResult(TestData.CreateTinyBitmap());
            }
        });

        WorkflowGraph graph = ParseGraph(
            registry,
            string.Join(",", NodeJson("load", "load"), NodeJson("a", "fake", """{"bad":1}""")),
            """["load","a"]""");

        var engine = new WorkflowEngine(registry);
        WorkflowNodeException ex = await Assert.ThrowsAsync<WorkflowNodeException>(
            () => engine.ExecuteAsync(graph));

        Assert.Contains("不支持参数", ex.Message);
    }

    [Fact]
    public async Task ExecuteAsync_NodeTimeout_ThrowsNodeTimeoutException()
    {
        var registry = CreateRegistry(new Dictionary<string, Func<NodeExecutionRequest, CancellationToken, Task<SKBitmap>>>
        {
            ["load"] = (_, _) => Task.FromResult(TestData.CreateTinyBitmap()),
            ["slow"] = async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return TestData.CreateTinyBitmap();
            }
        });

        WorkflowGraph graph = ParseGraph(
            registry,
            string.Join(",", NodeJson("load", "load"), NodeJson("slow", "slow")),
            """["load","slow"]""");

        var options = new WorkflowEngineOptions { NodeTimeout = TimeSpan.FromMilliseconds(150) };
        var engine = new WorkflowEngine(registry, options);

        WorkflowNodeTimeoutException ex = await Assert.ThrowsAsync<WorkflowNodeTimeoutException>(
            () => engine.ExecuteAsync(graph));

        Assert.Equal("slow", ex.NodeId);
    }

    [Fact]
    public async Task ExecuteAsync_TotalTimeout_ThrowsWorkflowTimeoutException()
    {
        var registry = CreateRegistry(new Dictionary<string, Func<NodeExecutionRequest, CancellationToken, Task<SKBitmap>>>
        {
            ["load"] = (_, _) => Task.FromResult(TestData.CreateTinyBitmap()),
            ["slow"] = async (_, token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return TestData.CreateTinyBitmap();
            }
        });

        WorkflowGraph graph = ParseGraph(
            registry,
            string.Join(",", NodeJson("load", "load"), NodeJson("slow", "slow")),
            """["load","slow"]""");

        var options = new WorkflowEngineOptions
        {
            NodeTimeout = null,
            TotalTimeout = TimeSpan.FromMilliseconds(150)
        };
        var engine = new WorkflowEngine(registry, options);

        await Assert.ThrowsAsync<WorkflowTimeoutException>(() => engine.ExecuteAsync(graph));
    }

    [Fact]
    public async Task ExecuteAsync_UnknownNodeType_FailsValidation()
    {
        WorkflowGraph graph = ParseGraph(
            null,
            string.Join(",", NodeJson("load", "load"), NodeJson("mystery", "mystery")),
            """["load","mystery"]""");

        var engine = new WorkflowEngine(NodeRegistry.CreateDefault());

        await Assert.ThrowsAsync<WorkflowFormatException>(() => engine.ExecuteAsync(graph));
    }

    [Fact]
    public async Task ExecuteAsync_SaveNodeState_IsExposedInResult()
    {
        var registry = CreateRegistry(new Dictionary<string, Func<NodeExecutionRequest, CancellationToken, Task<SKBitmap>>>
        {
            ["load"] = (_, _) => Task.FromResult(TestData.CreateTinyBitmap()),
            ["save"] = (request, _) =>
            {
                if (!request.State.TryGetValue(WorkflowStateKeys.SavedFiles, out object? value) ||
                    value is not List<string> files)
                {
                    files = [];
                    request.State[WorkflowStateKeys.SavedFiles] = files;
                }

                files.Add(@"C:\out\result.png");
                return Task.FromResult(request.Input!);
            }
        });

        WorkflowGraph graph = ParseGraph(
            registry,
            string.Join(",", NodeJson("load", "load"), NodeJson("save", "save")),
            """["load","save"]""");

        var engine = new WorkflowEngine(registry);
        using WorkflowExecutionResult result = await engine.ExecuteAsync(graph);

        Assert.Single(result.SavedFiles);
        Assert.Equal(@"C:\out\result.png", result.SavedFiles[0]);
    }

    private sealed class DelegateNode : IWorkflowNode
    {
        private readonly Func<NodeExecutionRequest, CancellationToken, Task<SKBitmap>> _executor;

        public DelegateNode(string type, Func<NodeExecutionRequest, CancellationToken, Task<SKBitmap>> executor)
        {
            Type = type;
            _executor = executor;
        }

        public string Type { get; }

        public Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
        {
            return _executor(request, cancellationToken);
        }
    }
}
