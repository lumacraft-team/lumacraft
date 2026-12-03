using System.Collections.ObjectModel;
using System.Windows.Input;
using LumaCraft.Core.Models;
using LumaCraft.Studio.MVVM;
using LumaCraft.Studio.Services;

namespace LumaCraft.Studio.ViewModels;

/// <summary>模型管理窗口的数据模型：卡片列表、CUDA 探测、安装汇总。</summary>
public sealed class ModelManagerViewModel : ObservableObject
{
    private readonly StudioContext _context;
    private bool _cudaDetected;
    private string _cudaSummary = "CUDA 驱动探测中…";
    private string _installedSummary = string.Empty;
    private bool _isProbing;

    public ModelManagerViewModel(StudioContext context, Func<string, bool> confirm)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        Banner = new BannerViewModel();
        Confirm = confirm ?? (_ => false);

        var items = new List<ModelItemViewModel>();
        if (context.Catalog is not null)
        {
            foreach (ModelDescriptor descriptor in context.Catalog.Models)
            {
                var item = new ModelItemViewModel(descriptor, context.Models, Confirm, Report);
                item.StateChanged += OnItemStateChanged;
                items.Add(item);
            }
        }

        // 推荐模型置顶：IAT/LaMa 等后加入的条目不会因为排在目录末尾而被忽略。
        Models = new ObservableCollection<ModelItemViewModel>(
            items
                .OrderByDescending(item => item.QualityTier == "当前推荐")
                .ThenByDescending(item => item.HasQualityTier)
                .ThenBy(item => item.DisplayName, StringComparer.CurrentCulture));
        OpenModelsFolderCommand = new RelayCommand(OpenModelsFolder);
        CopyModelsPathCommand = new RelayCommand(CopyModelsPath);
        UpdateSummary();

        if (context.Catalog is null)
        {
            Banner.Show(
                "模型目录不可用",
                context.ModelLoadError ?? "无法读取 models/catalog.json，模型列表为空。",
                null,
                true);
        }
    }

    public event Action? ModelsChanged;

    public BannerViewModel Banner { get; }

    public ObservableCollection<ModelItemViewModel> Models { get; }

    public Func<string, bool> Confirm { get; }

    public string ModelsDirectory => AppPaths.ModelsDirectory;

    public string CatalogPath => AppPaths.CatalogPath;

    public ICommand OpenModelsFolderCommand { get; }

    public ICommand CopyModelsPathCommand { get; }

    public bool CudaDetected
    {
        get => _cudaDetected;
        private set => SetProperty(ref _cudaDetected, value);
    }

    public string CudaSummary
    {
        get => _cudaSummary;
        private set => SetProperty(ref _cudaSummary, value);
    }

    public string InstalledSummary
    {
        get => _installedSummary;
        private set => SetProperty(ref _installedSummary, value);
    }

    public bool IsProbing
    {
        get => _isProbing;
        private set => SetProperty(ref _isProbing, value);
    }

    public bool HasModels => Models.Count > 0;

    /// <summary>窗口打开后调用：刷新磁盘状态并异步探测 CUDA 驱动。</summary>
    public async Task InitializeAsync()
    {
        foreach (ModelItemViewModel item in Models)
        {
            item.RefreshFromDisk(updateStatus: true);
        }

        UpdateSummary();
        await ProbeCudaAsync().ConfigureAwait(true);
    }

    /// <summary>外部（模型窗口关闭后）刷新汇总。</summary>
    public void RefreshAll()
    {
        foreach (ModelItemViewModel item in Models)
        {
            item.RefreshFromDisk(updateStatus: true);
        }

        UpdateSummary();
    }

    public void Report(string title, string message, bool isError)
    {
        Banner.Show(title, message, null, isError);
    }

    private async Task ProbeCudaAsync()
    {
        if (IsProbing)
        {
            return;
        }

        IsProbing = true;
        try
        {
            CudaProbeResult result = await CudaProbe.DetectAsync().ConfigureAwait(true);
            CudaDetected = result.Detected;
            CudaSummary = result.Summary;
        }
        catch (Exception ex)
        {
            CudaDetected = false;
            CudaSummary = "CUDA 驱动探测失败（将使用 CPU 推理）";
            AppLog.Warn($"CUDA 探测失败：{ex.Message}");
        }
        finally
        {
            IsProbing = false;
        }
    }

    private void OnItemStateChanged()
    {
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        int installed = 0;
        foreach (ModelItemViewModel item in Models)
        {
            if (item.IsInstalled)
            {
                installed++;
            }
        }

        InstalledSummary = $"已安装 {installed} / {Models.Count}";
        OnPropertyChanged(nameof(HasModels));
        try
        {
            ModelsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            AppLog.Error("模型汇总通知失败", ex);
        }
    }

    private void OpenModelsFolder()
    {
        var result = JianyingService.OpenDirectory(AppPaths.ModelsDirectory);
        if (!result.Ok)
        {
            Banner.Show("无法打开模型目录", result.Message, null, true);
        }
    }

    private void CopyModelsPath()
    {
        var result = JianyingService.CopyPath(AppPaths.ModelsDirectory);
        if (!result.Ok)
        {
            Banner.Show("复制失败", result.Message, null, true);
        }
        else
        {
            Banner.Show("路径已复制", AppPaths.ModelsDirectory, null, false);
        }
    }
}
