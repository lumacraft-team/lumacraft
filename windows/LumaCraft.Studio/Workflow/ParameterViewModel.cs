using System.Globalization;
using System.IO;
using System.Text.Json;
using LumaCraft.Studio.MVVM;

namespace LumaCraft.Studio.Workflow;

/// <summary>
/// 单个节点参数的可编辑状态。
/// 编辑时保留字符串原样（用户可能正在输入“0.”），只在执行/保存时解析并校验，
/// 这样输入过程不会因为中间态被频繁标红。
/// </summary>
public sealed class ParameterViewModel : ObservableObject
{
    private readonly ParameterDescriptor _descriptor;
    private string _text;
    private bool _boolValue;
    private bool _isInvalid;
    private string _validationError = string.Empty;

    public ParameterViewModel(ParameterDescriptor descriptor)
    {
        _descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _text = descriptor.DefaultText ?? string.Empty;
        _boolValue = ParseBoolDefault(_text);
    }

    public ParameterDescriptor Descriptor => _descriptor;

    public string Key => _descriptor.Key;
    public string Label => _descriptor.Label;
    public ParameterKind Kind => _descriptor.Kind;
    public IReadOnlyList<string> Options => _descriptor.Options;
    public bool IsOptional => _descriptor.Optional;
    public string Hint => _descriptor.Hint;

    /// <summary>编辑框下的范围/选项提示。</summary>
    public string EditorHint
    {
        get
        {
            string range = Kind switch
            {
                ParameterKind.Integer or ParameterKind.Decimal =>
                    $"{FormatNumber(_descriptor.Min)} – {FormatNumber(_descriptor.Max)}",
                ParameterKind.Choice when !_descriptor.AllowCustom && Options.Count > 0 =>
                    string.Join(" / ", Options),
                ParameterKind.Choice when Options.Count > 0 =>
                    "预设：" + string.Join(" / ", Options),
                _ => string.Empty
            };

            if (Hint.Length == 0)
            {
                return range;
            }

            return range.Length == 0 ? Hint : $"{Hint} · {range}";
        }
    }

    /// <summary>选项参数使用下拉框；可自定义选项（如 LUT 文件名）允许在下拉框里直接输入。</summary>
    public bool UseChoiceEditor => Kind == ParameterKind.Choice;

    /// <summary>可自定义选项：下拉框可编辑，用于输入 .cube 文件名或路径。</summary>
    public bool AllowCustom => _descriptor.AllowCustom;

    public bool UseTextEditor => Kind != ParameterKind.Boolean && !UseChoiceEditor;

    public bool UseBoolEditor => Kind == ParameterKind.Boolean;

    public string Text
    {
        get => _text;
        set
        {
            if (SetProperty(ref _text, value ?? string.Empty))
            {
                ClearInvalid();
            }
        }
    }

    public bool BoolValue
    {
        get => _boolValue;
        set
        {
            if (SetProperty(ref _boolValue, value))
            {
                ClearInvalid();
            }
        }
    }

    public bool IsInvalid
    {
        get => _isInvalid;
        private set => SetProperty(ref _isInvalid, value);
    }

    public string ValidationError
    {
        get => _validationError;
        private set => SetProperty(ref _validationError, value);
    }

    /// <summary>从工作流 JSON 读取已有值；类型不符时保留默认值（Core 会再次严格校验）。</summary>
    public void SetFromJson(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                Text = element.GetString() ?? string.Empty;
                break;
            case JsonValueKind.Number:
                Text = element.GetRawText();
                break;
            case JsonValueKind.True:
                BoolValue = true;
                break;
            case JsonValueKind.False:
                BoolValue = false;
                break;
            default:
                // null / 对象 / 数组：忽略，保留默认值，让用户自行修正
                break;
        }
    }

    /// <summary>
    /// 把参数写入 JSON。返回 false 表示该参数被有意省略（可选且为空）或校验失败。
    /// 调用方在写入前必须先调用 <see cref="Validate"/>，避免产生半截 JSON。
    /// </summary>
    public bool TryWrite(Utf8JsonWriter writer, out string? error)
    {
        error = null;
        string text = (_text ?? string.Empty).Trim();

        switch (Kind)
        {
            case ParameterKind.Boolean:
                writer.WriteBoolean(Key, _boolValue);
                return true;

            case ParameterKind.Text:
                if (text.Length == 0)
                {
                    if (IsOptional)
                    {
                        return false;
                    }

                    error = $"{Label}不能为空";
                    return false;
                }

                if (text.Length > 4096)
                {
                    error = $"{Label}过长（上限 4096 字符）";
                    return false;
                }

                writer.WriteString(Key, text);
                return true;

            case ParameterKind.Integer:
                if (text.Length == 0)
                {
                    if (IsOptional)
                    {
                        return false;
                    }

                    error = $"{Label}不能为空";
                    return false;
                }

                if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int intValue))
                {
                    error = $"{Label}必须是整数（当前：{text}）";
                    return false;
                }

                if (intValue < _descriptor.Min || intValue > _descriptor.Max)
                {
                    error = $"{Label}超出范围 {FormatNumber(_descriptor.Min)}–{FormatNumber(_descriptor.Max)}（当前：{intValue}）";
                    return false;
                }

                writer.WriteNumber(Key, intValue);
                return true;

            case ParameterKind.Decimal:
                if (text.Length == 0)
                {
                    if (IsOptional)
                    {
                        return false;
                    }

                    error = $"{Label}不能为空";
                    return false;
                }

                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double doubleValue) ||
                    !double.IsFinite(doubleValue))
                {
                    error = $"{Label}必须是有限数字（当前：{text}）";
                    return false;
                }

                if (doubleValue < _descriptor.Min || doubleValue > _descriptor.Max)
                {
                    error = $"{Label}超出范围 {FormatNumber(_descriptor.Min)}–{FormatNumber(_descriptor.Max)}（当前：{doubleValue}）";
                    return false;
                }

                writer.WriteNumber(Key, doubleValue);
                return true;

            case ParameterKind.Choice:
                if (text.Length == 0)
                {
                    if (IsOptional)
                    {
                        return false;
                    }

                    error = $"{Label}不能为空";
                    return false;
                }

                if (!_descriptor.AllowCustom &&
                    !Options.Any(option => string.Equals(option, text, StringComparison.OrdinalIgnoreCase)))
                {
                    error = $"{Label}必须是以下之一：{string.Join(" / ", Options)}（当前：{text}）";
                    return false;
                }

                writer.WriteString(Key, text);
                return true;

            default:
                error = $"{Label}的参数类型未知";
                return false;
        }
    }

    /// <summary>校验当前值，失败时在 UI 上标红并返回错误文本。</summary>
    public bool Validate()
    {
        // 用一个轻量 writer 复用同一套逻辑，避免校验与序列化规则漂移
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            try
            {
                if (!TryWrite(writer, out string? error))
                {
                    if (error is null)
                    {
                        // 可选且为空：合法
                        ClearInvalid();
                        writer.WriteEndObject();
                        return true;
                    }

                    MarkInvalid(error);
                    writer.WriteEndObject();
                    return false;
                }

                ClearInvalid();
                writer.WriteEndObject();
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                MarkInvalid($"参数“{Label}”格式错误：{ex.Message}");
                return false;
            }
        }
    }

    private void MarkInvalid(string error)
    {
        ValidationError = error;
        IsInvalid = true;
    }

    private void ClearInvalid()
    {
        if (_isInvalid)
        {
            IsInvalid = false;
        }

        if (_validationError.Length > 0)
        {
            ValidationError = string.Empty;
        }
    }

    private static bool ParseBoolDefault(string text)
    {
        return bool.TryParse(text, out bool value) && value;
    }

    private static string FormatNumber(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return "∞";
        }

        return Math.Abs(value - Math.Round(value)) < 0.0000001
            ? Math.Round(value).ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
