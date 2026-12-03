using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LumaCraft.Studio.Views.Controls;

/// <summary>
/// 圆形 HSV 色轮：中心为中性（饱和度 0），外圈为全饱和色相环。
///
/// - 拖动的点映射为 <see cref="X"/>（-1..1，右=红）与 <see cref="Y"/>（-1..1，上=蓝）；
/// - 色轮使用 WriteableBitmap 渲染，边框/标记/文字均使用 Token 画笔，明暗主题安全；
/// - 双击色轮或执行 <see cref="ResetCommand"/> 归零；设置命令时由外部一并重置 Master。
/// </summary>
public partial class ColorWheelPad : UserControl
{
    private const int WheelPixelSize = 160;

    public static readonly DependencyProperty XProperty = DependencyProperty.Register(
        nameof(X),
        typeof(double),
        typeof(ColorWheelPad),
        new FrameworkPropertyMetadata(
            0.0,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnPositionChanged,
            CoercePosition));

    public static readonly DependencyProperty YProperty = DependencyProperty.Register(
        nameof(Y),
        typeof(double),
        typeof(ColorWheelPad),
        new FrameworkPropertyMetadata(
            0.0,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnPositionChanged,
            CoercePosition));

    public static readonly DependencyProperty MasterProperty = DependencyProperty.Register(
        nameof(Master),
        typeof(double),
        typeof(ColorWheelPad),
        new FrameworkPropertyMetadata(
            0.0,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnMasterChanged,
            CoerceMaster));

    /// <summary>重置命令；为空时只把 X/Y 归零，设置后由外部同时重置 Master 等关联参数。</summary>
    public static readonly DependencyProperty ResetCommandProperty = DependencyProperty.Register(
        nameof(ResetCommand),
        typeof(ICommand),
        typeof(ColorWheelPad),
        new PropertyMetadata(null));

    private bool _dragging;
    private bool _masterDragging;

    public ColorWheelPad()
    {
        InitializeComponent();
        WheelImage.Source = CreateWheelBitmap(WheelPixelSize);
        Loaded += (_, _) =>
        {
            UpdateMarker();
            UpdateMasterVisuals();
        };
        SizeChanged += (_, _) =>
        {
            UpdateMarker();
            UpdateMasterVisuals();
        };
        MasterCanvas.SizeChanged += (_, _) => UpdateMasterVisuals();
    }

    /// <summary>水平偏移 -1..1（右为正，映射到 Red）。</summary>
    public double X
    {
        get => (double)GetValue(XProperty);
        set => SetValue(XProperty, value);
    }

    /// <summary>垂直偏移 -1..1（上为正，映射到 Blue）。</summary>
    public double Y
    {
        get => (double)GetValue(YProperty);
        set => SetValue(YProperty, value);
    }

    /// <summary>主增益 -1..1：上下拖动亮度，0 为中性。</summary>
    public double Master
    {
        get => (double)GetValue(MasterProperty);
        set => SetValue(MasterProperty, value);
    }

    /// <summary>重置命令；由页面绑定，用于同时重置该行 Master。</summary>
    public ICommand? ResetCommand
    {
        get => (ICommand?)GetValue(ResetCommandProperty);
        set => SetValue(ResetCommandProperty, value);
    }

    /// <summary>归零该色轮（X/Y 均为 0，即中心），并执行外部重置命令。</summary>
    public void Reset()
    {
        SetCurrentValue(XProperty, 0.0);
        SetCurrentValue(YProperty, 0.0);
        if (ResetCommand is { } command && command.CanExecute(null))
        {
            command.Execute(null);
        }
    }

    private static object CoercePosition(DependencyObject d, object baseValue)
    {
        double value = (double)baseValue;
        return double.IsFinite(value) ? Math.Clamp(value, -1.0, 1.0) : 0.0;
    }

    private static object CoerceMaster(DependencyObject d, object baseValue)
    {
        double value = (double)baseValue;
        return double.IsFinite(value) ? Math.Clamp(value, -1.0, 1.0) : 0.0;
    }

    private static void OnPositionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((ColorWheelPad)d).UpdateMarker();
    }

    private static void OnMasterChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((ColorWheelPad)d).UpdateMasterVisuals();
    }

    private (double CenterX, double CenterY, double Radius) GetGeometry()
    {
        double width = WheelImage.ActualWidth > 1 ? WheelImage.ActualWidth : WheelPixelSize;
        double height = WheelImage.ActualHeight > 1 ? WheelImage.ActualHeight : WheelPixelSize;
        double centerX = width / 2;
        double centerY = height / 2;
        double radius = Math.Max(1, Math.Min(width, height) / 2 - 2);
        return (centerX, centerY, radius);
    }

    private void UpdateMarker()
    {
        if (PointMarker is null || Overlay is null)
        {
            return;
        }

        (double centerX, double centerY, double radius) = GetGeometry();
        double left = centerX + X * radius - PointMarker.Width / 2;
        double top = centerY - Y * radius - PointMarker.Height / 2;
        Canvas.SetLeft(PointMarker, left);
        Canvas.SetTop(PointMarker, top);
    }

    private void WheelBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            Reset();
            e.Handled = true;
            return;
        }

        _dragging = true;
        WheelBorder.CaptureMouse();
        UpdateFromPoint(e.GetPosition(WheelImage));
        e.Handled = true;
    }

    private void WheelBorder_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        UpdateFromPoint(e.GetPosition(WheelImage));
        e.Handled = true;
    }

    private void WheelBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        WheelBorder.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void UpdateFromPoint(Point point)
    {
        (double centerX, double centerY, double radius) = GetGeometry();
        double x = Math.Clamp((point.X - centerX) / radius, -1.0, 1.0);
        double y = Math.Clamp(-(point.Y - centerY) / radius, -1.0, 1.0);

        // SetCurrentValue 保留外部 TwoWay 绑定
        SetCurrentValue(XProperty, x);
        SetCurrentValue(YProperty, y);
    }

    private void MasterStrip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            SetCurrentValue(MasterProperty, 0.0);
            e.Handled = true;
            return;
        }

        _masterDragging = true;
        MasterStrip.CaptureMouse();
        UpdateMasterFromPoint(e.GetPosition(MasterCanvas).Y);
        e.Handled = true;
    }

    private void MasterStrip_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_masterDragging || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        UpdateMasterFromPoint(e.GetPosition(MasterCanvas).Y);
        e.Handled = true;
    }

    private void MasterStrip_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_masterDragging)
        {
            return;
        }

        _masterDragging = false;
        MasterStrip.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void UpdateMasterFromPoint(double y)
    {
        double height = MasterCanvas.ActualHeight > 1 ? MasterCanvas.ActualHeight : 128;
        double t = 1.0 - Math.Clamp(y / height, 0.0, 1.0);
        double value = Math.Round(t * 2.0 - 1.0, 2, MidpointRounding.AwayFromZero);
        SetCurrentValue(MasterProperty, Math.Clamp(value, -1.0, 1.0));
    }

    private void UpdateMasterVisuals()
    {
        if (MasterThumb is null || MasterFillLine is null || MasterCenterTick is null ||
            MasterTrackLine is null || MasterCanvas is null)
        {
            return;
        }

        double width = MasterCanvas.ActualWidth > 1 ? MasterCanvas.ActualWidth : 10;
        double height = MasterCanvas.ActualHeight > 1 ? MasterCanvas.ActualHeight : 128;
        double centerX = width / 2;
        double centerY = height / 2;
        double t = (Master + 1.0) / 2.0;
        double thumbY = (1.0 - t) * height;
        double thumbHeight = MasterThumb.Height;
        double thumbWidth = MasterThumb.Width;

        Canvas.SetLeft(MasterThumb, centerX - thumbWidth / 2.0);
        Canvas.SetTop(MasterThumb, Math.Clamp(thumbY - thumbHeight / 2.0, 0.0, Math.Max(0.0, height - thumbHeight)));

        MasterTrackLine.X1 = centerX;
        MasterTrackLine.X2 = centerX;
        MasterTrackLine.Y1 = 0;
        MasterTrackLine.Y2 = height;

        MasterFillLine.X1 = centerX;
        MasterFillLine.X2 = centerX;
        MasterFillLine.Y1 = centerY;
        MasterFillLine.Y2 = thumbY;

        MasterCenterTick.X1 = Math.Max(0, centerX - 4);
        MasterCenterTick.X2 = Math.Min(width, centerX + 4);
        MasterCenterTick.Y1 = centerY;
        MasterCenterTick.Y2 = centerY;
    }

    private static BitmapSource CreateWheelBitmap(int size)
    {
        var pixels = new byte[size * size * 4];
        double center = size / 2.0;
        double radius = center - 1.0;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                double dx = (x + 0.5 - center) / radius;
                double dy = (y + 0.5 - center) / radius;
                double distance = Math.Sqrt(dx * dx + dy * dy);
                int offset = (y * size + x) * 4;

                if (distance > 1.0)
                {
                    // 圆外透明
                    pixels[offset + 3] = 0;
                    continue;
                }

                double hue = Math.Atan2(dy, dx) * 180.0 / Math.PI;
                if (hue < 0)
                {
                    hue += 360.0;
                }

                double saturation = Math.Clamp(distance, 0.0, 1.0);
                (byte r, byte g, byte b) = HsvToRgb(hue, saturation, 1.0);

                // 边缘 2px 做柔和抗锯齿
                double alpha = distance > 0.97 ? (1.0 - distance) / 0.03 : 1.0;
                pixels[offset] = b;
                pixels[offset + 1] = g;
                pixels[offset + 2] = r;
                pixels[offset + 3] = (byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255, MidpointRounding.AwayFromZero);
            }
        }

        var bitmap = new WriteableBitmap(size, size, 96, 96, PixelFormats.Bgra32, null);
        bitmap.WritePixels(new Int32Rect(0, 0, size, size), pixels, size * 4, 0);
        bitmap.Freeze();
        return bitmap;
    }

    private static (byte R, byte G, byte B) HsvToRgb(double hue, double saturation, double value)
    {
        double c = value * saturation;
        double h = hue / 60.0;
        double x = c * (1 - Math.Abs(h % 2 - 1));
        double m = value - c;

        (double r, double g, double b) = h switch
        {
            >= 0 and < 1 => (c, x, 0d),
            >= 1 and < 2 => (x, c, 0d),
            >= 2 and < 3 => (0d, c, x),
            >= 3 and < 4 => (0d, x, c),
            >= 4 and < 5 => (x, 0d, c),
            _ => (c, 0d, x)
        };

        return (
            (byte)Math.Round(Math.Clamp(r + m, 0, 1) * 255, MidpointRounding.AwayFromZero),
            (byte)Math.Round(Math.Clamp(g + m, 0, 1) * 255, MidpointRounding.AwayFromZero),
            (byte)Math.Round(Math.Clamp(b + m, 0, 1) * 255, MidpointRounding.AwayFromZero));
    }
}
