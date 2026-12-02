using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using LumaCraft.Core.Workflow;
using LumaCraft.Studio.MVVM;
using LumaCraft.Studio.Services;
using LumaCraft.Studio.Workflow;

namespace LumaCraft.Studio.ViewModels;

/// <summary>批量队列中的一张图片及其处理状态。</summary>
public sealed class BatchItemViewModel : ObservableObject
{
    private string _statusText = "等待";
    private double _progress;
    private bool _isSuccess;
    private bool _isFailed;
    private bool _isCanceled;
    private string _resultText = string.Empty;

    public BatchItemViewModel(ImageItemViewModel image)
    {
        Image = image ?? throw new ArgumentNullException(nameof(image));
    }

    public ImageItemViewModel Image { get; }

    public string FileName => Image.FileName;

    public string FilePath => Image.FilePath;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public double Progress
    {
        get => _progress;
        set => SetProperty(ref _progress, Math.Clamp(value, 0, 100));
    }

    public bool IsSuccess
    {
        get => _isSuccess;
        private set => SetProperty(ref _isSuccess, value);
    }

    public bool IsFailed
    {
        get => _isFailed;
        private set => SetProperty(ref _isFailed, value);
    }

    public bool IsCanceled
    {
        get => _isCanceled;
        private set => SetProperty(ref _isCanceled, value);
    }

    public string ResultText
    {
        get => _resultText;
        private set
        {
            if (SetProperty(ref _resultText, value))
            {
                OnPropertyChanged(nameof(HasResult));
            }
        }
    }

    public bool HasResult => ResultText.Length > 0;

    public void Reset()
    {
        StatusText = "等待";
        Progress = 0;
        IsSuccess = false;
        IsFailed = false;
        IsCanceled = false;
        ResultText = string.Empty;
    }

    public void ApplyRunning()
    {
        StatusText = "运行中";
        IsSuccess = false;
        IsFailed = false;
        IsCanceled = false;
        ResultText = string.Empty;
    }

    public void ApplySuccess(string result)
    {
        Progress = 100;
        StatusText = "完成";
        IsSuccess = true;
        IsFailed = false;
        ResultText = result;
    }

    public void ApplyFailed(string message)
    {
        StatusText = "失败";
        IsFailed = true;
        IsSuccess = false;
        ResultText = message.Length > 300 ? message[..299] + "…" : message;
    }

    public void ApplyCanceled()
    {
        StatusText = "已取消";
        IsCanceled = true;
        IsSuccess = false;
        IsFailed = false;
    }
}

/// <summary>
/// 批量处理：对图片库选中（或全部）图片依次执行当前工作流。
/// 顺序执行避免显存争用；单个文件失败不中断队列；取消只停止后续任务。
/// </summary>
public sealed class BatchViewModel : ObservableObject
{
    private readonly StudioContext _context;
    private readonly WorkflowCanvasViewModel _canvas;
    private CancellationTokenSource? _cts;
    private string _outputDirectory;
    private bool _isRunning;
    private double _progressPercent;
    private bool _isProgressVisible;
    private string _summaryText = "尚未开始";
    private string _folderPath = string.Empty;
    private bool _includeSubfolders;
    private bool _isScanning;
    private string _scanStatus = "选择文件夹后可扫描；默认只扫描当前文件夹";

    public BatchViewModel(
        StudioContext context,
        WorkflowCanvasViewModel canvas,
        IReadOnlyList<ImageItemViewModel> images,
        string? folderPath = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _canvas = canvas ?? throw new ArgumentNullException(nameof(canvas));
        ArgumentNullException.ThrowIfNull(images);

        Items = new ObservableCollection<BatchItemViewModel>(
            images.Select(static image => new BatchItemViewModel(image)));
        _folderPath = (folderPath ?? string.Empty).Trim();
        _outputDirectory = context.Settings.ExportDirectory;
        Banner = new BannerViewModel();
        RunCommand = new AsyncRelayCommand(
            RunAsync,
            () => !IsRunning && Items.Count > 0,
            ex => Banner.Show("批量处理异常", ex.Message, ex.ToString(), true));
        CancelCommand = new RelayCommand(Cancel, () => IsRunning);
        ScanFolderCommand = new AsyncRelayCommand(
            ScanFolderAsync,
            () => !IsRunning && !IsScanning && !string.IsNullOrWhiteSpace(FolderPath),
            ex => Banner.Show("扫描文件夹失败", ex.Message, ex.ToString(), true));
    }

    public BannerViewModel Banner { get; }

    public ObservableCollection<BatchItemViewModel> Items { get; }

    public ICommand RunCommand { get; }

    public ICommand CancelCommand { get; }

    public ICommand ScanFolderCommand { get; }

    /// <summary>文件夹来源；在主界面选择「批量文件夹」后传入，复选框决定是否递归。</summary>
    public string FolderPath
    {
        get => _folderPath;
        set
        {
            string normalized = (value ?? string.Empty).Trim();
            if (SetProperty(ref _folderPath, normalized))
            {
                OnPropertyChanged(nameof(HasFolder));
                OnPropertyChanged(nameof(SourceSummary));
                (ScanFolderCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasFolder => FolderPath.Length > 0;

    /// <summary>递归子目录，默认关闭（空复选框）。</summary>
    public bool IncludeSubfolders
    {
        get => _includeSubfolders;
        set
        {
            if (SetProperty(ref _includeSubfolders, value))
            {
                OnPropertyChanged(nameof(SourceSummary));
                if (!IsRunning)
                {
                    _ = ScanFolderAsync();
                }
            }
        }
    }

    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (SetProperty(ref _isScanning, value))
            {
                (ScanFolderCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public string ScanStatus
    {
        get => _scanStatus;
        private set => SetProperty(ref _scanStatus, value);
    }

    public string SourceSummary => HasFolder
        ? $"文件夹扫描{(IncludeSubfolders ? "（含子目录）" : "（不含子目录）")} · 队列 {Items.Count} 张"
        : $"已选照片 · 队列 {Items.Count} 张";

    public string WorkflowName => string.IsNullOrWhiteSpace(_canvas.Name) ? "未命名工作流" : _canvas.Name;

    public string WorkflowDescription => _canvas.Description;

    public string ItemCountText => $"{Items.Count} 张图片";

    public string OutputDirectory
    {
        get => _outputDirectory;
        set
        {
            if (SetProperty(ref _outputDirectory, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(OutputHint));
            }
        }
    }

    public string OutputHint => string.IsNullOrWhiteSpace(OutputDirectory)
        ? "未设置：成片将保存到每张源图所在目录（保存节点生成不冲突文件名）"
        : $"成片输出到：{OutputDirectory}";

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetProperty(ref _isRunning, value))
            {
                (RunCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
                (CancelCommand as RelayCommand)?.RaiseCanExecuteChanged();
                (ScanFolderCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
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

    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    /// <summary>把新来源加入队列；按完整路径去重。</summary>
    public void AddImages(IEnumerable<ImageItemViewModel> images)
    {
        ArgumentNullException.ThrowIfNull(images);

        var existing = new HashSet<string>(
            Items.Select(static item => item.FilePath),
            StringComparer.OrdinalIgnoreCase);
        int added = 0;
        foreach (ImageItemViewModel image in images)
        {
            if (existing.Add(image.FilePath))
            {
                Items.Add(new BatchItemViewModel(image));
                added++;
            }
        }

        if (added > 0)
        {
            OnPropertyChanged(nameof(ItemCountText));
            OnPropertyChanged(nameof(SourceSummary));
            (RunCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    /// <summary>扫描 FolderPath；递归由 IncludeSubfolders 决定（默认关闭）。</summary>
    public async Task ScanFolderAsync()
    {
        if (IsRunning || IsScanning || string.IsNullOrWhiteSpace(FolderPath))
        {
            return;
        }

        IsScanning = true;
        ScanStatus = "扫描中…";
        Banner.Hide();

        try
        {
            string folder = FolderPath;
            bool recursive = IncludeSubfolders;
            BatchFolderScanner.ScanResult result = await Task.Run(
                () => BatchFolderScanner.Scan(folder, recursive));

            if (result.Files.Count == 0)
            {
                ScanStatus = "未找到支持的图片";
                Banner.Show(
                    "没有找到可处理的图片",
                    "支持 JPG / JPEG / PNG / WebP / TIF / TIFF / BMP；可勾选「递归子目录」或更换文件夹。",
                    null,
                    false);
                return;
            }

            var images = result.Files
                .Select(static path => new ImageItemViewModel(path))
                .ToList();
            AddImages(images);

            ScanStatus = result.Truncated
                ? $"找到 {result.TotalFound} 张，仅加入前 {result.Files.Count} 张"
                : $"找到 {result.Files.Count} 张";
            if (result.SkippedDirectories > 0)
            {
                ScanStatus += $"（跳过 {result.SkippedDirectories} 个无权限目录）";
            }

            if (result.Truncated)
            {
                Banner.Show(
                    "文件数量较多",
                    $"共 {result.TotalFound} 张，仅加入前 {result.Files.Count} 张；请缩小范围或分批处理。",
                    null,
                    false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ScanStatus = "扫描失败";
            Banner.Show("扫描文件夹失败", ex.Message, ex.ToString(), true);
            UiLog.Error($"扫描文件夹失败：{ex.Message}", "批量");
        }
        finally
        {
            IsScanning = false;
        }
    }

    /// <summary>开始前检查模型与工作流有效性，避免整批失败。</summary>
    public bool ValidateBeforeRun()
    {
        if (Items.Count == 0)
        {
            Banner.Show("没有可处理的图片", "请在主界面图片库中选择图片后再打开批量处理。", null, true);
            return false;
        }

        if (_canvas.Nodes.Count == 0)
        {
            Banner.Show("工作流为空", "请先在右侧工作流面板中添加并连接节点。", null, true);
            return false;
        }

        var missingModels = new List<string>();
        foreach ((WorkflowNodeViewModel _, string modelId) in _canvas.GetUpscaleRequirements())
        {
            if (string.IsNullOrWhiteSpace(modelId))
            {
                Banner.Show("模型未设置", "工作流中的超分节点没有选择模型。", null, true);
                return false;
            }

            if (_context.Models?.IsInstalled(modelId) != true)
            {
                missingModels.Add(modelId);
            }
        }

        if (missingModels.Count > 0)
        {
            Banner.Show(
                "模型未安装",
                $"批量执行需要以下模型，请先在模型管理中安装：{string.Join("、", missingModels.Distinct())}",
                null,
                true);
            return false;
        }

        try
        {
            // 先以第一张图片做一次纯构建校验（不执行），尽早暴露参数/结构错误
            _canvas.BuildExecutionGraph(Items[0].FilePath, NullIfEmpty(OutputDirectory));
        }
        catch (StudioWorkflowException ex)
        {
            Banner.Show("工作流配置无效", ex.Message, ex.ToString(), true);
            return false;
        }

        return true;
    }

    public void Cancel()
    {
        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已结束
        }
    }

    public async Task RunAsync()
    {
        if (IsRunning || !ValidateBeforeRun())
        {
            return;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;

        foreach (BatchItemViewModel item in Items)
        {
            item.Reset();
        }

        IsRunning = true;
        IsProgressVisible = true;
        ProgressPercent = 0;
        SummaryText = "准备中…";
        Banner.Hide();

        string? outputDirectory = NullIfEmpty(OutputDirectory);
        int success = 0;
        int failed = 0;
        int canceled = 0;

        try
        {
            for (int index = 0; index < Items.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                BatchItemViewModel item = Items[index];
                item.ApplyRunning();
                SummaryText = $"({index + 1}/{Items.Count}) 正在处理：{item.FileName}";

                int currentIndex = index;
                try
                {
                    WorkflowGraph graph = _canvas.BuildExecutionGraph(item.FilePath, outputDirectory);
                    WorkflowEngine engine = _context.CreateEngine();
                    WorkflowServices services = _context.CreateWorkflowServices(outputDirectory);

                    var progress = new Progress<WorkflowProgress>(value =>
                    {
                        item.Progress = value.Percent;
                        ProgressPercent = ((double)currentIndex + value.Percent / 100.0) / Items.Count * 100;
                    });

                    var log = new Progress<WorkflowLogEntry>(entry =>
                        UiLog.Write(MapLevel(entry.Level), entry.Message, $"批量·{item.FileName}"));

                    using WorkflowExecutionResult result = await engine
                        .ExecuteAsync(graph, services, progress, log, token)
                        .ConfigureAwait(true);

                    string saved = result.SavedFiles.Count > 0
                        ? result.SavedFiles[result.SavedFiles.Count - 1]
                        : "（工作流未包含保存节点）";
                    item.ApplySuccess(saved);
                    success++;
                }
                catch (OperationCanceledException)
                {
                    item.ApplyCanceled();
                    canceled = Items.Count - index;
                    for (int rest = index + 1; rest < Items.Count; rest++)
                    {
                        Items[rest].ApplyCanceled();
                    }

                    break;
                }
                catch (Exception ex)
                {
                    item.ApplyFailed(ex.Message);
                    failed++;
                    UiLog.Error($"批量处理失败（{item.FileName}）：{ex.Message}", "批量");
                }

                ProgressPercent = (double)(index + 1) / Items.Count * 100;
            }

            SummaryText = $"完成 {success} 张 · 失败 {failed} 张" + (canceled > 0 ? $" · 取消 {canceled} 张" : string.Empty);
            UiLog.Info($"批量处理结束：{SummaryText}", "批量");

            if (canceled > 0 && success == 0 && failed == 0)
            {
                Banner.Show("批量处理已取消", SummaryText, null, false);
            }
            else if (failed > 0)
            {
                Banner.Show("批量处理完成（部分失败）", SummaryText, "失败原因见列表状态；单张失败不会中断队列。", true);
            }
            else
            {
                Banner.Show("批量处理完成", SummaryText, null, false);
            }
        }
        catch (OperationCanceledException)
        {
            SummaryText = $"已取消 · 完成 {success} 张 · 失败 {failed} 张";
            Banner.Show("批量处理已取消", SummaryText, null, false);
            UiLog.Warn("批量处理已取消。", "批量");
        }
        catch (Exception ex)
        {
            SummaryText = "批量处理异常终止";
            Banner.Show("批量处理异常", ex.Message, ex.ToString(), true);
            UiLog.Error($"批量处理异常：{ex.Message}", "批量");
        }
        finally
        {
            IsRunning = false;
            IsProgressVisible = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private static LogLevel MapLevel(WorkflowLogLevel level) => level switch
    {
        WorkflowLogLevel.Debug => LogLevel.Debug,
        WorkflowLogLevel.Info => LogLevel.Info,
        WorkflowLogLevel.Warning => LogLevel.Warning,
        WorkflowLogLevel.Error => LogLevel.Error,
        _ => LogLevel.Info
    };

    private static string? NullIfEmpty(string? text)
    {
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }
}
