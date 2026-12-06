using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using LumaCraft.Core.Models;
using LumaCraft.Core.Ffmpeg;
using LumaCraft.Core.Grading;
using LumaCraft.Core.Video;
using CoreAppPaths = LumaCraft.Core.Config.AppPaths;
using LumaCraft.Core.Workflow;
using LumaCraft.Studio.MVVM;
using LumaCraft.Studio.Services;
using LumaCraft.Studio.Views;
using LumaCraft.Studio.Workflow;
using SkiaSharp;

namespace LumaCraft.Studio.ViewModels;

/// <summary>
/// 主窗口 ViewModel：图片库、前后对比、工作流执行、日志、横幅与状态栏。
///
/// 线程模型：
/// - 所有可见状态只在 UI 线程修改；
/// - 解码/编码/推理在后台线程，通过 await 回 UI 线程或 IProgress 汇入；
/// - 每类长任务都有独立 CancellationTokenSource，切换图片/重跑/关闭时取消旧任务。
/// </summary>
public sealed class MainViewModel : ObservableObject
{
    private const int MaxLogEntries = 2000;
    private const int MaxImages = 500;

    /// <summary>规范 8.4：参数/预览快速切换时先防抖 150ms，避免逐键解码。</summary>
    private const int PreviewDebounceMilliseconds = 150;

    private readonly StudioContext _context;
    private readonly Func<string, bool> _confirm;
    private readonly Dispatcher _dispatcher;
    private ModelManagerViewModel? _modelManager;

    private ImageItemViewModel? _selectedImage;
    private PresetWorkflow? _selectedPreset;
    private string _selectedAddNodeType = "load";
    private ImageSource? _beforeImage;
    private ImageSource? _afterImage;
    private int _beforeSourceWidth;
    private int _beforeSourceHeight;
    private int _afterSourceWidth;
    private int _afterSourceHeight;
    private string _beforeInfoText = string.Empty;
    private string _afterInfoText = string.Empty;
    private bool _isPreviewLoading;
    private bool _isRunning;
    private double _progressPercent;
    private bool _isProgressVisible;
    private string _statusText = "就绪";
    private string _cudaSummary = "CUDA 驱动探测中…";
    private bool _cudaDetected;
    private string _modelsSummary = "模型加载中…";
    private string _exportDirectoryText = "未设置导出目录";
    private bool _hasExportDirectory;
    private string _lastSavedFile = string.Empty;
    private bool _isLogVisible; // 规范 2.9：日志默认隐藏，用户展开后由布局持久化恢复
    private double _canvasZoomPercent = 100;
    private string _logFilter = "all";
    private bool _autoScrollLogs = true;
    private string _lastLogText = "暂无日志";
    private readonly ICollectionView _logsView;

    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _previewDebounceCts;
    private CancellationTokenSource? _thumbnailCts;
    private CancellationTokenSource? _runCts;

    /// <summary>最近一次解码的 1800px 预览帧（BGRA），供调色页后台渲染复用。</summary>
    private PreviewFrame? _beforePreviewFrame;

    private readonly DispatcherTimer _gradeSyncTimer;
    private bool _gradeSyncInProgress;
    private bool _gradeApplyInProgress;
    private bool _gradeNameCustomized;
    private string _autoGradeName = string.Empty;
    private DateTime _lastGradeAutoSaveUtc = DateTime.MinValue;

    /// <summary>
    /// 手机远程处理读取画布快照：在 UI 线程导出，包含尚未保存的参数（如超分上限）。
    /// 导出失败返回 null，手机端回退到磁盘上的工作流文件。
    /// </summary>
    private StudioWorkflowSnapshot? GetActiveWorkflowSnapshot()
    {
        try
        {
            return _dispatcher.Invoke(() =>
            {
                try
                {
                    string? source = Canvas.SourcePath;
                    string name = string.IsNullOrWhiteSpace(Canvas.Name) ? "当前画布" : Canvas.Name;
                    return new StudioWorkflowSnapshot(
                        source,
                        name,
                        Canvas.BuildGraphJsonSnapshot());
                }
                catch
                {
                    return null;
                }
            });
        }
        catch
        {
            return null;
        }
    }

    public MainViewModel(StudioContext context, Func<string, bool> confirm)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _confirm = confirm ?? (_ => true);
        _dispatcher = Dispatcher.CurrentDispatcher;

        Canvas = new WorkflowCanvasViewModel(context.Registry);
        _context.ActiveWorkflowProvider = GetActiveWorkflowSnapshot;
        Palette = new NodePaletteViewModel(context.Registry);
        Banner = new BannerViewModel();
        PhoneSync = new PhoneSyncViewModel(context.PhoneSync);
        Images = new ObservableCollection<ImageItemViewModel>();
        Presets = new ObservableCollection<PresetWorkflow>();
        Logs = new ObservableCollection<UiLogEntry>();

        Grade = new GradeViewModel(
            context,
            () => _beforePreviewFrame,
            message =>
            {
                StatusText = message;
                UiLog.Warn(message, "调色");
            });
        Grade.PreviewReady += (frame, info) => ApplyGradePreview(frame, info);
        Grade.StateChanged += OnGradeStateChanged;
        Grade.ImmediateSyncRequested += OnGradeImmediateSyncRequested;
        Video = new VideoViewModel(this);
        Video.PropertyChanged += OnVideoPropertyChanged;

        _gradeSyncTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(600)
        };
        _gradeSyncTimer.Tick += (_, _) =>
        {
            _gradeSyncTimer.Stop();
            TrySyncGradeWorkflow();
        };

        // 日志过滤只影响视图，不复制/裁剪原始日志；最多 2000 条的截断仍在 Add 时执行。
        _logsView = CollectionViewSource.GetDefaultView(Logs);
        _logsView.Filter = FilterLogEntry;

        RunCommand = new AsyncRelayCommand(
            RunWorkflowAsync,
            CanRun,
            ex => ShowBanner("运行异常", ex.Message, ex.ToString(), true));
        CancelCommand = new RelayCommand(CancelRun, () => IsRunning);
        SaveWorkflowCommand = new RelayCommand(() => SaveWorkflow(), () => !IsRunning);
        ExportWorkflowCommand = new RelayCommand(ExportWorkflow, () => !IsRunning && Canvas.Nodes.Count > 0);
        ChooseWorkflowExportDirectoryCommand = new RelayCommand(ChooseWorkflowExportDirectory);
        OpenWorkflowExportDirectoryCommand = new RelayCommand(OpenWorkflowExportDirectory);
        LoadPresetCommand = new RelayCommand(LoadSelectedPreset, () => !IsRunning && SelectedPreset is not null);
        OpenWorkflowsFolderCommand = new RelayCommand(OpenWorkflowsFolder);
        RefreshPresetsCommand = new RelayCommand(() => RefreshPresets());
        DeletePresetCommand = new RelayCommand(
            DeleteSelectedPreset,
            () => !IsRunning && SelectedPreset is { IsUser: true });
        AddNodeCommand = new RelayCommand(
            AddSelectedNode, () => !IsRunning && !string.IsNullOrWhiteSpace(SelectedAddNodeType));
        DeleteNodeCommand = new RelayCommand(
            DeleteSelectedNode, () => !IsRunning && Canvas.SelectedNode is not null);
        CopyLogCommand = new RelayCommand(CopyLogs, () => Logs.Count > 0);
        ClearLogCommand = new RelayCommand(ClearLogs, () => Logs.Count > 0);
        ToggleLogCommand = new RelayCommand(() => IsLogVisible = !IsLogVisible);
        OpenExportDirectoryCommand = new RelayCommand(OpenExportDirectory, () => HasExportDirectory);
        CopyExportPathCommand = new RelayCommand(CopyExportPath, () => HasExportDirectory);
        RevealLastSavedCommand = new RelayCommand(RevealLastSaved, () => HasLastSaved);

        ResetGradeCommand = new RelayCommand(ResetGrade, () => !IsRunning);
        GenerateGradeWorkflowCommand = new RelayCommand(
            () => GenerateGradeWorkflow(force: true),
            () => SelectedImage is not null && !IsRunning);
        ApplyGradeCommand = new AsyncRelayCommand(
            ApplyGradeAsync,
            () => SelectedImage is not null && !IsRunning,
            ex => ShowBanner("应用调色失败", ex.Message, ex.ToString(), true));

        Images.CollectionChanged += OnImagesChanged;
        Canvas.PropertyChanged += OnCanvasPropertyChanged;
        Canvas.Nodes.CollectionChanged += (_, _) => RefreshCommands();
        Canvas.Edges.CollectionChanged += (_, _) => RefreshCommands();
        Logs.CollectionChanged += (_, _) =>
        {
            (CopyLogCommand as RelayCommand)?.RaiseCanExecuteChanged();
            (ClearLogCommand as RelayCommand)?.RaiseCanExecuteChanged();
        };

        UiLog.EntryAdded += OnUiLogEntry;
        RefreshExportInfo();
        RefreshModelsSummary();
    }

    public WorkflowCanvasViewModel Canvas { get; }

    /// <summary>ComfyUI 风格节点库（分类 + 搜索 + 可用性）。</summary>
    public NodePaletteViewModel Palette { get; }

    public BannerViewModel Banner { get; }

    /// <summary>手机同步窗口共用的 ViewModel；服务随 Studio 启动，窗口关闭不停止。</summary>
    public PhoneSyncViewModel PhoneSync { get; }

    /// <summary>调色页 ViewModel：手动调色状态、历史、预览与自动工作流映射。</summary>
    public GradeViewModel Grade { get; }

    /// <summary>视频处理页 ViewModel：播放对比、调色导出与 AI 工作流逐节点处理。</summary>
    public VideoViewModel Video { get; }

    public ObservableCollection<ImageItemViewModel> Images { get; }

    public ObservableCollection<PresetWorkflow> Presets { get; }

    public ObservableCollection<UiLogEntry> Logs { get; }

    /// <summary>日志抽屉的筛选视图（全部 / 信息 / 警告 / 错误），供 ListBox 绑定。</summary>
    public ICollectionView LogsView => _logsView;

    public IReadOnlyList<NodeTypeDescriptor> NodeTypes => Canvas.NodeTypes;

    public RelayCommand? CopyLogCommand { get; }
    public RelayCommand? ClearLogCommand { get; }
    public RelayCommand? ToggleLogCommand { get; }
    public RelayCommand? OpenExportDirectoryCommand { get; }
    public RelayCommand? CopyExportPathCommand { get; }
    public RelayCommand? RevealLastSavedCommand { get; }
    public AsyncRelayCommand RunCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand SaveWorkflowCommand { get; }
    public RelayCommand ExportWorkflowCommand { get; }
    public RelayCommand ChooseWorkflowExportDirectoryCommand { get; }
    public RelayCommand OpenWorkflowExportDirectoryCommand { get; }
    public RelayCommand LoadPresetCommand { get; }
    public RelayCommand OpenWorkflowsFolderCommand { get; }
    public RelayCommand RefreshPresetsCommand { get; }
    public RelayCommand DeletePresetCommand { get; }
    public RelayCommand AddNodeCommand { get; }
    public RelayCommand DeleteNodeCommand { get; }
    public RelayCommand ResetGradeCommand { get; }
    public RelayCommand GenerateGradeWorkflowCommand { get; }
    public AsyncRelayCommand ApplyGradeCommand { get; }

    public ImageItemViewModel? SelectedImage
    {
        get => _selectedImage;
        set
        {
            // 视频不进入图片预览/工作流管线（否则会被当作图片解码并报“格式损坏”）；
            // 视频由调色页的视频模式播放。
            if (value?.IsVideo == true)
            {
                return;
            }

            if (SetProperty(ref _selectedImage, value))
            {
                OnPropertyChanged(nameof(HasSelectedImage));
                RefreshCommands();
                SchedulePreview(value);
            }
        }
    }

    public bool HasSelectedImage => SelectedImage is not null;

    /// <summary>工作流 JSON 的自定义导出目录；空表示使用默认工作流库目录。</summary>
    public string WorkflowExportDirectory
    {
        get => _context.Settings.WorkflowExportDirectory;
        set
        {
            string normalized = (value ?? string.Empty).Trim();
            if (string.Equals(_context.Settings.WorkflowExportDirectory, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _context.Settings.WorkflowExportDirectory = normalized;
            SettingsQuiet();
            OnPropertyChanged();
        }
    }

    public PresetWorkflow? SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (SetProperty(ref _selectedPreset, value))
            {
                (LoadPresetCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (DeletePresetCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public string SelectedAddNodeType
    {
        get => _selectedAddNodeType;
        set
        {
            if (SetProperty(ref _selectedAddNodeType, value ?? string.Empty))
            {
                (AddNodeCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public ImageSource? BeforeImage
    {
        get => _beforeImage;
        private set
        {
            if (SetProperty(ref _beforeImage, value))
            {
                OnPropertyChanged(nameof(HasBeforeImage));
            }
        }
    }

    public ImageSource? AfterImage
    {
        get => _afterImage;
        private set
        {
            if (SetProperty(ref _afterImage, value))
            {
                OnPropertyChanged(nameof(HasAfterImage));
            }
        }
    }

    public bool HasBeforeImage => BeforeImage is not null;

    public bool HasAfterImage => AfterImage is not null;

    public int BeforeSourceWidth
    {
        get => _beforeSourceWidth;
        private set => SetProperty(ref _beforeSourceWidth, value);
    }

    public int BeforeSourceHeight
    {
        get => _beforeSourceHeight;
        private set => SetProperty(ref _beforeSourceHeight, value);
    }

    public int AfterSourceWidth
    {
        get => _afterSourceWidth;
        private set => SetProperty(ref _afterSourceWidth, value);
    }

    public int AfterSourceHeight
    {
        get => _afterSourceHeight;
        private set => SetProperty(ref _afterSourceHeight, value);
    }

    public string BeforeInfoText
    {
        get => _beforeInfoText;
        private set => SetProperty(ref _beforeInfoText, value);
    }

    public string AfterInfoText
    {
        get => _afterInfoText;
        private set => SetProperty(ref _afterInfoText, value);
    }

    public bool IsPreviewLoading
    {
        get => _isPreviewLoading;
        private set => SetProperty(ref _isPreviewLoading, value);
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetProperty(ref _isRunning, value))
            {
                RefreshCommands();
            }
        }
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        private set => SetProperty(ref _progressPercent, Math.Clamp(value, 0, 100));
    }

    public bool IsProgressVisible
    {
        get => _isProgressVisible;
        private set => SetProperty(ref _isProgressVisible, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string CudaSummary
    {
        get => _cudaSummary;
        private set => SetProperty(ref _cudaSummary, value);
    }

    public bool CudaDetected
    {
        get => _cudaDetected;
        private set => SetProperty(ref _cudaDetected, value);
    }

    public string ModelsSummary
    {
        get => _modelsSummary;
        private set => SetProperty(ref _modelsSummary, value);
    }

    public string ExportDirectoryText
    {
        get => _exportDirectoryText;
        private set => SetProperty(ref _exportDirectoryText, value);
    }

    public bool HasExportDirectory
    {
        get => _hasExportDirectory;
        private set => SetProperty(ref _hasExportDirectory, value);
    }

    public string LastSavedFile
    {
        get => _lastSavedFile;
        private set
        {
            if (SetProperty(ref _lastSavedFile, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(HasLastSaved));
            }
        }
    }

    public bool HasLastSaved => LastSavedFile.Length > 0;

    public bool IsLogVisible
    {
        get => _isLogVisible;
        set => SetProperty(ref _isLogVisible, value);
    }

    /// <summary>当前日志级别筛选：all / info / warning / error。</summary>
    public string LogFilter => _logFilter;

    /// <summary>自动滚动开关；用户手动向上滚动时由视图关闭，避免抢夺滚动位置。</summary>
    public bool AutoScrollLogs
    {
        get => _autoScrollLogs;
        set => SetProperty(ref _autoScrollLogs, value);
    }

    /// <summary>状态栏最后一条日志摘要（级别图标 + 时间 + 截断消息）。</summary>
    public string LastLogText
    {
        get => _lastLogText;
        private set => SetProperty(ref _lastLogText, value ?? string.Empty);
    }

    /// <summary>未保存工作流退出策略，读写持久化设置。</summary>
    public string UnsavedWorkflowPolicy
    {
        get => UnsavedWorkflowPolicies.Normalize(_context.Settings.UnsavedWorkflowPolicy);
        set
        {
            string normalized = UnsavedWorkflowPolicies.Normalize(value);
            if (string.Equals(_context.Settings.UnsavedWorkflowPolicy, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _context.Settings.UnsavedWorkflowPolicy = normalized;
            SettingsQuiet();
            OnPropertyChanged();
        }
    }

    /// <summary>切换日志级别筛选（只刷新视图，不复制集合）。</summary>
    public void SetLogFilter(string filter)
    {
        string normalized = (filter ?? "all").Trim().ToLowerInvariant();
        if (normalized is not ("all" or "info" or "warning" or "error"))
        {
            normalized = "all";
        }

        if (string.Equals(_logFilter, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _logFilter = normalized;
        _logsView.Refresh();
        OnPropertyChanged(nameof(LogFilter));
    }

    private bool FilterLogEntry(object item)
    {
        if (item is not UiLogEntry entry)
        {
            return true;
        }

        return _logFilter switch
        {
            "info" => entry.Level == LogLevel.Info,
            "warning" => entry.Level == LogLevel.Warning,
            "error" => entry.Level == LogLevel.Error,
            _ => true,
        };
    }

    /// <summary>工作流画布缩放百分比（5–400），由 WorkflowCanvasView 同步到状态栏/页面工具栏。</summary>
    public double CanvasZoomPercent
    {
        get => _canvasZoomPercent;
        private set => SetProperty(ref _canvasZoomPercent, Math.Clamp(value, 5, 400));
    }

    /// <summary>画布缩放变化入口；高频调用只更新一个属性，不做额外布局或日志。</summary>
    public void SetCanvasZoomPercent(double percent)
    {
        if (!double.IsFinite(percent))
        {
            return;
        }

        CanvasZoomPercent = Math.Round(percent, 1);
    }

    public string ImageCountText => $"{Images.Count} 张图片";

    public bool HasImages => Images.Count > 0;

    /// <summary>最近一次打开图片/文件夹的位置（供文件对话框使用）。</summary>
    public string LastImageDirectory
    {
        get => _context.Settings.LastImageDirectory;
        set
        {
            string directory = value ?? string.Empty;
            if (!string.Equals(_context.Settings.LastImageDirectory, directory, StringComparison.Ordinal))
            {
                _context.Settings.LastImageDirectory = directory;
                SettingsQuiet();
            }
        }
    }

    /// <summary>窗口显示后调用：加载工作流、刷新状态、异步探测 CUDA。</summary>
    public async Task InitializeAsync()
    {
        try
        {
            RefreshModelsSummary();
            RefreshExportInfo();
            RefreshPresets();

            if (_context.Catalog is null)
            {
                ShowBanner(
                    "模型目录未加载",
                    _context.ModelLoadError ?? "未找到 models/catalog.json，超分节点将不可用。",
                    AppPaths.CatalogPath,
                    true);
            }

            // 启动时不自动加载任何工作流；用户必须在工作流面板点击“加载”。
            // 仅把上次使用的工作流预先选中，方便一键加载，不改变画布内容。
            if (Presets.Count > 0)
            {
                SelectedPreset = Presets.FirstOrDefault(preset =>
                    string.Equals(preset.FilePath, _context.Settings.LastWorkflowFile, StringComparison.OrdinalIgnoreCase))
                    ?? Presets[0];
            }

            StatusText = Presets.Count > 0
                ? "请选择工作流并点击“加载”"
                : "工作流库为空，可新建节点或导入 JSON";
            UiLog.Info("启动时不自动加载工作流；请在工作流面板点击“加载”。", "工作流");

            CudaSummary = "CUDA 驱动探测中…";
            var probe = await CudaProbe.DetectAsync().ConfigureAwait(true);
            CudaDetected = probe.Detected;
            CudaSummary = probe.Summary;
            UiLog.Info($"CUDA 探测：{probe.Summary}", "系统");
        }
        catch (Exception ex)
        {
            AppLog.Error("主界面初始化失败", ex);
            ShowBanner("初始化未完成", ex.Message, ex.ToString(), true);
        }
        finally
        {
            RefreshCommands();
        }
    }

    /// <summary>
    /// 从图库移除图片条目；<paramref name="deleteFiles"/> 为 true 时同时删除磁盘文件。
    /// 删除文件不可恢复，必须先经过确认。
    /// </summary>
    public void RemoveImages(IReadOnlyCollection<ImageItemViewModel> items, bool deleteFiles = false)
    {
        if (items is null || items.Count == 0)
        {
            return;
        }

        List<ImageItemViewModel> targets = items.Distinct().ToList();
        if (deleteFiles)
        {
            string message =
                $"将从磁盘永久删除 {targets.Count} 个文件，删除后不可恢复。\n\n继续？";
            if (!_confirm(message))
            {
                return;
            }
        }

        ImageItemViewModel? current = SelectedImage;
        int removed = 0;
        int deletedFiles = 0;
        int failedDeletes = 0;

        foreach (ImageItemViewModel item in targets)
        {
            if (deleteFiles)
            {
                try
                {
                    if (File.Exists(item.FilePath))
                    {
                        File.Delete(item.FilePath);
                        deletedFiles++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                               or ArgumentException or NotSupportedException)
                {
                    failedDeletes++;
                    UiLog.Warn($"删除文件失败（{item.FilePath}）：{ex.Message}", "图库");
                }
            }

            if (Images.Remove(item))
            {
                removed++;
            }
        }

        if (removed == 0)
        {
            return;
        }

        if (current is not null && !Images.Contains(current))
        {
            SelectedImage = Images.LastOrDefault();
        }

        StatusText = deleteFiles
            ? $"已删除 {deletedFiles} 个文件" + (failedDeletes > 0 ? $"，{failedDeletes} 个失败" : string.Empty)
            : $"已从图库移除 {removed} 张（文件仍在磁盘）";
        UiLog.Info(
            deleteFiles
                ? $"已从图库移除 {removed} 个条目，删除磁盘文件 {deletedFiles} 个，失败 {failedDeletes} 个。"
                : $"已从图库移除 {removed} 个条目，未删除磁盘文件。",
            "图库");
    }

    /// <summary>
    /// 清理已在资源管理器/外部工具中删除、但图库仍保留缩略图的条目。
    /// 返回清理数量；不存在的文件不会再次出现在图库。
    /// </summary>
    public int CleanMissingImages()
    {
        var missing = Images
            .Where(item => !File.Exists(item.FilePath))
            .ToList();
        if (missing.Count == 0)
        {
            return 0;
        }

        ImageItemViewModel? current = SelectedImage;
        foreach (ImageItemViewModel item in missing)
        {
            Images.Remove(item);
        }

        if (current is not null && !Images.Contains(current))
        {
            SelectedImage = Images.LastOrDefault();
        }

        StatusText = $"已清理 {missing.Count} 个失效缩略图";
        UiLog.Info($"图库清理：移除 {missing.Count} 个磁盘上已不存在的文件条目。", "图库");
        return missing.Count;
    }

    /// <summary>从对话框/拖拽导入图片。任何单个文件失败都不会中断整体导入。</summary>
    public async Task ImportFilesAsync(IReadOnlyList<string> paths)
    {
        if (paths is null || paths.Count == 0)
        {
            return;
        }

        try
        {
            var accepted = new List<string>();
            int skipped = 0;

            foreach (string raw in paths)
            {
                try
                {
                    if (Directory.Exists(raw))
                    {
                        foreach (string file in Directory.EnumerateFiles(raw, "*", SearchOption.TopDirectoryOnly))
                        {
                            if (AppPaths.IsSupportedMedia(file))
                            {
                                accepted.Add(file);
                            }
                            else
                            {
                                skipped++;
                            }
                        }
                    }
                    else if (File.Exists(raw) && AppPaths.IsSupportedMedia(raw))
                    {
                        accepted.Add(raw);
                    }
                    else
                    {
                        skipped++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    skipped++;
                    AppLog.Warn($"导入路径失败（{raw}）：{ex.Message}");
                }
            }

            var existing = new HashSet<string>(Images.Select(static image => image.FilePath), StringComparer.OrdinalIgnoreCase);
            int capacity = Math.Max(0, MaxImages - Images.Count);
            var fresh = accepted
                .Select(TryGetFullPath)
                .Where(static path => path is not null)
                .Select(static path => path!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(path => !existing.Contains(path))
                .Take(capacity)
                .ToList();

            int overflow = Math.Max(0, accepted.Distinct(StringComparer.OrdinalIgnoreCase).Count() - fresh.Count - skipped);

            if (fresh.Count == 0)
            {
                ShowBanner(
                    "没有导入新文件",
                    skipped > 0 ? "所选内容不是受支持的图片/视频，或已经在图库中。" : "所选文件已经在图库中。",
                    null,
                    false);
                return;
            }

            var newItems = new List<ImageItemViewModel>(fresh.Count);
            foreach (string path in fresh)
            {
                try
                {
                    newItems.Add(new ImageItemViewModel(path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    AppLog.Warn($"创建图片条目失败（{path}）：{ex.Message}");
                }
            }

            foreach (ImageItemViewModel item in newItems)
            {
                Images.Add(item);
            }

            // 自动选中第一张图片；视频不设为当前图片（避免图片预览去解码视频）。
            if (SelectedImage is null)
            {
                ImageItemViewModel? firstStill = newItems.FirstOrDefault(static item => !item.IsVideo);
                if (firstStill is not null)
                {
                    SelectedImage = firstStill;
                }
            }

            string skipText = skipped > 0 ? $"，跳过 {skipped} 个不支持项" : string.Empty;
            string overflowText = overflow > 0 ? $"，{overflow} 张超出 {MaxImages} 张上限" : string.Empty;
            StatusText = $"已导入 {newItems.Count} 个文件{skipText}{overflowText}";
            UiLog.Info($"图库导入 {newItems.Count} 个文件。", "图库");

            await GenerateThumbnailsAsync(newItems).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Error("导入图片失败", ex);
            ShowBanner("导入图片失败", ex.Message, ex.ToString(), true);
        }
    }

    public BatchViewModel CreateBatchViewModel(
        IReadOnlyList<ImageItemViewModel> images,
        string? folderPath = null)
    {
        return new BatchViewModel(_context, Canvas, images, folderPath);
    }

    /// <summary>创建视频补帧页的 ViewModel（共享设置、模型目录与取消确认）。</summary>
    public InterpolateViewModel CreateInterpolateViewModel()
    {
        return new InterpolateViewModel(_context, _confirm);
    }

    /// <summary>创建模型管理窗口的 ViewModel（与模型页共享同一实例，避免两套状态分叉）。</summary>
    public ModelManagerViewModel CreateModelManagerViewModel()
    {
        return ModelManager;
    }

    /// <summary>模型页/模型窗口共用的模型管理 ViewModel；首次访问时惰性创建。</summary>
    public ModelManagerViewModel ModelManager => _modelManager ??= new ModelManagerViewModel(_context, _confirm);

    /// <summary>模型操作完成后刷新卡片与状态栏汇总。</summary>
    public void RefreshModelManager()
    {
        _modelManager?.RefreshAll();
        RefreshModelsSummary();
    }

    /// <summary>创建设置窗口的 ViewModel。</summary>
    public SettingsViewModel CreateSettingsViewModel()
    {
        return new SettingsViewModel(_context);
    }

    /// <summary>刷新模型安装汇总（模型管理窗口关闭后调用）。</summary>
    public void RefreshModelsSummary()
    {
        try
        {
            if (_context.Catalog is null)
            {
                ModelsSummary = "模型目录不可用";
                return;
            }

            int installed = 0;
            foreach (ModelDescriptor descriptor in _context.Catalog.Models)
            {
                if (_context.Models?.IsInstalled(descriptor) == true)
                {
                    installed++;
                }
            }

            ModelsSummary = $"模型 {installed}/{_context.Catalog.Models.Count} 已安装";
        }
        catch (Exception ex)
        {
            ModelsSummary = "模型状态未知";
            AppLog.Warn($"刷新模型汇总失败：{ex.Message}");
        }
    }

    /// <summary>设置保存后刷新导出目录与状态栏。</summary>
    public void RefreshFromSettings()
    {
        RefreshExportInfo();
        StatusText = "设置已更新";
    }

    public void RefreshExportInfo()
    {
        string directory = (_context.Settings.ExportDirectory ?? string.Empty).Trim();
        bool exists = false;
        if (directory.Length > 0)
        {
            try
            {
                exists = Directory.Exists(directory);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                exists = false;
            }
        }

        HasExportDirectory = exists;
        ExportDirectoryText = directory.Length == 0
            ? "未设置导出目录"
            : exists ? directory : $"{directory}（不存在）";
        (OpenExportDirectoryCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (CopyExportPathCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    public void ShowBanner(string title, string message, string? detail = null, bool isError = true)
    {
        Banner.Show(title, message, detail, isError);
    }

    /// <summary>关闭窗口前确认：运行中或未保存修改都会询问。</summary>
    public bool CanCloseWindow()
    {
        if (IsRunning && !_confirm("工作流正在运行，关闭窗口将取消当前任务。\n\n确定关闭？"))
        {
            return false;
        }

        if (Canvas.IsDirty && !_confirm("工作流有未保存的修改，关闭后将丢失。\n\n确定关闭？"))
        {
            return false;
        }

        return true;
    }

    /// <summary>窗口关闭 / 应用退出时释放：取消任务、保存设置、退订日志。</summary>
    public void Shutdown()
    {
        try
        {
            _previewDebounceCts?.Cancel();
            _previewCts?.Cancel();
            _thumbnailCts?.Cancel();
            _runCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 令牌已释放
        }

        _gradeSyncTimer.Stop();
        Grade.Dispose();

        try
        {
            _context.SettingsStore.Save(_context.Settings);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"退出保存设置失败：{ex.Message}");
        }

        UiLog.EntryAdded -= OnUiLogEntry;
    }

    private bool CanRun()
    {
        return !IsRunning &&
               Canvas.Nodes.Count > 0 &&
               (SelectedImage is not null || Video.HasVideo);
    }

    /// <summary>视频打开/关闭时刷新运行命令：工作流页可直接以视频为输入运行。</summary>
    private void OnVideoPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(VideoViewModel.HasVideo) or nameof(VideoViewModel.InputPath))
        {
            RefreshCommands();
            OnPropertyChanged(nameof(HasVideoInput));
        }
    }

    /// <summary>当前是否以视频作为工作流输入（供界面提示运行目标）。</summary>
    public bool HasVideoInput => Video.HasVideo;

    private void RefreshCommands()
    {
        RunCommand.RaiseCanExecuteChanged();
        (CancelCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (SaveWorkflowCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ExportWorkflowCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (LoadPresetCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (AddNodeCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (DeleteNodeCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (ResetGradeCommand as RelayCommand)?.RaiseCanExecuteChanged();
        (GenerateGradeWorkflowCommand as RelayCommand)?.RaiseCanExecuteChanged();
        ApplyGradeCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// 防抖调度预览：快速切换选中项时只解码最后一次，避免按键连发时排队解码造成卡顿。
    /// 取消旧任务后由 <see cref="LoadPreviewForSelectionAsync"/> 复用既有的取消/资源释放逻辑。
    /// </summary>
    private void SchedulePreview(ImageItemViewModel? image)
    {
        var cts = new CancellationTokenSource();
        CancellationTokenSource? previous = _previewDebounceCts;
        _previewDebounceCts = cts;
        try
        {
            previous?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 旧令牌已释放
        }

        _ = DebounceAndLoadPreviewAsync(image, cts);
    }

    private async Task DebounceAndLoadPreviewAsync(ImageItemViewModel? image, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(PreviewDebounceMilliseconds, cts.Token).ConfigureAwait(true);
            await LoadPreviewForSelectionAsync(image).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 快速连续选择：只保留最后一次
        }
        finally
        {
            if (ReferenceEquals(_previewDebounceCts, cts))
            {
                _previewDebounceCts = null;
            }

            cts.Dispose();
        }
    }

    private async Task LoadPreviewForSelectionAsync(ImageItemViewModel? image)
    {
        CancellationTokenSource cts = StartPreviewCancellation();
        CancellationToken token = cts.Token;

        // 切换图片时立刻清空旧的效果图，避免前后对比出现张冠李戴
        AfterImage = null;
        AfterInfoText = string.Empty;
        AfterSourceWidth = 0;
        AfterSourceHeight = 0;
        _beforePreviewFrame = null;
        Grade.NotifyImageChanged(null);

        if (image is null)
        {
            BeforeImage = null;
            BeforeInfoText = string.Empty;
            BeforeSourceWidth = 0;
            BeforeSourceHeight = 0;
            IsPreviewLoading = false;
            return;
        }

        IsPreviewLoading = true;
        StatusText = $"正在加载预览：{image.FileName}";
        try
        {
            // 调色预览固定 1280px 长边：显示/渲染足够清晰，同时把每帧 CPU 成本降约一半，
            // 拖动参数时更跟手；应用/导出仍使用全分辨率。
            DecodedPreview decoded = await Task.Run(
                () => BitmapFactory.LoadPreviewWithInfo(image.FilePath, 1280, token), token)
                .ConfigureAwait(true);

            if (token.IsCancellationRequested || !ReferenceEquals(SelectedImage, image))
            {
                return;
            }

            BeforeImage = BitmapFactory.ToWriteableBitmap(decoded.Frame);
            BeforeSourceWidth = decoded.SourceWidth;
            BeforeSourceHeight = decoded.SourceHeight;
            BeforeInfoText = $"原图 · {decoded.SourceWidth}×{decoded.SourceHeight}";

            // 保存 1280px 预览帧（BGRA），调色页渲染时复用，避免重复解码。
            _beforePreviewFrame = decoded.Frame;
            Grade.NotifyImageChanged(image.FileName);
            if (Canvas.IsGradeGenerated || (Canvas.Nodes.Count == 0 && Grade.HasEdits))
            {
                // 图片切换后更新自动工作流名称/参数；用户工作流不在此处打扰。
                ScheduleGradeWorkflowSync(immediate: false);
            }

            StatusText = $"{image.FileName} 已就绪";
        }
        catch (OperationCanceledException)
        {
            // 快速切换图片属于正常取消
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                BeforeImage = null;
                BeforeInfoText = string.Empty;
                BeforeSourceWidth = 0;
                BeforeSourceHeight = 0;
                _beforePreviewFrame = null;
                Grade.NotifyImageChanged(null);
                ShowBanner("图片预览失败", $"{image.FileName}：{ex.Message}", ex.ToString(), true);
                StatusText = "图片预览失败";
                AppLog.Warn($"图片预览失败（{image.FilePath}）：{ex.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(_previewCts, cts))
            {
                IsPreviewLoading = false;
            }
        }
    }

    private CancellationTokenSource StartPreviewCancellation()
    {
        try
        {
            _previewCts?.Cancel();
            _previewCts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // 旧令牌已释放
        }

        _previewCts = new CancellationTokenSource();
        return _previewCts;
    }

    private async Task GenerateThumbnailsAsync(List<ImageItemViewModel> items)
    {
        try
        {
            _thumbnailCts?.Cancel();
            _thumbnailCts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // 旧令牌已释放
        }

        _thumbnailCts = new CancellationTokenSource();
        CancellationToken token = _thumbnailCts.Token;

        foreach (ImageItemViewModel item in items)
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            // 视频不参与缩略图解码：双击进入调色页播放，卡片显示播放角标。
            if (item.IsVideo)
            {
                continue;
            }

            try
            {
                DecodedPreview decoded = await Task.Run(
                    () => BitmapFactory.LoadPreviewWithInfo(item.FilePath, 160, token), token)
                    .ConfigureAwait(true);

                if (!token.IsCancellationRequested)
                {
                    item.ApplyPreview(decoded);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                item.MarkThumbnailFailed(ex.Message);
            }
        }
    }

    private async Task RunWorkflowAsync()
    {
        // 视频作为当前输入时（调色页打开视频后），工作流页直接运行视频逐帧处理。
        if (SelectedImage is null && Video.HasVideo)
        {
            await RunVideoWorkflowAsync().ConfigureAwait(true);
            return;
        }

        ImageItemViewModel? image = SelectedImage;
        if (image is null)
        {
            ShowBanner("尚未选择图片", "请从左侧图片库选择图片，或按 Ctrl+O 打开。", null, false);
            return;
        }

        if (Canvas.Nodes.Count == 0)
        {
            ShowBanner("工作流为空", "请先添加节点并连接成链路。", null, false);
            return;
        }

        _runCts?.Dispose();
        _runCts = new CancellationTokenSource();
        CancellationToken token = _runCts.Token;

        IsRunning = true;
        IsProgressVisible = true;
        ProgressPercent = 0;
        StatusText = "正在准备…";
        RefreshCommands();

        string? outputDirectory = NullIfEmpty(_context.Settings.ExportDirectory);
        string outcome = "完成";

        // 运行队列条从这一刻开始计时；模型准备也计入用户感知的等待时间
        Canvas.BeginRun();

        try
        {
            await EnsureRequiredModelsAsync(token).ConfigureAwait(true);

            token.ThrowIfCancellationRequested();
            WorkflowGraph graph = Canvas.BuildExecutionGraph(image.FilePath, outputDirectory);
            WorkflowServices services = _context.CreateWorkflowServices(outputDirectory);
            WorkflowEngine engine = _context.CreateEngine();

            Canvas.PrepareForRun();
            StatusText = "正在执行工作流…";
            ProgressPercent = 0;

            var progress = new Progress<WorkflowProgress>(OnWorkflowProgress);
            var log = new Progress<WorkflowLogEntry>(OnWorkflowLog);

            using WorkflowExecutionResult result = await engine
                .ExecuteAsync(graph, services, progress, log, token)
                .ConfigureAwait(true);

            token.ThrowIfCancellationRequested();

            SKBitmap? output = result.FirstOutput;
            if (output is not null)
            {
                int outputWidth = output.Width;
                int outputHeight = output.Height;
                PreviewFrame frame = await Task.Run(() => BitmapFactory.FromBitmap(output, 1800))
                    .ConfigureAwait(true);
                token.ThrowIfCancellationRequested();

                AfterImage = BitmapFactory.ToWriteableBitmap(frame);
                AfterSourceWidth = outputWidth;
                AfterSourceHeight = outputHeight;
                AfterInfoText = $"效果 · {outputWidth}×{outputHeight} · {FormatUtil.FormatDuration(result.Duration)}";
            }
            else
            {
                AfterImage = null;
                AfterInfoText = string.Empty;
                AfterSourceWidth = 0;
                AfterSourceHeight = 0;
            }

            LastSavedFile = result.SavedFiles.Count > 0
                ? result.SavedFiles[result.SavedFiles.Count - 1]
                : string.Empty;

            ProgressPercent = 100;
            StatusText = $"完成 · 用时 {FormatUtil.FormatDuration(result.Duration)}";
            string message = result.SavedFiles.Count > 0
                ? $"已保存：{LastSavedFile}"
                : "工作流已完成（没有保存节点，结果仅在预览中显示）。";
            ShowBanner("处理完成", message, null, false);
            UiLog.Info($"工作流“{Canvas.Name}”执行完成，用时 {FormatUtil.FormatDuration(result.Duration)}。", "工作流");
        }
        catch (OperationCanceledException)
        {
            outcome = "已取消";
            StatusText = "已取消";
            ShowBanner("已取消执行", "当前工作流已停止，已完成节点的中间结果已释放。", null, false);
            UiLog.Warn("工作流已取消。", "工作流");
        }
        catch (WorkflowNodeException ex)
        {
            outcome = "失败";
            Canvas.MarkNodeFailed(ex.NodeId, ex.Message);
            Canvas.AppendRunLog(LogLevel.Error, NodeDisplayName(ex.NodeId), ex.Message);
            StatusText = "执行失败";
            ShowBanner("工作流节点失败", ex.Message, ex.ToString(), true);
            UiLog.Error(ex.Message, "工作流");
        }
        catch (StudioWorkflowException ex)
        {
            outcome = "失败";
            Canvas.AppendRunLog(LogLevel.Error, "运行", ex.Message);
            StatusText = "配置错误";
            ShowBanner("工作流配置错误", ex.Message, ex.ToString(), true);
            UiLog.Error(ex.Message, "工作流");
        }
        catch (WorkflowTimeoutException ex)
        {
            outcome = "失败";
            Canvas.AppendRunLog(LogLevel.Error, "运行", ex.Message);
            StatusText = "执行超时";
            ShowBanner("工作流超时", ex.Message, ex.ToString(), true);
            UiLog.Error(ex.Message, "工作流");
        }
        catch (WorkflowExecutionException ex)
        {
            outcome = "失败";
            Canvas.AppendRunLog(LogLevel.Error, "运行", ex.Message);
            StatusText = "执行失败";
            ShowBanner("工作流执行失败", ex.Message, ex.ToString(), true);
            UiLog.Error(ex.Message, "工作流");
        }
        catch (Exception ex)
        {
            outcome = "失败";
            Canvas.AppendRunLog(LogLevel.Error, "运行", $"运行异常：{ex.Message}");
            StatusText = "执行失败";
            ShowBanner("运行异常", ex.Message, ex.ToString(), true);
            UiLog.Error($"运行异常：{ex.Message}", "工作流");
        }
        finally
        {
            IsRunning = false;
            IsProgressVisible = false;
            Canvas.FinishRun(outcome);
            RefreshCommands();
            _runCts?.Dispose();
            _runCts = null;

            // 运行期间若调整过调色参数，运行结束后补一次自动同步（应用流程自身已重建，跳过）。
            if (!_gradeApplyInProgress &&
                (Canvas.IsGradeGenerated || Canvas.Nodes.Count == 0))
            {
                ScheduleGradeWorkflowSync(immediate: false);
            }
        }
    }

    /// <summary>视频输出目录：上次选择的视频目录 → 图片导出目录 → 默认导出目录。</summary>
    private string ResolveVideoOutputDirectory()
    {
        foreach (string? candidate in new[]
                 {
                     _context.Settings.VideoExportDirectory,
                     _context.Settings.ExportDirectory
                 })
        {
            string directory = (candidate ?? string.Empty).Trim();
            if (directory.Length == 0)
            {
                continue;
            }

            try
            {
                Directory.CreateDirectory(directory);
                return directory;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or ArgumentException or NotSupportedException)
            {
                AppLog.Warn($"视频输出目录不可用（{directory}）：{ex.Message}");
            }
        }

        string fallback = CoreAppPaths.DefaultExportDirectory;
        try
        {
            Directory.CreateDirectory(fallback);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"默认视频输出目录不可用：{ex.Message}");
        }

        return fallback;
    }

    /// <summary>
    /// 视频输入的工作流运行：在工作流页直接按当前画布逐帧处理视频，
    /// 运行前选择输出目录（记住上次选择），文件名带时间戳避免覆盖。
    /// </summary>
    private async Task RunVideoWorkflowAsync()
    {
        string inputPath = Video.InputPath;
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            ShowBanner("视频不可用", "视频文件已移动或删除，请重新打开。", null, true);
            return;
        }

        // 画布为空或本来就是调色页自动生成的：先同步当前调色参数，
        // 保证工作流页运行的视频与调色页看到的效果一致。
        if (Canvas.Nodes.Count == 0 || Canvas.IsGradeGenerated)
        {
            GenerateGradeWorkflowForFileName(
                Path.GetFileName(inputPath), force: false, quiet: true);
        }

        if (Canvas.Nodes.Count == 0)
        {
            ShowBanner("工作流为空", "请先添加节点，或在调色页调整参数生成工作流。", null, false);
            return;
        }

        // 视频输出目录：每次运行前选择，默认上次视频目录/图片导出目录。
        string outputDirectory = ResolveVideoOutputDirectory();
        var folderDialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择视频输出文件夹",
            InitialDirectory = outputDirectory,
            Multiselect = false
        };
        if (folderDialog.ShowDialog() != true || string.IsNullOrWhiteSpace(folderDialog.FolderName))
        {
            StatusText = "已取消视频处理";
            return;
        }

        outputDirectory = folderDialog.FolderName;
        if (!string.Equals(
                _context.Settings.VideoExportDirectory,
                outputDirectory,
                StringComparison.Ordinal))
        {
            _context.Settings.VideoExportDirectory = outputDirectory;
            SettingsQuiet();
        }

        _runCts?.Dispose();
        _runCts = new CancellationTokenSource();
        CancellationToken token = _runCts.Token;

        IsRunning = true;
        IsProgressVisible = true;
        ProgressPercent = 0;
        StatusText = "正在准备视频处理…";
        RefreshCommands();
        Canvas.BeginRun();

        void OnVideoProgress(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(VideoViewModel.Progress))
            {
                ProgressPercent = Video.Progress * 100;
            }
            else if (e.PropertyName == nameof(VideoViewModel.StatusText))
            {
                StatusText = Video.StatusText;
            }
        }

        Video.PropertyChanged += OnVideoProgress;
        string outcome = "完成";
        try
        {
            // 视频超分自动使用 2x 专用模型，不再下载/执行画布中选择的图片超分模型。
            await EnsureVideoUpscaleModelAsync(token).ConfigureAwait(true);
            if (Canvas.Nodes.Any(static node =>
                    node.Type.Equals("frameInterp", StringComparison.OrdinalIgnoreCase)))
            {
                await EnsureVideoInterpolationModelAsync(token).ConfigureAwait(true);
            }

            token.ThrowIfCancellationRequested();

            Directory.CreateDirectory(outputDirectory);
            string stem = Path.GetFileNameWithoutExtension(inputPath);
            string outputName = $"{stem}_workflow_{DateTime.Now:HHmmss}.mp4";
            string outputPath = Path.Combine(outputDirectory, outputName);
            int suffix = 1;
            while (File.Exists(outputPath))
            {
                outputPath = Path.Combine(
                    outputDirectory, $"{stem}_workflow_{DateTime.Now:HHmmss}_{suffix++}.mp4");
            }

            StatusText = "正在处理视频…";
            await Video.ProcessWorkflowAsync(outputPath, VideoContainer.Mp4, token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();

            LastSavedFile = outputPath;
            ProgressPercent = 100;
            StatusText = "视频处理完成";
            ShowBanner("视频处理完成", $"已保存：{outputPath}", outputPath, false);
            UiLog.Info($"视频工作流执行完成：{outputPath}", "工作流");
        }
        catch (OperationCanceledException)
        {
            outcome = "已取消";
            StatusText = "已取消";
            ShowBanner("已取消执行", "视频处理已停止。", null, false);
            UiLog.Warn("视频工作流已取消。", "工作流");
        }
        catch (VideoProcessingException ex)
        {
            outcome = "失败";
            Canvas.AppendRunLog(LogLevel.Error, "视频", ex.Message);
            StatusText = "视频处理失败";
            ShowBanner("视频处理失败", ex.Message, ex.ToString(), true);
            UiLog.Error(ex.Message, "视频");
        }
        catch (Exception ex)
        {
            outcome = "失败";
            Canvas.AppendRunLog(LogLevel.Error, "视频", $"运行异常：{ex.Message}");
            StatusText = "执行失败";
            ShowBanner("运行异常", ex.Message, ex.ToString(), true);
            UiLog.Error($"视频运行异常：{ex.Message}", "视频");
        }
        finally
        {
            Video.PropertyChanged -= OnVideoProgress;
            IsRunning = false;
            IsProgressVisible = false;
            Canvas.FinishRun(outcome);
            RefreshCommands();
            _runCts?.Dispose();
            _runCts = null;
        }
    }

    /// <summary>
    /// 执行前检查 upscale 节点的模型；缺失时自动下载（架构要求的工作流模型联动），
    /// 下载失败会抛出 <see cref="StudioWorkflowException"/>，由运行流程切到错误横幅。
    /// </summary>
    private async Task EnsureRequiredModelsAsync(CancellationToken token)
    {
        IReadOnlyList<(WorkflowNodeViewModel Node, string ModelId)> requirements = Canvas.GetUpscaleRequirements();
        if (requirements.Count == 0)
        {
            return;
        }

        ModelManager? manager = _context.Models;
        if (manager is null || _context.Catalog is null)
        {
            throw new StudioWorkflowException(
                "模型目录不可用，无法执行超分节点。请检查 models/catalog.json 后重启应用。");
        }

        foreach ((WorkflowNodeViewModel node, string modelId) in requirements)
        {
            token.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(modelId))
            {
                throw new StudioWorkflowException($"节点“{node.DisplayName}”未选择模型。");
            }

            ModelDescriptor? descriptor = _context.Catalog.Find(modelId);
            if (descriptor is null)
            {
                throw new StudioWorkflowException($"模型“{modelId}”不在模型目录中，请更新 models/catalog.json。");
            }

            if (manager.IsInstalled(descriptor))
            {
                continue;
            }

            StatusText = $"模型未安装，正在下载：{descriptor.DisplayName}";
            UiLog.Info($"模型“{modelId}”未安装，自动下载。", "模型");
            ProgressPercent = 0;

            var progress = new Progress<ModelDownloadProgress>(value =>
            {
                if (value.Fraction >= 0)
                {
                    ProgressPercent = value.Fraction * 100;
                }

                StatusText = $"下载模型 {descriptor.DisplayName} · {FormatUtil.FormatSpeed(value.BytesPerSecond)}";
            });

            try
            {
                await manager.EnsureModelAsync(modelId, progress, token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new StudioWorkflowException(
                    $"模型“{descriptor.DisplayName}”自动下载失败：{ex.Message}。可在模型管理窗口中重试或本地导入。",
                    ex);
            }

            RefreshModelsSummary();
            UiLog.Info($"模型“{modelId}”下载完成。", "模型");
            ProgressPercent = 0;
        }
    }

    /// <summary>视频专用超分模型：缺失时自动下载；失败时处理器会回退到工作流原模型。</summary>
    public Task<bool> EnsureVideoUpscaleModelAsync(CancellationToken cancellationToken) =>
        EnsureVideoModelAsync(VideoUpscalePolicy.ModelId, "视频超分", cancellationToken);

    /// <summary>视频补帧模型：缺失时自动下载；失败时补帧节点会跳过。</summary>
    public Task<bool> EnsureVideoInterpolationModelAsync(CancellationToken cancellationToken) =>
        EnsureVideoModelAsync("rife-v425-lite", "视频补帧", cancellationToken);

    private async Task<bool> EnsureVideoModelAsync(
        string modelId,
        string label,
        CancellationToken cancellationToken)
    {
        ModelManager? manager = _context.Models;
        ModelDescriptor? descriptor = _context.Catalog?.Find(modelId);
        if (manager is null || descriptor is null)
        {
            return false;
        }

        if (manager.IsInstalled(descriptor))
        {
            return true;
        }

        StatusText = $"模型未安装，正在下载：{descriptor.DisplayName}";
        UiLog.Info($"{label}模型“{descriptor.DisplayName}”未安装，自动下载。", "模型");
        var progress = new Progress<ModelDownloadProgress>(value =>
        {
            if (value.Fraction >= 0)
            {
                ProgressPercent = value.Fraction * 100;
            }

            StatusText = $"下载模型 {descriptor.DisplayName} · {FormatUtil.FormatSpeed(value.BytesPerSecond)}";
        });

        try
        {
            await manager
                .EnsureModelAsync(modelId, progress, cancellationToken)
                .ConfigureAwait(true);
            RefreshModelsSummary();
            UiLog.Info($"{label}模型“{descriptor.DisplayName}”下载完成。", "模型");
            return manager.IsInstalled(descriptor);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"{label}模型下载失败，将跳过/回退：{ex.Message}");
            UiLog.Warn($"{label}模型下载失败，将跳过/回退：{ex.Message}", "模型");
            return false;
        }
    }

    private void OnWorkflowProgress(WorkflowProgress progress)
    {
        switch (progress.Phase)
        {
            case WorkflowProgressPhase.Started:
                StatusText = "正在执行工作流…";
                break;

            case WorkflowProgressPhase.NodeStarted:
                Canvas.SetRunningNode(progress.NodeId, progress.NodeIndex, progress.TotalNodes);
                ProgressPercent = progress.Percent;
                StatusText = $"[{progress.NodeIndex}/{progress.TotalNodes}] {NodeDisplayName(progress.NodeId)}";
                break;

            case WorkflowProgressPhase.NodeProgress:
                ProgressPercent = progress.Percent;
                if (progress.NodeId is not null && progress.TotalNodes > 0)
                {
                    double nodeFraction = progress.Percent / 100.0 * progress.TotalNodes - (progress.NodeIndex - 1);
                    Canvas.SetNodeProgress(progress.NodeId, Math.Clamp(nodeFraction, 0, 1) * 100);
                }

                break;

            case WorkflowProgressPhase.NodeCompleted:
                if (progress.NodeId is not null)
                {
                    Canvas.MarkNodeCompleted(progress.NodeId);
                }

                ProgressPercent = progress.Percent;
                break;

            case WorkflowProgressPhase.Completed:
                ProgressPercent = 100;
                break;

            case WorkflowProgressPhase.Canceled:
                StatusText = "已取消";
                break;

            case WorkflowProgressPhase.Failed:
                StatusText = progress.Message ?? "执行失败";
                break;
        }
    }

    private void OnWorkflowLog(WorkflowLogEntry entry)
    {
        LogLevel level = entry.Level switch
        {
            WorkflowLogLevel.Debug => LogLevel.Debug,
            WorkflowLogLevel.Warning => LogLevel.Warning,
            WorkflowLogLevel.Error => LogLevel.Error,
            _ => LogLevel.Info
        };

        string source = string.IsNullOrWhiteSpace(entry.NodeId) ? "工作流" : NodeDisplayName(entry.NodeId);
        UiLog.Write(level, entry.Message, source);
        Canvas.AppendRunLog(level, source, entry.Message);
    }

    private string NodeDisplayName(string? nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return "工作流";
        }

        return Canvas.FindNode(nodeId)?.DisplayName ?? nodeId;
    }

    private void CancelRun()
    {
        try
        {
            _runCts?.Cancel();
            StatusText = "正在取消…";
        }
        catch (ObjectDisposedException)
        {
            // 已结束
        }
    }

    /// <summary>
    /// 保存当前工作流；供命令、关闭标签、关闭主窗口三处共用。
    /// 返回 false 表示保存失败，调用方必须保持页面/窗口打开，不能丢弃未保存内容。
    /// </summary>
    public bool SaveWorkflow()
    {
        try
        {
            bool isNew = !Canvas.IsUserWorkflow || string.IsNullOrWhiteSpace(Canvas.SourcePath);
            if (isNew)
            {
                var dialog = new WorkflowNameDialog(Canvas.Name)
                {
                    Owner = Application.Current?.MainWindow
                };
                if (dialog.ShowDialog() != true)
                {
                    return false;
                }

                Canvas.Name = dialog.WorkflowName;
                _gradeNameCustomized = true;
            }

            string path = Canvas.Save();
            RefreshPresets(path);
            _context.Settings.LastWorkflowFile = path;
            SettingsQuiet();
            ShowBanner("工作流已保存", path, null, false);
            UiLog.Info($"工作流已保存：{path}", "工作流");
            StatusText = "工作流已保存";
            return true;
        }
        catch (StudioWorkflowException ex)
        {
            ShowBanner("保存工作流失败", ex.Message, ex.ToString(), true);
            return false;
        }
        catch (Exception ex)
        {
            ShowBanner("保存工作流失败", ex.Message, ex.ToString(), true);
            AppLog.Error("保存工作流失败", ex);
            return false;
        }
    }

    /// <summary>把当前工作流另存为 JSON 到用户选择的位置；不影响工作流库里的原文件。</summary>
    private void ExportWorkflow()
    {
        if (Canvas.Nodes.Count == 0)
        {
            ShowBanner("没有可导出的工作流", "当前画布为空，请先加载或添加节点。", null, false);
            return;
        }

        string initialDirectory = ResolveWorkflowExportDirectory(create: true);
        string fileName = AppPaths.SanitizeFileName(Canvas.Name, "workflow") + ".json";
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "导出工作流",
            Filter = "LumaCraft 工作流 (*.json)|*.json|所有文件 (*.*)|*.*",
            DefaultExt = ".json",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = fileName,
            InitialDirectory = initialDirectory
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            File.WriteAllText(
                dialog.FileName,
                Canvas.ExportJson(),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            string? parent = Path.GetDirectoryName(dialog.FileName);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                WorkflowExportDirectory = parent;
            }

            ShowBanner("工作流已导出", dialog.FileName, null, false);
            UiLog.Info($"工作流已导出：{dialog.FileName}", "工作流");
            StatusText = "工作流已导出";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or StudioWorkflowException or ArgumentException)
        {
            ShowBanner("导出工作流失败", ex.Message, ex.ToString(), true);
            AppLog.Error("导出工作流失败", ex);
        }
    }

    private void ChooseWorkflowExportDirectory()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择工作流导出文件夹",
            InitialDirectory = ResolveWorkflowExportDirectory(create: false)
        };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            WorkflowExportDirectory = dialog.FolderName;
            StatusText = "工作流导出文件夹已更新";
        }
    }

    private void OpenWorkflowExportDirectory()
    {
        string directory = ResolveWorkflowExportDirectory(create: true);
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{directory}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowBanner("打开导出文件夹失败", ex.Message, null, true);
        }
    }

    private string ResolveWorkflowExportDirectory(bool create)
    {
        string configured = (WorkflowExportDirectory ?? string.Empty).Trim();
        string directory = configured.Length == 0 ? AppPaths.WorkflowsDirectory : configured;
        if (create && !Directory.Exists(directory))
        {
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return AppPaths.WorkflowsDirectory;
            }
        }

        return directory;
    }

    private void LoadSelectedPreset()
    {
        PresetWorkflow? preset = SelectedPreset;
        if (preset is null)
        {
            return;
        }

        if (!ConfirmDiscardIfDirty())
        {
            return;
        }

        try
        {
            Canvas.LoadPreset(preset.FilePath);
            LogWorkflowWarnings();
            // 加载工作流后把调色页反向同步到工作流参数；后续调色变化再自动写回。
            _gradeNameCustomized = true;
            Grade.LoadFromWorkflow(Canvas.CreateGraphSnapshot());
            _context.Settings.LastWorkflowFile = preset.FilePath;
            SettingsQuiet();
            StatusText = $"已加载：{Canvas.Name}";
            Banner.Hide();
            UiLog.Info($"已加载工作流“{Canvas.Name}”。", "工作流");
        }
        catch (Exception ex)
        {
            ShowBanner("加载工作流失败", ex.Message, ex.ToString(), true);
            UiLog.Error($"加载工作流失败：{ex.Message}", "工作流");
        }
    }

    private void OpenWorkflowsFolder()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.WorkflowsDirectory);
            var result = JianyingService.OpenDirectory(AppPaths.WorkflowsDirectory);
            if (!result.Ok)
            {
                ShowBanner("无法打开工作流文件夹", result.Message, null, true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowBanner("无法打开工作流文件夹", ex.Message, null, true);
        }
    }

    private void DeleteSelectedPreset()
    {
        PresetWorkflow? preset = SelectedPreset;
        if (preset is null || !preset.IsUser)
        {
            return;
        }

        if (!_confirm(
                $"删除用户工作流“{preset.DisplayName}”？\n\n文件：{preset.FilePath}\n删除后不可恢复。"))
        {
            return;
        }

        try
        {
            File.Delete(preset.FilePath);
            RefreshPresets();
            StatusText = $"已删除工作流：{preset.DisplayName}";
            UiLog.Info($"已删除用户工作流“{preset.DisplayName}”（{preset.FilePath}）。", "工作流");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ShowBanner("删除工作流失败", ex.Message, ex.ToString(), true);
            UiLog.Error($"删除工作流失败：{ex.Message}", "工作流");
        }
    }

    private void AddSelectedNode()
    {
        if (string.IsNullOrWhiteSpace(SelectedAddNodeType))
        {
            return;
        }

        AddNodeAt(SelectedAddNodeType, null, null);
    }

    /// <summary>
    /// 从节点面板/画布拖放添加节点；x/y 为世界坐标（null 使用级联默认位置）。
    /// 失败时给出非阻塞横幅与状态栏原因，不产生半添加状态。
    /// </summary>
    public WorkflowNodeViewModel? AddNodeAt(string type, double? x, double? y)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            return null;
        }

        if (!_context.Registry.IsRegistered(type) || NodeTypeSchema.Find(type) is null)
        {
            ReportNodeUnavailable(type, "该节点类型未在 Core 注册表或 Studio 编辑器中定义。");
            return null;
        }

        try
        {
            WorkflowNodeViewModel node = Canvas.AddNode(type, x, y);
            StatusText = $"已添加节点：{node.DisplayName}";
            UiLog.Info($"已添加节点“{node.DisplayName}”（{node.Id}）。", "工作流");
            return node;
        }
        catch (Exception ex)
        {
            ShowBanner("添加节点失败", ex.Message, ex.ToString(), true);
            StatusText = "添加节点失败";
            return null;
        }
    }

    /// <summary>节点类型不可用时统一给出非阻塞提示。</summary>
    public void ReportNodeUnavailable(string type, string reason)
    {
        string message = string.IsNullOrWhiteSpace(reason) ? "该节点类型当前不可用。" : reason;
        ShowBanner("节点不可用", $"{type}：{message}", null, true);
        StatusText = $"节点不可用：{type}";
        UiLog.Warn($"节点类型“{type}”不可用：{message}", "工作流");
    }

    private void DeleteSelectedNode()
    {
        WorkflowNodeViewModel? node = Canvas.SelectedNode;
        if (node is null)
        {
            return;
        }

        if (Canvas.RemoveSelectedNode())
        {
            StatusText = $"已删除节点：{node.DisplayName}";
        }
    }

    private void RefreshPresets(string? selectPath = null)
    {
        string? previous = selectPath ?? SelectedPreset?.FilePath;
        IReadOnlyList<PresetWorkflow> presets = WorkflowLibrary.LoadAll();

        Presets.Clear();
        foreach (PresetWorkflow preset in presets)
        {
            Presets.Add(preset);
        }

        SelectedPreset = previous is null
            ? Presets.FirstOrDefault()
            : Presets.FirstOrDefault(preset =>
                  string.Equals(preset.FilePath, previous, StringComparison.OrdinalIgnoreCase))
              ?? Presets.FirstOrDefault();

        RefreshCommands();
    }

    private bool ConfirmDiscardIfDirty()
    {
        if (!Canvas.IsDirty)
        {
            return true;
        }

        return _confirm($"工作流“{Canvas.Name}”有未保存的修改，继续操作将丢失这些修改。\n\n确定继续？");
    }

    private void LogWorkflowWarnings()
    {
        foreach (string warning in Canvas.LoadWarnings)
        {
            UiLog.Warn(warning, "工作流");
        }
    }

    private void SettingsQuiet()
    {
        try
        {
            _context.SettingsStore.Save(_context.Settings);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"保存设置失败：{ex.Message}");
        }
    }

    private void OnImagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(ImageCountText));
        OnPropertyChanged(nameof(HasImages));
        RefreshCommands();
    }

    private void OnCanvasPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkflowCanvasViewModel.SelectedNode))
        {
            (DeleteNodeCommand as RelayCommand)?.RefreshIfChanged();
        }
        else if (e.PropertyName == nameof(WorkflowCanvasViewModel.IsDirty))
        {
            (SaveWorkflowCommand as RelayCommand)?.RefreshIfChanged();
            // 画布节点参数变化 → 反向同步到调色页（双向同步）。
            // 只同步包含调色/AI 节点的工作流，避免单纯添加 load/save 节点把调色清零。
            if (Canvas.IsDirty && !_gradeSyncInProgress && HasGradeNodes())
            {
                try
                {
                    Grade.LoadFromWorkflow(Canvas.CreateGraphSnapshot());
                }
                catch (Exception ex) when (ex is StudioWorkflowException or WorkflowFormatException)
                {
                    AppLog.Warn($"画布调色参数同步失败：{ex.Message}");
                }
            }
        }
        else if (e.PropertyName == nameof(WorkflowCanvasViewModel.Name))
        {
            // 用户在画布上改名后，后续自动同步必须保留该名称；改回自动名称则恢复默认跟随图片名。
            if (!_gradeSyncInProgress && !string.IsNullOrWhiteSpace(Canvas.Name))
            {
                _gradeNameCustomized = !string.Equals(Canvas.Name, _autoGradeName, StringComparison.Ordinal);
            }
        }
        else if (e.PropertyName == nameof(WorkflowCanvasViewModel.IsGradeGenerated) &&
                 Canvas.IsGradeGenerated)
        {
        }
    }

    private void OnGradeStateChanged()
    {
        ScheduleGradeWorkflowSync(immediate: false);
    }

    private void OnGradeImmediateSyncRequested()
    {
        ScheduleGradeWorkflowSync(immediate: true);
    }

    /// <summary>调色参数变化 → 600 ms 去抖后重建自动工作流；撤销/重做/历史跳转立即重建。</summary>
    private void ScheduleGradeWorkflowSync(bool immediate)
    {
        _gradeSyncTimer.Stop();
        if (immediate)
        {
            TrySyncGradeWorkflow();
        }
        else
        {
            _gradeSyncTimer.Start();
        }
    }

    /// <summary>视频页与工作流共享的节点注册表。</summary>
    public NodeRegistry Registry => _context.Registry;

    /// <summary>视频页构造节点运行服务（模型/LUT/输出目录）。</summary>
    public WorkflowServices CreateWorkflowServices(string? outputDirectory) =>
        _context.CreateWorkflowServices(outputDirectory);

    /// <summary>
    /// 视频暂停定格：抽取当前帧接入图片调色管线，
    /// 拖动色轮/曲线时与图片一样即时看到效果（不跑视频编码）。
    /// </summary>
    public async Task<bool> PrepareVideoStillAsync(double seconds)
    {
        if (!Video.HasVideo)
        {
            return false;
        }

        try
        {
            string? framePath = await Video.ExtractFrameAsync(seconds).ConfigureAwait(true);
            if (string.IsNullOrWhiteSpace(framePath))
            {
                return false;
            }

            DecodedPreview decoded = await Task
                .Run(() => BitmapFactory.LoadPreviewWithInfo(framePath, 1280, CancellationToken.None))
                .ConfigureAwait(true);

            AfterImage = null;
            AfterInfoText = string.Empty;
            AfterSourceWidth = 0;
            AfterSourceHeight = 0;
            BeforeImage = BitmapFactory.ToWriteableBitmap(decoded.Frame);
            BeforeSourceWidth = decoded.SourceWidth;
            BeforeSourceHeight = decoded.SourceHeight;
            string stamp = TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"mm\:ss");
            BeforeInfoText = $"视频帧 · {stamp}";
            _beforePreviewFrame = decoded.Frame;
            Grade.NotifyImageChanged(Path.GetFileName(framePath));
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"视频定格帧加载失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>把调色页当前参数转换为线性工作流图，供视频预览/导出。</summary>
    public WorkflowGraph BuildGradeVideoGraph(string? name)
    {
        GradeWorkflowPlan plan = Grade.BuildWorkflowPlan(name);
        return VideoGraphFactory.FromStages(plan.Stages, _context.Registry);
    }

    private bool HasGradeNodes()
    {
        foreach (WorkflowNodeViewModel node in Canvas.Nodes)
        {
            if (node.Type is "colorWheels" or "curves" or "hslCurves" or "colorAdjust" or "lut"
                or "denoise" or "sharpen" or "upscale")
            {
                return true;
            }
        }

        return false;
    }

    private void TrySyncGradeWorkflow()
    {
        // 图片与视频共用调色参数：视频打开时也把当前参数同步到画布，
        // 这样工作流页直接运行视频时用的就是调色页看到的效果。
        string? targetName = SelectedImage?.FileName;
        if (string.IsNullOrWhiteSpace(targetName) && Video.HasVideo)
        {
            targetName = Path.GetFileName(Video.InputPath);
        }

        if (string.IsNullOrWhiteSpace(targetName) || IsRunning || _gradeApplyInProgress)
        {
            return;
        }

        // 自动同步始终开启：加载过的工作流/用户工作流直接更新，不再要求点击按钮。
        GenerateGradeWorkflowForFileName(targetName, force: true, quiet: true);
    }

    /// <summary>
    /// 生成/更新自动调色工作流：load → 调色阶段 → save。
    /// <paramref name="force"/> 为 false 时仅允许覆盖空画布或已自动生成的画布；
    /// 用户显式点击“生成工作流”时传入 true。
    /// </summary>
    public bool GenerateGradeWorkflow(bool force, bool quiet = false)
    {
        ImageItemViewModel? image = SelectedImage;
        if (image is null)
        {
            if (!quiet)
            {
                ShowBanner("尚未选择图片", "请从左侧图片库选择图片，或按 Ctrl+O 打开。", null, false);
            }

            return false;
        }

        return GenerateGradeWorkflowForFileName(image.FileName, force, quiet);
    }

    /// <summary>按给定文件名（图片或视频）生成调色工作流。</summary>
    private bool GenerateGradeWorkflowForFileName(string fileName, bool force, bool quiet)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        if (!force && Canvas.Nodes.Count > 0 && !Canvas.IsGradeGenerated)
        {
            Grade.WorkflowStatusText = "当前工作流非自动生成，点击“生成工作流”覆盖";
            return false;
        }

        GradeWorkflowPlan plan;
        try
        {
            plan = Grade.BuildWorkflowPlan(fileName);
        }
        catch (Exception ex)
        {
            Grade.WorkflowStatusText = $"调色参数无法映射到工作流：{ex.Message}";
            AppLog.Warn($"生成调色工作流参数失败：{ex.Message}");
            if (!quiet)
            {
                ShowBanner("生成工作流失败", ex.Message, ex.ToString(), true);
            }

            return false;
        }

        bool wasGenerated = Canvas.IsGradeGenerated;
        bool loadedUserWorkflow = Canvas.IsUserWorkflow && !string.IsNullOrWhiteSpace(Canvas.SourcePath);
        if (force && !wasGenerated && !loadedUserWorkflow)
        {
            // 仅在新建画布被强制覆盖时回到默认命名；已加载的工作流保留原名称。
            _gradeNameCustomized = false;
        }

        string name = ResolveGradeWorkflowName(plan.Name);
        _gradeSyncInProgress = true;
        try
        {
            // 非调色节点（AI 降采样、去水印、OCR 等）只要存在就尽量保留：
            // 已保存的用户工作流即使画布由调色页生成过也保留；未保存但已有手工节点的
            // 画布（点击调色参数会把 IsGradeGenerated 置 false）同样不应被整图替换。
            bool preserveCustomNodes = Canvas.HasNonGradeNodes() &&
                (Canvas.IsUserWorkflow && !string.IsNullOrWhiteSpace(Canvas.SourcePath) ||
                 !Canvas.IsGradeGenerated);
            bool updatedInPlace = preserveCustomNodes && Canvas.UpdateGradePlanInPlace(plan);
            if (!updatedInPlace)
            {
                Canvas.ReplaceWithGradeWorkflow(name, plan.Description, plan.Stages);
            }

            _autoGradeName = name;
            Grade.WorkflowStatusText = $"工作流已同步：{name} · {Canvas.Nodes.Count} 个节点";
            if (!quiet)
            {
                UiLog.Info($"已生成调色工作流“{name}”（{Canvas.Nodes.Count} 个节点）。", "工作流");
            }

            AutoSaveGradeWorkflow(force: !quiet);
            return true;
        }
        catch (Exception ex)
        {
            Grade.WorkflowStatusText = $"工作流同步失败：{ex.Message}";
            AppLog.Error("生成调色工作流失败", ex);
            if (!quiet)
            {
                ShowBanner("生成工作流失败", ex.Message, ex.ToString(), true);
            }

            return false;
        }
        finally
        {
            _gradeSyncInProgress = false;
            RefreshCommands();
        }
    }

    private string ResolveGradeWorkflowName(string defaultName)
    {
        if (_gradeNameCustomized && !string.IsNullOrWhiteSpace(Canvas.Name))
        {
            return Canvas.Name.Trim();
        }

        return string.IsNullOrWhiteSpace(defaultName) ? "手动调色" : defaultName;
    }

    /// <summary>自动生成的工作流可选自动保存；失败只记录日志，不影响调色。</summary>
    private void AutoSaveGradeWorkflow(bool force = false)
    {
        // “始终不保存”不仅控制退出询问，也必须阻止调色页的自动落盘；
        // 否则用户选择不保存后，新的自动工作流仍会出现在工作流库。
        if (UnsavedWorkflowPolicy == UnsavedWorkflowPolicies.Discard)
        {
            return;
        }

        if (!Canvas.IsGradeGenerated || !Canvas.IsDirty)
        {
            return;
        }

        DateTime now = DateTime.UtcNow;
        if (!force && now - _lastGradeAutoSaveUtc < TimeSpan.FromSeconds(2))
        {
            return;
        }

        _lastGradeAutoSaveUtc = now;
        try
        {
            string path = Canvas.Save();
            _context.Settings.LastWorkflowFile = path;
            SettingsQuiet();
            UiLog.Info($"调色工作流已自动保存：{path}", "工作流");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"自动保存调色工作流失败：{ex.Message}");
            Grade.WorkflowStatusText = "工作流自动保存失败（调色不受影响）";
        }
    }

    private void ResetGrade()
    {
        Grade.Reset();
        StatusText = "调色参数已重置";
    }

    /// <summary>
    /// 应用：先强制按当前参数重建工作流（保证与预览一致），再以全分辨率执行并保存。
    /// 预览渲染在运行期间暂停，避免覆盖全分辨率结果图。
    /// </summary>
    private async Task ApplyGradeAsync()
    {
        if (SelectedImage is null)
        {
            ShowBanner("尚未选择图片", "请从左侧图片库选择图片，或按 Ctrl+O 打开。", null, false);
            return;
        }

        if (!GenerateGradeWorkflow(force: true, quiet: true))
        {
            ShowBanner("无法应用调色", Grade.WorkflowStatusText, null, true);
            return;
        }
        // 运行前强制落盘：否则 2 秒自动保存节流可能让曲线等修改只存在于内存，
        // 用户重新加载工作流时又回到旧参数。
        AutoSaveGradeWorkflow(force: true);

        _gradeApplyInProgress = true;
        Grade.CancelPreview();
        try
        {
            await RunWorkflowAsync().ConfigureAwait(true);
        }
        finally
        {
            _gradeApplyInProgress = false;
        }
    }

    /// <summary>
    /// 调色预览结果写入前后对比视图（内部方法：AfterImage 等设置器保持私有）。
    /// 由 <see cref="GradeViewModel.PreviewReady"/> 在 UI 线程回调。
    /// </summary>
    internal void ApplyGradePreview(PreviewFrame frame, string infoText)
    {
        if (_gradeApplyInProgress || IsRunning)
        {
            return;
        }

        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(new Action(() => ApplyGradePreview(frame, infoText)));
            return;
        }

        try
        {
            AfterImage = BitmapFactory.ToWriteableBitmap(frame);
            AfterSourceWidth = frame.Width;
            AfterSourceHeight = frame.Height;
            AfterInfoText = string.IsNullOrWhiteSpace(infoText) ? "调色预览" : infoText;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"写入调色预览失败：{ex.Message}");
        }
    }

    private void OnUiLogEntry(UiLogEntry entry)
    {
        if (entry is null)
        {
            return;
        }

        if (_dispatcher.CheckAccess())
        {
            AppendLogEntry(entry);
        }
        else
        {
            try
            {
                _dispatcher.BeginInvoke(new Action(() => AppendLogEntry(entry)));
            }
            catch (Exception ex)
            {
                AppLog.Error("日志调度失败", ex);
            }
        }
    }

    private void AppendLogEntry(UiLogEntry entry)
    {
        Logs.Add(entry);
        while (Logs.Count > MaxLogEntries)
        {
            Logs.RemoveAt(0);
        }

        // 状态栏只保留最后一条摘要；错误/警告前缀由级别文本体现，不逐帧刷新其他区域。
        string message = entry.Message.Length > 120 ? entry.Message[..120] + "…" : entry.Message;
        LastLogText = $"{entry.LevelText} {entry.Timestamp:HH:mm:ss} · {message}";
    }

    private void CopyLogs()
    {
        if (Logs.Count == 0)
        {
            return;
        }

        try
        {
            var builder = new StringBuilder();
            foreach (UiLogEntry entry in Logs)
            {
                builder.AppendLine(entry.Formatted);
            }

            Clipboard.SetText(builder.ToString());
            StatusText = "日志已复制到剪贴板";
        }
        catch (Exception ex) when (ex is COMException or ExternalException or ArgumentException)
        {
            ShowBanner("复制日志失败", $"剪贴板可能被其他程序占用：{ex.Message}", null, true);
        }
    }

    private void ClearLogs()
    {
        Logs.Clear();
    }

    private void OpenExportDirectory()
    {
        var result = JianyingService.OpenDirectory(_context.Settings.ExportDirectory);
        if (!result.Ok)
        {
            ShowBanner("打开导出目录失败", result.Message, null, true);
        }
    }

    private void CopyExportPath()
    {
        var result = JianyingService.CopyPath(_context.Settings.ExportDirectory);
        if (result.Ok)
        {
            ShowBanner("已复制导出目录", _context.Settings.ExportDirectory, null, false);
        }
        else
        {
            ShowBanner("复制路径失败", result.Message, null, true);
        }
    }

    private void RevealLastSaved()
    {
        var result = JianyingService.RevealFile(LastSavedFile);
        if (!result.Ok)
        {
            ShowBanner("定位成片失败", result.Message, null, true);
        }
    }

    private static string? TryGetFullPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string? NullIfEmpty(string? text)
    {
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }
}
