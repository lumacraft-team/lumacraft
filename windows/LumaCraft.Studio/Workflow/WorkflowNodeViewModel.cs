using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using LumaCraft.Core.Grading;
using LumaCraft.Studio.MVVM;

namespace LumaCraft.Studio.Workflow;

/// <summary>
/// 画布上的一个节点卡片。
/// X/Y 是世界坐标（不受缩放影响），由画布视图拖动修改；
/// 执行状态（运行中/完成/失败/进度）由主流程驱动，只用于可视化反馈。
/// </summary>
public sealed class WorkflowNodeViewModel : ObservableObject
{
    /// <summary>节点卡片在世界坐标中的固定尺寸（与画布模板一致）。</summary>
    public const double NodeWidth = 220;
    public const double NodeHeight = 112;

    /// <summary>端口在卡片内的垂直位置：左/右边缘垂直居中。</summary>
    public const double PortOffsetY = NodeHeight / 2;

    private double _x;
    private double _y;
    private bool _isSelected;
    private bool _isRunning;
    private bool _isCompleted;
    private bool _isError;
    private bool _isConnectTarget;
    private bool _connectTargetValid;
    private double _progress;
    private string _statusText = string.Empty;

    public WorkflowNodeViewModel(
        string id,
        NodeTypeDescriptor descriptor,
        IEnumerable<ParameterViewModel> parameters,
        double x,
        double y)
    {
        Id = id ?? throw new ArgumentNullException(nameof(id));
        Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        Parameters = new ObservableCollection<ParameterViewModel>(parameters);
        _x = x;
        _y = y;

        foreach (ParameterViewModel parameter in Parameters)
        {
            parameter.PropertyChanged += (_, _) => OnPropertyChanged(nameof(Summary));
        }
    }

    /// <summary>节点变化时通知画布（标记未保存）。</summary>
    public Action? Changed { get; set; }

    public string Id { get; }

    public NodeTypeDescriptor Descriptor { get; }

    public string Type => Descriptor.Type;
    public string DisplayName => Descriptor.DisplayName;
    public string Glyph => Descriptor.Glyph;
    public string AccentColor => Descriptor.AccentColor;
    public string Description => Descriptor.Description;
    public string Category => Descriptor.Category;

    /// <summary>加载节点没有输入端口；其余节点均接收一条图像输入。</summary>
    public bool HasInput => !string.Equals(Type, "load", StringComparison.OrdinalIgnoreCase);

    /// <summary>输出端口的世界坐标（连线起点）。</summary>
    public double OutputPortX => X + NodeWidth;

    public double OutputPortY => Y + PortOffsetY;

    /// <summary>输入端口的世界坐标（连线终点）。</summary>
    public double InputPortX => X;

    public double InputPortY => Y + PortOffsetY;

    public ObservableCollection<ParameterViewModel> Parameters { get; }

    /// <summary>卡片上展示的参数摘要，跟随参数编辑即时刷新。</summary>
    public string Summary => BuildSummary();

    public double X
    {
        get => _x;
        set
        {
            if (SetProperty(ref _x, Math.Clamp(value, -4000, 8000)))
            {
                Changed?.Invoke();
            }
        }
    }

    public double Y
    {
        get => _y;
        set
        {
            if (SetProperty(ref _y, Math.Clamp(value, -4000, 8000)))
            {
                Changed?.Invoke();
            }
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsRunning
    {
        get => _isRunning;
        set => SetProperty(ref _isRunning, value);
    }

    public bool IsCompleted
    {
        get => _isCompleted;
        set => SetProperty(ref _isCompleted, value);
    }

    public bool IsError
    {
        get => _isError;
        set => SetProperty(ref _isError, value);
    }

    /// <summary>正在拖拽连线时，该节点是当前悬停的输入目标。</summary>
    public bool IsConnectTarget
    {
        get => _isConnectTarget;
        private set => SetProperty(ref _isConnectTarget, value);
    }

    /// <summary>当前悬停目标是否可连接（false 时输入端口显示危险色）。</summary>
    public bool ConnectTargetValid
    {
        get => _connectTargetValid;
        private set => SetProperty(ref _connectTargetValid, value);
    }

    public void SetConnectTarget(bool isTarget, bool isValid)
    {
        if (isTarget)
        {
            ConnectTargetValid = isValid;
        }

        IsConnectTarget = isTarget;
    }

    public void ClearConnectTarget()
    {
        IsConnectTarget = false;
        ConnectTargetValid = false;
    }

    public double Progress
    {
        get => _progress;
        set => SetProperty(ref _progress, Math.Clamp(value, 0, 100));
    }

    public string StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value ?? string.Empty);
    }

    public ParameterViewModel? FindParameter(string key)
    {
        foreach (ParameterViewModel parameter in Parameters)
        {
            if (string.Equals(parameter.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return parameter;
            }
        }

        return null;
    }

    /// <summary>读取字符串参数（不存在返回空字符串）。</summary>
    public string GetParameterText(string key)
    {
        return FindParameter(key)?.Text ?? string.Empty;
    }

    /// <summary>从工作流定义加载参数；未知参数名返回给调用方记录预警。</summary>
    public void ApplyParameters(IReadOnlyDictionary<string, JsonElement> values, List<string> warnings)
    {
        foreach (KeyValuePair<string, JsonElement> pair in values)
        {
            ParameterViewModel? parameter = FindParameter(pair.Key);
            if (parameter is null)
            {
                warnings.Add($"节点“{Id}”包含未知参数“{pair.Key}”，已忽略（Core 也不支持该参数）。");
                continue;
            }

            parameter.SetFromJson(pair.Value);
        }
    }

    /// <summary>把执行状态复位（新一次运行前调用）。</summary>
    public void ResetExecutionState()
    {
        IsRunning = false;
        IsCompleted = false;
        IsError = false;
        Progress = 0;
        StatusText = string.Empty;
        ClearConnectTarget();
    }

    private string BuildSummary()
    {
        try
        {
            string summary = Type switch
            {
                "load" => SummarizeLoad(),
                "resize" => SummarizeResize(),
                "modelAi" => SummarizeModelAi(),
                "upscale" => SummarizeUpscale(),
                "lut" => SummarizeLut(),
                "curves" => SummarizeCurves(),
                "hslCurves" => "HSL 颜色曲线",
                "sharpen" => SummarizeSharpen(),
                "save" => SummarizeSave(),
                _ => BuildGenericSummary()
            };

            return summary.Length > 34 ? summary[..33] + "…" : summary;
        }
        catch (Exception)
        {
            // 摘要仅用于展示，任何异常都不能影响画布
            return DisplayName;
        }
    }

    private string SummarizeLoad()
    {
        string path = GetParameterText("path").Trim();
        if (path.Length == 0)
        {
            return "运行时填入源图";
        }

        try
        {
            string name = Path.GetFileName(path);
            return name.Length > 0 ? name : path;
        }
        catch (Exception)
        {
            return path;
        }
    }

    private string SummarizeResize()
    {
        string scale = GetParameterText("scale").Trim();
        string width = GetParameterText("width").Trim();
        string height = GetParameterText("height").Trim();
        if (width.Length > 0 || height.Length > 0)
        {
            return $"{(width.Length > 0 ? width : "自动")} × {(height.Length > 0 ? height : "自动")} px";
        }

        return scale.Length > 0 ? $"{scale}× 比例" : "未设置尺寸";
    }

    private string SummarizeModelAi()
    {
        string resolution = GetParameterText("resolution").Trim();
        return resolution.Length > 0 ? $"AI 降采样 · {resolution}" : "AI 降采样 · 1K";
    }

    private string SummarizeUpscale()
    {
        string model = GetParameterText("model").Trim();
        string scale = GetParameterText("scale").Trim();
        return $"{ShortenModel(model)} · {scale}×";
    }

    private string SummarizeLut()
    {
        string lut = GetParameterText("lut").Trim();
        string strength = GetParameterText("strength").Trim();
        if (double.TryParse(strength, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
        {
            return $"{lut} · {value * 100:0}%";
        }

        return lut;
    }

    private string SummarizeCurves()
    {
        int count = 0;
        if (!CurveText.IsIdentity(GetParameterText("luma")))
        {
            count++;
        }

        if (!CurveText.IsIdentity(GetParameterText("red")))
        {
            count++;
        }

        if (!CurveText.IsIdentity(GetParameterText("green")))
        {
            count++;
        }

        if (!CurveText.IsIdentity(GetParameterText("blue")))
        {
            count++;
        }

        return count == 0 ? "恒等曲线" : $"{count} 条非恒等曲线";
    }

    private string SummarizeSharpen()
    {
        string amount = GetParameterText("amount").Trim();
        return amount.Length > 0 ? $"强度 {amount}" : "未设置强度";
    }

    private string SummarizeSave()
    {
        string format = GetParameterText("format").Trim().ToUpperInvariant();
        string suffix = GetParameterText("suffix").Trim();
        return suffix.Length > 0 ? $"{format} · {suffix}" : $"{format} · 默认命名";
    }

    private string BuildGenericSummary()
    {
        ParameterViewModel? first = Parameters.FirstOrDefault(p =>
            p.Kind != ParameterKind.Boolean && p.Text.Trim().Length > 0);
        return first is null ? DisplayName : $"{first.Label}: {first.Text}";
    }

    private static string ShortenModel(string model)
    {
        if (model.Length <= 22)
        {
            return model;
        }

        return model[..21] + "…";
    }
}
