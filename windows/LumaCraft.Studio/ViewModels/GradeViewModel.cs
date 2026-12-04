using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Threading;
using LumaCraft.Core.Grading;
using LumaCraft.Core.Imaging;
using LumaCraft.Core.Inference;
using LumaCraft.Core.Lut;
using LumaCraft.Core.Models;
using LumaCraft.Core.Workflow;
using LumaCraft.Studio.MVVM;
using LumaCraft.Studio.Services;
using LumaCraft.Studio.Workflow;
using SkiaSharp;

namespace LumaCraft.Studio.ViewModels;

/// <summary>调色历史中的一个快照条目（用于右侧历史列表）。</summary>
public sealed class GradeHistoryItem : ObservableObject
{
    internal GradeHistoryItem(GradeState state, string label)
    {
        State = state;
        Label = label;
    }

    internal GradeState State { get; }

    public string Label { get; }

    private bool _isCurrent;

    /// <summary>是否为当前所在的历史步骤（用于高亮）。</summary>
    public bool IsCurrent
    {
        get => _isCurrent;
        internal set => SetProperty(ref _isCurrent, value);
    }
}

/// <summary>
/// 调色页 ViewModel：持有 GradeState、撤销/重做历史、参数绑定、LUT 列表与预览渲染。
///
/// 线程模型：
/// - 所有状态与历史只在 UI 线程修改；
/// - 预览在后台线程渲染（<see cref="GradePreviewRenderer"/>），新参数会取消旧渲染；
/// - 只有最新版本可以写入 UI（版本号 + CancellationToken 双重校验）。
///
/// 历史合并：连续拖动时 350 ms 合并为一步；最多 200 步。
/// 预览防抖：120 ms；预览与导出共用同一份参数，AI 阶段只在导出/应用时执行。
/// </summary>
public sealed class GradeViewModel : ObservableObject, IDisposable
{
    private const int MaxHistory = 200;
    private const string NoLutLabel = "无";
    private static readonly TimeSpan HistoryCommitDelay = TimeSpan.FromMilliseconds(350);
    /// <summary>节流窗口：拖动期间最多每 50 ms 启动一帧，而不是等用户停手才渲染。</summary>
    private static readonly TimeSpan PreviewThrottle = TimeSpan.FromMilliseconds(50);
    /// <summary>拖动期间按 640px 长边快速预览；停手 400 ms 后补一帧 1280px 全质量预览。</summary>
    private const int InteractivePreviewEdge = 640;
    private const int FullPreviewEdge = 1280;
    private static readonly TimeSpan InteractiveIdleDelay = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan ReadoutThrottle = TimeSpan.FromMilliseconds(80);
    private static readonly GradeState DefaultState = new();

    // 曲线编辑区固定白底，所以曲线/直方图使用与主题无关的深色高对比画笔。
    private static readonly Brush LumaCurveBrush = Freeze(Color.FromRgb(0x0F, 0x17, 0x2A));
    private static readonly Brush RedCurveBrush = Freeze(Color.FromRgb(0xDC, 0x26, 0x26));
    private static readonly Brush GreenCurveBrush = Freeze(Color.FromRgb(0x16, 0xA3, 0x4A));
    private static readonly Brush BlueCurveBrush = Freeze(Color.FromRgb(0x25, 0x63, 0xEB));
    private static readonly Brush HslHueBrush = Freeze(Color.FromRgb(0xD9, 0x46, 0xEF));
    private static readonly Brush HslSatBrush = Freeze(Color.FromRgb(0xEA, 0x58, 0x0C));
    private static readonly Brush HslLumBrush = Freeze(Color.FromRgb(0x0D, 0x94, 0x88));
    private static readonly Brush LumSatBrush = Freeze(Color.FromRgb(0x7C, 0x3A, 0xED));
    private static readonly Brush SatLumBrush = Freeze(Color.FromRgb(0xDB, 0x27, 0x77));
    private static readonly Brush GrayHistogramBrush = Freeze(Color.FromRgb(0x64, 0x74, 0x8B));
    private static readonly Brush HueHistogramBrush = CreateHueGradient();
    private static readonly Brush LumaHistogramBrush = CreateGrayGradient();
    private static readonly Brush SatHistogramBrush = CreateSaturationGradient();

    private readonly Func<PreviewFrame?> _previewProvider;
    private readonly Func<string, string?>? _modelPathResolver;
    private readonly bool _preferCuda;
    private readonly Action<string>? _warning;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _commitTimer;
    private readonly DispatcherTimer _renderTimer;
    private readonly DispatcherTimer _idlePreviewTimer;
    private readonly DispatcherTimer _readoutTimer;
    private readonly Dictionary<string, Lut3D> _lutCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lutLock = new();

    private GradeState _state = new();
    private GradeHistoryItem? _selectedHistoryItem;
    private int _historyIndex;
    private string? _pendingLabel;
    private bool _suppressHistorySelection;
    private CancellationTokenSource? _renderCts;
    private int _renderVersion;
    private bool _isRendering;
    private bool _renderPending;
    private bool _forceFullPreview = true;
    private int _dirtyReadoutMask;
    private bool _isDisposed;
    private string _selectedCurveChannel = "Luma";
    private string _selectedSceneLook = SceneLookPresets.All[0].DisplayName;
    private string _workflowStatusText = "调色参数会自动同步到工作流";
    private HistogramData? _scopeHistogram;
    private HistogramData? _sourceHistogram;
    private int[]? _sourceHueHistogram;
    private int[]? _sourceSatHistogram;
    private string _imageName = string.Empty;
    private bool _autoSyncWorkflow = true;
    private bool _aiPreviewEnabled = true;
    private bool _isHistogramVisible = true;
    private string _exportFormat = "jpeg";
    private int _exportQuality = 90;
    private bool _exportLossless;

    public GradeViewModel(
        StudioContext context,
        Func<PreviewFrame?> previewProvider,
        Action<string>? warning = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        _previewProvider = previewProvider ?? throw new ArgumentNullException(nameof(previewProvider));
        _modelPathResolver = context.ResolveModelPath;
        _preferCuda = context.Settings.PreferCuda;
        _warning = warning;
        _dispatcher = Dispatcher.CurrentDispatcher;

        History.Add(new GradeHistoryItem(_state, "初始状态") { IsCurrent = true });
        _selectedHistoryItem = History[0];

        DenoiseModelOptions = BuildModelOptions(
            context,
            static id => id.Contains("denoise", StringComparison.OrdinalIgnoreCase),
            "nafnet-denoise-sidd-w64");
        UpscaleModelOptions = BuildModelOptions(
            context,
            static id => id.Contains("esrgan", StringComparison.OrdinalIgnoreCase) ||
                         id.Contains("heart", StringComparison.OrdinalIgnoreCase),
            "heart-4x-otf-gan-fp32");

        RefreshLutOptions();

        _commitTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = HistoryCommitDelay
        };
        _commitTimer.Tick += (_, _) => CommitPendingHistory();

        _renderTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = PreviewThrottle
        };
        _renderTimer.Tick += (_, _) =>
        {
            _renderTimer.Stop();
            if (_renderPending && !_isRendering)
            {
                StartRender();
            }
        };

        // 停手后补一帧全质量预览（拖动期间只渲染 640px 小图，避免 CPU 饱和拖慢交互）。
        _idlePreviewTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = InteractiveIdleDelay
        };
        _idlePreviewTimer.Tick += (_, _) =>
        {
            _idlePreviewTimer.Stop();
            _forceFullPreview = true;
            ScheduleRender();
        };

        // 色轮 RGB 读数只是辅助信息，没必要每次 MouseMove 都触发布局；聚合到 80 ms 一次。
        _readoutTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = ReadoutThrottle
        };
        _readoutTimer.Tick += (_, _) => FlushReadouts();

        UndoCommand = new RelayCommand(Undo, () => CanUndo);
        RedoCommand = new RelayCommand(Redo, () => CanRedo);
        ResetActiveCurveCommand = new RelayCommand(
            () => SetCurve(SelectedCurveChannel, null),
            () => true);
        ResetLiftCommand = new RelayCommand(
            () => ResetWheel(0, "阴影", nameof(LiftX), nameof(LiftY), nameof(LiftMaster)));
        ResetGammaCommand = new RelayCommand(
            () => ResetWheel(1, "中间调", nameof(GammaX), nameof(GammaY), nameof(GammaMaster)));
        ResetGainCommand = new RelayCommand(
            () => ResetWheel(2, "高光", nameof(GainX), nameof(GainY), nameof(GainMaster)));
        ResetOffsetCommand = new RelayCommand(
            () => ResetWheel(3, "偏移", nameof(OffsetX), nameof(OffsetY), nameof(OffsetMaster)));
        ApplySceneLookCommand = new RelayCommand(ApplySelectedSceneLook);
    }

    /// <summary>预览帧就绪（BGRA、预览尺寸）。订阅方负责在 UI 线程创建 WriteableBitmap。</summary>
    public event Action<PreviewFrame, string>? PreviewReady;

    /// <summary>任意参数变更（用于 600 ms 自动工作流同步去抖）。</summary>
    public event Action? StateChanged;

    /// <summary>撤销/重做/历史跳转：要求立即同步工作流。</summary>
    public event Action? ImmediateSyncRequested;

    public ObservableCollection<GradeHistoryItem> History { get; } = [];

    public ObservableCollection<string> LutOptions { get; } = [];

    public IReadOnlyList<string> DenoiseModelOptions { get; }

    public IReadOnlyList<string> UpscaleModelOptions { get; }

    public RelayCommand UndoCommand { get; }

    public RelayCommand RedoCommand { get; }

    public RelayCommand ResetActiveCurveCommand { get; }

    public RelayCommand ResetLiftCommand { get; }

    public RelayCommand ResetGammaCommand { get; }

    public RelayCommand ResetGainCommand { get; }

    public RelayCommand ResetOffsetCommand { get; }

    public RelayCommand ApplySceneLookCommand { get; }

    /// <summary>大师场景预设名称列表（大疆 7 类场景 + 影视飓风一级调色流程）。</summary>
    public IReadOnlyList<string> SceneLookOptions { get; } =
        SceneLookPresets.All.Select(static preset => preset.DisplayName).ToArray();

    public string SelectedSceneLook
    {
        get => _selectedSceneLook;
        set => SetProperty(ref _selectedSceneLook, value);
    }

    public bool CanUndo => _historyIndex > 0;

    public bool CanRedo => _historyIndex < History.Count - 1;

    /// <summary>当前完整参数快照。</summary>
    public GradeState CurrentState => _state;

    /// <summary>是否已偏离中性默认值（图片切换时决定是否需要同步工作流名称）。</summary>
    public bool HasEdits => _state != DefaultState;

    /// <summary>实时视频预览用：解析当前 LUT；不可用/文件丢失时返回 null，不打断播放。</summary>
    public Lut3D? ResolveCurrentLut(CancellationToken cancellationToken = default)
    {
        GradeState state = _state;
        if (!state.HasLut)
        {
            return null;
        }

        try
        {
            return ResolveLut(state.Lut, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public string SelectedCurveChannel
    {
        get => _selectedCurveChannel;
        set
        {
            string normalized = NormalizeChannel(value);
            if (string.Equals(_selectedCurveChannel, normalized, StringComparison.Ordinal))
            {
                return;
            }

            CommitPendingHistory();
            _selectedCurveChannel = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActiveCurveText));
            OnPropertyChanged(nameof(CurveHistogram));
            OnPropertyChanged(nameof(CurveXAxisMax));
            OnPropertyChanged(nameof(CurveYAxisMax));
            OnPropertyChanged(nameof(CurveXAxisSuffix));
            OnPropertyChanged(nameof(CurveYAxisSuffix));
            OnPropertyChanged(nameof(CurveReferenceHorizontal));
            OnPropertyChanged(nameof(CurveDisplayBrush));
            OnPropertyChanged(nameof(CurveDisplayHistogramBrush));
            OnPropertyChanged(nameof(CurveDisplayPointBrush));
            OnPropertyChanged(nameof(CurveShowGradientStrip));
            OnPropertyChanged(nameof(CurveDisplayStripBrush));
        }
    }

    /// <summary>当前通道的曲线文本；两个方向都写回对应通道。</summary>
    public string ActiveCurveText
    {
        get => SelectedCurveChannel switch
        {
            "Red" => _state.RedCurve,
            "Green" => _state.GreenCurve,
            "Blue" => _state.BlueCurve,
            "HueVsHue" => _state.Hsl.HueVsHue,
            "HueVsSat" => _state.Hsl.HueVsSat,
            "HueVsLum" => _state.Hsl.HueVsLum,
            "LumVsSat" => _state.Hsl.LumVsSat,
            "SatVsLum" => _state.Hsl.SatVsLum,
            _ => _state.LumaCurve
        };
        set => SetCurve(SelectedCurveChannel, value);
    }

    /// <summary>当前通道曲线编辑器的背景直方图：统计对象是原图（调色前），不是调色结果。</summary>
    public int[]? CurveHistogram
    {
        get
        {
            return SelectedCurveChannel switch
            {
                "HueVsHue" or "HueVsSat" or "HueVsLum" => _sourceHueHistogram,
                "SatVsLum" => _sourceSatHistogram,
                "LumVsSat" => _sourceHistogram?.Luma,
                _ when _sourceHistogram is null => null,
                "Red" => _sourceHistogram.Red,
                "Green" => _sourceHistogram.Green,
                "Blue" => _sourceHistogram.Blue,
                _ => _sourceHistogram.Luma
            };
        }
    }

    /// <summary>曲线横轴最大值：RGB 为 255，色相为 360°，饱和度/亮度为 100%。</summary>
    public double CurveXAxisMax => SelectedCurveChannel switch
    {
        "HueVsHue" or "HueVsSat" or "HueVsLum" => 360,
        "LumVsSat" or "SatVsLum" => 100,
        _ => 255
    };

    /// <summary>曲线纵轴最大值：Hue vs Hue 是 360°，其余是 0–100%。</summary>
    public double CurveYAxisMax => SelectedCurveChannel == "HueVsHue" ? 360 : SelectedCurveChannel is
        "HueVsSat" or "HueVsLum" or "LumVsSat" or "SatVsLum"
        ? 100
        : 255;

    public string CurveXAxisSuffix => SelectedCurveChannel is
        "HueVsHue" or "HueVsSat" or "HueVsLum"
        ? "°"
        : SelectedCurveChannel is "LumVsSat" or "SatVsLum"
            ? "%"
            : string.Empty;

    public string CurveYAxisSuffix => SelectedCurveChannel switch
    {
        "HueVsHue" => "°",
        "HueVsSat" or "HueVsLum" or "LumVsSat" or "SatVsLum" => "%",
        _ => string.Empty
    };

    /// <summary>因数曲线（Hue vs Sat/Lum、Lum vs Sat、Sat vs Lum）的中性线是水平的。</summary>
    public bool CurveReferenceHorizontal => SelectedCurveChannel is
        "HueVsSat" or "HueVsLum" or "LumVsSat" or "SatVsLum";

    /// <summary>曲线线条颜色：RGB 通道用对应通道色，HSL 曲线用各自强调色。</summary>
    public Brush CurveDisplayBrush => SelectedCurveChannel switch
    {
        "Red" => RedCurveBrush,
        "Green" => GreenCurveBrush,
        "Blue" => BlueCurveBrush,
        "HueVsHue" => HslHueBrush,
        "HueVsSat" => HslSatBrush,
        "HueVsLum" => HslLumBrush,
        "LumVsSat" => LumSatBrush,
        "SatVsLum" => SatLumBrush,
        _ => LumaCurveBrush
    };

    /// <summary>曲线背景直方图：通道色 / 色相光谱 / 亮度或饱和度渐变。</summary>
    public Brush CurveDisplayHistogramBrush => SelectedCurveChannel switch
    {
        "Red" => RedCurveBrush,
        "Green" => GreenCurveBrush,
        "Blue" => BlueCurveBrush,
        "HueVsHue" or "HueVsSat" or "HueVsLum" => HueHistogramBrush,
        "LumVsSat" => LumaHistogramBrush,
        "SatVsLum" => SatHistogramBrush,
        _ => GrayHistogramBrush
    };

    /// <summary>控制点与曲线同色，切换映射时整组控件有明确的颜色身份。</summary>
    public Brush CurveDisplayPointBrush => CurveDisplayBrush;

    /// <summary>HSL 曲线在横轴底部叠加色带：色相光谱 / 亮度渐变 / 饱和度渐变。</summary>
    public bool CurveShowGradientStrip => SelectedCurveChannel is
        "HueVsHue" or "HueVsSat" or "HueVsLum" or "LumVsSat" or "SatVsLum";

    public Brush CurveDisplayStripBrush => CurveDisplayHistogramBrush;

    public string LumaCurve
    {
        get => _state.LumaCurve;
        set => SetCurve("Luma", value);
    }

    public string RedCurve
    {
        get => _state.RedCurve;
        set => SetCurve("Red", value);
    }

    public string GreenCurve
    {
        get => _state.GreenCurve;
        set => SetCurve("Green", value);
    }

    public string BlueCurve
    {
        get => _state.BlueCurve;
        set => SetCurve("Blue", value);
    }

    public bool AutoSyncWorkflow
    {
        get => _autoSyncWorkflow;
        set => SetProperty(ref _autoSyncWorkflow, value);
    }

    /// <summary>调色预览是否运行 AI 降噪/超分；关闭后只显示颜色管线。</summary>
    public bool AiPreviewEnabled
    {
        get => _aiPreviewEnabled;
        set
        {
            if (SetProperty(ref _aiPreviewEnabled, value))
            {
                ScheduleRender();
            }
        }
    }

    public bool IsHistogramVisible
    {
        get => _isHistogramVisible;
        set => SetProperty(ref _isHistogramVisible, value);
    }

    /// <summary>调色导出的图像格式（jpeg / webp / png）；无损时强制 PNG。</summary>
    public string ExportFormat
    {
        get => _exportFormat;
        set
        {
            string normalized = value is "jpeg" or "webp" or "png" ? value : "jpeg";
            if (SetProperty(ref _exportFormat, normalized))
            {
                ImmediateSyncRequested?.Invoke();
            }
        }
    }

    /// <summary>导出质量 1..100；PNG 忽略该值。</summary>
    public int ExportQuality
    {
        get => _exportQuality;
        set
        {
            if (SetProperty(ref _exportQuality, Math.Clamp(value, 1, 100)))
            {
                ImmediateSyncRequested?.Invoke();
            }
        }
    }

    /// <summary>无损压缩：强制 PNG，体积通常更大但像素无损。</summary>
    public bool ExportLossless
    {
        get => _exportLossless;
        set
        {
            if (SetProperty(ref _exportLossless, value))
            {
                ImmediateSyncRequested?.Invoke();
            }
        }
    }

    public IReadOnlyList<string> ExportFormats { get; } = ["jpeg", "webp", "png"];

    public bool IsRendering
    {
        get => _isRendering;
        private set => SetProperty(ref _isRendering, value);
    }

    public HistogramData? ScopeHistogram
    {
        get => _scopeHistogram;
        private set => SetProperty(ref _scopeHistogram, value);
    }

    /// <summary>调色页状态栏提示（由主界面/自动同步写入）。</summary>
    public string WorkflowStatusText
    {
        get => _workflowStatusText;
        set => SetProperty(ref _workflowStatusText, value ?? string.Empty);
    }

    public GradeHistoryItem? SelectedHistoryItem
    {
        get => _selectedHistoryItem;
        set
        {
            if (!SetProperty(ref _selectedHistoryItem, value))
            {
                return;
            }

            if (_suppressHistorySelection || value is null)
            {
                return;
            }

            CommitPendingHistory();
            int index = History.IndexOf(value);
            if (index < 0 || index == _historyIndex)
            {
                return;
            }

            RestoreHistory(index);
        }
    }

    // ============================ 主调色 ============================

    public double Exposure
    {
        get => _state.Primaries.Exposure;
        set => Mutate(
            _state with { Primaries = _state.Primaries with { Exposure = (float)ClampFinite(value, -5, 5) } },
            $"曝光 {Signed(value)}",
            nameof(Exposure));
    }

    public double Contrast
    {
        get => _state.Primaries.Contrast;
        set => Mutate(
            _state with { Primaries = _state.Primaries with { Contrast = (float)ClampFinite(value, -1, 1) } },
            $"对比度 {Signed(value)}",
            nameof(Contrast));
    }

    public double Pivot
    {
        get => _state.Primaries.Pivot;
        set => Mutate(
            _state with { Primaries = _state.Primaries with { Pivot = (float)ClampFinite(value, 0.05, 0.95) } },
            $"对比轴心 {value:0.00}",
            nameof(Pivot));
    }

    public double Temperature
    {
        get => _state.Primaries.Temperature;
        set => Mutate(
            _state with { Primaries = _state.Primaries with { Temperature = (float)ClampFinite(value, -1, 1) } },
            $"色温 {Signed(value)}",
            nameof(Temperature));
    }

    public double Tint
    {
        get => _state.Primaries.Tint;
        set => Mutate(
            _state with { Primaries = _state.Primaries with { Tint = (float)ClampFinite(value, -1, 1) } },
            $"色调 {Signed(value)}",
            nameof(Tint));
    }

    public double Saturation
    {
        get => _state.Primaries.Saturation;
        set => Mutate(
            _state with { Primaries = _state.Primaries with { Saturation = (float)ClampFinite(value, -1, 1) } },
            $"饱和度 {Signed(value)}",
            nameof(Saturation));
    }

    public double HueDegrees
    {
        get => _state.Primaries.HueDegrees;
        set => Mutate(
            _state with { Primaries = _state.Primaries with { HueDegrees = (float)ClampFinite(value, -180, 180) } },
            $"色相 {Signed(value)}°",
            nameof(HueDegrees));
    }

    // ============================ 四向色轮 ============================

    public double LiftX
    {
        get => _state.Wheels.Lift.Red;
        set => SetWheel(0, value, null, null, nameof(LiftX), "阴影色轮");
    }

    public double LiftY
    {
        get => _state.Wheels.Lift.Blue;
        set => SetWheel(0, null, value, null, nameof(LiftY), "阴影色轮");
    }

    public double LiftMaster
    {
        get => _state.Wheels.Lift.Master;
        set => SetWheel(0, null, null, value, nameof(LiftMaster), "阴影主增益");
    }

    public double GammaX
    {
        get => _state.Wheels.Gamma.Red;
        set => SetWheel(1, value, null, null, nameof(GammaX), "中间调色轮");
    }

    public double GammaY
    {
        get => _state.Wheels.Gamma.Blue;
        set => SetWheel(1, null, value, null, nameof(GammaY), "中间调色轮");
    }

    public double GammaMaster
    {
        get => _state.Wheels.Gamma.Master;
        set => SetWheel(1, null, null, value, nameof(GammaMaster), "中间调主增益");
    }

    public double GainX
    {
        get => _state.Wheels.Gain.Red;
        set => SetWheel(2, value, null, null, nameof(GainX), "高光色轮");
    }

    public double GainY
    {
        get => _state.Wheels.Gain.Blue;
        set => SetWheel(2, null, value, null, nameof(GainY), "高光色轮");
    }

    public double GainMaster
    {
        get => _state.Wheels.Gain.Master;
        set => SetWheel(2, null, null, value, nameof(GainMaster), "高光主增益");
    }

    public double OffsetX
    {
        get => _state.Wheels.Offset.Red;
        set => SetWheel(3, value, null, null, nameof(OffsetX), "偏移色轮");
    }

    public double OffsetY
    {
        get => _state.Wheels.Offset.Blue;
        set => SetWheel(3, null, value, null, nameof(OffsetY), "偏移色轮");
    }

    public double OffsetMaster
    {
        get => _state.Wheels.Offset.Master;
        set => SetWheel(3, null, null, value, nameof(OffsetMaster), "偏移主增益");
    }

    /// <summary>色轮下方的 RGB 读数：直接反映实际写入工作流的通道偏移，便于精确调色。</summary>
    public string LiftWheelReadout => FormatWheel(_state.Wheels.Lift);
    public string GammaWheelReadout => FormatWheel(_state.Wheels.Gamma);
    public string GainWheelReadout => FormatWheel(_state.Wheels.Gain);
    public string OffsetWheelReadout => FormatWheel(_state.Wheels.Offset);

    // ============================ 细节 / 全局 ============================

    public double Highlights
    {
        get => _state.Adjustments.Highlights;
        set => Mutate(
            _state with { Adjustments = _state.Adjustments with { Highlights = (float)ClampFinite(value, -1, 1) } },
            $"高光 {Signed(value)}",
            nameof(Highlights));
    }

    public double Shadows
    {
        get => _state.Adjustments.Shadows;
        set => Mutate(
            _state with { Adjustments = _state.Adjustments with { Shadows = (float)ClampFinite(value, -1, 1) } },
            $"阴影 {Signed(value)}",
            nameof(Shadows));
    }

    public double Vibrance
    {
        get => _state.Adjustments.Vibrance;
        set => Mutate(
            _state with { Adjustments = _state.Adjustments with { Vibrance = (float)ClampFinite(value, -1, 1) } },
            $"自然饱和 {Signed(value)}",
            nameof(Vibrance));
    }

    public double Clarity
    {
        get => _state.Adjustments.Clarity;
        set => Mutate(
            _state with { Adjustments = _state.Adjustments with { Clarity = (float)ClampFinite(value, -1, 1) } },
            $"清晰度 {Signed(value)}",
            nameof(Clarity));
    }

    public double Vignette
    {
        get => _state.Adjustments.Vignette;
        set => Mutate(
            _state with { Adjustments = _state.Adjustments with { Vignette = (float)ClampFinite(value, -1, 1) } },
            $"暗角 {Signed(value)}",
            nameof(Vignette));
    }

    public double Grain
    {
        get => _state.Adjustments.Grain;
        set => Mutate(
            _state with { Adjustments = _state.Adjustments with { Grain = (float)ClampFinite(value, 0, 1) } },
            $"颗粒 {value:0.00}",
            nameof(Grain));
    }

    public double Sharpen
    {
        get => _state.Sharpen;
        set => Mutate(
            _state with { Sharpen = ClampFinite(value, 0, 5) },
            $"锐化 {value:0.00}",
            nameof(Sharpen));
    }

    public double GlobalStrength
    {
        get => _state.GlobalStrength;
        set => Mutate(
            _state with { GlobalStrength = ClampFinite(value, 0, 1) },
            $"全局强度 {value:0.00}",
            nameof(GlobalStrength));
    }

    // ============================ LUT ============================

    public string SelectedLut
    {
        get => string.IsNullOrWhiteSpace(_state.Lut) ? NoLutLabel : LutPresets.DisplayName(_state.Lut);
        set
        {
            string lut = string.IsNullOrWhiteSpace(value) || string.Equals(value, NoLutLabel, StringComparison.Ordinal)
                ? string.Empty
                : value.Trim();
            double strength = _state.LutStrength;
            if (lut.Length > 0 && strength <= 0)
            {
                strength = 1;
            }

            GradeState next = _state with { Lut = lut, LutStrength = Math.Clamp(strength, 0, 1) };
            if (next == _state)
            {
                return;
            }

            Mutate(
                next,
                lut.Length == 0 ? "关闭 LUT" : $"LUT：{lut}",
                nameof(SelectedLut),
                nameof(LutStrength));
        }
    }

    public double LutStrength
    {
        get => _state.LutStrength;
        set => Mutate(
            _state with { LutStrength = ClampFinite(value, 0, 1) },
            $"LUT 强度 {value:0.00}",
            nameof(LutStrength));
    }

    /// <summary>导入 .cube：先校验，再复制到 %LOCALAPPDATA%/LumaCraft/luts，并选中该文件。</summary>
    public string ImportLut(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new InvalidOperationException("LUT 文件路径为空。");
        }

        if (!File.Exists(sourcePath))
        {
            throw new InvalidOperationException($"LUT 文件不存在：{sourcePath}");
        }

        if (!Lut3D.IsSupportedExtension(sourcePath))
        {
            throw new InvalidOperationException("仅支持 .cube / .look 3D LUT 文件。");
        }

        // 校验失败会抛出 LutFormatException（消息面向用户），不会复制坏文件。
        _ = Lut3D.LoadFile(sourcePath);

        string fileName = Path.GetFileName(sourcePath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new InvalidOperationException("无法确定 LUT 文件名。");
        }

        string destination;
        try
        {
            Directory.CreateDirectory(AppPaths.LutDirectory);
            destination = Path.Combine(AppPaths.LutDirectory, fileName);
            if (!string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(sourcePath, destination, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException($"复制 LUT 到本地目录失败：{ex.Message}", ex);
        }

        lock (_lutLock)
        {
            _lutCache.Remove(fileName);
        }

        if (!LutOptions.Contains(fileName, StringComparer.OrdinalIgnoreCase))
        {
            LutOptions.Add(fileName);
        }

        SelectedLut = fileName;
        return destination;
    }

    // ============================ AI 增强 / 超分 ============================

    public bool DenoiseEnabled
    {
        get => _state.DenoiseEnabled;
        set => Mutate(
            _state with { DenoiseEnabled = value },
            value ? "降噪 开启" : "降噪 关闭",
            nameof(DenoiseEnabled));
    }

    public string SelectedDenoiseModel
    {
        get => _state.DenoiseModel;
        set
        {
            string model = string.IsNullOrWhiteSpace(value) ? _state.DenoiseModel : value.Trim();
            if (string.Equals(model, _state.DenoiseModel, StringComparison.Ordinal))
            {
                return;
            }

            Mutate(_state with { DenoiseModel = model }, "降噪模型", nameof(SelectedDenoiseModel));
        }
    }

    public double DenoiseStrength
    {
        get => _state.DenoiseStrength;
        set => Mutate(
            _state with { DenoiseStrength = ClampFinite(value, 0, 1) },
            $"降噪强度 {value:0.00}",
            nameof(DenoiseStrength));
    }

    public bool UpscaleEnabled
    {
        get => _state.UpscaleEnabled;
        set => Mutate(
            _state with { UpscaleEnabled = value },
            value ? "超分 开启" : "超分 关闭",
            nameof(UpscaleEnabled));
    }

    public string SelectedUpscaleModel
    {
        get => _state.UpscaleModel;
        set
        {
            string model = string.IsNullOrWhiteSpace(value) ? _state.UpscaleModel : value.Trim();
            if (string.Equals(model, _state.UpscaleModel, StringComparison.Ordinal))
            {
                return;
            }

            Mutate(_state with { UpscaleModel = model }, "超分模型", nameof(SelectedUpscaleModel));
        }
    }

    public double UpscaleScale
    {
        get => _state.UpscaleScale;
        set => Mutate(
            _state with { UpscaleScale = (int)Math.Round(ClampFinite(value, 1, 8), MidpointRounding.AwayFromZero) },
            $"超分倍率 {value:0}×",
            nameof(UpscaleScale));
    }

    public double UpscaleStrength
    {
        get => _state.UpscaleStrength;
        set => Mutate(
            _state with { UpscaleStrength = ClampFinite(value, 0, 1) },
            $"超分强度 {value:0.00}",
            nameof(UpscaleStrength));
    }

    // ============================ 历史 / 状态 ============================

    /// <summary>恢复默认参数（作为一步可撤销历史）。</summary>
    public void Reset()
    {
        CommitPendingHistory();
        var next = new GradeState();
        if (next == _state)
        {
            WorkflowStatusText = "调色参数已为默认值";
            return;
        }

        _state = next;
        OnPropertyChanged(string.Empty);
        ScheduleRender();
        BeginHistoryCommit("重置调色");
        StateChanged?.Invoke();
    }

    public void Undo()
    {
        CommitPendingHistory();
        if (_historyIndex <= 0)
        {
            return;
        }

        RestoreHistory(_historyIndex - 1);
    }

    public void Redo()
    {
        CommitPendingHistory();
        if (_historyIndex >= History.Count - 1)
        {
            return;
        }

        RestoreHistory(_historyIndex + 1);
    }

    /// <summary>图片切换：取消旧渲染，用同一组参数渲染新图（名称变化由主界面同步）。</summary>
    public void NotifyImageChanged(string? fileName)
    {
        CommitPendingHistory();
        _imageName = fileName ?? string.Empty;
        if (string.IsNullOrWhiteSpace(_imageName))
        {
            _sourceHistogram = null;
            _sourceHueHistogram = null;
            _sourceSatHistogram = null;
            OnPropertyChanged(nameof(CurveHistogram));
            CancelPreview();
            return;
        }

        // 切图先让旧帧失效，再用新图帧重新渲染。
        CancelPreview();
        RefreshSourceHistogram();
        _forceFullPreview = true;
        ScheduleRender();
    }

    /// <summary>统计原图（调色前）的 Luma/R/G/B 分布，作为曲线编辑器横轴背景。</summary>
    private void RefreshSourceHistogram()
    {
        PreviewFrame frame = _previewProvider() ?? default;
        if (frame.Bgra is null || frame.Width <= 0 || frame.Height <= 0)
        {
            _sourceHistogram = null;
            _sourceHueHistogram = null;
            _sourceSatHistogram = null;
            OnPropertyChanged(nameof(CurveHistogram));
            return;
        }

        _sourceHistogram = ComputeSourceHistogram(frame, out _sourceHueHistogram, out _sourceSatHistogram);
        OnPropertyChanged(nameof(CurveHistogram));
    }

    private static HistogramData ComputeSourceHistogram(
        PreviewFrame frame,
        out int[] hueHistogram,
        out int[] satHistogram)
    {
        int width = frame.Width;
        int height = frame.Height;
        byte[] bgra = frame.Bgra;
        int step = Scopes.DownsampleStep(width, height);
        var luma = new int[HistogramData.Size];
        var red = new int[HistogramData.Size];
        var green = new int[HistogramData.Size];
        var blue = new int[HistogramData.Size];
        hueHistogram = new int[HistogramData.Size];
        satHistogram = new int[HistogramData.Size];
        int count = 0;

        for (int y = 0; y < height; y += step)
        {
            int row = y * width * 4;
            for (int x = 0; x < width; x += step)
            {
                int index = row + x * 4;
                int b = bgra[index];
                int g = bgra[index + 1];
                int r = bgra[index + 2];
                int lumaBin = (int)MathF.Round(
                    ColorMath.Luma(r / 255f, g / 255f, b / 255f) * 255f,
                    MidpointRounding.AwayFromZero);
                luma[Math.Clamp(lumaBin, 0, 255)]++;
                red[r]++;
                green[g]++;
                blue[b]++;
                count++;

                // 颜色曲线背景：色相分布忽略近灰像素，饱和度按 HSV 定义统计。
                float max = Math.Max(r, Math.Max(g, b)) / 255f;
                float min = Math.Min(r, Math.Min(g, b)) / 255f;
                float delta = max - min;
                float saturation = max <= 1e-6f ? 0f : delta / max;
                int satBin = Math.Clamp(
                    (int)MathF.Round(saturation * 255f, MidpointRounding.AwayFromZero), 0, 255);
                satHistogram[satBin]++;

                if (saturation > 0.04f && delta > 1e-6f)
                {
                    float hue;
                    if (max == r / 255f)
                    {
                        hue = (g - b) / 255f / delta;
                        if (hue < 0f)
                        {
                            hue += 6f;
                        }
                    }
                    else if (max == g / 255f)
                    {
                        hue = (b - r) / 255f / delta + 2f;
                    }
                    else
                    {
                        hue = (r - g) / 255f / delta + 4f;
                    }

                    int hueBin = Math.Clamp(
                        (int)MathF.Round(hue / 6f * 255f, MidpointRounding.AwayFromZero), 0, 255);
                    hueHistogram[hueBin]++;
                }
            }
        }

        return new HistogramData
        {
            Luma = luma,
            Red = red,
            Green = green,
            Blue = blue,
            SampleCount = count
        };
    }

    /// <summary>
    /// 从已加载的工作流反向同步调色参数：读取 colorWheels / curves / colorAdjust / lut /
    /// denoise / sharpen / upscale 节点，尽量还原到调色页。不会触发 StateChanged，
    /// 避免“加载 → 自动同步 → 重建工作流”的循环。
    /// </summary>
    public void LoadFromWorkflow(WorkflowGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        GradeState next = BuildStateFromWorkflow(graph);
        if (next == _state)
        {
            return;
        }

        CommitPendingHistory();
        _state = next;
        OnPropertyChanged(string.Empty);
        _forceFullPreview = true;
        ScheduleRender();
        BeginHistoryCommit("载入工作流调色");
    }

    private static GradeState BuildStateFromWorkflow(WorkflowGraph graph)
    {
        var state = new GradeState();
        WorkflowNodeDefinition? wheels = FirstEnabled(graph, "colorWheels");
        if (wheels is not null)
        {
            state = state with
            {
                Wheels = new ColorWheels
                {
                    Lift = Wheel(wheels, "lift"),
                    Gamma = Wheel(wheels, "gamma"),
                    Gain = Wheel(wheels, "gain"),
                    Offset = Wheel(wheels, "offset")
                },
                Primaries = new Primaries
                {
                    Temperature = (float)GetDouble(wheels, "temperature", 0),
                    Tint = (float)GetDouble(wheels, "tint", 0),
                    Exposure = (float)GetDouble(wheels, "exposure", 0),
                    Contrast = (float)GetDouble(wheels, "contrast", 0),
                    Pivot = (float)GetDouble(wheels, "pivot", 0.5),
                    Saturation = (float)GetDouble(wheels, "saturation", 0),
                    HueDegrees = (float)GetDouble(wheels, "hue", 0)
                }
            };
        }

        WorkflowNodeDefinition? curves = FirstEnabled(graph, "curves");
        if (curves is not null)
        {
            state = state with
            {
                LumaCurve = GetString(curves, "luma", CurveText.IdentityText),
                RedCurve = GetString(curves, "red", CurveText.IdentityText),
                GreenCurve = GetString(curves, "green", CurveText.IdentityText),
                BlueCurve = GetString(curves, "blue", CurveText.IdentityText)
            };
        }

        WorkflowNodeDefinition? hslCurves = FirstEnabled(graph, "hslCurves");
        if (hslCurves is not null)
        {
            state = state with
            {
                Hsl = new HslCurves
                {
                    HueVsHue = GetString(hslCurves, "hueVsHue", HslCurves.HueNeutralText),
                    HueVsSat = GetString(hslCurves, "hueVsSat", HslCurves.FactorNeutralText),
                    HueVsLum = GetString(hslCurves, "hueVsLum", HslCurves.FactorNeutralText),
                    LumVsSat = GetString(hslCurves, "lumVsSat", HslCurves.FactorNeutralText),
                    SatVsLum = GetString(hslCurves, "satVsLum", HslCurves.FactorNeutralText)
                }
            };
        }

        WorkflowNodeDefinition? adjust = FirstEnabled(graph, "colorAdjust");
        if (adjust is not null)
        {
            state = state with
            {
                Adjustments = new ColorAdjustments
                {
                    Highlights = (float)GetDouble(adjust, "highlights", 0),
                    Shadows = (float)GetDouble(adjust, "shadows", 0),
                    Vibrance = (float)GetDouble(adjust, "vibrance", 0),
                    Clarity = (float)GetDouble(adjust, "clarity", 0),
                    Vignette = (float)GetDouble(adjust, "vignette", 0),
                    Grain = (float)GetDouble(adjust, "grain", 0)
                }
            };
        }

        WorkflowNodeDefinition? lut = FirstEnabled(graph, "lut");
        if (lut is not null)
        {
            string name = GetString(lut, "lut", string.Empty);
            double strength = GetDouble(lut, "strength", 1);
            state = state with { Lut = name, LutStrength = Math.Clamp(strength, 0, 1) };
        }

        WorkflowNodeDefinition? sharpen = FirstEnabled(graph, "sharpen");
        if (sharpen is not null)
        {
            state = state with { Sharpen = Math.Clamp(GetDouble(sharpen, "amount", 0), 0, 5) };
        }

        WorkflowNodeDefinition? denoise = FirstEnabled(graph, "denoise");
        if (denoise is not null)
        {
            double strength = GetDouble(denoise, "strength", 1);
            state = state with
            {
                DenoiseEnabled = strength > 0,
                DenoiseModel = GetString(denoise, "model", "nafnet-denoise-sidd-w64"),
                DenoiseStrength = Math.Clamp(strength, 0, 1)
            };
        }

        WorkflowNodeDefinition? upscale = FirstEnabled(graph, "upscale");
        if (upscale is not null)
        {
            double strength = GetDouble(upscale, "strength", 1);
            state = state with
            {
                UpscaleEnabled = strength > 0,
                UpscaleModel = GetString(upscale, "model", "heart-4x-otf-gan-fp32"),
                UpscaleScale = (int)Math.Clamp(GetDouble(upscale, "scale", 4), 1, 8),
                UpscaleStrength = Math.Clamp(strength, 0, 1)
            };
        }

        return state;
    }

    private static WorkflowNodeDefinition? FirstEnabled(WorkflowGraph graph, string type)
    {
        return graph.Nodes.FirstOrDefault(node =>
            node.Enabled && string.Equals(node.Type, type, StringComparison.OrdinalIgnoreCase));
    }

    private static ColorWheelValue Wheel(WorkflowNodeDefinition node, string prefix)
    {
        return new ColorWheelValue(
            (float)GetDouble(node, prefix + "R", 0),
            (float)GetDouble(node, prefix + "G", 0),
            (float)GetDouble(node, prefix + "B", 0),
            (float)GetDouble(node, prefix + "Master", 0));
    }

    private static double GetDouble(WorkflowNodeDefinition node, string name, double fallback)
    {
        if (node.Parameters.TryGetValue(name, out JsonElement element) &&
            element.ValueKind == JsonValueKind.Number &&
            element.TryGetDouble(out double value) &&
            double.IsFinite(value))
        {
            return value;
        }

        return fallback;
    }

    private static string GetString(WorkflowNodeDefinition node, string name, string fallback)
    {
        return node.Parameters.TryGetValue(name, out JsonElement element) &&
               element.ValueKind == JsonValueKind.String
            ? element.GetString() ?? fallback
            : fallback;
    }

    /// <summary>构建自动工作流计划（不修改画布）。</summary>
    public GradeWorkflowPlan BuildWorkflowPlan(string? imageName = null)
    {
        return GradeWorkflowBuilder.Build(
            _state,
            imageName ?? _imageName,
            new GradeWorkflowExport(_exportFormat, _exportQuality, _exportLossless));
    }

    private void ApplySelectedSceneLook()
    {
        SceneLookPreset? preset = SceneLookPresets.Find(SelectedSceneLook);
        if (preset is null)
        {
            return;
        }

        GradeState next = preset.Apply(_state);
        if (next == _state)
        {
            return;
        }

        Mutate(
            next,
            $"场景：{preset.DisplayName}",
            string.Empty,
            nameof(SelectedLut),
            nameof(LutStrength));
        QueueReadoutUpdate(0);
        QueueReadoutUpdate(1);
        QueueReadoutUpdate(2);
        QueueReadoutUpdate(3);
    }

    /// <summary>取消当前预览渲染（例如应用全分辨率工作流前）。</summary>
    public void CancelPreview()
    {
        _renderTimer.Stop();
        _idlePreviewTimer.Stop();
        _renderPending = false;
        // 让仍在后台运行的旧帧失效，避免切图后被旧结果覆盖。
        _renderVersion++;
        try
        {
            _renderCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放
        }

        IsRendering = false;
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _commitTimer.Stop();
        _idlePreviewTimer.Stop();
        _readoutTimer.Stop();
        CancelPreview();
        try
        {
            _renderCts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // 已释放
        }

        _renderCts = null;
        History.Clear();
    }

    // ============================ 内部实现 ============================

    private void Mutate(GradeState next, string label, string propertyName, params string[] additionalProperties)
    {
        if (next == _state)
        {
            return;
        }

        _state = next;
        OnPropertyChanged(propertyName);
        foreach (string property in additionalProperties)
        {
            OnPropertyChanged(property);
        }

        MarkInteractiveInput();
        ScheduleRender();
        BeginHistoryCommit(label);
        StateChanged?.Invoke();
    }

    /// <summary>记录一次参数输入：拖动期间用小图预览，停手 400 ms 后自动补全质量帧。</summary>
    private void MarkInteractiveInput()
    {
        _forceFullPreview = false;
        _idlePreviewTimer.Stop();
        _idlePreviewTimer.Start();
    }

    /// <summary>重置单个色轮：X/Y 回到中心，并清零同一行的 Master。</summary>
    private void ResetWheel(int wheelIndex, string label, params string[] propertyNames)
    {
        ColorWheelValue current = GetWheel(_state.Wheels, wheelIndex);
        if (current.Red == 0 && current.Green == 0 && current.Blue == 0 && current.Master == 0)
        {
            return;
        }

        ColorWheels wheels = WithWheel(_state.Wheels, wheelIndex, new ColorWheelValue(0, 0, 0, 0));
        Mutate(
            _state with { Wheels = wheels },
            $"{label}色轮重置",
            propertyNames[0],
            propertyNames[1..]);
        QueueReadoutUpdate(wheelIndex);
    }

    private void SetWheel(
        int wheelIndex,
        double? x,
        double? y,
        double? master,
        string propertyName,
        string label)
    {
        ColorWheelValue current = GetWheel(_state.Wheels, wheelIndex);
        ColorWheelValue updated = BuildWheel(current, x, y, master);
        if (updated.Equals(current))
        {
            return;
        }

        ColorWheels wheels = WithWheel(_state.Wheels, wheelIndex, updated);
        Mutate(_state with { Wheels = wheels }, label, propertyName);
        QueueReadoutUpdate(wheelIndex);
    }

    private void QueueReadoutUpdate(int wheelIndex)
    {
        _dirtyReadoutMask |= 1 << wheelIndex;
        if (!_readoutTimer.IsEnabled)
        {
            _readoutTimer.Start();
        }
    }

    private void FlushReadouts()
    {
        _readoutTimer.Stop();
        int mask = _dirtyReadoutMask;
        _dirtyReadoutMask = 0;
        for (int index = 0; index < 4; index++)
        {
            if ((mask & (1 << index)) != 0)
            {
                OnPropertyChanged(WheelReadoutProperty(index));
            }
        }
    }

    private static string WheelReadoutProperty(int wheelIndex) => wheelIndex switch
    {
        0 => nameof(LiftWheelReadout),
        1 => nameof(GammaWheelReadout),
        2 => nameof(GainWheelReadout),
        _ => nameof(OffsetWheelReadout)
    };

    private static string FormatWheel(ColorWheelValue wheel)
    {
        return $"红{Signed2(wheel.Red)} 绿{Signed2(wheel.Green)} 蓝{Signed2(wheel.Blue)}";
    }

    private static string Signed2(float value)
    {
        return value.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture);
    }

    private static Brush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Brush CreateHueGradient()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0.5),
            EndPoint = new System.Windows.Point(1, 0.5)
        };
        (double Offset, Color Color)[] stops =
        [
            (0.0, Color.FromRgb(0xFF, 0x00, 0x00)),
            (1.0 / 6, Color.FromRgb(0xFF, 0xFF, 0x00)),
            (2.0 / 6, Color.FromRgb(0x00, 0xFF, 0x00)),
            (3.0 / 6, Color.FromRgb(0x00, 0xFF, 0xFF)),
            (4.0 / 6, Color.FromRgb(0x00, 0x00, 0xFF)),
            (5.0 / 6, Color.FromRgb(0xFF, 0x00, 0xFF)),
            (1.0, Color.FromRgb(0xFF, 0x00, 0x00))
        ];
        foreach ((double offset, Color color) in stops)
        {
            brush.GradientStops.Add(new GradientStop(color, offset));
        }

        brush.Freeze();
        return brush;
    }

    private static Brush CreateGrayGradient()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0.5),
            EndPoint = new System.Windows.Point(1, 0.5)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x0F, 0x17, 0x2A), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xCB, 0xD5, 0xE1), 1));
        brush.Freeze();
        return brush;
    }

    private static Brush CreateSaturationGradient()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0.5),
            EndPoint = new System.Windows.Point(1, 0.5)
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xCB, 0xD5, 0xE1), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0xDB, 0x27, 0x77), 1));
        brush.Freeze();
        return brush;
    }

    private static ColorWheelValue GetWheel(ColorWheels wheels, int index)
    {
        return index switch
        {
            0 => wheels.Lift,
            1 => wheels.Gamma,
            2 => wheels.Gain,
            _ => wheels.Offset
        };
    }

    private static ColorWheels WithWheel(ColorWheels wheels, int index, ColorWheelValue value)
    {
        return index switch
        {
            0 => wheels with { Lift = value },
            1 => wheels with { Gamma = value },
            2 => wheels with { Gain = value },
            _ => wheels with { Offset = value }
        };
    }

    private static ColorWheelValue BuildWheel(
        ColorWheelValue current,
        double? x,
        double? y,
        double? master)
    {
        float masterValue = (float)ClampFinite(master ?? current.Master, -1, 1);
        if (x is null && y is null)
        {
            return new ColorWheelValue(current.Red, current.Green, current.Blue, masterValue);
        }

        // X → Red，Y → Blue；Green = -(Red+Blue)/2 保持亮度中性。
        // 未拖动的轴沿用原值，避免只动一个轴时另一轴被意外重置。
        float red = (float)ClampFinite(x ?? current.Red, -1, 1);
        float blue = (float)ClampFinite(y ?? current.Blue, -1, 1);
        float green = (float)ClampFinite(-(red + blue) / 2.0, -1, 1);
        return new ColorWheelValue(red, green, blue, masterValue);
    }

    private void SetCurve(string channel, string? value)
    {
        string mode = NormalizeChannel(channel);
        string fallback = IsHslMode(mode) ? HslCurves.NeutralText(mode) : CurveText.IdentityText;
        string text = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        if (!CurveText.TryParse(text, out _, out string? error))
        {
            RaiseWarning($"曲线格式错误：{error ?? "无法解析曲线文本"}");
            return;
        }

        GradeState next = mode switch
        {
            "Red" => _state with { RedCurve = text },
            "Green" => _state with { GreenCurve = text },
            "Blue" => _state with { BlueCurve = text },
            "HueVsHue" => _state with { Hsl = _state.Hsl with { HueVsHue = text } },
            "HueVsSat" => _state with { Hsl = _state.Hsl with { HueVsSat = text } },
            "HueVsLum" => _state with { Hsl = _state.Hsl with { HueVsLum = text } },
            "LumVsSat" => _state with { Hsl = _state.Hsl with { LumVsSat = text } },
            "SatVsLum" => _state with { Hsl = _state.Hsl with { SatVsLum = text } },
            _ => _state with { LumaCurve = text }
        };

        if (next == _state)
        {
            return;
        }

        Mutate(
            next,
            $"{ChannelLabel(mode)} 曲线",
            nameof(ActiveCurveText),
            ChannelPropertyName(mode));
    }

    private static bool IsHslMode(string mode)
    {
        return mode is "HueVsHue" or "HueVsSat" or "HueVsLum" or "LumVsSat" or "SatVsLum";
    }

    private static string NormalizeChannel(string? channel)
    {
        if (string.Equals(channel, "Red", StringComparison.OrdinalIgnoreCase))
        {
            return "Red";
        }

        if (string.Equals(channel, "Green", StringComparison.OrdinalIgnoreCase))
        {
            return "Green";
        }

        if (string.Equals(channel, "Blue", StringComparison.OrdinalIgnoreCase))
        {
            return "Blue";
        }

        if (string.Equals(channel, "HueVsHue", StringComparison.OrdinalIgnoreCase))
        {
            return "HueVsHue";
        }

        if (string.Equals(channel, "HueVsSat", StringComparison.OrdinalIgnoreCase))
        {
            return "HueVsSat";
        }

        if (string.Equals(channel, "HueVsLum", StringComparison.OrdinalIgnoreCase))
        {
            return "HueVsLum";
        }

        if (string.Equals(channel, "LumVsSat", StringComparison.OrdinalIgnoreCase))
        {
            return "LumVsSat";
        }

        if (string.Equals(channel, "SatVsLum", StringComparison.OrdinalIgnoreCase))
        {
            return "SatVsLum";
        }

        return "Luma";
    }

    private static string ChannelLabel(string? channel)
    {
        return NormalizeChannel(channel) switch
        {
            "Red" => "红色",
            "Green" => "绿色",
            "Blue" => "蓝色",
            "HueVsHue" => "色相 → 色相",
            "HueVsSat" => "色相 → 饱和度",
            "HueVsLum" => "色相 → 亮度",
            "LumVsSat" => "亮度 → 饱和度",
            "SatVsLum" => "饱和度 → 亮度",
            _ => "亮度"
        };
    }

    private static string ChannelPropertyName(string? channel)
    {
        return NormalizeChannel(channel) switch
        {
            "Red" => nameof(RedCurve),
            "Green" => nameof(GreenCurve),
            "Blue" => nameof(BlueCurve),
            _ => nameof(ActiveCurveText)
        };
    }

    private void BeginHistoryCommit(string label)
    {
        _pendingLabel ??= label;
        _commitTimer.Stop();
        _commitTimer.Start();
    }

    private void CommitPendingHistory()
    {
        _commitTimer.Stop();
        if (_pendingLabel is null)
        {
            return;
        }

        string label = _pendingLabel;
        _pendingLabel = null;
        FlushReadouts();
        AddHistoryEntry(label);
    }

    private void AddHistoryEntry(string label)
    {
        while (History.Count > _historyIndex + 1)
        {
            History.RemoveAt(History.Count - 1);
        }

        if (History.Count >= MaxHistory)
        {
            History.RemoveAt(0);
            _historyIndex = Math.Max(0, _historyIndex - 1);
        }

        var item = new GradeHistoryItem(_state, label);
        History.Add(item);
        _historyIndex = History.Count - 1;
        UpdateHistoryFlags();
        SelectCurrentHistoryItem();
        RefreshHistoryCommands();
    }

    private void RestoreHistory(int index)
    {
        if (index < 0 || index >= History.Count)
        {
            return;
        }

        _historyIndex = index;
        _state = History[index].State;
        OnPropertyChanged(string.Empty);
        FlushReadouts();
        _forceFullPreview = true;
        ScheduleRender();
        UpdateHistoryFlags();
        SelectCurrentHistoryItem();
        RefreshHistoryCommands();
        ImmediateSyncRequested?.Invoke();
    }

    private void UpdateHistoryFlags()
    {
        for (int i = 0; i < History.Count; i++)
        {
            History[i].IsCurrent = i == _historyIndex;
        }
    }

    private void SelectCurrentHistoryItem()
    {
        _suppressHistorySelection = true;
        try
        {
            SelectedHistoryItem = History[_historyIndex];
        }
        finally
        {
            _suppressHistorySelection = false;
        }
    }

    private void RefreshHistoryCommands()
    {
        UndoCommand.RaiseCanExecuteChanged();
        RedoCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    private void ScheduleRender()
    {
        if (_isDisposed)
        {
            return;
        }

        // 节流而非去抖：连续拖动时每 50 ms 允许启动一帧，停止后一定会补最后一帧。
        _renderPending = true;
        if (_isRendering)
        {
            // 当前帧完成后会立即用最新参数再渲染。
            return;
        }

        if (!_renderTimer.IsEnabled)
        {
            _renderTimer.Start();
        }
    }

    private void StartRender()
    {
        if (_isDisposed)
        {
            return;
        }

        PreviewFrame? frame = _previewProvider();
        if (frame is not { Width: > 0, Height: > 0 } sourceFrame)
        {
            IsRendering = false;
            return;
        }

        try
        {
            _renderCts?.Cancel();
            _renderCts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // 已释放
        }

        var cts = new CancellationTokenSource();
        _renderCts = cts;
        int version = ++_renderVersion;
        GradeState snapshot = _state;
        _renderPending = false;
        IsRendering = true;

        // 拖动参数时只渲染 640px 快速预览（像素量约 1/4），并把 AI 预览推迟到停手后，
        // 避免 ONNX 推理与全分辨率调色把 CPU 占满，导致色轮/滑杆拖动滞后。
        bool fullQuality = _forceFullPreview;
        if (fullQuality)
        {
            _forceFullPreview = false;
        }

        _ = Task.Run(() =>
        {
            try
            {
                CancellationToken token = cts.Token;
                token.ThrowIfCancellationRequested();

                PrepareSourceRgba(
                    sourceFrame,
                    fullQuality ? FullPreviewEdge : InteractivePreviewEdge,
                    out byte[] rgba,
                    out int width,
                    out int height);

                string? lutWarning = null;
                Lut3D? lut = null;
                if (snapshot.HasLut)
                {
                    try
                    {
                        lut = ResolveLut(snapshot.Lut, token);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        lutWarning = ex.Message;
                    }
                }

                byte[] graded = GradePreviewRenderer.Render(rgba, width, height, snapshot, lut, token);
                token.ThrowIfCancellationRequested();

                bool aiApplied = false;
                if (fullQuality && AiPreviewEnabled && (snapshot.DenoiseEnabled || snapshot.UpscaleEnabled))
                {
                    graded = ApplyAiPreview(graded, width, height, snapshot, token, out aiApplied);
                    token.ThrowIfCancellationRequested();
                }

                HistogramData histogram = Scopes.Histogram(graded, width, height, cancellationToken: token);
                token.ThrowIfCancellationRequested();

                var output = new byte[graded.Length];
                for (int i = 0; i + 3 < graded.Length; i += 4)
                {
                    output[i] = graded[i + 2];
                    output[i + 1] = graded[i + 1];
                    output[i + 2] = graded[i];
                    output[i + 3] = graded[i + 3];
                }

                var frameResult = new PreviewFrame(output, width, height);
                _dispatcher.BeginInvoke(new Action(() =>
                    CompleteRender(version, frameResult, histogram, lutWarning, aiApplied, fullQuality)));
            }
            catch (OperationCanceledException)
            {
                // 新参数/切换图片导致取消：正常路径
            }
            catch (Exception ex)
            {
                _dispatcher.BeginInvoke(new Action(() =>
                {
                    if (version == _renderVersion)
                    {
                        IsRendering = false;
                    }

                    RaiseWarning($"预览渲染失败：{ex.Message}");
                }));
            }
        }, cts.Token);
    }

    /// <summary>在颜色管线结果上运行 AI 降噪/超分的小图预览；失败时保留纯调色结果。</summary>
    private byte[] ApplyAiPreview(
        byte[] rgba,
        int width,
        int height,
        GradeState snapshot,
        CancellationToken cancellationToken,
        out bool applied)
    {
        applied = false;
        byte[] current = rgba;
        try
        {
            if (snapshot.DenoiseEnabled && snapshot.DenoiseStrength > 0.001 &&
                !string.IsNullOrWhiteSpace(snapshot.DenoiseModel))
            {
                string? path = _modelPathResolver?.Invoke(snapshot.DenoiseModel);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    using SKBitmap input = SkiaImageCodec.FromRgbaBytes(current, width, height);
                    using SKBitmap output = AiPreviewRunner.Run(
                        input, path, denoise: true, snapshot.DenoiseStrength, 1,
                        _preferCuda, 512, cancellationToken);
                    current = SkiaImageCodec.ToRgbaBytes(output);
                    applied = true;
                }
            }

            if (snapshot.UpscaleEnabled && snapshot.UpscaleStrength > 0.001 &&
                !string.IsNullOrWhiteSpace(snapshot.UpscaleModel))
            {
                string? path = _modelPathResolver?.Invoke(snapshot.UpscaleModel);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    using SKBitmap input = SkiaImageCodec.FromRgbaBytes(current, width, height);
                    using SKBitmap output = AiPreviewRunner.Run(
                        input, path, denoise: false, snapshot.UpscaleStrength, snapshot.UpscaleScale,
                        _preferCuda, 512, cancellationToken);
                    current = SkiaImageCodec.ToRgbaBytes(output);
                    applied = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // AI 仅预览：模型缺失/显存不足时保留调色结果，不打断拖动。
            AppLog.Warn($"AI 预览失败：{ex.Message}");
        }

        return current;
    }

    private void CompleteRender(
        int version,
        PreviewFrame frame,
        HistogramData histogram,
        string? lutWarning,
        bool aiApplied,
        bool fullQuality)
    {
        if (_isDisposed || version != _renderVersion)
        {
            return;
        }

        IsRendering = false;
        ScopeHistogram = histogram;
        string info = fullQuality
            ? $"{(aiApplied ? "调色 + AI 预览" : "调色预览")} · {frame.Width}×{frame.Height}"
            : $"快速调色预览 · {frame.Width}×{frame.Height}";
        PreviewReady?.Invoke(frame, info);
        if (!string.IsNullOrWhiteSpace(lutWarning))
        {
            RaiseWarning($"LUT 未应用：{lutWarning}");
        }

        // 拖动期间参数持续变化：让出 50 ms 给输入/布局，再用最新状态补一帧，避免连续
        // 后台渲染把 UI 线程的位图拷贝压满。
        if (_renderPending && !_isDisposed)
        {
            ScheduleRender();
        }
    }

    /// <summary>
    /// 把预览帧（BGRA）按最长边限制转换为调色管线使用的 RGBA。
    /// 交互期间限制到 640px，像素量约为 1280px 的 1/4；最近邻采样只用于拖动预览，
    /// 停手后会补一帧全质量结果，不影响导出。
    /// </summary>
    private static void PrepareSourceRgba(
        PreviewFrame source,
        int maxEdge,
        out byte[] rgba,
        out int width,
        out int height)
    {
        int sourceWidth = source.Width;
        int sourceHeight = source.Height;
        long expected = (long)sourceWidth * sourceHeight * 4;
        if (source.Bgra.Length < expected)
        {
            throw new InvalidOperationException("预览帧像素数据不足。");
        }

        int longest = Math.Max(sourceWidth, sourceHeight);
        int targetLongest = Math.Min(Math.Max(32, maxEdge), longest);
        double scale = (double)targetLongest / longest;
        width = Math.Max(1, (int)Math.Round(sourceWidth * scale));
        height = Math.Max(1, (int)Math.Round(sourceHeight * scale));

        byte[] bgra = source.Bgra;
        if (width == sourceWidth && height == sourceHeight)
        {
            rgba = new byte[expected];
            for (int i = 0; i + 3 < expected; i += 4)
            {
                rgba[i] = bgra[i + 2];
                rgba[i + 1] = bgra[i + 1];
                rgba[i + 2] = bgra[i];
                rgba[i + 3] = bgra[i + 3];
            }

            return;
        }

        rgba = new byte[(long)width * height * 4];
        for (int y = 0; y < height; y++)
        {
            int sourceY = (int)((long)y * sourceHeight / height);
            int sourceRow = sourceY * sourceWidth * 4;
            int targetRow = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int sourceX = (int)((long)x * sourceWidth / width);
                int sourceIndex = sourceRow + sourceX * 4;
                int targetIndex = targetRow + x * 4;
                rgba[targetIndex] = bgra[sourceIndex + 2];
                rgba[targetIndex + 1] = bgra[sourceIndex + 1];
                rgba[targetIndex + 2] = bgra[sourceIndex];
                rgba[targetIndex + 3] = bgra[sourceIndex + 3];
            }
        }
    }

    private Lut3D? ResolveLut(string name, CancellationToken cancellationToken)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        lock (_lutLock)
        {
            if (_lutCache.TryGetValue(trimmed, out Lut3D? cached))
            {
                return cached;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        Lut3D? lut;
        if (LutPresets.TryCreate(trimmed, out Lut3D? preset) && preset is not null)
        {
            lut = preset;
        }
        else
        {
            string stem = trimmed.EndsWith(".cube", StringComparison.OrdinalIgnoreCase)
                ? trimmed[..^5]
                : trimmed.EndsWith(".look", StringComparison.OrdinalIgnoreCase)
                    ? trimmed[..^5]
                    : trimmed;
            if (LutPresets.TryCreate(stem, out preset) && preset is not null)
            {
                lut = preset;
            }
            else
            {
                var fileNames = Lut3D.IsSupportedExtension(trimmed)
                    ? new[] { trimmed }
                    : new[] { trimmed + ".cube", trimmed + ".look" };
                string? path = null;
                foreach (string fileName in fileNames)
                {
                    string candidate = Path.IsPathRooted(trimmed)
                        ? trimmed
                        : Path.Combine(AppPaths.LutDirectory, fileName);
                    if (File.Exists(candidate))
                    {
                        path = candidate;
                        break;
                    }
                }

                if (path is null)
                {
                    throw new InvalidOperationException(
                        $"找不到 LUT“{trimmed}”；请先导入 .cube/.look 或选择内置预设。");
                }

                lut = Lut3D.LoadFile(path);
            }
        }

        lock (_lutLock)
        {
            _lutCache[trimmed] = lut;
        }

        return lut;
    }

    private void RefreshLutOptions()
    {
        LutOptions.Clear();
        LutOptions.Add(NoLutLabel);
        foreach (string preset in LutPresets.Names)
        {
            if (!string.Equals(preset, "identity", StringComparison.OrdinalIgnoreCase))
            {
                LutOptions.Add(LutPresets.DisplayName(preset));
            }
        }

        try
        {
            if (Directory.Exists(AppPaths.LutDirectory))
            {
                foreach (string file in Directory
                             .EnumerateFiles(AppPaths.LutDirectory, "*.*", SearchOption.TopDirectoryOnly)
                             .Where(Lut3D.IsSupportedExtension)
                             .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(file);
                    if (!LutOptions.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        LutOptions.Add(name);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLog.Warn($"枚举 LUT 目录失败：{ex.Message}");
        }
    }

    private static IReadOnlyList<string> BuildModelOptions(
        StudioContext context,
        Func<string, bool> predicate,
        string fallback)
    {
        var options = new List<string> { fallback };
        try
        {
            IReadOnlyList<ModelDescriptor> models = context.Catalog?.Models ?? Array.Empty<ModelDescriptor>();
            foreach (ModelDescriptor model in models)
            {
                if (predicate(model.Id) &&
                    !options.Contains(model.Id, StringComparer.OrdinalIgnoreCase))
                {
                    options.Add(model.Id);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            AppLog.Warn($"读取模型列表失败：{ex.Message}");
        }

        return options;
    }

    private void RaiseWarning(string message)
    {
        if (_warning is null)
        {
            return;
        }

        if (_dispatcher.CheckAccess())
        {
            _warning(message);
        }
        else
        {
            _dispatcher.BeginInvoke(new Action(() => _warning(message)));
        }
    }

    private static double ClampFinite(double value, double min, double max)
    {
        if (!double.IsFinite(value))
        {
            return Math.Clamp(0, min, max);
        }

        return Math.Clamp(value, min, max);
    }

    private static string Signed(double value)
    {
        return value.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture);
    }
}
