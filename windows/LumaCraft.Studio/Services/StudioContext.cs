using System.IO;
using LumaCraft.Core.Inference;
using LumaCraft.Core.Models;
using LumaCraft.Core.PhoneSync;
using LumaCraft.Core.Workflow;
using LumaCraft.Studio.Workflow;

namespace LumaCraft.Studio.Services;

/// <summary>
/// 应用级共享上下文：设置、节点注册表、模型目录与管理器、工作流服务工厂。
/// 主窗口、批量窗口与设置窗口共享同一实例，保证 CUDA/分块等设置变更立即生效。
/// </summary>
public sealed class StudioContext : IDisposable
{
    private bool _disposed;

    public StudioContext(StudioSettings settings, SettingsStore settingsStore, NodeRegistry registry)
    {
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        SettingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        Registry = registry ?? throw new ArgumentNullException(nameof(registry));
        LutDirectories = BuildLutDirectories();

        // 手机同步与 Studio 同生命周期：窗口关闭不停止，只有用户点“停止服务”或退出应用才停止
        PhoneSync = new PhoneSyncServer(new PhoneSyncSettingsStore(AppPaths.PhoneSyncSettingsPath));
        PhoneSync.Diagnostic += message => AppLog.Info($"手机同步：{message}");

        // “手机选片 → 电脑工作流处理 → 结果回传”的电脑端执行器。
        ProcessingHost = new StudioPhoneProcessingHost(this);
        PhoneSync.ProcessingHost = ProcessingHost;

        // BLE 发现与配对只是可选加速路径；API/适配器不可用时降级为 UDP/手动 IP + 6 位码。
        try
        {
            PairingBeacon = new WindowsBlePairingBeacon();
            PhoneSync.PairingBeacon = PairingBeacon;
        }
        catch (Exception ex)
        {
            AppLog.Info($"蓝牙广播不可用（非致命）：{ex.Message}");
        }
    }

    /// <summary>手机处理宿主（工作流列表与执行）。</summary>
    public StudioPhoneProcessingHost ProcessingHost { get; }

    /// <summary>
    /// 当前 Studio 画布快照提供者（含未保存参数修改）。由主窗口 ViewModel 注册；
    /// 手机选中当前工作流时优先使用它，保证与电脑直接执行一致。
    /// </summary>
    public Func<StudioWorkflowSnapshot?>? ActiveWorkflowProvider { get; set; }

    /// <summary>BLE 配对广播实现；系统不支持时为 null。</summary>
    public WindowsBlePairingBeacon? PairingBeacon { get; }

    public StudioSettings Settings { get; }

    public SettingsStore SettingsStore { get; }

    public NodeRegistry Registry { get; }

    /// <summary>手机同步服务（协议见 docs/phone-pc-sync.md）。</summary>
    public PhoneSyncServer PhoneSync { get; }

    public ModelCatalog? Catalog { get; private set; }

    public ModelManager? Models { get; private set; }

    /// <summary>模型目录加载失败的说明；成功时为 null。</summary>
    public string? ModelLoadError { get; private set; }

    /// <summary>LUT 搜索目录（用户导入目录优先）。</summary>
    public IReadOnlyList<string> LutDirectories { get; }

    /// <summary>Windows 系统 OCR；不可用时节点会给出语言包安装提示。</summary>
    public LumaCraft.Core.Ocr.IOcrService Ocr { get; } = new WindowsOcrService();

    /// <summary>加载模型目录与管理器；失败时保留 Catalog=null 并记录原因，UI 负责降级提示。</summary>
    public void LoadModels()
    {
        try
        {
            Catalog = ModelCatalog.Load(
                AppPaths.CatalogPath,
                Path.Combine(AppPaths.ModelsDirectory, "catalog.json"));
            Models?.Dispose();
            Models = new ModelManager(Catalog, AppPaths.ModelsDirectory);
            NodeTypeSchema.Configure(Catalog.Models.Select(static model => model.Id));
            ModelLoadError = null;
            AppLog.Info($"模型目录已加载：{Catalog.Models.Count} 个模型。");
        }
        catch (Exception ex) when (ex is ModelCatalogException or ModelDownloadException
                                       or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Catalog = null;
            Models?.Dispose();
            Models = null;
            ModelLoadError = ex.Message;
            NodeTypeSchema.Configure(null);
            AppLog.Error("模型目录加载失败", ex);
        }
    }

    /// <summary>创建一次执行所需的服务（输出目录、模型解析、LUT 目录、推理参数）。</summary>
    public WorkflowServices CreateWorkflowServices(string? outputDirectory)
    {
        return new WorkflowServices
        {
            OutputDirectory = string.IsNullOrWhiteSpace(outputDirectory) ? null : outputDirectory,
            ModelPathResolver = ResolveModelPath,
            LutDirectories = LutDirectories,
            Ocr = Ocr,
            InferenceOptions = new OnnxRunnerOptions
            {
                PreferCuda = Settings.PreferCuda,
                TileSize = Settings.TileSize,
                TileOverlap = Settings.TileOverlap
            }
        };
    }

    public WorkflowEngine CreateEngine()
    {
        return new WorkflowEngine(Registry);
    }

    public string? ResolveModelPath(string modelId)
    {
        try
        {
            return Models?.TryGetInstalledPath(modelId);
        }
        catch (Exception ex) when (ex is ModelCatalogException or ArgumentException)
        {
            AppLog.Warn($"解析模型路径失败（{modelId}）：{ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 随 Studio 启动手机同步服务。失败（如端口被占用）只记录日志并保留错误状态，
    /// 用户可在“手机同步”窗口查看原因并重试，不影响主程序启动。
    /// </summary>
    public void StartPhoneSync()
    {
        try
        {
            if (PhoneSync.Start(out string? warning))
            {
                PhoneSyncSnapshot snapshot = PhoneSync.GetSnapshot();
                AppLog.Info($"手机同步已启动：{snapshot.LocalAddress}:{snapshot.HttpPort}，" +
                            $"UDP {snapshot.DiscoveryPort}，同步目录“{snapshot.SyncDirectory}”。");
                if (!string.IsNullOrWhiteSpace(warning))
                {
                    AppLog.Warn($"手机同步发现服务未启动：{warning}");
                }
            }
            else
            {
                PhoneSyncSnapshot snapshot = PhoneSync.GetSnapshot();
                AppLog.Warn($"手机同步未启动：{snapshot.Error ?? "未知错误"}");
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("启动手机同步服务失败", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            PhoneSync.Dispose();
        }
        catch (Exception ex)
        {
            AppLog.Error("停止手机同步服务失败", ex);
        }

        Models?.Dispose();
        Models = null;
    }

    private static IReadOnlyList<string> BuildLutDirectories()
    {
        var directories = new List<string>();
        AddIfExists(directories, AppPaths.LutDirectory);
        AddIfExists(directories, Path.Combine(AppPaths.BaseDirectory, "luts"));
        return directories;
    }

    private static void AddIfExists(List<string> directories, string path)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            if (Directory.Exists(fullPath) && !directories.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
            {
                directories.Add(fullPath);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // 非法目录忽略
        }
    }
}
