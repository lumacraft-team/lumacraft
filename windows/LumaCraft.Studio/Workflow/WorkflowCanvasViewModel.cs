using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows.Threading;
using LumaCraft.Core.Grading;
using LumaCraft.Core.Workflow;
using LumaCraft.Studio.MVVM;
using LumaCraft.Studio.Services;

namespace LumaCraft.Studio.Workflow;

/// <summary>工作流编辑 / 校验失败时抛出，消息面向用户。</summary>
public sealed class StudioWorkflowException : Exception
{
    public StudioWorkflowException(string message) : base(message) { }
    public StudioWorkflowException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// 可视化工作流画布的数据模型：节点位置、连线、选中、参数与用户工作流持久化。
///
/// 设计要点：
/// - 图结构（节点/边）以 Core 的 WorkflowGraph 规则为准，保存与运行前都会再次校验；
/// - 节点位置是纯 UI 数据，写入自定义 JSON 的 "ui" 段，Core 解析时会忽略未知根字段；
/// - 连线只允许单输入、无环、无重复；非法拖拽即时反馈并短暂以红色虚线保留；
/// - 用户工作流保存到 %LOCALAPPDATA%/LumaCraft/workflows，内置预设目录只读。
/// </summary>
public sealed class WorkflowCanvasViewModel : ObservableObject
{
    private const int MaxNodes = WorkflowGraph.MaxNodes;
    private const int MaxEdges = WorkflowGraph.MaxEdges;

    private readonly NodeRegistry _registry;
    private readonly DispatcherTimer _rejectFlashTimer;
    private readonly DispatcherTimer _runTicker;
    private readonly Stopwatch _runStopwatch = new();
    private WorkflowEdgeViewModel? _selectedEdge;
    private string _currentNodeText = "空闲";
    private string _runStateText = "空闲";
    private string _runElapsedText = "00:00";
    private bool _runPrepared;
    private string _name = "未命名工作流";
    private string _description = string.Empty;
    private WorkflowNodeViewModel? _selectedNode;
    private PendingConnection? _pending;
    private string _sourcePath = string.Empty;
    private bool _isUserWorkflow;
    private bool _isDirty;
    private bool _isRunning;
    private bool _isGradeGenerated;
    private bool _isGradeBuilding;
    private IReadOnlyList<string> _loadWarnings = [];

    public WorkflowCanvasViewModel(NodeRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        Nodes.CollectionChanged += OnNodesChanged;

        _rejectFlashTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(950)
        };
        _rejectFlashTimer.Tick += (_, _) =>
        {
            _rejectFlashTimer.Stop();
            ClearPending();
        };

        _runTicker = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _runTicker.Tick += (_, _) =>
        {
            if (_runStopwatch.IsRunning)
            {
                RunElapsedText = FormatElapsed(_runStopwatch.Elapsed);
            }
        };
    }

    /// <summary>工作流加载完成（画布视图据此执行“适应窗口”）。</summary>
    public event Action? GraphLoaded;

    public ObservableCollection<WorkflowNodeViewModel> Nodes { get; } = [];

    public ObservableCollection<WorkflowEdgeViewModel> Edges { get; } = [];

    public IReadOnlyList<NodeTypeDescriptor> NodeTypes => NodeTypeSchema.All;

    public string Name
    {
        get => _name;
        set
        {
            if (SetProperty(ref _name, value ?? string.Empty))
            {
                MarkDirty();
            }
        }
    }

    public string Description
    {
        get => _description;
        set
        {
            if (SetProperty(ref _description, value ?? string.Empty))
            {
                MarkDirty();
            }
        }
    }

    public WorkflowNodeViewModel? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (ReferenceEquals(_selectedNode, value))
            {
                return;
            }

            if (_selectedNode is not null)
            {
                _selectedNode.IsSelected = false;
            }

            _selectedNode = value;
            if (_selectedNode is not null)
            {
                _selectedNode.IsSelected = true;
                ClearEdgeSelection();
            }

            OnPropertyChanged();
        }
    }

    /// <summary>当前选中的连线（与 SelectedNode 互斥，纯 UI 状态）。</summary>
    public WorkflowEdgeViewModel? SelectedEdge
    {
        get => _selectedEdge;
        set
        {
            if (ReferenceEquals(_selectedEdge, value))
            {
                return;
            }

            if (_selectedEdge is not null)
            {
                _selectedEdge.IsSelected = false;
            }

            _selectedEdge = value;
            if (_selectedEdge is not null)
            {
                _selectedEdge.IsSelected = true;
                if (_selectedNode is not null)
                {
                    _selectedNode.IsSelected = false;
                    _selectedNode = null;
                    OnPropertyChanged(nameof(SelectedNode));
                }
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedEdge));
        }
    }

    public bool HasSelectedEdge => _selectedEdge is not null;

    /// <summary>运行队列/日志（真实来源：引擎日志与进度事件）。</summary>
    public ObservableCollection<WorkflowRunLogEntry> RunLogs { get; } = [];

    /// <summary>最近 6 条运行日志，新的在前，供画布/检查器的紧凑队列条绑定。</summary>
    public ObservableCollection<WorkflowRunLogEntry> RunLogTail { get; } = [];

    public bool HasRunLogs => RunLogTail.Count > 0;

    public string CurrentNodeText
    {
        get => _currentNodeText;
        private set => SetProperty(ref _currentNodeText, value ?? string.Empty);
    }

    public string RunStateText
    {
        get => _runStateText;
        private set => SetProperty(ref _runStateText, value ?? string.Empty);
    }

    public string RunElapsedText
    {
        get => _runElapsedText;
        private set => SetProperty(ref _runElapsedText, value ?? string.Empty);
    }

    public PendingConnection? Pending
    {
        get => _pending;
        private set => SetProperty(ref _pending, value);
    }

    /// <summary>当前工作流来源文件（内置预设或用户工作流）。</summary>
    public string SourcePath
    {
        get => _sourcePath;
        private set => SetProperty(ref _sourcePath, value);
    }

    public bool IsUserWorkflow
    {
        get => _isUserWorkflow;
        private set => SetProperty(ref _isUserWorkflow, value);
    }

    public bool IsDirty
    {
        get => _isDirty;
        private set => SetProperty(ref _isDirty, value);
    }

    /// <summary>
    /// 当前画布是否由调色页自动生成。手动编辑节点/连线/参数或位置后置 false，
    /// 避免之后的自动同步覆盖用户的手工修改；<see cref="ReplaceWithGradeWorkflow"/> 构建期间保持 true。
    /// </summary>
    public bool IsGradeGenerated
    {
        get => _isGradeGenerated;
        private set => SetProperty(ref _isGradeGenerated, value);
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set => SetProperty(ref _isRunning, value);
    }

    /// <summary>加载时发现的可忽略问题（未知参数等），由主界面转成日志。</summary>
    public IReadOnlyList<string> LoadWarnings
    {
        get => _loadWarnings;
        private set => SetProperty(ref _loadWarnings, value);
    }

    /// <summary>从磁盘加载工作流（内置预设或用户文件）。</summary>
    public void LoadPreset(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new StudioWorkflowException("工作流路径不能为空。");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new StudioWorkflowException($"工作流路径非法：{ex.Message}", ex);
        }

        string text;
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                throw new StudioWorkflowException($"工作流文件不存在：{fullPath}");
            }

            if (info.Length <= 0 || info.Length > WorkflowGraph.MaxJsonCharacters * 4L)
            {
                throw new StudioWorkflowException($"工作流文件大小异常（{info.Length:N0} 字节）：{fullPath}");
            }

            text = File.ReadAllText(fullPath, Encoding.UTF8);
        }
        catch (StudioWorkflowException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new StudioWorkflowException($"无法读取工作流文件“{fullPath}”：{ex.Message}", ex);
        }

        WorkflowGraph graph;
        try
        {
            graph = WorkflowGraph.FromJson(text, _registry);
        }
        catch (WorkflowFormatException ex)
        {
            throw new StudioWorkflowException($"工作流“{Path.GetFileName(fullPath)}”校验失败：{ex.Message}", ex);
        }

        Dictionary<string, NodePosition> positions = ReadPositions(text);
        var warnings = new List<string>();
        var newNodes = new List<WorkflowNodeViewModel>();

        for (int index = 0; index < graph.Nodes.Count; index++)
        {
            WorkflowNodeDefinition definition = graph.Nodes[index];
            NodeTypeDescriptor descriptor = NodeTypeSchema.Find(definition.Type)
                ?? throw new StudioWorkflowException(
                    $"节点类型“{definition.Type}”在 Studio 中没有编辑器定义，无法加载。");

            var parameters = descriptor.Parameters
                .Select(static parameter => new ParameterViewModel(parameter))
                .ToList();

            double x = 48 + index % 3 * 236;
            double y = 48 + index / 3 * 152;
            if (positions.TryGetValue(definition.Id, out NodePosition saved))
            {
                x = saved.X;
                y = saved.Y;
            }

            var node = new WorkflowNodeViewModel(definition.Id, descriptor, parameters, x, y);
            node.ApplyParameters(definition.Parameters, warnings);
            node.ResetExecutionState();
            newNodes.Add(node);
        }

        _selectedEdge = null;
        OnPropertyChanged(nameof(SelectedEdge));
        OnPropertyChanged(nameof(HasSelectedEdge));
        Nodes.Clear();
        Edges.Clear();
        foreach (WorkflowNodeViewModel node in newNodes)
        {
            node.Changed = MarkManualEdit;
            Nodes.Add(node);
        }

        foreach (WorkflowEdge edge in graph.Edges)
        {
            Edges.Add(new WorkflowEdgeViewModel(edge.From, edge.To));
        }

        SetMeta(graph.Name, graph.Description);
        SourcePath = fullPath;
        string userDirectory = SafeFullPath(AppPaths.WorkflowsDirectory);
        IsUserWorkflow = userDirectory.Length > 0 &&
            fullPath.StartsWith(userDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        LoadWarnings = warnings;
        IsDirty = false;
        IsGradeGenerated = false;
        SelectedNode = newNodes.FirstOrDefault(static node => node.Type == "load") ?? newNodes.FirstOrDefault();

        GraphLoaded?.Invoke();
    }

    /// <summary>添加节点（默认参数来自 schema），返回新节点。</summary>
    public WorkflowNodeViewModel AddNode(string type)
    {
        return AddNode(type, null, null);
    }

    /// <summary>
    /// 在指定世界坐标添加节点；x/y 为空时使用级联默认位置。
    /// 位置会 clamp 到工作流有效范围，并与已有节点错开避免完全重叠。
    /// </summary>
    public WorkflowNodeViewModel AddNode(string type, double? x, double? y)
    {
        NodeTypeDescriptor? descriptor = NodeTypeSchema.Find(type)
            ?? throw new StudioWorkflowException($"未知节点类型：{type}");

        if (Nodes.Count >= MaxNodes)
        {
            throw new StudioWorkflowException($"节点数量已达上限 {MaxNodes}。");
        }

        string id = CreateUniqueId(type);
        var parameters = descriptor.Parameters
            .Select(static parameter => new ParameterViewModel(parameter))
            .ToList();

        int index = Nodes.Count;
        double nodeX = x ?? 48 + index % 3 * 236;
        double nodeY = y ?? 48 + index / 3 * 152;
        var node = new WorkflowNodeViewModel(
            id,
            descriptor,
            parameters,
            Math.Clamp(nodeX, -4000, 8000),
            Math.Clamp(nodeY, -4000, 8000));

        // 若位置重叠（默认级联或用户在同一落点重复添加），向右下错开；
        // 限制尝试次数，避免节点位于坐标上限时因 clamp 无法继续错开而死循环。
        for (int attempt = 0;
             attempt < 64 && Nodes.Any(existing =>
                 Math.Abs(existing.X - node.X) < 40 && Math.Abs(existing.Y - node.Y) < 40);
             attempt++)
        {
            node.X += 28;
            node.Y += 28;
        }

        node.Changed = MarkManualEdit;
        Nodes.Add(node);
        SelectedNode = node;
        MarkManualEdit();
        return node;
    }

    /// <summary>删除当前选中的连线；没有选中连线时返回 false。</summary>
    public bool RemoveSelectedEdge()
    {
        WorkflowEdgeViewModel? edge = SelectedEdge;
        if (edge is null)
        {
            return false;
        }

        SelectedEdge = null;
        if (Edges.Remove(edge))
        {
            MarkManualEdit();
            return true;
        }

        return false;
    }

    /// <summary>删除选中节点及其所有连线。</summary>
    public bool RemoveSelectedNode()
    {
        WorkflowNodeViewModel? node = SelectedNode;
        if (node is null)
        {
            return false;
        }

        for (int i = Edges.Count - 1; i >= 0; i--)
        {
            if (string.Equals(Edges[i].From, node.Id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Edges[i].To, node.Id, StringComparison.OrdinalIgnoreCase))
            {
                if (ReferenceEquals(SelectedEdge, Edges[i]))
                {
                    SelectedEdge = null;
                }

                Edges.RemoveAt(i);
            }
        }

        SelectedNode = null;
        Nodes.Remove(node);
        MarkManualEdit();
        return true;
    }

    /// <summary>检查连线是否合法；非法时给出用户可读原因（用于红色反馈）。</summary>
    public bool CanConnect(string fromId, string toId, out string reason)
    {
        reason = string.Empty;

        WorkflowNodeViewModel? from = FindNode(fromId);
        WorkflowNodeViewModel? to = FindNode(toId);
        if (from is null || to is null)
        {
            reason = "节点不存在。";
            return false;
        }

        if (string.Equals(from.Id, to.Id, StringComparison.OrdinalIgnoreCase))
        {
            reason = "节点不能连接到自身。";
            return false;
        }

        if (string.Equals(to.Type, "load", StringComparison.OrdinalIgnoreCase))
        {
            reason = "加载节点不接受输入，请从它的输出端连接。";
            return false;
        }

        if (Edges.Any(edge => string.Equals(edge.To, to.Id, StringComparison.OrdinalIgnoreCase)))
        {
            reason = $"节点“{to.DisplayName}”已有输入（首版每个节点只允许一条输入）。";
            return false;
        }

        if (Edges.Any(edge =>
                string.Equals(edge.From, from.Id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(edge.To, to.Id, StringComparison.OrdinalIgnoreCase)))
        {
            reason = "该连线已存在。";
            return false;
        }

        if (Edges.Count >= MaxEdges)
        {
            reason = $"连线数量已达上限 {MaxEdges}。";
            return false;
        }

        if (WouldCreateCycle(from.Id, to.Id))
        {
            reason = "该连线会形成环，工作流必须是有向无环图。";
            return false;
        }

        return true;
    }

    /// <summary>尝试添加连线；失败时不改变图。</summary>
    public bool TryConnect(string fromId, string toId, out string reason)
    {
        if (!CanConnect(fromId, toId, out reason))
        {
            return false;
        }

        Edges.Add(new WorkflowEdgeViewModel(fromId, toId));
        MarkManualEdit();
        return true;
    }

    /// <summary>开始拖动连线。</summary>
    public void BeginPending(string fromId)
    {
        WorkflowNodeViewModel? node = FindNode(fromId);
        if (node is null)
        {
            return;
        }

        _rejectFlashTimer.Stop();
        SelectedEdge = null;
        Pending = new PendingConnection(node.Id, node.OutputPortX, node.OutputPortY);
    }

    /// <summary>拖动过程中更新终点与合法性（invalid 时红色虚线）。</summary>
    public void UpdatePending(double x, double y, bool invalid, bool snapped)
    {
        PendingConnection? pending = Pending;
        if (pending is null)
        {
            return;
        }

        pending.X = x;
        pending.Y = y;
        pending.IsInvalid = invalid;
        pending.IsSnapped = snapped;
        // 同一个 Pending 实例内部已通知；这里额外通知画布重绘
        OnPropertyChanged(nameof(Pending));
    }

    /// <summary>结束拖动（无论成功与否都清理临时线）。</summary>
    public void ClearPending()
    {
        _rejectFlashTimer.Stop();
        if (Pending is null)
        {
            return;
        }

        Pending = null;
    }

    /// <summary>非法拖放：保留约 1 秒红色虚线，让用户看清错误位置。</summary>
    public void ShowRejectedConnection(double x, double y)
    {
        PendingConnection? pending = Pending;
        if (pending is null)
        {
            return;
        }

        pending.X = x;
        pending.Y = y;
        pending.IsInvalid = true;
        pending.IsSnapped = false;
        OnPropertyChanged(nameof(Pending));
        _rejectFlashTimer.Stop();
        _rejectFlashTimer.Start();
    }

    /// <summary>把当前画布转成 WorkflowGraph 快照（用于调色页反向同步）。</summary>
    public WorkflowGraph CreateGraphSnapshot()
    {
        return WorkflowGraph.FromJson(BuildJson(null, null, includeUi: true), _registry);
    }

    /// <summary>导出当前工作流 JSON（用于“另存到自定义文件夹”）；会先做一次格式校验。</summary>
    public string ExportJson()
    {
        string json = BuildJson(null, null, includeUi: true);
        try
        {
            WorkflowGraph.FromJson(json, _registry);
        }
        catch (WorkflowFormatException ex)
        {
            throw new StudioWorkflowException($"工作流校验失败，未导出：{ex.Message}", ex);
        }

        return json;
    }

    /// <summary>保存到用户工作流目录（内置预设不会被子覆盖）。</summary>
    public string Save()
    {
        string json = BuildJson(null, null, includeUi: true);

        try
        {
            WorkflowGraph.FromJson(json, _registry);
        }
        catch (WorkflowFormatException ex)
        {
            throw new StudioWorkflowException($"工作流校验失败，未保存：{ex.Message}", ex);
        }

        string targetPath;
        if (IsUserWorkflow && !string.IsNullOrWhiteSpace(SourcePath))
        {
            targetPath = SourcePath;
        }
        else
        {
            string fileName = AppPaths.SanitizeFileName(Name, "workflow") + ".json";
            targetPath = Path.Combine(AppPaths.WorkflowsDirectory, fileName);
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath) ?? AppPaths.WorkflowsDirectory);
            string tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tempPath, targetPath, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 临时文件清理失败不影响已完成的原子替换
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new StudioWorkflowException($"保存工作流失败（{targetPath}）：{ex.Message}", ex);
        }

        SourcePath = targetPath;
        IsUserWorkflow = true;
        IsDirty = false;
        return targetPath;
    }

    /// <summary>
    /// 导出当前画布的图 JSON（不含 load/save 的运行时路径，不含 UI 坐标），
    /// 供手机远程处理使用：包含尚未保存到磁盘的参数修改，避免手机读到旧值。
    /// </summary>
    public string BuildGraphJsonSnapshot()
    {
        return BuildJson(null, null, includeUi: false);
    }

    /// <summary>构建可供 Core 引擎执行的图；imagePath 自动填入 load 节点。</summary>
    public WorkflowGraph BuildExecutionGraph(string imagePath, string? outputDirectory)
    {
        string json = BuildJson(imagePath, outputDirectory, includeUi: false);
        try
        {
            return WorkflowGraph.FromJson(json, _registry);
        }
        catch (WorkflowFormatException ex)
        {
            throw new StudioWorkflowException($"工作流无法执行：{ex.Message}", ex);
        }
    }

    public WorkflowNodeViewModel? FindNode(string id)
    {
        foreach (WorkflowNodeViewModel node in Nodes)
        {
            if (string.Equals(node.Id, id, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }
        }

        return null;
    }

    /// <summary>所有 upscale 节点的模型需求（运行前检查安装状态）。</summary>
    public IReadOnlyList<(WorkflowNodeViewModel Node, string ModelId)> GetUpscaleRequirements()
    {
        var result = new List<(WorkflowNodeViewModel, string)>();
        foreach (WorkflowNodeViewModel node in Nodes)
        {
            if (!string.Equals(node.Type, "upscale", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string modelId = node.GetParameterText("model").Trim();
            result.Add((node, modelId));
        }

        return result;
    }

    /// <summary>
    /// 开始一次运行（模型准备阶段即可调用）：清空上一轮日志、启动计时器并复位节点状态。
    /// 不会修改引擎语义，只反映 MainViewModel 持有的进度/日志事件。
    /// </summary>
    public void BeginRun()
    {
        if (_runPrepared)
        {
            return;
        }

        _runPrepared = true;
        ClearPending();
        foreach (WorkflowNodeViewModel node in Nodes)
        {
            node.ResetExecutionState();
        }

        RunLogs.Clear();
        RunLogTail.Clear();
        OnPropertyChanged(nameof(HasRunLogs));
        CurrentNodeText = "准备中…";
        RunStateText = "准备中";
        RunElapsedText = "00:00";
        _runStopwatch.Restart();
        _runTicker.Start();
        IsRunning = true;
        AppendRunLog(LogLevel.Info, "运行", "开始执行工作流。");
    }

    public void PrepareForRun()
    {
        if (!_runPrepared)
        {
            BeginRun();
        }

        ClearPending();
        foreach (WorkflowNodeViewModel node in Nodes)
        {
            node.ResetExecutionState();
        }

        RunStateText = "运行中";
        CurrentNodeText = "正在执行…";
        IsRunning = true;
    }

    public void SetRunningNode(string? nodeId, int nodeIndex = 0, int totalNodes = 0)
    {
        WorkflowNodeViewModel? current = null;
        foreach (WorkflowNodeViewModel node in Nodes)
        {
            bool isCurrent = nodeId is not null &&
                             string.Equals(node.Id, nodeId, StringComparison.OrdinalIgnoreCase);
            node.IsRunning = isCurrent;
            if (isCurrent)
            {
                current = node;
                node.StatusText = "运行中";
                node.IsError = false;
            }
        }

        if (current is not null)
        {
            CurrentNodeText = nodeIndex > 0 && totalNodes > 0
                ? $"[{nodeIndex}/{totalNodes}] {current.DisplayName}"
                : current.DisplayName;
            RunStateText = "运行中";
        }
    }

    public void SetNodeProgress(string nodeId, double percent)
    {
        WorkflowNodeViewModel? node = FindNode(nodeId);
        if (node is null)
        {
            return;
        }

        node.Progress = percent;
        node.StatusText = $"运行中 {percent:0}%";
        CurrentNodeText = $"{node.DisplayName} · {percent:0}%";
    }

    /// <summary>追加一条真实运行日志（来源：引擎日志 / 运行结果），并维护最近日志尾。</summary>
    public void AppendRunLog(LogLevel level, string source, string message)
    {
        string text = (message ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return;
        }

        // Progress<T> 与异常处理可能先后报告同一条错误，去重避免刷屏
        if (RunLogTail.Count > 0)
        {
            WorkflowRunLogEntry last = RunLogTail[0];
            if (string.Equals(last.Message, text, StringComparison.Ordinal) &&
                DateTimeOffset.Now - last.Timestamp < TimeSpan.FromSeconds(1.5))
            {
                return;
            }
        }

        var entry = new WorkflowRunLogEntry(DateTimeOffset.Now, level, source ?? string.Empty, text);
        RunLogs.Add(entry);
        while (RunLogs.Count > 200)
        {
            RunLogs.RemoveAt(0);
        }

        RunLogTail.Insert(0, entry);
        while (RunLogTail.Count > 6)
        {
            RunLogTail.RemoveAt(RunLogTail.Count - 1);
        }

        OnPropertyChanged(nameof(HasRunLogs));
    }

    public void ClearRunLogs()
    {
        RunLogs.Clear();
        RunLogTail.Clear();
        OnPropertyChanged(nameof(HasRunLogs));
    }

    public void MarkNodeCompleted(string nodeId)
    {
        WorkflowNodeViewModel? node = FindNode(nodeId);
        if (node is null)
        {
            return;
        }

        node.IsRunning = false;
        node.IsCompleted = true;
        node.IsError = false;
        node.Progress = 100;
        node.StatusText = "完成";
    }

    public void MarkNodeFailed(string nodeId, string message)
    {
        WorkflowNodeViewModel? node = FindNode(nodeId);
        if (node is null)
        {
            return;
        }

        node.IsRunning = false;
        node.IsError = true;
        node.StatusText = message.Length > 40 ? message[..39] + "…" : message;
    }

    /// <summary>运行结束：停止计时、清除运行中标志并写入结果摘要。</summary>
    public void FinishRun(string outcome = "完成")
    {
        if (!_runPrepared)
        {
            IsRunning = false;
            return;
        }

        _runPrepared = false;
        _runTicker.Stop();
        _runStopwatch.Stop();
        RunElapsedText = FormatElapsed(_runStopwatch.Elapsed);
        IsRunning = false;
        foreach (WorkflowNodeViewModel node in Nodes)
        {
            node.IsRunning = false;
            node.ClearConnectTarget();
        }

        string state = string.IsNullOrWhiteSpace(outcome) ? "完成" : outcome.Trim();
        RunStateText = state;
        CurrentNodeText = state switch
        {
            "完成" => "已完成",
            "已取消" => "已取消",
            "失败" => "执行失败",
            _ => state
        };

        LogLevel level = state switch
        {
            "失败" => LogLevel.Error,
            "已取消" => LogLevel.Warning,
            _ => LogLevel.Info
        };
        AppendRunLog(level, "运行", $"运行结束：{state}，用时 {RunElapsedText}。");
    }

    private static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed.TotalHours >= 1)
        {
            return $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        }

        return $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
    }

    public void MarkDirty()
    {
        if (!IsDirty)
        {
            IsDirty = true;
        }
    }

    /// <summary>
    /// 用户手动编辑（参数/位置/节点/连线）时调用：标记未保存并取消“调色自动生成”标记。
    /// 自动生成构建期间不触发，避免构建过程自己把标记清掉。
    /// </summary>
    private void MarkManualEdit()
    {
        if (_isGradeBuilding)
        {
            return;
        }

        if (IsGradeGenerated)
        {
            IsGradeGenerated = false;
        }

        MarkDirty();
    }

    /// <summary>当前画布是否含非调色节点（去水印/OCR/分割等）。</summary>
    public bool HasNonGradeNodes()
    {
        foreach (WorkflowNodeViewModel node in Nodes)
        {
            if (node.Type is not ("load" or "save" or "colorWheels" or "curves" or "hslCurves"
                or "colorAdjust" or "lut" or "denoise" or "sharpen" or "upscale"))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 在不删除用户自定义节点（去水印/OCR 等）的前提下，把调色计划写回已有节点参数。
    /// 找不到对应调色节点时返回 false，由调用方决定是否回退到整图替换。
    /// </summary>
    public bool UpdateGradePlanInPlace(GradeWorkflowPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var stages = new Dictionary<string, GradeWorkflowStage>(StringComparer.OrdinalIgnoreCase);
        foreach (GradeWorkflowStage stage in plan.Stages)
        {
            if (stage.Type is not ("load" or "save"))
            {
                stages[stage.Type] = stage;
            }
        }

        bool changed = false;
        _isGradeBuilding = true;
        try
        {
            // 1) 已存在的阶段就地更新；2) 缺失阶段按固定顺序插入链中。
            //    之前只更新已有节点，工作流没有 curves 节点时，新增的 RGB 曲线会被静默丢弃。
            foreach (GradeWorkflowStage stage in stages.Values)
            {
                var matches = Nodes
                    .Where(node => string.Equals(node.Type, stage.Type, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (matches.Count > 0)
                {
                    foreach (WorkflowNodeViewModel node in matches)
                    {
                        ApplyStageParameters(node, stage.Parameters);
                    }
                    changed = true;
                }
                else if (InsertGradeStageNode(stage) is not null)
                {
                    changed = true;
                }
            }

            // 3) 调色页已归零/移除的阶段，删除对应旧节点并把前后节点重新连起来。
            var planTypes = new HashSet<string>(stages.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (WorkflowNodeViewModel node in Nodes.ToList())
            {
                if (GradeStageRank(node.Type) <= 0 || planTypes.Contains(node.Type))
                {
                    continue;
                }
                if (RemoveGradeStageNode(node))
                {
                    changed = true;
                }
            }

            if (!changed)
            {
                return false;
            }

            IsGradeGenerated = true;
            IsDirty = true;
            return true;
        }
        finally
        {
            _isGradeBuilding = false;
        }
    }

    /// <summary>调色阶段在固定链中的顺序；非调色节点返回 -1。</summary>
    private static int GradeStageRank(string type) => type.ToLowerInvariant() switch
    {
        "load" => 0,
        "colorwheels" => 1,
        "curves" => 2,
        "hslcurves" => 3,
        "coloradjust" => 4,
        "lut" => 5,
        "denoise" => 6,
        "sharpen" => 7,
        "upscale" => 8,
        "save" => 9,
        _ => -1
    };

    /// <summary>在现有链中按调色阶段顺序插入缺失节点，不破坏自定义节点。</summary>
    private WorkflowNodeViewModel? InsertGradeStageNode(GradeWorkflowStage stage)
    {
        NodeTypeDescriptor? descriptor = NodeTypeSchema.Find(stage.Type);
        if (descriptor is null)
        {
            return null;
        }

        int rank = GradeStageRank(stage.Type);
        if (rank <= 0 || rank >= 9)
        {
            return null;
        }

        WorkflowNodeViewModel? anchor = Nodes
            .Where(node => GradeStageRank(node.Type) > rank && GradeStageRank(node.Type) < 9)
            .OrderBy(node => GradeStageRank(node.Type))
            .FirstOrDefault()
            ?? Nodes.FirstOrDefault(node => string.Equals(node.Type, "save", StringComparison.OrdinalIgnoreCase));

        if (anchor is not null &&
            Edges.Count(edge => string.Equals(edge.To, anchor.Id, StringComparison.OrdinalIgnoreCase)) > 1)
        {
            // 分支汇合点不擅自改线，交给整图替换或用户手动处理。
            return null;
        }

        WorkflowEdgeViewModel? incoming = anchor is null
            ? null
            : Edges.FirstOrDefault(edge => string.Equals(edge.To, anchor.Id, StringComparison.OrdinalIgnoreCase));
        if (incoming is not null)
        {
            Edges.Remove(incoming);
        }

        double x = anchor?.X ?? (Nodes.Count == 0 ? 48 : Nodes.Max(node => node.X) + 260);
        double y = anchor?.Y ?? 96;
        if (incoming is not null)
        {
            WorkflowNodeViewModel? predecessor = Nodes.FirstOrDefault(node =>
                string.Equals(node.Id, incoming.From, StringComparison.OrdinalIgnoreCase));
            if (predecessor is not null)
            {
                x = (predecessor.X + x) / 2;
                y = (predecessor.Y + y) / 2;
            }
        }

        string id = CreateUniqueId(stage.Type);
        var parameters = descriptor.Parameters
            .Select(static parameter => new ParameterViewModel(parameter))
            .ToList();
        var node = new WorkflowNodeViewModel(id, descriptor, parameters, x, y);
        ApplyStageParameters(node, stage.Parameters);
        node.ResetExecutionState();
        node.Changed = MarkManualEdit;
        Nodes.Add(node);

        if (incoming is not null)
        {
            Edges.Add(new WorkflowEdgeViewModel(incoming.From, id));
        }
        if (anchor is not null)
        {
            Edges.Add(new WorkflowEdgeViewModel(id, anchor.Id));
        }
        else if (Nodes.Count > 1)
        {
            WorkflowNodeViewModel? previous = Nodes
                .Where(candidate => !ReferenceEquals(candidate, node))
                .OrderBy(candidate => GradeStageRank(candidate.Type) < 0 ? int.MaxValue : GradeStageRank(candidate.Type))
                .LastOrDefault();
            if (previous is not null)
            {
                Edges.Add(new WorkflowEdgeViewModel(previous.Id, id));
            }
        }
        return node;
    }

    /// <summary>删除单个调色阶段节点，并把其前驱与后继直接相连；分支节点不处理。</summary>
    private bool RemoveGradeStageNode(WorkflowNodeViewModel node)
    {
        int incomingCount = Edges.Count(edge =>
            string.Equals(edge.To, node.Id, StringComparison.OrdinalIgnoreCase));
        int outgoingCount = Edges.Count(edge =>
            string.Equals(edge.From, node.Id, StringComparison.OrdinalIgnoreCase));
        if (incomingCount > 1 || outgoingCount > 1)
        {
            return false;
        }

        WorkflowEdgeViewModel? incoming = Edges.FirstOrDefault(edge =>
            string.Equals(edge.To, node.Id, StringComparison.OrdinalIgnoreCase));
        WorkflowEdgeViewModel? outgoing = Edges.FirstOrDefault(edge =>
            string.Equals(edge.From, node.Id, StringComparison.OrdinalIgnoreCase));
        if (incoming is not null)
        {
            Edges.Remove(incoming);
        }
        if (outgoing is not null)
        {
            Edges.Remove(outgoing);
        }
        if (incoming is not null && outgoing is not null)
        {
            Edges.Add(new WorkflowEdgeViewModel(incoming.From, outgoing.To));
        }

        if (ReferenceEquals(SelectedNode, node))
        {
            SelectedNode = null;
        }
        Nodes.Remove(node);
        return true;
    }

    /// <summary>
    /// 用调色页生成的固定线性链替换画布：load → 阶段节点 → save，按顺序连线。
    ///
    /// 设计约束：
    /// - 构建期间 <see cref="IsGradeGenerated"/> 保持 true，参数写入不触发手动编辑标记；
    /// - 节点位置确定（单行等距），保证每次同步后的画布布局一致；
    /// - 保留用户自定义名称（调用方决定传入的 name）；
    /// - 生成工作流不继承用户工作流的 SourcePath，避免自动保存覆盖用户文件。
    /// </summary>
    public void ReplaceWithGradeWorkflow(
        string name,
        string description,
        IReadOnlyList<GradeWorkflowStage> stages)
    {
        ArgumentNullException.ThrowIfNull(stages);

        bool wasGenerated = IsGradeGenerated;
        string priorSource = SourcePath;
        bool priorUserWorkflow = IsUserWorkflow;

        _isGradeBuilding = true;
        try
        {
            ClearPending();
            SelectedEdge = null;
            SelectedNode = null;
            Nodes.Clear();
            Edges.Clear();
            IsGradeGenerated = true;

            var middle = new List<GradeWorkflowStage>(stages);
            GradeWorkflowStage? loadStage = null;
            GradeWorkflowStage? saveStage = null;
            if (middle.Count > 0 && string.Equals(middle[0].Type, "load", StringComparison.OrdinalIgnoreCase))
            {
                loadStage = middle[0];
                middle.RemoveAt(0);
            }

            if (middle.Count > 0 &&
                string.Equals(middle[^1].Type, "save", StringComparison.OrdinalIgnoreCase))
            {
                saveStage = middle[^1];
                middle.RemoveAt(middle.Count - 1);
            }

            var definitions = new List<GradeWorkflowStage>(middle.Count + 2)
            {
                loadStage ?? new GradeWorkflowStage(
                    "load", new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase))
            };
            definitions.AddRange(middle);
            definitions.Add(saveStage ?? new GradeWorkflowStage(
                "save", new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)));

            for (int index = 0; index < definitions.Count; index++)
            {
                GradeWorkflowStage stage = definitions[index];
                NodeTypeDescriptor descriptor = NodeTypeSchema.Find(stage.Type)
                    ?? throw new StudioWorkflowException(
                        $"自动工作流引用了 Studio 未定义的节点类型“{stage.Type}”。");

                string id = CreateUniqueId(stage.Type);
                var parameters = descriptor.Parameters
                    .Select(static parameter => new ParameterViewModel(parameter))
                    .ToList();

                // 单行等距布局：节点宽 220，间距 40；所有阶段从同一 y 开始。
                var node = new WorkflowNodeViewModel(
                    id,
                    descriptor,
                    parameters,
                    48 + index * 260,
                    96);
                ApplyStageParameters(node, stage.Parameters);
                node.ResetExecutionState();
                node.Changed = MarkManualEdit;
                Nodes.Add(node);
            }

            for (int index = 0; index + 1 < Nodes.Count; index++)
            {
                Edges.Add(new WorkflowEdgeViewModel(Nodes[index].Id, Nodes[index + 1].Id));
            }

            SetMeta(
                string.IsNullOrWhiteSpace(name) ? "手动调色" : name.Trim(),
                description ?? string.Empty);

            // 自动同步会更新已加载的工作流：只要此前是用户工作流且有保存路径，就沿用该文件。
            // 这样调色页的修改会写回原 JSON，而不是每次生成一个新文件。
            bool keepSource = priorUserWorkflow && !string.IsNullOrWhiteSpace(priorSource);
            SourcePath = keepSource ? priorSource : string.Empty;
            IsUserWorkflow = keepSource;
            IsGradeGenerated = true;
            IsDirty = true;
            SelectedNode = Nodes.FirstOrDefault(static node => node.Type == "load") ?? Nodes.FirstOrDefault();
            GraphLoaded?.Invoke();
        }
        catch
        {
            IsGradeGenerated = false;
            throw;
        }
        finally
        {
            _isGradeBuilding = false;
        }
    }

    private static void ApplyStageParameters(
        WorkflowNodeViewModel node,
        IReadOnlyDictionary<string, JsonElement> values)
    {
        foreach (KeyValuePair<string, JsonElement> pair in values)
        {
            ParameterViewModel? parameter = node.FindParameter(pair.Key);
            if (parameter is null)
            {
                continue;
            }

            switch (parameter.Kind)
            {
                case ParameterKind.Boolean:
                    if (pair.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        parameter.BoolValue = pair.Value.GetBoolean();
                    }

                    break;

                case ParameterKind.Integer:
                case ParameterKind.Decimal:
                    if (pair.Value.ValueKind == JsonValueKind.Number)
                    {
                        parameter.Text = pair.Value.GetRawText();
                    }

                    break;

                case ParameterKind.Choice:
                    if (pair.Value.ValueKind == JsonValueKind.String)
                    {
                        string text = pair.Value.GetString() ?? string.Empty;
                        bool allowed = parameter.Descriptor.AllowCustom ||
                                       parameter.Options.Any(option =>
                                           string.Equals(option, text, StringComparison.OrdinalIgnoreCase));
                        if (allowed)
                        {
                            parameter.Text = text;
                        }
                        else if (parameter.Options.Count > 0)
                        {
                            // 模型目录缺失时避免把不存在于下拉选项的 id 写进严格 Choice 参数。
                            parameter.Text = parameter.Options[0];
                        }
                    }

                    break;

                default:
                    if (pair.Value.ValueKind == JsonValueKind.String)
                    {
                        parameter.Text = pair.Value.GetString() ?? string.Empty;
                    }

                    break;
            }
        }
    }

    private void ClearEdgeSelection()
    {
        if (_selectedEdge is null)
        {
            return;
        }

        _selectedEdge.IsSelected = false;
        _selectedEdge = null;
        OnPropertyChanged(nameof(SelectedEdge));
        OnPropertyChanged(nameof(HasSelectedEdge));
    }

    private void OnNodesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (WorkflowNodeViewModel node in e.OldItems.OfType<WorkflowNodeViewModel>())
            {
                node.PropertyChanged -= OnNodePropertyChanged;
            }
        }

        if (e.NewItems is not null)
        {
            foreach (WorkflowNodeViewModel node in e.NewItems.OfType<WorkflowNodeViewModel>())
            {
                node.PropertyChanged += OnNodePropertyChanged;
            }
        }

        OnPropertyChanged(nameof(NodeTypes));
    }

    /// <summary>节点参数被编辑（色轮/曲线等）；视频页用它触发纯调色预览刷新。</summary>
    public event EventHandler? ParametersEdited;

    private void OnNodePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 参数编辑只会改变 Summary；位置变化由 node.Changed 单独处理
        if (e.PropertyName == nameof(WorkflowNodeViewModel.Summary))
        {
            MarkManualEdit();
            ParametersEdited?.Invoke(this, EventArgs.Empty);
        }
    }

    private string BuildJson(string? imagePath, string? outputDirectory, bool includeUi)
    {
        string name = (Name ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            name = "未命名工作流";
        }

        if (name.Length > WorkflowGraph.MaxNameLength)
        {
            throw new StudioWorkflowException($"工作流名称过长（{name.Length}，上限 {WorkflowGraph.MaxNameLength}）。");
        }

        string description = (Description ?? string.Empty).Trim();
        if (description.Length > WorkflowGraph.MaxDescriptionLength)
        {
            throw new StudioWorkflowException(
                $"工作流描述过长（{description.Length}，上限 {WorkflowGraph.MaxDescriptionLength}）。");
        }

        if (Nodes.Count == 0)
        {
            throw new StudioWorkflowException("工作流至少需要一个节点。");
        }

        var errors = new List<string>();
        foreach (WorkflowNodeViewModel node in Nodes)
        {
            foreach (ParameterViewModel parameter in node.Parameters)
            {
                if (!parameter.Validate())
                {
                    errors.Add($"节点“{node.DisplayName}”：{parameter.ValidationError}");
                }
            }
        }

        if (errors.Count > 0)
        {
            throw new StudioWorkflowException(string.Join(Environment.NewLine, errors.Distinct()));
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            writer.WriteStartObject();
            writer.WriteString("name", name);
            writer.WriteString("description", description);

            writer.WriteStartArray("nodes");
            foreach (WorkflowNodeViewModel node in Nodes)
            {
                writer.WriteStartObject();
                writer.WriteString("id", node.Id);
                writer.WriteString("type", node.Type);
                writer.WriteStartObject("params");
                foreach (ParameterViewModel parameter in node.Parameters)
                {
                    if (imagePath is not null &&
                        string.Equals(node.Type, "load", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(parameter.Key, "path", StringComparison.OrdinalIgnoreCase))
                    {
                        writer.WriteString("path", imagePath);
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(outputDirectory) &&
                        string.Equals(node.Type, "save", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(parameter.Key, "directory", StringComparison.OrdinalIgnoreCase) &&
                        parameter.Text.Trim().Length == 0)
                    {
                        writer.WriteString("directory", outputDirectory);
                        continue;
                    }

                    if (!parameter.TryWrite(writer, out string? error))
                    {
                        if (error is not null)
                        {
                            throw new StudioWorkflowException($"节点“{node.DisplayName}”：{error}");
                        }
                    }
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            writer.WriteStartArray("edges");
            foreach (WorkflowEdgeViewModel edge in Edges)
            {
                writer.WriteStartArray();
                writer.WriteStringValue(edge.From);
                writer.WriteStringValue(edge.To);
                writer.WriteEndArray();
            }

            writer.WriteEndArray();

            if (includeUi)
            {
                writer.WriteStartObject("ui");
                writer.WriteStartArray("nodes");
                foreach (WorkflowNodeViewModel node in Nodes)
                {
                    writer.WriteStartObject();
                    writer.WriteString("id", node.Id);
                    writer.WriteNumber("x", Math.Round(node.X, 1));
                    writer.WriteNumber("y", Math.Round(node.Y, 1));
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private bool WouldCreateCycle(string fromId, string toId)
    {
        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var children = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (WorkflowNodeViewModel node in Nodes)
        {
            inDegree[node.Id] = 0;
            children[node.Id] = [];
        }

        foreach (WorkflowEdgeViewModel edge in Edges)
        {
            if (inDegree.ContainsKey(edge.From) && inDegree.ContainsKey(edge.To))
            {
                inDegree[edge.To]++;
                children[edge.From].Add(edge.To);
            }
        }

        if (!inDegree.ContainsKey(toId) || !children.ContainsKey(fromId))
        {
            return false;
        }

        inDegree[toId]++;
        children[fromId].Add(toId);

        var queue = new Queue<string>();
        foreach (KeyValuePair<string, int> pair in inDegree)
        {
            if (pair.Value == 0)
            {
                queue.Enqueue(pair.Key);
            }
        }

        int processed = 0;
        while (queue.Count > 0)
        {
            string id = queue.Dequeue();
            processed++;
            foreach (string child in children[id])
            {
                inDegree[child]--;
                if (inDegree[child] == 0)
                {
                    queue.Enqueue(child);
                }
            }
        }

        return processed != Nodes.Count;
    }

    private string CreateUniqueId(string type)
    {
        string baseId = type;
        if (FindNode(baseId) is null)
        {
            return baseId;
        }

        for (int index = 2; index < 1000; index++)
        {
            string candidate = $"{type}{index}";
            if (candidate.Length > WorkflowGraph.MaxIdLength)
            {
                break;
            }

            if (FindNode(candidate) is null)
            {
                return candidate;
            }
        }

        throw new StudioWorkflowException("无法生成唯一的节点 id，请先清理工作流。");
    }

    private void SetMeta(string name, string description)
    {
        _name = name;
        _description = description;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Description));
    }

    private static Dictionary<string, NodePosition> ReadPositions(string json)
    {
        var result = new Dictionary<string, NodePosition>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("ui", out JsonElement ui) ||
                ui.ValueKind != JsonValueKind.Object ||
                !ui.TryGetProperty("nodes", out JsonElement nodes) ||
                nodes.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (JsonElement item in nodes.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object ||
                    !item.TryGetProperty("id", out JsonElement idElement) ||
                    idElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                if (!item.TryGetProperty("x", out JsonElement xElement) ||
                    !item.TryGetProperty("y", out JsonElement yElement) ||
                    !xElement.TryGetDouble(out double x) ||
                    !yElement.TryGetDouble(out double y) ||
                    !double.IsFinite(x) || !double.IsFinite(y))
                {
                    continue;
                }

                string? id = idElement.GetString();
                if (!string.IsNullOrWhiteSpace(id))
                {
                    result[id] = new NodePosition(Math.Clamp(x, -4000, 8000), Math.Clamp(y, -4000, 8000));
                }
            }
        }
        catch (JsonException)
        {
            // 位置信息损坏只影响布局，工作流主体已通过 Core 校验
        }

        return result;
    }

    private static string SafeFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }
    }

    private readonly record struct NodePosition(double X, double Y);
}

/// <summary>工作流运行日志（紧凑队列条与检查器共用，来源为引擎日志/运行结果）。</summary>
public sealed record WorkflowRunLogEntry(
    DateTimeOffset Timestamp,
    LogLevel Level,
    string Source,
    string Message)
{
    public string TimeText => Timestamp.ToLocalTime().ToString("HH:mm:ss");

    public string LevelText => Level switch
    {
        LogLevel.Debug => "DBG",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        _ => "INF"
    };
}
