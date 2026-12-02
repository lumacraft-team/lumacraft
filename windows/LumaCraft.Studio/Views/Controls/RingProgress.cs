using System.Windows;
using System.Windows.Media;

namespace LumaCraft.Studio.Views.Controls;

/// <summary>
/// 环形进度（模型下载）。手写 OnRender 绘制圆弧，避免引入图表/控件库。
/// 100% 时画整圆，避免 ArcTo 起点终点重合导致缺角。
/// </summary>
public sealed class RingProgress : FrameworkElement
{
    private static readonly Brush DefaultTrack = Freeze(new SolidColorBrush(Color.FromRgb(0x22, 0x2A, 0x38)));
    private static readonly Brush DefaultProgress = Freeze(new SolidColorBrush(Color.FromRgb(0x22, 0xD3, 0xEE)));

    public static readonly DependencyProperty PercentProperty = DependencyProperty.Register(
        nameof(Percent),
        typeof(double),
        typeof(RingProgress),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush),
        typeof(Brush),
        typeof(RingProgress),
        new FrameworkPropertyMetadata(DefaultTrack, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ProgressBrushProperty = DependencyProperty.Register(
        nameof(ProgressBrush),
        typeof(Brush),
        typeof(RingProgress),
        new FrameworkPropertyMetadata(DefaultProgress, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(
        nameof(Thickness),
        typeof(double),
        typeof(RingProgress),
        new FrameworkPropertyMetadata(5.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShowTrackProperty = DependencyProperty.Register(
        nameof(ShowTrack),
        typeof(bool),
        typeof(RingProgress),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>进度 0..100。</summary>
    public double Percent
    {
        get => (double)GetValue(PercentProperty);
        set => SetValue(PercentProperty, value);
    }

    public Brush TrackBrush
    {
        get => (Brush)GetValue(TrackBrushProperty);
        set => SetValue(TrackBrushProperty, value);
    }

    public Brush ProgressBrush
    {
        get => (Brush)GetValue(ProgressBrushProperty);
        set => SetValue(ProgressBrushProperty, value);
    }

    public double Thickness
    {
        get => (double)GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    public bool ShowTrack
    {
        get => (bool)GetValue(ShowTrackProperty);
        set => SetValue(ShowTrackProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        double size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 6)
        {
            return;
        }

        double thickness = Thickness;
        if (!double.IsFinite(thickness) || thickness <= 0)
        {
            thickness = 5;
        }

        thickness = Math.Min(thickness, size / 2 - 1);
        double radius = (size - thickness) / 2;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);

        if (ShowTrack && TrackBrush is not null)
        {
            drawingContext.DrawEllipse(null, new Pen(TrackBrush, thickness), center, radius, radius);
        }

        double fraction = Math.Clamp(Percent / 100.0, 0, 1);
        if (fraction <= 0.0001 || ProgressBrush is null)
        {
            return;
        }

        if (fraction >= 0.9999)
        {
            var fullPen = new Pen(ProgressBrush, thickness)
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round
            };
            drawingContext.DrawEllipse(null, fullPen, center, radius, radius);
            return;
        }

        double sweep = fraction * 360;
        Point start = PointOnCircle(center, radius, -90);
        Point end = PointOnCircle(center, radius, -90 + sweep);

        var geometry = new StreamGeometry();
        using (StreamGeometryContext context = geometry.Open())
        {
            context.BeginFigure(start, isFilled: false, isClosed: false);
            context.ArcTo(
                end,
                new Size(radius, radius),
                0,
                isLargeArc: sweep > 180,
                SweepDirection.Clockwise,
                isStroked: true,
                isSmoothJoin: false);
        }

        geometry.Freeze();
        var pen = new Pen(ProgressBrush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        drawingContext.DrawGeometry(null, pen, geometry);
    }

    private static Point PointOnCircle(Point center, double radius, double angleDegrees)
    {
        double radians = angleDegrees * Math.PI / 180.0;
        return new Point(
            center.X + radius * Math.Cos(radians),
            center.Y + radius * Math.Sin(radians));
    }

    private static Brush Freeze(Brush brush)
    {
        if (brush.CanFreeze)
        {
            brush.Freeze();
        }

        return brush;
    }
}
