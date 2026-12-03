using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace LumaCraft.Studio.Views.Controls;

/// <summary>
/// 标签 + 数值输入框 + 滑杆的紧凑参数行。
///
/// Value 为双向依赖属性（默认 BindsTwoWayByDefault），直接绑定 ViewModel 参数；
/// 输入框支持 InvariantCulture 与当前区域小数格式，回车/失焦提交并钳制范围。
/// </summary>
public partial class ValueSlider : UserControl
{
    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label),
        typeof(string),
        typeof(ValueSlider),
        new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum),
        typeof(double),
        typeof(ValueSlider),
        new PropertyMetadata(0.0));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum),
        typeof(double),
        typeof(ValueSlider),
        new PropertyMetadata(1.0));

    public static readonly DependencyProperty StepProperty = DependencyProperty.Register(
        nameof(Step),
        typeof(double),
        typeof(ValueSlider),
        new PropertyMetadata(0.01));

    public static readonly DependencyProperty DisplayFormatProperty = DependencyProperty.Register(
        nameof(DisplayFormat),
        typeof(string),
        typeof(ValueSlider),
        new PropertyMetadata("0.00"));

    /// <summary>是否显示横向滑杆；色轮主增益用纵向条时关闭，只保留标签与数值输入。</summary>
    public static readonly DependencyProperty ShowSliderProperty = DependencyProperty.Register(
        nameof(ShowSlider),
        typeof(bool),
        typeof(ValueSlider),
        new PropertyMetadata(true, OnShowSliderChanged));

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value),
        typeof(double),
        typeof(ValueSlider),
        new FrameworkPropertyMetadata(
            0.0,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnValueChanged,
            CoerceValue));

    private bool _updatingText;

    public ValueSlider()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            UpdateTextFromValue();
            UpdateSliderVisibility();
        };
    }

    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public double Minimum
    {
        get => (double)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public double Step
    {
        get => (double)GetValue(StepProperty);
        set => SetValue(StepProperty, value);
    }

    public string DisplayFormat
    {
        get => (string)GetValue(DisplayFormatProperty);
        set => SetValue(DisplayFormatProperty, value);
    }

    public bool ShowSlider
    {
        get => (bool)GetValue(ShowSliderProperty);
        set => SetValue(ShowSliderProperty, value);
    }

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    private static object CoerceValue(DependencyObject d, object baseValue)
    {
        var control = (ValueSlider)d;
        double value = (double)baseValue;
        if (!double.IsFinite(value))
        {
            return 0.0;
        }

        double min = Math.Min(control.Minimum, control.Maximum);
        double max = Math.Max(control.Minimum, control.Maximum);
        return Math.Clamp(value, min, max);
    }

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((ValueSlider)d).UpdateTextFromValue();
    }

    private static void OnShowSliderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((ValueSlider)d).UpdateSliderVisibility();
    }

    private void UpdateSliderVisibility()
    {
        if (ValueSliderControl is null)
        {
            return;
        }

        ValueSliderControl.Visibility = ShowSlider ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateTextFromValue()
    {
        if (ValueBox is null)
        {
            return;
        }

        _updatingText = true;
        try
        {
            string format = string.IsNullOrWhiteSpace(DisplayFormat) ? "0.00" : DisplayFormat;
            ValueBox.Text = Value.ToString(format, CultureInfo.CurrentCulture);
        }
        finally
        {
            _updatingText = false;
        }
    }

    private void ValueBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        CommitText();
    }

    private void ValueBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitText();
            ValueSliderControl.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            UpdateTextFromValue();
            ValueSliderControl.Focus();
            e.Handled = true;
        }
    }

    private void CommitText()
    {
        if (_updatingText)
        {
            return;
        }

        string text = ValueBox.Text.Trim();
        bool parsed =
            double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out double value) ||
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

        if (!parsed || !double.IsFinite(value))
        {
            UpdateTextFromValue();
            return;
        }

        SetCurrentValue(ValueProperty, Math.Clamp(value, Math.Min(Minimum, Maximum), Math.Max(Minimum, Maximum)));
        UpdateTextFromValue();
    }
}
