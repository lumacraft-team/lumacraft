using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using LumaCraft.Core.Ffmpeg;
using LumaCraft.Core.Gpu;
using LumaCraft.Core.Models;
using LumaCraft.Core.Video;
using LumaCraft.Studio.MVVM;
using LumaCraft.Studio.Services;
using CoreAppPaths = LumaCraft.Core.Config.AppPaths;

namespace LumaCraft.Studio.ViewModels;

/// <summary>补帧倍数选项（Core 仅支持 2/4）。</summary>
public sealed record InterpolationMultiplierOption(int Value, string DisplayName);

/// <summary>输出容器选项（扩展名与 Core 校验一致）。</summary>
public sealed record InterpolationContainerOption(
    VideoContainer Value,
    string DisplayName,
    string Extension);

/// <summary>编码器选项；WebM 容器固定使用 VP9，忽略此选项。</summary>
public sealed record InterpolationCodecOption(VideoCodec Value, string DisplayName);

/// <summary>
/// 视频补帧页 ViewModel：输入探测、输出/编码参数、RIFE 模型安装、GPU 门控、
/// 真实 <see cref="FrameInterpolator"/> 运行、分阶段进度/取消/日志与结果回退展示。
///
/// 线程模型：
/// - 可见状态只在 UI 线程修改；
/// - 补帧/探测/下载全部异步，进度通过创建于 UI 线程的 <see cref="Progress{T}"/> 汇入；
/// - 管线日志可能来自后台线程，统一调度回 UI 线程；
/// - 取消通过 CancellationTokenSource 传递，取消后不产生输出文件。
/// </summary>
public sealed class InterpolateViewModel : ObservableObject
{
    /// <summary>模型目录中的 RIFE 4.25 Lite 条目 id（MIT，不随仓库分发权重）。</summary>
    public const string RifeModelId = "rife-v425-lite";

    private const int MaxLogEntries = 1000;
    private const string FfmpegSetupHint =
        "未找到 FFmpeg。请把 ffmpeg.exe 与 ffprobe.exe 放到 %LOCALAPPDATA%/LumaCraft/tools/ffmpeg/，" +
        "或把它们所在目录加入 PATH，然后点击“重新检测 FFmpeg”。";
    private static readonly TimeSpan FfmpegProbeTimeout = TimeSpan.FromSeconds(10);
    private static readonly double MaxSegmentSeconds = TimeSpan.FromDays(10).TotalSeconds;

    private static readonly IReadOnlyList<InterpolationMultiplierOption> Multipliers =
    [
        new(2, "2×"),
        new(4, "4×")
    ];

    private static readonly IReadOnlyList<InterpolationContainerOption> Containers =
    [
        new(VideoContainer.Mp4, "MP4（H.264 / H.265）", ".mp4"),
        new(VideoContainer.Mkv, "MKV（H.264 / H.265）", ".mkv"),
        new(VideoContainer.Avi, "AVI（H.264 / H.265）", ".avi"),
        new(VideoContainer.Webm, "WebM（VP9）", ".webm")
    ];

    private static readonly IReadOnlyList<InterpolationCodecOption> Codecs =
    [
        new(VideoCodec.H264, "H.264（兼容性最好）"),
        new(VideoCodec.H265, "H.265（更高压缩率）")
    ];

    private static readonly IReadOnlyList<string> PresetNames =
    [
        "ultrafast", "superfast", "veryfast", "faster", "fast",
        "medium", "slow", "slower", "veryslow"
    ];

    private static readonly HashSet<string> SupportedVideoExtensions = new(
        [".mp4", ".mov", ".mkv", ".webm", ".avi"],
        StringComparer.OrdinalIgnoreCase);

    private readonly StudioContext _context;
    private readonly Func<string, bool> _confirm;
    private readonly Dispatcher _dispatcher;
    private readonly FfmpegLocator _ffmpegLocator = new();
    private readonly GpuCapabilityProbe _gpuProbe = new();
    private readonly DispatcherTimer _elapsedTimer;

    private InterpolationMultiplierOption _selectedMultiplier;
    private InterpolationContainerOption _selectedContainer;
    private InterpolationCodecOption _selectedCodec;

    private CancellationTokenSource? _probeCts;
    private CancellationTokenSource? _runCts;
    private Stopwatch _runStopwatch = new();
    private bool _commandsReady;
    private bool _initialized;

    private string _inputPath = string.Empty;
    private string _inputInfoText = string.Empty;
    private string _inputErrorText = string.Empty;
    private bool _isInputProbing;
    private SourceVideoInfo? _sourceInfo;
    private bool _inputProbeSucceeded;

    private string _outputDirectory;
    private string _outputFileName;
    private bool _outputNameCustom;
    private bool _overwriteExisting;

    private string _crfText = "20";
    private string _startSecondsText = string.Empty;
    private string _durationSecondsText = string.Empty;
    private string _selectedPreset = "medium";
    private bool _keepTemporaryFiles;
    private bool _preferCuda;
    private bool _allowUnsupportedGpu;

    private string _ffmpegStatusText = "正在检测 FFmpeg…";
    private string _ffmpegVersionText = string.Empty;
    private string _ffmpegGuidanceText = string.Empty;
    private string _ffmpegTooltip = string.Empty;
    private bool _ffmpegFound;
    private bool _isFfmpegProbing;
    private string? _ffmpegPath;

    private GpuCapabilityResult? _gpu;
    private string _gpuSummaryText = "正在探测 GPU 能力…";
    private string _gpuTierText = "未知";
    private string _gpuNoteText = "尚未完成 GPU 探测。";
    private bool _gpuTierSufficient;
    private bool _isGpuProbing;

    private string _modelCatalogErrorText = string.Empty;
    private string _modelPathText = string.Empty;

    private bool _isRunning;
    private double _progressPercent;
    private string _stageLabel = "就绪";
    private string _progressMessage = "选择视频并确认模型后即可开始补帧。";
    private string _frameProgressText = string.Empty;
    private string _elapsedText = "用时 —";

    private bool _hasSuccessfulResult;
    private bool _hasFailedResult;
    private bool _hasCanceledResult;
    private bool _resultTimedOut;
    private string _resultOutputPath = string.Empty;
    private string _resultSuccessText = string.Empty;
    private string _resultErrorText = string.Empty;
    private string _resultFallbackText = string.Empty;
    private string _resultCanceledText = string.Empty;
    private bool _isLogExpanded;

    public InterpolateViewModel(StudioContext context, Func<string, bool> confirm)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _confirm = confirm ?? (_ => false);
        _dispatcher = Dispatcher.CurrentDispatcher;

        _selectedMultiplier = Multipliers[0];
        _selectedContainer = Containers[0];
        _selectedCodec = Codecs[0];
        _preferCuda = context.Settings.PreferCuda;
        _outputDirectory = Path.Combine(CoreAppPaths.DefaultExportDirectory, "Interpolate");
        _outputFileName = $"interpolated_{_selectedMultiplier.Value}x{_selectedContainer.Extension}";

        Logs = new ObservableCollection<string>();
        Logs.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasLogs));
            if (!_commandsReady)
            {
                return;
            }

            CopyLogsCommand!.RaiseCanExecuteChanged();
        };

        ModelDescriptor? descriptor = _context.Catalog?.Find(RifeModelId);
        if (_context.Catalog is null)
        {
            _modelCatalogErrorText = string.IsNullOrWhiteSpace(_context.ModelLoadError)
                ? "模型目录不可用；请检查 models/catalog.json 后重启应用。"
                : _context.ModelLoadError;
        }
        else if (_context.Models is null)
        {
            _modelCatalogErrorText = "模型管理器不可用；无法下载或校验 RIFE 模型。";
        }
        else if (descriptor is null)
        {
            _modelCatalogErrorText =
                $"模型目录中缺少“{RifeModelId}”。请更新 models/catalog.json 后重启应用。";
        }
        else
        {
            RifeModel = new ModelItemViewModel(descriptor, _context.Models, _confirm, ReportModelEvent);
            RifeModel.StateChanged += OnRifeModelStateChanged;
            RifeModel.PropertyChanged += OnRifeModelPropertyChanged;
        }

        UpdateModelPathText();

        RunCommand = new AsyncRelayCommand(
            RunAsync,
            () => CanRun,
            ex => HandleUnexpected("视频补帧失败", ex));
        CancelCommand = new RelayCommand(Cancel, () => IsRunning);
        RefreshFfmpegCommand = new AsyncRelayCommand(
            RefreshFfmpegAsync,
            () => !IsRunning && !IsFfmpegProbing,
            ex => UiLog.Warn($"FFmpeg 检测失败：{ex.Message}", "补帧"));
        RefreshGpuCommand = new AsyncRelayCommand(
            RefreshGpuAsync,
            () => !IsRunning && !IsGpuProbing,
            ex => UiLog.Warn($"GPU 探测失败：{ex.Message}", "补帧"));
        RefreshModelCommand = new RelayCommand(
            RefreshModelState,
            () => !IsRunning && RifeModel is not null && !RifeModel.IsBusy);
        RefreshAllCommand = new AsyncRelayCommand(
            RefreshAllAsync,
            () => !IsRunning && !IsFfmpegProbing && !IsGpuProbing,
            ex => UiLog.Warn($"刷新补帧状态失败：{ex.Message}", "补帧"));
        OpenOutputFolderCommand = new RelayCommand(
            OpenOutputFolder,
            () => _resultOutputPath.Length > 0 && File.Exists(_resultOutputPath));
        CopyLogsCommand = new RelayCommand(CopyLogs, () => Logs.Count > 0);

        _elapsedTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _elapsedTimer.Tick += (_, _) =>
        {
            if (_runStopwatch.IsRunning)
            {
                ElapsedText = $"已用 {FormatClock(_runStopwatch.Elapsed)}";
            }
        };

        Application? app = Application.Current;
        if (app is not null)
        {
            app.Exit += (_, _) => CancelAll();
        }

        _commandsReady = true;
        RefreshRunState();
    }

    public ObservableCollection<string> Logs { get; }

    public ModelItemViewModel? RifeModel { get; }

    public bool HasRifeModel => RifeModel is not null;

    public string ModelCatalogErrorText => _modelCatalogErrorText;

    public string ModelPathText
    {
        get => _modelPathText;
        private set => SetProperty(ref _modelPathText, value);
    }

    public string ModelLicenseText => RifeModel?.License ?? "—";

    public string ModelSizeText => RifeModel?.SizeText ?? "—";

    public bool IsModelInstalled => RifeModel?.IsInstalled == true;

    public IReadOnlyList<InterpolationMultiplierOption> MultiplierOptions => Multipliers;

    public IReadOnlyList<InterpolationContainerOption> ContainerOptions => Containers;

    public IReadOnlyList<InterpolationCodecOption> CodecOptions => Codecs;

    public IReadOnlyList<string> PresetOptions => PresetNames;

    public InterpolationMultiplierOption SelectedMultiplier
    {
        get => _selectedMultiplier;
        set
        {
            if (value is null || value.Value == _selectedMultiplier.Value)
            {
                return;
            }

            _selectedMultiplier = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Multiplier));
            OnPropertyChanged(nameof(TargetFpsText));
            if (!_outputNameCustom)
            {
                ApplyAutoOutputName();
            }

            RefreshRunState();
        }
    }

    public int Multiplier => _selectedMultiplier.Value;

    public InterpolationContainerOption SelectedContainer
    {
        get => _selectedContainer;
        set
        {
            if (value is null || value.Value == _selectedContainer.Value)
            {
                return;
            }

            _selectedContainer = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Container));
            OnPropertyChanged(nameof(IsCodecEnabled));
            OnPropertyChanged(nameof(IsPresetEnabled));
            OnPropertyChanged(nameof(CrfRangeText));
            UpdateOutputExtension();
            RefreshRunState();
        }
    }

    public VideoContainer Container => _selectedContainer.Value;

    public InterpolationCodecOption SelectedCodec
    {
        get => _selectedCodec;
        set
        {
            if (value is null || value.Value == _selectedCodec.Value)
            {
                return;
            }

            _selectedCodec = value;
            OnPropertyChanged();
        }
    }

    public VideoCodec Codec => _selectedCodec.Value;

    /// <summary>WebM 固定 VP9，H.264/H.265 选项不生效。</summary>
    public bool IsCodecEnabled => Container != VideoContainer.Webm;

    /// <summary>WebM 忽略 x264/x265 预设。</summary>
    public bool IsPresetEnabled => Container != VideoContainer.Webm;

    public string CrfRangeText => $"CRF（0–{CrfMax}）";

    public int CrfMax => Container == VideoContainer.Webm ? 63 : 51;

    public string InputPath
    {
        get => _inputPath;
        private set
        {
            if (SetProperty(ref _inputPath, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(HasInput));
                OnPropertyChanged(nameof(InputFileName));
                RefreshRunState();
            }
        }
    }

    public string InputFileName => InputPath.Length > 0 ? Path.GetFileName(InputPath) : string.Empty;

    public bool HasInput => InputPath.Length > 0;

    public string InputInfoText
    {
        get => _inputInfoText;
        private set => SetProperty(ref _inputInfoText, value ?? string.Empty);
    }

    public string InputErrorText
    {
        get => _inputErrorText;
        private set
        {
            if (SetProperty(ref _inputErrorText, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(HasInputError));
                RefreshRunState();
            }
        }
    }

    public bool HasInputError => InputErrorText.Length > 0;

    public bool IsInputProbing
    {
        get => _isInputProbing;
        private set
        {
            if (SetProperty(ref _isInputProbing, value))
            {
                RefreshRunState();
            }
        }
    }

    public string TargetFpsText => _sourceInfo is { Fps: > 0 } info
        ? $"{info.Fps * Multiplier:0.###} fps"
        : "—";

    public string OutputDirectory
    {
        get => _outputDirectory;
        set
        {
            if (SetProperty(ref _outputDirectory, (value ?? string.Empty).Trim()))
            {
                OnPropertyChanged(nameof(OutputPathText));
                OnPropertyChanged(nameof(OutputExists));
                RefreshRunState();
            }
        }
    }

    public string OutputFileName
    {
        get => _outputFileName;
        set
        {
            string name = (value ?? string.Empty).Trim();
            if (SetProperty(ref _outputFileName, name))
            {
                _outputNameCustom = true;
                OnPropertyChanged(nameof(OutputPathText));
                OnPropertyChanged(nameof(OutputExists));
                RefreshRunState();
            }
        }
    }

    public string OutputPathText => TryCombineOutputPath(out string path) ? path : "（输出路径未就绪）";

    public bool OutputExists => TryCombineOutputPath(out string path) && File.Exists(path);

    public bool OverwriteExisting
    {
        get => _overwriteExisting;
        set
        {
            if (SetProperty(ref _overwriteExisting, value))
            {
                RefreshRunState();
            }
        }
    }

    public string CrfText
    {
        get => _crfText;
        set
        {
            if (SetProperty(ref _crfText, value ?? string.Empty))
            {
                RefreshRunState();
            }
        }
    }

    public string StartSecondsText
    {
        get => _startSecondsText;
        set
        {
            if (SetProperty(ref _startSecondsText, value ?? string.Empty))
            {
                RefreshRunState();
            }
        }
    }

    public string DurationSecondsText
    {
        get => _durationSecondsText;
        set
        {
            if (SetProperty(ref _durationSecondsText, value ?? string.Empty))
            {
                RefreshRunState();
            }
        }
    }

    public string SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (SetProperty(ref _selectedPreset, value ?? string.Empty))
            {
                RefreshRunState();
            }
        }
    }

    public bool KeepTemporaryFiles
    {
        get => _keepTemporaryFiles;
        set => SetProperty(ref _keepTemporaryFiles, value);
    }

    public bool PreferCuda
    {
        get => _preferCuda;
        set => SetProperty(ref _preferCuda, value);
    }

    /// <summary>低档位/未知档位手动放行，对应 FrameInterpolationRequest.AllowUnsupportedGpu。</summary>
    public bool AllowUnsupportedGpu
    {
        get => _allowUnsupportedGpu;
        set
        {
            if (SetProperty(ref _allowUnsupportedGpu, value))
            {
                RefreshRunState();
            }
        }
    }

    public string FfmpegStatusText
    {
        get => _ffmpegStatusText;
        private set => SetProperty(ref _ffmpegStatusText, value ?? string.Empty);
    }

    public string FfmpegVersionText
    {
        get => _ffmpegVersionText;
        private set => SetProperty(ref _ffmpegVersionText, value ?? string.Empty);
    }

    public string FfmpegGuidanceText
    {
        get => _ffmpegGuidanceText;
        private set
        {
            if (SetProperty(ref _ffmpegGuidanceText, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(HasFfmpegGuidance));
            }
        }
    }

    public bool HasFfmpegGuidance => FfmpegGuidanceText.Length > 0;

    public string FfmpegTooltip
    {
        get => _ffmpegTooltip;
        private set => SetProperty(ref _ffmpegTooltip, value ?? string.Empty);
    }

    public bool FfmpegFound
    {
        get => _ffmpegFound;
        private set
        {
            if (SetProperty(ref _ffmpegFound, value))
            {
                RefreshRunState();
            }
        }
    }

    public bool IsFfmpegProbing
    {
        get => _isFfmpegProbing;
        private set
        {
            if (SetProperty(ref _isFfmpegProbing, value))
            {
                RefreshRunState();
            }
        }
    }

    public string GpuSummaryText
    {
        get => _gpuSummaryText;
        private set => SetProperty(ref _gpuSummaryText, value ?? string.Empty);
    }

    public string GpuTierText
    {
        get => _gpuTierText;
        private set => SetProperty(ref _gpuTierText, value ?? string.Empty);
    }

    public string GpuNoteText
    {
        get => _gpuNoteText;
        private set => SetProperty(ref _gpuNoteText, value ?? string.Empty);
    }

    public bool GpuTierSufficient
    {
        get => _gpuTierSufficient;
        private set
        {
            if (SetProperty(ref _gpuTierSufficient, value))
            {
                OnPropertyChanged(nameof(RequiresUnsupportedGpuConsent));
                OnPropertyChanged(nameof(GpuGateHintText));
                RefreshRunState();
            }
        }
    }

    public bool IsGpuProbing
    {
        get => _isGpuProbing;
        private set
        {
            if (SetProperty(ref _isGpuProbing, value))
            {
                RefreshRunState();
            }
        }
    }

    public bool RequiresUnsupportedGpuConsent => !GpuTierSufficient;

    public string GpuGateHintText => GpuTierSufficient
        ? "当前显卡达到默认门槛，可直接使用 CUDA 推理。"
        : "默认仅对 40 系及以上 NVIDIA 显卡启用；如确认可接受较慢速度，请勾选“仍然尝试（可能很慢）”。无 NVIDIA 显卡时会回退 CPU 推理。";

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetProperty(ref _isRunning, value))
            {
                OnPropertyChanged(nameof(IsIdle));
                RefreshRunState();
            }
        }
    }

    public bool IsIdle => !IsRunning;

    public double ProgressPercent
    {
        get => _progressPercent;
        private set => SetProperty(ref _progressPercent, Math.Clamp(value, 0, 100));
    }

    public string StageLabel
    {
        get => _stageLabel;
        private set => SetProperty(ref _stageLabel, value ?? string.Empty);
    }

    public string ProgressMessage
    {
        get => _progressMessage;
        private set => SetProperty(ref _progressMessage, value ?? string.Empty);
    }

    public string FrameProgressText
    {
        get => _frameProgressText;
        private set => SetProperty(ref _frameProgressText, value ?? string.Empty);
    }

    public string ElapsedText
    {
        get => _elapsedText;
        private set => SetProperty(ref _elapsedText, value ?? string.Empty);
    }

    public bool HasSuccessfulResult
    {
        get => _hasSuccessfulResult;
        private set => SetProperty(ref _hasSuccessfulResult, value);
    }

    public bool HasFailedResult
    {
        get => _hasFailedResult;
        private set => SetProperty(ref _hasFailedResult, value);
    }

    public bool HasCanceledResult
    {
        get => _hasCanceledResult;
        private set => SetProperty(ref _hasCanceledResult, value);
    }

    public bool ResultTimedOut
    {
        get => _resultTimedOut;
        private set => SetProperty(ref _resultTimedOut, value);
    }

    public string ResultOutputPath
    {
        get => _resultOutputPath;
        private set
        {
            if (SetProperty(ref _resultOutputPath, value ?? string.Empty))
            {
                OpenOutputFolderCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    public string ResultSuccessText
    {
        get => _resultSuccessText;
        private set => SetProperty(ref _resultSuccessText, value ?? string.Empty);
    }

    public string ResultErrorText
    {
        get => _resultErrorText;
        private set => SetProperty(ref _resultErrorText, value ?? string.Empty);
    }

    public string ResultFallbackText
    {
        get => _resultFallbackText;
        private set => SetProperty(ref _resultFallbackText, value ?? string.Empty);
    }

    public string ResultCanceledText
    {
        get => _resultCanceledText;
        private set => SetProperty(ref _resultCanceledText, value ?? string.Empty);
    }

    public bool IsLogExpanded
    {
        get => _isLogExpanded;
        set => SetProperty(ref _isLogExpanded, value);
    }

    public bool HasLogs => Logs.Count > 0;

    /// <summary>前置条件满足（FFmpeg、输入探测、模型、GPU 放行），不含输出冲突。</summary>
    public bool IsReady =>
        !IsRunning &&
        FfmpegFound &&
        SafeFileExists(InputPath) &&
        _inputProbeSucceeded &&
        IsModelInstalled &&
        (GpuTierSufficient || AllowUnsupportedGpu);

    public bool CanRun => !IsRunning && RunBlockerText.Length == 0;

    /// <summary>第一条阻止运行的原因；为空表示可以运行。</summary>
    public string RunBlockerText
    {
        get
        {
            if (IsRunning)
            {
                return string.Empty;
            }

            if (!FfmpegFound)
            {
                return IsFfmpegProbing
                    ? "正在检测 FFmpeg…"
                    : "未找到 FFmpeg。请安装 FFmpeg（PATH 或 %LOCALAPPDATA%/LumaCraft/tools/ffmpeg/）后点击“重新检测 FFmpeg”。";
            }

            if (InputPath.Length == 0)
            {
                return "请选择输入视频（支持 mp4 / mov / mkv / webm / avi）。";
            }

            if (!SafeFileExists(InputPath))
            {
                return "输入视频不存在或无法访问。";
            }

            if (IsInputProbing)
            {
                return "正在探测视频信息…";
            }

            if (!_inputProbeSucceeded)
            {
                return InputErrorText.Length > 0
                    ? $"无法读取视频信息：{InputErrorText}"
                    : "无法读取视频信息；请重新选择视频或点击“重新检测”。";
            }

            if (!IsModelInstalled)
            {
                return RifeModel is null
                    ? "RIFE 模型不可用；请先修复模型目录。"
                    : "RIFE 模型未安装；请先下载安装或本地导入 .onnx。";
            }

            string optionError = DescribeOptionError();
            if (optionError.Length > 0)
            {
                return optionError;
            }

            if (!TryBuildOutputPath(out string outputPath, out string outputError))
            {
                return outputError;
            }

            if (CoreAppPaths.PathsEqual(outputPath, InputPath))
            {
                return "输出视频不能与输入视频相同。";
            }

            if (Directory.Exists(outputPath))
            {
                return "输出路径指向一个已存在的文件夹，请更换文件名。";
            }

            if (File.Exists(outputPath) && !OverwriteExisting)
            {
                return "输出文件已存在；请勾选“覆盖已有文件”或更换文件名。";
            }

            if (!GpuTierSufficient && !AllowUnsupportedGpu)
            {
                return "当前 GPU 档位低于 40 系；如确认可接受较慢速度，请勾选“仍然尝试（可能很慢）”。";
            }

            return string.Empty;
        }
    }

    public AsyncRelayCommand RunCommand { get; }

    public RelayCommand CancelCommand { get; }

    public AsyncRelayCommand RefreshFfmpegCommand { get; }

    public AsyncRelayCommand RefreshGpuCommand { get; }

    public RelayCommand RefreshModelCommand { get; }

    public AsyncRelayCommand RefreshAllCommand { get; }

    public RelayCommand OpenOutputFolderCommand { get; }

    public RelayCommand CopyLogsCommand { get; }

    /// <summary>页面显示后调用：刷新模型状态，并异步探测 FFmpeg / GPU。</summary>
    public async Task InitializeAsync()
    {
        RefreshModelState();
        if (_initialized)
        {
            RefreshRunState();
            return;
        }

        _initialized = true;
        await Task.WhenAll(RefreshFfmpegAsync(), RefreshGpuAsync()).ConfigureAwait(true);
        RefreshRunState();
    }

    /// <summary>选择/拖入视频后调用：校验扩展名并探测分辨率/帧率/时长。</summary>
    public async Task SetInputFileAsync(string path)
    {
        string fullPath = TryGetFullPath(path);
        _sourceInfo = null;
        _inputProbeSucceeded = false;
        InputInfoText = string.Empty;
        InputErrorText = string.Empty;

        if (fullPath.Length == 0)
        {
            InputPath = path ?? string.Empty;
            InputErrorText = "视频路径非法。";
            OnPropertyChanged(nameof(TargetFpsText));
            return;
        }

        CancelInputProbe();
        InputPath = fullPath;
        OnPropertyChanged(nameof(TargetFpsText));
        if (!_outputNameCustom)
        {
            ApplyAutoOutputName();
        }

        if (!IsSupportedVideoFile(fullPath))
        {
            InputErrorText = "仅支持 mp4 / mov / mkv / webm / avi 视频。";
            return;
        }

        if (!SafeFileExists(fullPath))
        {
            InputErrorText = "文件不存在或无法访问。";
            return;
        }

        await ProbeInputAsync(fullPath).ConfigureAwait(true);
    }

    /// <summary>仅导入到 RIFE 模型目录；与模型页共用 ModelManager 的校验/原子替换逻辑。</summary>
    public async Task ImportModelAsync(string sourcePath)
    {
        if (RifeModel is null)
        {
            return;
        }

        await RifeModel.ImportAsync(sourcePath).ConfigureAwait(true);
        UpdateModelPathText();
        RefreshRunState();
    }

    /// <summary>本地导入 .onnx 由页面文件对话框调用。</summary>
    public bool IsSupportedVideo(string path) => IsSupportedVideoFile(path);

    public static bool IsSupportedVideoFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return SupportedVideoExtensions.Contains(Path.GetExtension(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private async Task ProbeInputAsync(string path)
    {
        if (!FfmpegFound || string.IsNullOrEmpty(_ffmpegPath))
        {
            _inputProbeSucceeded = false;
            InputErrorText =
                "未找到 FFmpeg/ffprobe，无法读取视频信息。请安装 FFmpeg 后点击“重新检测”。";
            return;
        }

        CancelInputProbe();
        var cts = new CancellationTokenSource();
        _probeCts = cts;
        IsInputProbing = true;

        try
        {
            SourceVideoInfo info = await FrameInterpolator
                .ProbeAsync(_ffmpegPath, path, cts.Token)
                .ConfigureAwait(true);

            if (cts.IsCancellationRequested ||
                !string.Equals(path, InputPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _sourceInfo = info;
            _inputProbeSucceeded = true;
            InputErrorText = string.Empty;
            InputInfoText = BuildInputInfoText(info);
            OnPropertyChanged(nameof(TargetFpsText));
            UiLog.Info(
                $"视频探测完成：{info.Width}×{info.Height}，{info.Fps:0.###} fps，" +
                $"时长 {info.DurationSeconds:0.###} 秒。",
                "补帧");
        }
        catch (OperationCanceledException)
        {
            // 重新选择视频/页面关闭属于正常取消
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            if (!cts.IsCancellationRequested)
            {
                _sourceInfo = null;
                _inputProbeSucceeded = false;
                InputErrorText = ex.Message;
                OnPropertyChanged(nameof(TargetFpsText));
                AppLog.Warn($"视频探测失败（{path}）：{ex.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(_probeCts, cts))
            {
                _probeCts = null;
                IsInputProbing = false;
            }

            cts.Dispose();
            RefreshRunState();
        }
    }

    private async Task RefreshFfmpegAsync()
    {
        if (IsFfmpegProbing)
        {
            return;
        }

        IsFfmpegProbing = true;
        try
        {
            FfmpegLocationResult location = await _ffmpegLocator
                .LocateWithProbeAsync(FfmpegProbeTimeout)
                .ConfigureAwait(true);

            if (location.Usable)
            {
                _ffmpegPath = location.ExecutablePath;
                FfmpegFound = true;
                FfmpegStatusText = "FFmpeg 已就绪";
                FfmpegVersionText = location.Version ?? "版本未知";
                FfmpegGuidanceText = string.Empty;
                FfmpegTooltip = $"{location.ExecutablePath}\n{location.Version}";
            }
            else
            {
                _ffmpegPath = null;
                FfmpegFound = false;
                FfmpegStatusText = string.IsNullOrWhiteSpace(location.Error)
                    ? "未找到 FFmpeg"
                    : location.Error;
                FfmpegVersionText = string.Empty;
                FfmpegGuidanceText = FfmpegSetupHint;
                FfmpegTooltip = string.IsNullOrWhiteSpace(location.Error)
                    ? FfmpegSetupHint
                    : $"{FfmpegSetupHint}\n{location.Error}";
                AppLog.Warn($"FFmpeg 不可用：{FfmpegStatusText}");
            }
        }
        catch (OperationCanceledException)
        {
            // 页面生命周期内无外部取消源；保留当前状态
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            _ffmpegPath = null;
            FfmpegFound = false;
            FfmpegStatusText = $"FFmpeg 检测失败：{ex.Message}";
            FfmpegGuidanceText = FfmpegSetupHint;
            FfmpegTooltip = $"{FfmpegSetupHint}\n{ex.Message}";
            AppLog.Warn($"FFmpeg 检测失败：{ex.Message}");
        }
        finally
        {
            IsFfmpegProbing = false;
            RefreshRunState();
        }

        if (FfmpegFound && !_inputProbeSucceeded && InputPath.Length > 0 && !IsInputProbing)
        {
            await ProbeInputAsync(InputPath).ConfigureAwait(true);
        }
    }

    private async Task RefreshGpuAsync()
    {
        if (IsGpuProbing)
        {
            return;
        }

        IsGpuProbing = true;
        try
        {
            GpuCapabilityResult result = await _gpuProbe.GetAsync(refresh: true).ConfigureAwait(true);
            _gpu = result;
            GpuTierSufficient = result.Tier >= GpuTier.Rtx40;
            GpuTierText = result.Tier.GetDisplayName();
            GpuSummaryText = result.Detected
                ? result.Summary
                : result.Error ?? "未检测到可用的 NVIDIA 显卡。";
            GpuNoteText = result.Tier switch
            {
                >= GpuTier.Rtx40 => result.InterpolateNote,
                GpuTier.Rtx30 =>
                    "30 系未达 40 系默认门槛；勾选“仍然尝试”后可运行，但可能很慢或失败。",
                GpuTier.Below30 =>
                    "30 系以下未达默认门槛；勾选“仍然尝试”后仍可能因性能或兼容性失败。",
                _ =>
                    "未检测到可用 NVIDIA 显卡；默认不启用补帧。如勾选“仍然尝试”，将回退 CPU 推理（非常慢）。"
            };
        }
        catch (OperationCanceledException)
        {
            // 页面生命周期内无外部取消源
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            _gpu = null;
            GpuTierSufficient = false;
            GpuTierText = "未知";
            GpuSummaryText = $"GPU 探测失败：{ex.Message}";
            GpuNoteText = "无法确认显卡档位；如继续执行将回退 CPU 推理。";
            AppLog.Warn($"GPU 能力探测失败：{ex.Message}");
        }
        finally
        {
            IsGpuProbing = false;
            RefreshRunState();
        }
    }

    private async Task RefreshAllAsync()
    {
        if (IsRunning)
        {
            return;
        }

        RefreshModelState();
        await Task.WhenAll(RefreshFfmpegAsync(), RefreshGpuAsync()).ConfigureAwait(true);
        RefreshRunState();
    }

    private async Task RunAsync()
    {
        if (!CanRun)
        {
            return;
        }

        ResetResultState();
        Logs.Clear();
        IsLogExpanded = false;

        _runCts?.Dispose();
        var cts = new CancellationTokenSource();
        _runCts = cts;
        CancellationToken token = cts.Token;

        IsRunning = true;
        ProgressPercent = 0;
        StageLabel = "准备";
        ProgressMessage = "正在准备补帧任务…";
        FrameProgressText = string.Empty;
        _runStopwatch = Stopwatch.StartNew();
        ElapsedText = "已用 00:00:00";
        _elapsedTimer.Start();
        RefreshRunState();

        try
        {
            if (!TryBuildRequest(out FrameInterpolationRequest? request, out string requestError))
            {
                MarkFailure(requestError);
                UiLog.Error($"视频补帧参数无效：{requestError}", "补帧");
                return;
            }

            AppendLog($"开始补帧：{request.InputPath}");
            AppendLog(
                $"参数：{Multiplier}× · {SelectedContainer.DisplayName} · CRF {request.Crf} · " +
                $"预设 {request.Preset} · GPU {GpuTierText} · CUDA {(PreferCuda ? "优先" : "关闭")}");

            FrameInterpolator pipeline = FrameInterpolator.CreateDefault(
                _ffmpegPath!,
                new FrameInterpolatorOptions { Log = AppendLogFromBackground });

            var progress = new Progress<FrameInterpolationProgress>(OnPipelineProgress);
            UiLog.Info(
                $"开始视频补帧：{Path.GetFileName(request.InputPath)} → {Path.GetFileName(request.OutputPath)}",
                "补帧");

            FrameInterpolationResult result = await pipeline
                .InterpolateAsync(request, progress, token)
                .ConfigureAwait(true);

            ApplyResult(result);
        }
        catch (OperationCanceledException)
        {
            StageLabel = "已取消";
            ProgressPercent = 0;
            ProgressMessage = "补帧已取消，临时文件已清理；未生成输出文件。";
            FrameProgressText = string.Empty;
            ResultCanceledText = "补帧已取消，未生成输出文件；原始视频未被修改。";
            HasCanceledResult = true;
            HasSuccessfulResult = false;
            HasFailedResult = false;
            ResultTimedOut = false;
            ElapsedText = $"已用 {FormatClock(_runStopwatch.Elapsed)}";
            AppendLog("补帧已取消，临时文件已清理。");
            UiLog.Warn("视频补帧已取消。", "补帧");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            MarkFailure($"补帧失败：{ex.Message}");
            UiLog.Error($"视频补帧失败：{ex.Message}", "补帧");
        }
        finally
        {
            _runStopwatch.Stop();
            _elapsedTimer.Stop();
            IsRunning = false;
            if (ReferenceEquals(_runCts, cts))
            {
                _runCts = null;
            }

            cts.Dispose();
            RefreshRunState();
        }
    }

    private bool TryBuildRequest(
        [NotNullWhen(true)] out FrameInterpolationRequest? request,
        out string error)
    {
        request = null;
        error = string.Empty;

        if (!FfmpegFound || string.IsNullOrEmpty(_ffmpegPath))
        {
            error = "未找到 FFmpeg。";
            return false;
        }

        if (RifeModel is null || !RifeModel.IsInstalled || _context.Models is null)
        {
            error = "RIFE 模型未安装。";
            return false;
        }

        if (!TryParseCrf(out int crf, out string crfError))
        {
            error = crfError;
            return false;
        }

        if (!TryParseOptionalSeconds(StartSecondsText, out double? startSeconds, out string startError))
        {
            error = $"起始时间：{startError}";
            return false;
        }

        if (!TryParseOptionalSeconds(DurationSecondsText, out double? durationSeconds, out string durationError))
        {
            error = $"处理时长：{durationError}";
            return false;
        }

        if (!TryBuildOutputPath(out string outputPath, out string outputError))
        {
            error = outputError;
            return false;
        }

        string modelPath;
        try
        {
            modelPath = _context.Models.GetModelPath(RifeModel.Descriptor);
        }
        catch (Exception ex) when (ex is ModelCatalogException or ArgumentException
                                       or NotSupportedException or PathTooLongException)
        {
            error = $"RIFE 模型路径不可用：{ex.Message}";
            return false;
        }

        request = new FrameInterpolationRequest
        {
            InputPath = InputPath,
            OutputPath = outputPath,
            ModelPath = modelPath,
            Multiplier = Multiplier,
            SourceFps = _sourceInfo?.Fps,
            StartSeconds = startSeconds,
            DurationSeconds = durationSeconds,
            GpuTier = _gpu?.Tier ?? GpuTier.Unknown,
            AllowUnsupportedGpu = AllowUnsupportedGpu,
            PreferCuda = PreferCuda,
            OverwriteExisting = OverwriteExisting,
            KeepTemporaryFiles = KeepTemporaryFiles,
            Container = Container,
            Codec = Codec,
            Crf = crf,
            Preset = SelectedPreset
        };

        return true;
    }

    private void ApplyResult(FrameInterpolationResult result)
    {
        if (result.Success && !string.IsNullOrWhiteSpace(result.OutputPath))
        {
            string outputPath = result.OutputPath!;
            ResultOutputPath = outputPath;
            ResultSuccessText =
                $"{outputPath}\n{result.OutputFrameCount:N0} 帧 · {result.TargetFps:0.###} fps · " +
                $"用时 {FormatUtil.FormatDuration(result.Elapsed)}";
            HasSuccessfulResult = true;
            HasFailedResult = false;
            HasCanceledResult = false;
            ResultTimedOut = false;
            StageLabel = "完成";
            ProgressPercent = 100;
            FrameProgressText = $"{result.OutputFrameCount:N0} 帧输出";
            ProgressMessage = "补帧完成。";
            ElapsedText = $"用时 {FormatClock(result.Elapsed)}";
            AppendLog(
                $"补帧完成：{result.OutputFrameCount} 帧，{result.TargetFps:0.###} fps，输出 {outputPath}。");
            UiLog.Info(
                $"视频补帧完成：{outputPath}（{result.OutputFrameCount:N0} 帧，{result.TargetFps:0.###} fps）。",
                "补帧");
            return;
        }

        MarkFailure(result.Error ?? "补帧失败（未知原因）。");
        ResultTimedOut = result.TimedOut;
        ElapsedText = $"用时 {FormatClock(result.Elapsed)}";
        if (result.TimedOut)
        {
            ResultErrorText = $"补帧超时：{ResultErrorText}";
        }

        foreach (string line in result.Logs)
        {
            if (!Logs.Contains(line))
            {
                AppendLog(line);
            }
        }

        IsLogExpanded = HasLogs;
        UiLog.Error($"视频补帧失败：{ResultErrorText}", "补帧");
    }

    private void MarkFailure(string message)
    {
        HasSuccessfulResult = false;
        HasFailedResult = true;
        HasCanceledResult = false;
        ResultTimedOut = false;
        ResultOutputPath = string.Empty;
        ResultErrorText = message;
        ResultFallbackText = "已回退原视频：未生成输出文件，原始视频未被修改。";
        StageLabel = "失败";
        ProgressPercent = 0;
        ProgressMessage = message;
        FrameProgressText = string.Empty;
        if (Logs.Count == 0)
        {
            AppendLog($"失败：{message}");
        }

        IsLogExpanded = HasLogs;
    }

    private void ResetResultState()
    {
        HasSuccessfulResult = false;
        HasFailedResult = false;
        HasCanceledResult = false;
        ResultTimedOut = false;
        ResultOutputPath = string.Empty;
        ResultSuccessText = string.Empty;
        ResultErrorText = string.Empty;
        ResultFallbackText = string.Empty;
        ResultCanceledText = string.Empty;
    }

    private void OnPipelineProgress(FrameInterpolationProgress progress)
    {
        if (progress is null)
        {
            return;
        }

        ProgressPercent = progress.OverallFraction * 100;
        StageLabel = progress.Stage switch
        {
            FrameInterpolationStage.Preparing => "准备",
            FrameInterpolationStage.Extracting => "抽帧",
            FrameInterpolationStage.Inferring => "推理",
            FrameInterpolationStage.Encoding => "编码",
            FrameInterpolationStage.Completed => "完成",
            FrameInterpolationStage.Canceled => "已取消",
            FrameInterpolationStage.Failed => "失败",
            _ => "处理中"
        };
        ProgressMessage = progress.Message;

        if (progress.CurrentFrame is int current && progress.TotalFrames is int total && total > 0)
        {
            FrameProgressText = $"帧对 {current:N0} / {total:N0}";
        }
        else if (progress.Stage is FrameInterpolationStage.Completed && progress.TotalFrames is int done)
        {
            FrameProgressText = $"{done:N0} 帧输出";
        }
    }

    private void Cancel()
    {
        try
        {
            _runCts?.Cancel();
            StageLabel = "取消中…";
            ProgressMessage = "正在取消补帧；ONNX 推理在当前帧对结束后停止。";
        }
        catch (ObjectDisposedException)
        {
            // 任务已结束
        }
    }

    private void CancelInputProbe()
    {
        try
        {
            _probeCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 探测已结束
        }
    }

    private void CancelAll()
    {
        CancelInputProbe();
        try
        {
            _runCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 任务已结束
        }

        _elapsedTimer.Stop();
    }

    private void RefreshModelState()
    {
        try
        {
            RifeModel?.RefreshFromDisk(updateStatus: true);
            UpdateModelPathText();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            ModelPathText = "模型状态未知";
            AppLog.Warn($"刷新 RIFE 模型状态失败：{ex.Message}");
        }

        OnPropertyChanged(nameof(IsModelInstalled));
        OnPropertyChanged(nameof(ModelLicenseText));
        OnPropertyChanged(nameof(ModelSizeText));
        RefreshRunState();
    }

    private void UpdateModelPathText()
    {
        if (RifeModel is null)
        {
            ModelPathText = string.Empty;
            return;
        }

        if (!RifeModel.IsInstalled)
        {
            ModelPathText = "未安装 · 下载后显示本地路径";
            return;
        }

        try
        {
            ModelPathText = _context.Models is null
                ? "已安装（模型管理器不可用）"
                : _context.Models.GetModelPath(RifeModel.Descriptor);
        }
        catch (Exception ex) when (ex is ModelCatalogException or ArgumentException
                                       or NotSupportedException or PathTooLongException)
        {
            ModelPathText = "已安装（路径解析失败）";
            AppLog.Warn($"解析 RIFE 模型路径失败：{ex.Message}");
        }
    }

    private void OnRifeModelStateChanged()
    {
        UpdateModelPathText();
        OnPropertyChanged(nameof(IsModelInstalled));
        RefreshRunState();
    }

    private void OnRifeModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ModelItemViewModel.IsInstalled) or nameof(ModelItemViewModel.IsBusy))
        {
            UpdateModelPathText();
            OnPropertyChanged(nameof(IsModelInstalled));
            RefreshRunState();
        }
    }

    private void ReportModelEvent(string title, string message, bool isError)
    {
        if (isError)
        {
            UiLog.Error($"{title}：{message}", "模型");
        }
        else
        {
            UiLog.Info($"{title}：{message}", "模型");
        }
    }

    private void OpenOutputFolder()
    {
        (bool Ok, string Message) result = _resultOutputPath.Length > 0 && File.Exists(_resultOutputPath)
            ? JianyingService.RevealFile(_resultOutputPath)
            : JianyingService.OpenDirectory(OutputDirectory);

        if (!result.Ok)
        {
            UiLog.Warn(result.Message, "补帧");
        }
        else
        {
            UiLog.Info(result.Message, "补帧");
        }
    }

    private void CopyLogs()
    {
        if (Logs.Count == 0)
        {
            return;
        }

        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, Logs));
            UiLog.Info("补帧日志已复制到剪贴板。", "补帧");
        }
        catch (Exception ex) when (ex is COMException or ExternalException or ArgumentException)
        {
            UiLog.Warn($"复制补帧日志失败（剪贴板可能被占用）：{ex.Message}", "补帧");
        }
    }

    private void AppendLogFromBackground(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        if (_dispatcher.CheckAccess())
        {
            AppendLog(message);
            return;
        }

        try
        {
            _dispatcher.BeginInvoke(new Action(() => AppendLog(message)));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"补帧日志调度失败：{ex.Message}");
        }
    }

    private void AppendLog(string message)
    {
        Logs.Add(message);
        while (Logs.Count > MaxLogEntries)
        {
            Logs.RemoveAt(0);
        }

        OnPropertyChanged(nameof(HasLogs));
    }

    private void HandleUnexpected(string title, Exception ex)
    {
        MarkFailure($"{title}：{ex.Message}");
        UiLog.Error($"{title}：{ex.Message}", "补帧");
    }

    private void RefreshRunState()
    {
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(CanRun));
        OnPropertyChanged(nameof(RunBlockerText));
        OnPropertyChanged(nameof(TargetFpsText));
        OnPropertyChanged(nameof(OutputPathText));
        OnPropertyChanged(nameof(OutputExists));
        OnPropertyChanged(nameof(IsModelInstalled));
        OnPropertyChanged(nameof(RequiresUnsupportedGpuConsent));

        if (!_commandsReady)
        {
            return;
        }

        RunCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        RefreshFfmpegCommand.RaiseCanExecuteChanged();
        RefreshGpuCommand.RaiseCanExecuteChanged();
        RefreshModelCommand.RaiseCanExecuteChanged();
        RefreshAllCommand.RaiseCanExecuteChanged();
        OpenOutputFolderCommand.RaiseCanExecuteChanged();
        CopyLogsCommand.RaiseCanExecuteChanged();
        (RifeModel?.InstallCommand as AsyncRelayCommand)?.RaiseCanExecuteChanged();
        (RifeModel?.CancelCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private string DescribeOptionError()
    {
        if (!TryParseCrf(out _, out string crfError))
        {
            return crfError;
        }

        if (_sourceInfo is { Fps: > 0 } fpsInfo && fpsInfo.Fps * Multiplier > 240)
        {
            return "目标帧率超过 240 fps 上限，请降低补帧倍数。";
        }

        if (!TryParseOptionalSeconds(StartSecondsText, out double? startSeconds, out string startError))
        {
            return $"起始时间：{startError}";
        }

        if (startSeconds is double start && (start < 0 || start > MaxSegmentSeconds))
        {
            return "起始时间必须位于 0 秒到 10 天之间。";
        }

        if (startSeconds is double startWithinVideo &&
            _sourceInfo is { DurationSeconds: > 0 } source &&
            startWithinVideo >= source.DurationSeconds)
        {
            return "起始时间超出视频时长。";
        }

        if (!TryParseOptionalSeconds(DurationSecondsText, out double? durationSeconds, out string durationError))
        {
            return $"处理时长：{durationError}";
        }

        if (durationSeconds is double duration && (duration <= 0 || duration > MaxSegmentSeconds))
        {
            return "处理时长必须大于 0 秒且不超过 10 天。";
        }

        if (!PresetNames.Contains(SelectedPreset, StringComparer.Ordinal))
        {
            return "编码预设无效。";
        }

        return string.Empty;
    }

    private bool TryParseCrf(out int crf, out string error)
    {
        error = string.Empty;
        if (!int.TryParse(CrfText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out crf))
        {
            error = "CRF 必须是整数。";
            return false;
        }

        if (crf < 0 || crf > CrfMax)
        {
            error = $"CRF 必须位于 0–{CrfMax}。";
            return false;
        }

        return true;
    }

    private static bool TryParseOptionalSeconds(
        string? text,
        out double? seconds,
        out string error)
    {
        seconds = null;
        error = string.Empty;

        string trimmed = text?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return true;
        }

        bool parsed = double.TryParse(
                          trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                      double.TryParse(
                          trimmed, NumberStyles.Float, CultureInfo.CurrentCulture, out value);
        if (!parsed || !double.IsFinite(value))
        {
            error = "请输入有效数字（秒）。";
            return false;
        }

        seconds = value;
        return true;
    }

    private bool TryBuildOutputPath(out string path, out string error)
    {
        path = string.Empty;
        error = string.Empty;

        string directory = OutputDirectory.Trim();
        if (directory.Length == 0)
        {
            error = "请选择输出目录。";
            return false;
        }

        if (!Path.IsPathFullyQualified(directory))
        {
            error = "输出目录必须是绝对路径。";
            return false;
        }

        string name = OutputFileName.Trim();
        if (name.Length == 0)
        {
            error = "请填写输出文件名。";
            return false;
        }

        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            error = "输出文件名包含非法字符。";
            return false;
        }

        if (!name.EndsWith(_selectedContainer.Extension, StringComparison.OrdinalIgnoreCase))
        {
            error = $"输出文件名扩展名应为 {_selectedContainer.Extension}（与所选容器一致）。";
            return false;
        }

        try
        {
            path = Path.GetFullPath(Path.Combine(directory, name));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"输出路径非法：{ex.Message}";
            return false;
        }

        return true;
    }

    private bool TryCombineOutputPath(out string path)
    {
        path = string.Empty;
        try
        {
            string directory = OutputDirectory.Trim();
            string name = OutputFileName.Trim();
            if (directory.Length == 0 || name.Length == 0)
            {
                return false;
            }

            path = Path.Combine(directory, name);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private void ApplyAutoOutputName()
    {
        string stem = "interpolated";
        if (InputPath.Length > 0)
        {
            string raw = Path.GetFileNameWithoutExtension(InputPath);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                stem = AppPaths.SanitizeFileName(raw, "interpolated");
            }
        }

        if (stem.Length > 60)
        {
            stem = stem[..60];
        }

        _outputNameCustom = false;
        SetOutputFileNameInternal($"{stem}_{Multiplier}x{_selectedContainer.Extension}");
    }

    private void UpdateOutputExtension()
    {
        if (!_outputNameCustom || string.IsNullOrWhiteSpace(_outputFileName))
        {
            ApplyAutoOutputName();
            return;
        }

        string stem = Path.GetFileNameWithoutExtension(_outputFileName);
        if (stem.Length == 0)
        {
            ApplyAutoOutputName();
            return;
        }

        SetOutputFileNameInternal(stem + _selectedContainer.Extension);
    }

    private void SetOutputFileNameInternal(string name)
    {
        if (SetProperty(ref _outputFileName, name, nameof(OutputFileName)))
        {
            OnPropertyChanged(nameof(OutputPathText));
            OnPropertyChanged(nameof(OutputExists));
            RefreshRunState();
        }
    }

    private static string BuildInputInfoText(SourceVideoInfo info)
    {
        string frameText = info.FrameCount is int frames && frames > 0
            ? $"{frames:N0} 帧"
            : "帧数未知";
        return $"{info.Width}×{info.Height} · {info.Fps:0.###} fps · " +
               $"{FormatDurationSeconds(info.DurationSeconds)} · {frameText}";
    }

    private static string FormatDurationSeconds(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0)
        {
            return "时长未知";
        }

        var value = TimeSpan.FromSeconds(seconds);
        return value.TotalHours >= 1
            ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{value.Minutes:00}:{value.Seconds:00}";
    }

    private static string FormatClock(TimeSpan value)
    {
        if (value < TimeSpan.Zero)
        {
            value = TimeSpan.Zero;
        }

        return value.TotalHours >= 1
            ? $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{value.Minutes:00}:{value.Seconds:00}";
    }

    private static string TryGetFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }
    }

    private static bool SafeFileExists(string path)
    {
        try
        {
            return File.Exists(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
