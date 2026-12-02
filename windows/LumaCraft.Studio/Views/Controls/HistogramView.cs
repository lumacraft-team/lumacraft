using System.Windows;
using System.Windows.Media;
using LumaCraft.Core.Grading;

namespace LumaCraft.Studio.Views.Controls;

/// <summary>
/// 紧凑直方图：RGB 填充 + 亮度轮廓，数据来自 <see cref="Scopes.Histogram"/>。
///
/// 使用依赖属性接收 Token 画笔（页面用 DynamicResource 绑定），主题切换时自动重绘，
/// 不在控件内硬编码任何主题颜色。
/// </summary>
public sealed class HistogramView : FrameworkElement
{
    public static readonly DependencyProperty HistogramProperty = DependencyProperty.Register(
        nameof(Histogram),
        typeof(HistogramData),
        typeof(HistogramView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        nameof(GridBrush),
        typeof(Brush),
        typeof(HistogramView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LumaBrushProperty = DependencyProperty.Register(
        nameof(LumaBrush),
        typeof(Brush),
        typeof(HistogramView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RedBrushProperty = DependencyProperty.Register(
        nameof(RedBrush),
        typeof(Brush),
        typeof(HistogramView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GreenBrushProperty = DependencyProperty.Register(
        nameof(GreenBrush),
        typeof(Brush),
        typeof(HistogramView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BlueBrushProperty = DependencyProperty.Register(
        nameof(BlueBrush),
        typeof(Brush),
        typeof(HistogramView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public HistogramData? Histogram
    {
        get => (HistogramData?)GetValue(HistogramProperty);
        set => SetValue(HistogramProperty, value);
    }

    public Brush? GridBrush
    {
        get => (Brush?)GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public Brush? LumaBrush
    {
        get => (Brush?)GetValue(LumaBrushProperty);
        set => SetValue(LumaBrushProperty, value);
    }

    public Brush? RedBrush
    {
        get => (Brush?)GetValue(RedBrushProperty);
        set => SetValue(RedBrushProperty, value);
    }

    public Brush? GreenBrush
    {
        get => (Brush?)GetValue(GreenBrushProperty);
        set => SetValue(GreenBrushProperty, value);
    }

    public Brush? BlueBrush
    {
        get => (Brush?)GetValue(BlueBrushProperty);
        set => SetValue(BlueBrushProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        double width = ActualWidth;
        double height = ActualHeight;
        if (width < 4 || height < 4)
        {
            return;
        }

        var gridPen = new Pen(GridBrush ?? Brushes.Transparent, 1);
        for (int i = 1; i < 4; i++)
        {
            double x = width * i / 4.0;
            double y = height * i / 4.0;
            drawingContext.DrawLine(gridPen, new Point(x, 0), new Point(x, height));
            drawingContext.DrawLine(gridPen, new Point(0, y), new Point(width, y));
        }

        HistogramData? histogram = Histogram;
        if (histogram is null || !histogram.Validate())
        {
            return;
        }

        int max = 1;
        for (int i = 0; i < HistogramData.Size; i++)
        {
            max = Math.Max(max, histogram.Luma[i]);
            max = Math.Max(max, histogram.Red[i]);
            max = Math.Max(max, histogram.Green[i]);
            max = Math.Max(max, histogram.Blue[i]);
        }

        double scale = Math.Log(1 + max);
        DrawChannel(drawingContext, histogram.Red, RedBrush, 0.45, width, height, scale);
        DrawChannel(drawingContext, histogram.Green, GreenBrush, 0.45, width, height, scale);
        DrawChannel(drawingContext, histogram.Blue, BlueBrush, 0.45, width, height, scale);
        DrawLuma(drawingContext, histogram.Luma, LumaBrush ?? Brushes.Transparent, width, height, scale);
    }

    private static void DrawChannel(
        DrawingContext drawingContext,
        int[] bins,
        Brush? brush,
        double opacity,
        double width,
        double height,
        double scale)
    {
        if (brush is null)
        {
            return;
        }

        var geometry = new StreamGeometry();
        using (StreamGeometryContext context = geometry.Open())
        {
            context.BeginFigure(new Point(0, height), isFilled: true, isClosed: true);
            for (int i = 0; i < HistogramData.Size; i++)
            {
                double x = width * i / (HistogramData.Size - 1.0);
                double y = height - Math.Log(1 + bins[i]) / scale * (height - 2);
                context.LineTo(new Point(x, y), isStroked: false, isSmoothJoin: false);
            }

            context.LineTo(new Point(width, height), isStroked: false, isSmoothJoin: false);
        }

        geometry.Freeze();
        drawingContext.PushOpacity(opacity);
        drawingContext.DrawGeometry(brush, null, geometry);
        drawingContext.Pop();
    }

    private static void DrawLuma(
        DrawingContext drawingContext,
        int[] bins,
        Brush brush,
        double width,
        double height,
        double scale)
    {
        var geometry = new StreamGeometry();
        using (StreamGeometryContext context = geometry.Open())
        {
            for (int i = 0; i < HistogramData.Size; i++)
            {
                double x = width * i / (HistogramData.Size - 1.0);
                double y = height - Math.Log(1 + bins[i]) / scale * (height - 2);
                if (i == 0)
                {
                    context.BeginFigure(new Point(x, y), isFilled: false, isClosed: false);
                }
                else
                {
                    context.LineTo(new Point(x, y), isStroked: true, isSmoothJoin: true);
                }
            }
        }

        geometry.Freeze();
        drawingContext.DrawGeometry(null, new Pen(brush, 1.2), geometry);
    }
}
