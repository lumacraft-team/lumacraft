using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LumaCraft.Core.Grading;

namespace LumaCraft.Studio.Views.Controls;

/// <summary>
/// 单调曲线编辑器：网格 + 参考对角线 + 曲线 + 控制点。
///
/// 交互（与 docs/manual-grading.md 第 4 节一致）：
/// - 左键空白处添加控制点；
/// - 左键拖动控制点（端点只能上下移动，中间点 x 被相邻点夹住）；
/// - 右键删除中间控制点（端点不可删），始终至少保留 2 个点。
///
/// <see cref="PointsText"/> 为双向依赖属性，格式 "x,y;x,y"（0..1）；
/// 通道页签（Luma/R/G/B）由外部页面提供，本控件只编辑一条曲线。
/// 绘制颜色全部来自外部绑定的 Token 画笔，明暗主题安全。
/// </summary>
public partial class CurveEditor : UserControl
{
    private const double PlotPadding = 14;
    private const double HitRadius = 10;

    public static readonly DependencyProperty PointsTextProperty = DependencyProperty.Register(
        nameof(PointsText),
        typeof(string),
        typeof(CurveEditor),
        new FrameworkPropertyMetadata(
            "0,0;0.5,0.55;1,1",
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnPointsTextChanged));

    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        nameof(GridBrush),
        typeof(Brush),
        typeof(CurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ReferenceBrushProperty = DependencyProperty.Register(
        nameof(ReferenceBrush),
        typeof(Brush),
        typeof(CurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CurveBrushProperty = DependencyProperty.Register(
        nameof(CurveBrush),
        typeof(Brush),
        typeof(CurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PointBrushProperty = DependencyProperty.Register(
        nameof(PointBrush),
        typeof(Brush),
        typeof(CurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>原图（调色前）该通道的 256 桶直方图，用于给横轴输入值提供参考。</summary>
    public static readonly DependencyProperty HistogramProperty = DependencyProperty.Register(
        nameof(Histogram),
        typeof(int[]),
        typeof(CurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty HistogramBrushProperty = DependencyProperty.Register(
        nameof(HistogramBrush),
        typeof(Brush),
        typeof(CurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty XAxisMaxProperty = DependencyProperty.Register(
        nameof(XAxisMax),
        typeof(double),
        typeof(CurveEditor),
        new FrameworkPropertyMetadata(255.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty YAxisMaxProperty = DependencyProperty.Register(
        nameof(YAxisMax),
        typeof(double),
        typeof(CurveEditor),
        new FrameworkPropertyMetadata(255.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty XAxisSuffixProperty = DependencyProperty.Register(
        nameof(XAxisSuffix),
        typeof(string),
        typeof(CurveEditor),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty YAxisSuffixProperty = DependencyProperty.Register(
        nameof(YAxisSuffix),
        typeof(string),
        typeof(CurveEditor),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Hue vs Sat 等因数曲线的中性参考线是水平 y=0.5，而不是对角线。</summary>
    public static readonly DependencyProperty ReferenceHorizontalProperty = DependencyProperty.Register(
        nameof(ReferenceHorizontal),
        typeof(bool),
        typeof(CurveEditor),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>坐标刻度文字画笔；曲线区固定白底时使用深灰以保证可读性。</summary>
    public static readonly DependencyProperty AxisBrushProperty = DependencyProperty.Register(
        nameof(AxisBrush),
        typeof(Brush),
        typeof(CurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>当前曲线模式（Luma/Red/.../HueVsHue）。切换时强制刷新 PointsText 绑定，
    /// 避免目标值未回写导致把上一条曲线带到新通道。</summary>
    public static readonly DependencyProperty ModeKeyProperty = DependencyProperty.Register(
        nameof(ModeKey),
        typeof(string),
        typeof(CurveEditor),
        new PropertyMetadata(string.Empty, OnModeKeyChanged));

    public static readonly DependencyProperty GradientStripBrushProperty = DependencyProperty.Register(
        nameof(GradientStripBrush),
        typeof(Brush),
        typeof(CurveEditor),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowGradientStripProperty = DependencyProperty.Register(
        nameof(ShowGradientStrip),
        typeof(bool),
        typeof(CurveEditor),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    private readonly List<CurvePoint> _points =
    [
        new CurvePoint(0f, 0f),
        new CurvePoint(0.5f, 0.55f),
        new CurvePoint(1f, 1f)
    ];

    private Curve _curve = Curve.FromPairs((0f, 0f), (0.5f, 0.55f), (1f, 1f));
    private int _dragIndex = -1;
    private bool _updatingText;

    public CurveEditor()
    {
        InitializeComponent();
        Loaded += (_, _) => ApplyPointsText(PointsText);
        LostMouseCapture += Editor_LostMouseCapture;
    }

    /// <summary>控制点文本 "x,y;x,y"（双向）。</summary>
    public string PointsText
    {
        get => (string)GetValue(PointsTextProperty);
        set => SetValue(PointsTextProperty, value);
    }

    public Brush? GridBrush
    {
        get => (Brush?)GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public Brush? ReferenceBrush
    {
        get => (Brush?)GetValue(ReferenceBrushProperty);
        set => SetValue(ReferenceBrushProperty, value);
    }

    public Brush? CurveBrush
    {
        get => (Brush?)GetValue(CurveBrushProperty);
        set => SetValue(CurveBrushProperty, value);
    }

    public Brush? PointBrush
    {
        get => (Brush?)GetValue(PointBrushProperty);
        set => SetValue(PointBrushProperty, value);
    }

    public int[]? Histogram
    {
        get => (int[]?)GetValue(HistogramProperty);
        set => SetValue(HistogramProperty, value);
    }

    public Brush? HistogramBrush
    {
        get => (Brush?)GetValue(HistogramBrushProperty);
        set => SetValue(HistogramBrushProperty, value);
    }

    public double XAxisMax
    {
        get => (double)GetValue(XAxisMaxProperty);
        set => SetValue(XAxisMaxProperty, value);
    }

    public double YAxisMax
    {
        get => (double)GetValue(YAxisMaxProperty);
        set => SetValue(YAxisMaxProperty, value);
    }

    public string XAxisSuffix
    {
        get => (string)GetValue(XAxisSuffixProperty);
        set => SetValue(XAxisSuffixProperty, value);
    }

    public string YAxisSuffix
    {
        get => (string)GetValue(YAxisSuffixProperty);
        set => SetValue(YAxisSuffixProperty, value);
    }

    public bool ReferenceHorizontal
    {
        get => (bool)GetValue(ReferenceHorizontalProperty);
        set => SetValue(ReferenceHorizontalProperty, value);
    }

    public Brush? AxisBrush
    {
        get => (Brush?)GetValue(AxisBrushProperty);
        set => SetValue(AxisBrushProperty, value);
    }

    public string ModeKey
    {
        get => (string)GetValue(ModeKeyProperty);
        set => SetValue(ModeKeyProperty, value);
    }

    public Brush? GradientStripBrush
    {
        get => (Brush?)GetValue(GradientStripBrushProperty);
        set => SetValue(GradientStripBrushProperty, value);
    }

    public bool ShowGradientStrip
    {
        get => (bool)GetValue(ShowGradientStripProperty);
        set => SetValue(ShowGradientStripProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= PlotPadding * 2 || height <= PlotPadding * 2)
        {
            return;
        }

        double plotWidth = width - PlotPadding * 2;
        double plotHeight = height - PlotPadding * 2;

        DrawHistogram(drawingContext, width, height, plotWidth, plotHeight);
        DrawGradientStrip(drawingContext, width, height, plotWidth, plotHeight);

        Brush gridBrush = GridBrush ?? Brushes.Transparent;
        var gridPen = new Pen(gridBrush, 1);
        for (int i = 0; i <= 4; i++)
        {
            double fraction = i / 4.0;
            double x = PlotPadding + plotWidth * fraction;
            double y = PlotPadding + plotHeight * fraction;
            drawingContext.DrawLine(gridPen, new Point(x, PlotPadding), new Point(x, height - PlotPadding));
            drawingContext.DrawLine(gridPen, new Point(PlotPadding, y), new Point(width - PlotPadding, y));
        }

        Brush referenceBrush = ReferenceBrush ?? Brushes.Transparent;
        var referencePen = new Pen(referenceBrush, 1) { DashStyle = DashStyles.Dash };
        if (ReferenceHorizontal)
        {
            double centerY = PlotPadding + plotHeight / 2;
            drawingContext.DrawLine(
                referencePen,
                new Point(PlotPadding, centerY),
                new Point(width - PlotPadding, centerY));
        }
        else
        {
            drawingContext.DrawLine(
                referencePen,
                new Point(PlotPadding, height - PlotPadding),
                new Point(width - PlotPadding, PlotPadding));
        }

        Brush curveBrush = CurveBrush ?? Brushes.Transparent;
        var curvePen = new Pen(curveBrush, 2) { LineJoin = PenLineJoin.Round };
        var geometry = new StreamGeometry();
        using (StreamGeometryContext context = geometry.Open())
        {
            const int Samples = 160;
            for (int i = 0; i <= Samples; i++)
            {
                float x = i / (float)Samples;
                float y = _curve.Sample(x);
                Point point = ToScreen(x, y, width, height);
                if (i == 0)
                {
                    context.BeginFigure(point, isFilled: false, isClosed: false);
                }
                else
                {
                    context.LineTo(point, isStroked: true, isSmoothJoin: true);
                }
            }
        }

        geometry.Freeze();
        drawingContext.DrawGeometry(null, curvePen, geometry);

        Brush pointBrush = PointBrush ?? Brushes.Transparent;
        var pointPen = new Pen(gridBrush, 1.5);
        foreach (CurvePoint point in _points)
        {
            Point screen = ToScreen(point.X, point.Y, width, height);
            drawingContext.DrawEllipse(pointBrush, pointPen, screen, 4.5, 4.5);
        }

        DrawAxisLabels(drawingContext, width, height, AxisBrush ?? gridBrush);
    }

    /// <summary>HSL 曲线：在横轴底部叠一条色带，直观显示 0–360° 色相或亮度/饱和度映射。</summary>
    private void DrawGradientStrip(
        DrawingContext drawingContext,
        double width,
        double height,
        double plotWidth,
        double plotHeight)
    {
        if (!ShowGradientStrip || GradientStripBrush is not { } brush)
        {
            return;
        }

        double stripHeight = 8;
        double bottom = height - PlotPadding - stripHeight;
        var rect = new Rect(PlotPadding, bottom, plotWidth, stripHeight);
        drawingContext.DrawRoundedRectangle(brush, null, rect, 2, 2);
    }

    /// <summary>原图直方图作为曲线背景：横轴就是原图输入值，纵轴为输出值。</summary>
    private void DrawHistogram(
        DrawingContext drawingContext,
        double width,
        double height,
        double plotWidth,
        double plotHeight)
    {
        int[]? histogram = Histogram;
        if (histogram is not { Length: HistogramData.Size })
        {
            return;
        }

        int max = 0;
        foreach (int value in histogram)
        {
            if (value > max)
            {
                max = value;
            }
        }

        if (max <= 0)
        {
            return;
        }

        Brush brush = HistogramBrush ?? Brushes.Transparent;
        double bottom = height - PlotPadding;
        var geometry = new StreamGeometry();
        using (StreamGeometryContext context = geometry.Open())
        {
            context.BeginFigure(new Point(PlotPadding, bottom), isFilled: true, isClosed: true);
            for (int i = 0; i < HistogramData.Size; i++)
            {
                double x = PlotPadding + plotWidth * i / (HistogramData.Size - 1.0);
                double value = plotHeight * histogram[i] / max;
                context.LineTo(new Point(x, bottom - value), isStroked: false, isSmoothJoin: false);
            }

            context.LineTo(new Point(width - PlotPadding, bottom), isStroked: false, isSmoothJoin: false);
        }

        geometry.Freeze();
        drawingContext.PushOpacity(0.42);
        drawingContext.DrawGeometry(brush, null, geometry);
        drawingContext.Pop();
    }

    private void DrawAxisLabels(
        DrawingContext drawingContext,
        double width,
        double height,
        Brush brush)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var typeface = new Typeface(
            new FontFamily("Microsoft YaHei UI"),
            FontStyles.Normal,
            FontWeights.Normal,
            FontStretches.Normal);

        FormattedText Create(string text)
        {
            return new FormattedText(
                text,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                9,
                brush,
                dpi);
        }

        void DrawAt(FormattedText text, double x, double y)
        {
            drawingContext.DrawText(text, new Point(x, y));
        }

        double xMax = Math.Max(1, XAxisMax);
        double yMax = Math.Max(1, YAxisMax);
        string xSuffix = XAxisSuffix ?? string.Empty;
        string ySuffix = YAxisSuffix ?? string.Empty;

        string Format(double value, string suffix) =>
            value.ToString("0", CultureInfo.CurrentUICulture) + suffix;

        double bottomLabelY = height - PlotPadding + 2;
        DrawAt(Create(Format(0, xSuffix)), PlotPadding, bottomLabelY);

        FormattedText xMiddle = Create(Format(xMax / 2, xSuffix));
        DrawAt(
            xMiddle,
            PlotPadding + (width - PlotPadding * 2 - xMiddle.Width) / 2,
            bottomLabelY);

        FormattedText xMaxLabel = Create(Format(xMax, xSuffix));
        DrawAt(xMaxLabel, width - PlotPadding - xMaxLabel.Width, bottomLabelY);

        // 左轴：输出值；Hue vs Hue 为色相 0–360°，其余为 0–100%。
        DrawAt(Create(Format(yMax, ySuffix)), 0, PlotPadding - 11);
        DrawAt(Create(Format(0, ySuffix)), 0, height - PlotPadding - 10);
    }

    private static void OnPointsTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var editor = (CurveEditor)d;
        if (!editor._updatingText)
        {
            editor.ApplyPointsText(e.NewValue as string);
        }
    }

    private static void OnModeKeyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var editor = (CurveEditor)d;
        // 切换曲线模式时，绑定更新可能比 ToggleButton 晚一拍；强制拉取新通道的文本，
        // 并丢弃编辑器里尚未回写的旧控制点。
        editor.Dispatcher.BeginInvoke(
            DispatcherPriority.DataBind,
            new Action(() =>
            {
                editor.GetBindingExpression(PointsTextProperty)?.UpdateTarget();
                editor.ApplyPointsText(editor.PointsText);
            }));
    }

    private void ApplyPointsText(string? text)
    {
        if (!CurveText.TryParse(text, out Curve curve, out _))
        {
            // 外部非法文本不破坏当前编辑状态
            return;
        }

        _points.Clear();
        _points.AddRange(curve.ControlPoints);
        _curve = curve;
        InvalidateVisual();
    }

    private void PublishPoints()
    {
        try
        {
            _curve = Curve.Create(_points);
        }
        catch (ArgumentException)
        {
            return;
        }

        _updatingText = true;
        try
        {
            SetCurrentValue(PointsTextProperty, CurveText.Format(_points));
            // SetCurrentValue 保留绑定，但 TwoWay 绑定不一定立即回写 ViewModel；
            // 显式 UpdateSource，避免切换通道时把旧曲线带到新通道。
            GetBindingExpression(PointsTextProperty)?.UpdateSource();
        }
        finally
        {
            _updatingText = false;
        }

        InvalidateVisual();
    }

    private Point ToScreen(float x, float y, double width, double height)
    {
        double plotWidth = width - PlotPadding * 2;
        double plotHeight = height - PlotPadding * 2;
        return new Point(
            PlotPadding + Math.Clamp(x, 0f, 1f) * plotWidth,
            PlotPadding + (1 - Math.Clamp(y, 0f, 1f)) * plotHeight);
    }

    private (double X, double Y) ToNormalized(Point point, double width, double height)
    {
        double plotWidth = Math.Max(1, width - PlotPadding * 2);
        double plotHeight = Math.Max(1, height - PlotPadding * 2);
        double x = Math.Clamp((point.X - PlotPadding) / plotWidth, 0, 1);
        double y = Math.Clamp(1 - (point.Y - PlotPadding) / plotHeight, 0, 1);
        return (x, y);
    }

    private int FindPoint(Point point, double width, double height)
    {
        int best = -1;
        double bestDistance = HitRadius;
        for (int i = 0; i < _points.Count; i++)
        {
            Point screen = ToScreen(_points[i].X, _points[i].Y, width, height);
            double distance = (screen - point).Length;
            if (distance <= bestDistance)
            {
                bestDistance = distance;
                best = i;
            }
        }

        return best;
    }

    private void Editor_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        double width = ActualWidth;
        double height = ActualHeight;
        Point position = e.GetPosition(this);
        int hit = FindPoint(position, width, height);

        if (hit >= 0)
        {
            _dragIndex = hit;
            CaptureMouse();
            e.Handled = true;
            return;
        }

        if (_points.Count >= Curve.MaxPoints)
        {
            return;
        }

        (double x, double y) = ToNormalized(position, width, height);
        int index = _points.FindIndex(point => point.X > x);
        if (index < 0)
        {
            index = _points.Count;
        }

        if (index == 0)
        {
            x = 0;
        }
        else if (index == _points.Count)
        {
            x = 1;
        }

        double previousX = index > 0 ? _points[index - 1].X : 0;
        double nextX = index < _points.Count ? _points[index].X : 1;
        if (x <= previousX + 0.001 || x >= nextX - 0.001)
        {
            return;
        }

        _points.Insert(index, new CurvePoint((float)x, (float)y));
        _dragIndex = index;
        PublishPoints();
        CaptureMouse();
        e.Handled = true;
    }

    private void Editor_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragIndex < 0 || _dragIndex >= _points.Count || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        double width = ActualWidth;
        double height = ActualHeight;
        (double x, double y) = ToNormalized(e.GetPosition(this), width, height);

        double finalX;
        if (_dragIndex == 0)
        {
            finalX = 0;
        }
        else if (_dragIndex == _points.Count - 1)
        {
            finalX = 1;
        }
        else
        {
            double previousX = _points[_dragIndex - 1].X + 0.001;
            double nextX = _points[_dragIndex + 1].X - 0.001;
            finalX = Math.Clamp(x, previousX, Math.Max(previousX, nextX));
        }

        _points[_dragIndex] = new CurvePoint((float)finalX, (float)y);
        PublishPoints();
        e.Handled = true;
    }

    private void Editor_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragIndex < 0)
        {
            return;
        }

        _dragIndex = -1;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    private void Editor_LostMouseCapture(object sender, MouseEventArgs e)
    {
        _dragIndex = -1;
    }

    private void Editor_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        Point position = e.GetPosition(this);
        int hit = FindPoint(position, ActualWidth, ActualHeight);
        if (hit <= 0 || hit >= _points.Count - 1 || _points.Count <= Curve.MinPoints)
        {
            e.Handled = true;
            return;
        }

        _points.RemoveAt(hit);
        _dragIndex = -1;
        PublishPoints();
        e.Handled = true;
    }
}
