using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LumaCraft.Core.Imaging;
using LumaCraft.Core.PhoneSync;
using LumaCraft.Core.Workflow;
using SkiaSharp;

namespace LumaCraft.Studio.Services;

/// <summary>Studio 当前画布快照：源文件路径（可为空）、显示名与当前图 JSON。</summary>
public sealed record StudioWorkflowSnapshot(string? SourcePath, string DisplayName, string Json);

/// <summary>
/// “手机上传 → 电脑工作流处理 → 结果回传”的 Studio 实现：
/// - 工作流只从内置预设目录与用户工作流目录解析（id = 文件名去掉 .json）；
/// - 执行前把 load 节点路径替换为收到的原图，save 节点目录替换为每任务临时目录并加 _pc 后缀；
/// - 同一时间只执行一个 GPU 任务（信号量 1），排队任务在 JOB_ACCEPTED 后等待；
/// - 结果优先使用 save 节点输出，没有 save 节点时保存第一个汇节点位图。
/// </summary>
public sealed class StudioPhoneProcessingHost : IPhoneProcessingHost
{
    private const string ActiveCanvasWorkflowId = "__active_canvas__";

    private readonly StudioContext _context;
    private readonly Func<IReadOnlyList<PresetWorkflow>> _libraryLoader;
    private readonly SemaphoreSlim _gpuGate = new(1, 1);

    public StudioPhoneProcessingHost(
        StudioContext context,
        Func<IReadOnlyList<PresetWorkflow>>? libraryLoader = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _libraryLoader = libraryLoader ?? WorkflowLibrary.LoadAll;
    }

    public IReadOnlyList<PhoneWorkflowInfo> ListWorkflows()
    {
        IReadOnlyList<PresetWorkflow> presets;
        try
        {
            presets = _libraryLoader();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLog.Warn($"列出手机可用工作流失败：{ex.Message}");
            return [];
        }

        var byId = new Dictionary<string, PhoneWorkflowInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (PresetWorkflow preset in presets)
        {
            string id;
            try
            {
                id = Path.GetFileNameWithoutExtension(preset.FilePath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                continue;
            }

            if (!WorkflowIdRules.IsValid(id))
            {
                continue;
            }

            string description = ReadDescription(preset.FilePath);
            var info = new PhoneWorkflowInfo(id, preset.DisplayName, description);

            // 同一 id 同时存在于内置与用户目录时，优先用户版本。
            if (!byId.ContainsKey(id) || preset.IsUser)
            {
                byId[id] = info;
            }
        }

        // 当前画布可能含未保存的参数修改；若它还没有对应文件，补一个虚拟工作流，
        // 让手机可以明确选择“当前画布”，而不是只能读到磁盘旧值。
        StudioWorkflowSnapshot? active = TryGetActiveWorkflow();
        string? activeId = ActiveWorkflowId(active);
        if (active is not null && activeId is not null && !byId.ContainsKey(activeId))
        {
            string displayName = string.IsNullOrWhiteSpace(active.DisplayName)
                ? "当前画布"
                : active.DisplayName;
            byId[activeId] = new PhoneWorkflowInfo(
                activeId,
                displayName,
                "Studio 当前画布（包含未保存的参数修改）");
        }

        return byId.Values
            .OrderBy(static item => item.Name, StringComparer.CurrentCulture)
            .Take(P2PProtocol.MaxWorkflows)
            .ToArray();
    }

    public async Task<PhoneProcessingResult> ProcessAsync(
        PhoneProcessingRequest request,
        IProgress<PhoneProcessingProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!WorkflowIdRules.IsValid(request.WorkflowId))
        {
            throw new InvalidOperationException("工作流 id 无效。");
        }

        if (string.IsNullOrWhiteSpace(request.ImagePath) || !File.Exists(request.ImagePath))
        {
            throw new FileNotFoundException("收到的原图不存在。", request.ImagePath);
        }

        string outputDirectory;
        try
        {
            outputDirectory = Path.GetFullPath(request.OutputDirectory);
            Directory.CreateDirectory(outputDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new InvalidOperationException($"无法创建任务输出目录：{ex.Message}", ex);
        }

        // 手机选中的正是当前画布（或其源文件）时，使用画布实时参数，
        // 避免“电脑上没保存的超分上限 128M / 手机上读到的 64M”这类不一致。
        StudioWorkflowSnapshot? active = TryGetActiveWorkflow();
        string? activeId = ActiveWorkflowId(active);
        bool useActive = active is not null && activeId is not null &&
            string.Equals(request.WorkflowId, activeId, StringComparison.OrdinalIgnoreCase);

        string? workflowPath = null;
        if (!useActive)
        {
            workflowPath = WorkflowIdRules.Resolve(
                request.WorkflowId,
                [AppPaths.BuiltInWorkflowsDirectory, AppPaths.WorkflowsDirectory]);
            if (workflowPath is null)
            {
                throw new FileNotFoundException($"未找到工作流“{request.WorkflowId}”。");
            }
        }

        await _gpuGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            progress?.Report(new PhoneProcessingProgress(request.JobId, 0, "准备工作流"));

            string graphJson = useActive
                ? BuildGraphJsonFromText(active!.Json, request.ImagePath, outputDirectory)
                : BuildGraphJson(workflowPath!, request.ImagePath, outputDirectory);
            WorkflowGraph graph = WorkflowGraph.FromJson(graphJson, _context.Registry);
            WorkflowServices services = _context.CreateWorkflowServices(outputDirectory);
            WorkflowEngine engine = _context.CreateEngine();
            var relay = new WorkflowProgressRelay(request.JobId, progress);

            using WorkflowExecutionResult result = await engine.ExecuteAsync(
                graph, services, relay, logProgress: null, cancellationToken).ConfigureAwait(false);

            string resultPath = SaveOrResolveResult(result, request.ImagePath, outputDirectory, cancellationToken);
            long size = new FileInfo(resultPath).Length;
            if (size <= 0 || size > P2PProtocol.MaxResultBytes)
            {
                throw new InvalidOperationException("结果文件为空或超过 512 MB。");
            }

            string sha256 = await ComputeSha256Async(resultPath, cancellationToken).ConfigureAwait(false);

            // 持久化一份结果到“电脑处理结果”，手机回传失败时可稍后重新下载。
            string syncDirectory = Path.GetDirectoryName(request.ImagePath) ?? outputDirectory;
            PhoneProcessingResult? archived = PhoneResultStore.Save(
                syncDirectory,
                resultPath,
                Path.GetFileName(request.ImagePath),
                request.WorkflowId,
                request.JobId,
                sha256);
            if (archived is not null)
            {
                resultPath = archived.FilePath;
                size = archived.Size;
            }

            progress?.Report(new PhoneProcessingProgress(request.JobId, 100, "完成"));
            return new PhoneProcessingResult(
                request.JobId, resultPath, Path.GetFileName(resultPath), size, sha256);
        }
        finally
        {
            _gpuGate.Release();
        }
    }

    /// <summary>
    /// 读取工作流 JSON，替换 load/save 参数。只接受带 load 节点的工作流；
    /// 返回的 JSON 仍由 WorkflowGraph 做完整结构与拓扑校验。
    /// </summary>
    private static string BuildGraphJson(string workflowPath, string imagePath, string outputDirectory)
    {
        var info = new FileInfo(workflowPath);
        if (!info.Exists || info.Length <= 0)
        {
            throw new InvalidOperationException("工作流文件为空或不存在。");
        }

        if (info.Length > (long)WorkflowGraph.MaxJsonCharacters * 4)
        {
            throw new InvalidOperationException("工作流 JSON 过大。");
        }

        string text = File.ReadAllText(workflowPath, Encoding.UTF8);
        return BuildGraphJsonFromText(text, imagePath, outputDirectory);
    }

    /// <summary>把已经读入内存的工作流 JSON 的 load/save 参数替换为本次任务路径。</summary>
    private static string BuildGraphJsonFromText(
        string text,
        string imagePath,
        string outputDirectory)
    {
        if (text.Length > WorkflowGraph.MaxJsonCharacters)
        {
            throw new InvalidOperationException("工作流 JSON 过大。");
        }

        JsonNode? root = JsonNode.Parse(text, nodeOptions: null, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
            MaxDepth = 32,
        });

        if (root is not JsonObject graph)
        {
            throw new InvalidOperationException("工作流根节点必须是 JSON 对象。");
        }

        if (GetNode(graph, "nodes") is not JsonArray nodes)
        {
            throw new InvalidOperationException("工作流必须包含 nodes 数组。");
        }

        string fullImagePath = Path.GetFullPath(imagePath);
        int loadCount = 0;

        foreach (JsonNode? item in nodes)
        {
            if (item is not JsonObject node)
            {
                continue;
            }

            string type = GetString(node, "type") ?? string.Empty;
            if (string.Equals(type, "load", StringComparison.OrdinalIgnoreCase))
            {
                loadCount++;
                JsonObject parameters = GetOrCreateParameters(node);
                SetNode(parameters, "path", JsonValue.Create(fullImagePath));
            }
            else if (string.Equals(type, "save", StringComparison.OrdinalIgnoreCase))
            {
                JsonObject parameters = GetOrCreateParameters(node);
                // path 会覆盖 directory/suffix，必须移除；overwrite 关闭以免覆盖同任务其他输出。
                RemoveNode(parameters, "path");
                SetNode(parameters, "directory", JsonValue.Create(outputDirectory));
                SetNode(parameters, "suffix", JsonValue.Create("_pc"));
                SetNode(parameters, "overwrite", JsonValue.Create(false));
            }
        }

        if (loadCount == 0)
        {
            throw new InvalidOperationException("工作流缺少 load 节点，无法处理手机照片。");
        }

        return graph.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    private static string SaveOrResolveResult(
        WorkflowExecutionResult result,
        string sourcePath,
        string outputDirectory,
        CancellationToken cancellationToken)
    {
        string? saved = result.SavedFiles.FirstOrDefault(
            static path => !string.IsNullOrWhiteSpace(path) && File.Exists(path));
        if (saved is not null && IsSupportedResultExtension(saved))
        {
            return Path.GetFullPath(saved);
        }

        SKBitmap? bitmap = result.FirstOutput;
        if (bitmap is null)
        {
            throw new InvalidOperationException("工作流没有可回传的图像。");
        }

        ImageFileFormat format = ChooseResultFormat(IsSupportedResultExtension(saved ?? string.Empty)
            ? saved!
            : sourcePath);
        string extension = SkiaImageCodec.GetExtension(format);
        string stem = UploadFileName.Sanitize(Path.GetFileNameWithoutExtension(sourcePath));
        if (stem.Length == 0)
        {
            stem = "lumacraft";
        }

        string path = Path.Combine(outputDirectory, stem + "_pc" + extension);
        for (int index = 1; File.Exists(path) && index < 1000; index++)
        {
            path = Path.Combine(outputDirectory, $"{stem}_pc_{index}{extension}");
        }

        SkiaImageCodec.Save(bitmap, path, format, quality: 92, overwrite: false,
            cancellationToken: cancellationToken);
        return Path.GetFullPath(path);
    }

    private static bool IsSupportedResultExtension(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp";
    }

    private static ImageFileFormat ChooseResultFormat(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => ImageFileFormat.Jpeg,
            ".webp" => ImageFileFormat.Webp,
            _ => ImageFileFormat.Png,
        };
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[81920];
        while (true)
        {
            int read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            hash.AppendData(buffer, 0, read);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static string ReadDescription(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length > 512 * 1024)
            {
                return string.Empty;
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("description", out JsonElement element) &&
                element.ValueKind == JsonValueKind.String)
            {
                string description = (element.GetString() ?? string.Empty).Trim();
                return description.Length > 500 ? description[..500] : description;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or JsonException or ArgumentException or NotSupportedException)
        {
            // 描述读取失败不影响工作流列表
        }

        return string.Empty;
    }

    private StudioWorkflowSnapshot? TryGetActiveWorkflow()
    {
        try
        {
            StudioWorkflowSnapshot? snapshot = _context.ActiveWorkflowProvider?.Invoke();
            if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.Json))
            {
                return null;
            }
            return snapshot;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"读取 Studio 当前画布失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 当前画布的工作流 id：有源文件时沿用文件名，保证手机列表中的同名项
    /// 命中实时快照；没有源文件时使用固定的虚拟 id。
    /// </summary>
    private static string? ActiveWorkflowId(StudioWorkflowSnapshot? snapshot)
    {
        if (snapshot is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.SourcePath))
        {
            try
            {
                string id = Path.GetFileNameWithoutExtension(snapshot.SourcePath);
                if (WorkflowIdRules.IsValid(id))
                {
                    return id;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                // 回退到虚拟 id。
            }
        }

        return ActiveCanvasWorkflowId;
    }

    private static JsonObject GetOrCreateParameters(JsonObject node)
    {
        JsonNode? existing = GetNode(node, "params") ?? GetNode(node, "parameters");
        if (existing is JsonObject parameters)
        {
            return parameters;
        }

        var created = new JsonObject();
        SetNode(node, "params", created);
        return created;
    }

    private static JsonNode? GetNode(JsonObject node, string name)
    {
        foreach (KeyValuePair<string, JsonNode?> pair in node)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static string? GetString(JsonObject node, string name)
    {
        return GetNode(node, name) is JsonValue value && value.TryGetValue(out string? text)
            ? text
            : null;
    }

    private static void SetNode(JsonObject node, string name, JsonNode? value)
    {
        RemoveNode(node, name);
        node[name] = value;
    }

    private static void RemoveNode(JsonObject node, string name)
    {
        var keys = new List<string>();
        foreach (KeyValuePair<string, JsonNode?> pair in node)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                keys.Add(pair.Key);
            }
        }

        foreach (string key in keys)
        {
            node.Remove(key);
        }
    }

    private sealed class WorkflowProgressRelay : IProgress<WorkflowProgress>
    {
        private readonly string _jobId;
        private readonly IProgress<PhoneProcessingProgress>? _progress;

        public WorkflowProgressRelay(string jobId, IProgress<PhoneProcessingProgress>? progress)
        {
            _jobId = jobId;
            _progress = progress;
        }

        public void Report(WorkflowProgress value)
        {
            string stage = value.Phase switch
            {
                WorkflowProgressPhase.Started => "开始执行工作流",
                WorkflowProgressPhase.NodeStarted => $"执行节点 {value.NodeId}",
                WorkflowProgressPhase.NodeProgress => value.NodeId is null
                    ? "处理中"
                    : $"处理节点 {value.NodeId}",
                WorkflowProgressPhase.Completed => "完成",
                WorkflowProgressPhase.Canceled => "已取消",
                WorkflowProgressPhase.Failed => value.Message ?? "失败",
                _ => value.NodeId ?? string.Empty,
            };

            try
            {
                _progress?.Report(new PhoneProcessingProgress(
                    _jobId, Math.Clamp(value.Percent, 0, 100), stage));
            }
            catch (Exception)
            {
                // 进度回调异常不得中断工作流
            }
        }
    }
}
