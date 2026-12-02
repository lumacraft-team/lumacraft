using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using LumaCraft.Studio.Services;
using LumaCraft.Studio.Workflow;

namespace LumaCraft.Studio.Views.Controls;

/// <summary>
/// 工作流连线层：用 OnRender 直接绘制三次贝塞尔曲线与箭头。
///
/// 为什么不用 XAML 绑定：连线端点依赖两个节点的实时位置，且需要“拖动中的临时连线”
/// 与非法红线的即时反馈；集中在一个 DrawingContext 中绘制最简单、性能也稳定。
/// 该元素位于缩放/平移画布内部，因此坐标一律用世界坐标。
///
/// 主题：画笔全部来自 ThemeService 的 Token.* 资源，并在主题切换时重建，
/// 浅色主题使用深青/深紫连线，深色主题使用亮青/亮紫，避免固定深色资源。
/// </summary>
public sealed class BezierEdgeLayer : FrameworkElement
{
    private string _themeId = string.Empty;
    private Pen? _edgePen;
    private Pen? _edgeGlowPen;
    private Pen? _selectedPen;
    private Pen? _selectedGlowPen;
    private Pen? _pendingPen;
    private Pen? _invalidPen;
    private Brush? _arrowBrush;
    private Brush? _sourceDotBrush;
    private Brush? _accentBrush;
    private Brush? _dangerBrush;

    private WorkflowCanvasViewModel? _viewModel;
    private PendingConnection? _pending;
    private readonly HashSet<WorkflowNodeViewModel> _trackedNodes = new();

    public BezierEdgeLayer()
    {
        DataContextChanged += (_, e) => Attach(e.NewValue as WorkflowCanvasViewModel);
        ThemeService.ThemeChanged += _ =>
        {
            _themeId = string.Empty;
            InvalidateVisual();
        };
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        WorkflowCanvasViewModel? viewModel = _viewModel;
        if (viewModel is null)
        {
            return;
        }

        EnsureThemeResources();
        var byId = new Dictionary<string, WorkflowNodeViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (WorkflowNodeViewModel node in viewModel.Nodes)
        {
            byId[node.Id] = node;
        }

        // 先画普通连线，再画选中连线，保证选中高亮不被覆盖
        foreach (WorkflowEdgeViewModel edge in viewModel.Edges)
        {
            if (ReferenceEquals(edge, viewModel.SelectedEdge))
            {
                continue;
            }

            if (TryGetPoints(byId, edge, out Point start, out Point end))
            {
                DrawEdge(drawingContext, start, end, selected: false);
            }
        }

        WorkflowEdgeViewModel? selected = viewModel.SelectedEdge;
        if (selected is not null &&
            byId.ContainsKey(selected.From) &&
            byId.ContainsKey(selected.To))
        {
            Point start = OutputPoint(byId[selected.From]);
            Point end = InputPoint(byId[selected.To]);
            DrawEdge(drawingContext, start, end, selected: true);
        }

        PendingConnection? pending = _pending;
        if (pending is not null && byId.TryGetValue(pending.FromId, out WorkflowNodeViewModel? source))
        {
            Point start = OutputPoint(source);
            var end = new Point(pending.X, pending.Y);
            (Point control1, Point control2) = ControlPoints(start, end);
            Pen pen = pending.IsInvalid ? _invalidPen! : _pendingPen!;
            DrawBezier(drawingContext, start, control1, control2, end, pen);
            Brush endpointBrush = pending.IsInvalid ? _dangerBrush! : _accentBrush!;
            drawingContext.DrawEllipse(
                endpointBrush,
                null,
                end,
                pending.IsInvalid ? 5 : 3.5,
                pending.IsInvalid ? 5 : 3.5);
        }
    }

    /// <summary>
    /// 命中测试（世界坐标）：返回距离点在容差内、且最靠近顶层的连线。
    /// 供画布点击选线 / Delete 删除连线使用。
    /// </summary>
    public WorkflowEdgeViewModel? HitTest(Point worldPoint, double tolerance)
    {
        WorkflowCanvasViewModel? viewModel = _viewModel;
        if (viewModel is null)
        {
            return null;
        }

        var byId = new Dictionary<string, WorkflowNodeViewModel>(StringComparer.OrdinalIgnoreCase);
        foreach (WorkflowNodeViewModel node in viewModel.Nodes)
        {
            byId[node.Id] = node;
        }

        double best = double.MaxValue;
        WorkflowEdgeViewModel? found = null;
        for (int i = viewModel.Edges.Count - 1; i >= 0; i--)
        {
            WorkflowEdgeViewModel edge = viewModel.Edges[i];
            if (!TryGetPoints(byId, edge, out Point start, out Point end))
            {
                continue;
            }

            (Point c1, Point c2) = ControlPoints(start, end);
            double distance = DistanceToBezier(worldPoint, start, c1, c2, end);
            if (distance <= tolerance && distance < best)
            {
                best = distance;
                found = edge;
            }
        }

        return found;
    }

    private void DrawEdge(DrawingContext drawingContext, Point start, Point end, bool selected)
    {
        (Point control1, Point control2) = ControlPoints(start, end);

        if (selected)
        {
            DrawBezier(drawingContext, start, control1, control2, end, _selectedGlowPen!);
            DrawBezier(drawingContext, start, control1, control2, end, _selectedPen!);
            DrawArrow(drawingContext, control2, end, _accentBrush!, 9.5);
        }
        else
        {
            DrawBezier(drawingContext, start, control1, control2, end, _edgeGlowPen!);
            DrawBezier(drawingContext, start, control1, control2, end, _edgePen!);
            DrawArrow(drawingContext, control2, end, _arrowBrush!, 8);
        }

        drawingContext.DrawEllipse(
            selected ? _accentBrush : _sourceDotBrush,
            null,
            start,
            selected ? 3.4 : 2.4,
            selected ? 3.4 : 2.4);
    }

    private void Attach(WorkflowCanvasViewModel? viewModel)
    {
        Detach();
        _viewModel = viewModel;
        if (viewModel is null)
        {
            return;
        }

        viewModel.Nodes.CollectionChanged += OnStructureChanged;
        viewModel.Edges.CollectionChanged += OnStructureChanged;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        HookNodes(viewModel);
        HookPending(viewModel.Pending);
        InvalidateVisual();
    }

    private void Detach()
    {
        if (_viewModel is not null)
        {
            _viewModel.Nodes.CollectionChanged -= OnStructureChanged;
            _viewModel.Edges.CollectionChanged -= OnStructureChanged;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        foreach (WorkflowNodeViewModel node in _trackedNodes)
        {
            node.PropertyChanged -= OnNodePropertyChanged;
        }

        _trackedNodes.Clear();
        HookPending(null);
        _viewModel = null;
    }

    private void OnStructureChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            HookNodes(_viewModel);
        }

        InvalidateVisual();
    }

    private void HookNodes(WorkflowCanvasViewModel viewModel)
    {
        foreach (WorkflowNodeViewModel node in _trackedNodes)
        {
            node.PropertyChanged -= OnNodePropertyChanged;
        }

        _trackedNodes.Clear();
        foreach (WorkflowNodeViewModel node in viewModel.Nodes)
        {
            node.PropertyChanged += OnNodePropertyChanged;
            _trackedNodes.Add(node);
        }
    }

    private void OnNodePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkflowNodeViewModel.X)
            or nameof(WorkflowNodeViewModel.Y)
            or nameof(WorkflowNodeViewModel.IsSelected)
            or nameof(WorkflowNodeViewModel.IsRunning)
            or nameof(WorkflowNodeViewModel.IsCompleted)
            or nameof(WorkflowNodeViewModel.IsError))
        {
            InvalidateVisual();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkflowCanvasViewModel.Pending))
        {
            HookPending(_viewModel?.Pending);
            InvalidateVisual();
        }
        else if (e.PropertyName == nameof(WorkflowCanvasViewModel.SelectedEdge))
        {
            InvalidateVisual();
        }
    }

    private void HookPending(PendingConnection? pending)
    {
        if (_pending is not null)
        {
            _pending.PropertyChanged -= OnPendingPropertyChanged;
        }

        _pending = pending;
        if (_pending is not null)
        {
            _pending.PropertyChanged += OnPendingPropertyChanged;
        }
    }

    private void OnPendingPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        InvalidateVisual();
    }

    private void DrawBezier(
        DrawingContext drawingContext,
        Point start,
        Point control1,
        Point control2,
        Point end,
        Pen pen)
    {
        var geometry = new StreamGeometry();
        using (StreamGeometryContext context = geometry.Open())
        {
            context.BeginFigure(start, isFilled: false, isClosed: false);
            context.BezierTo(control1, control2, end, isStroked: true, isSmoothJoin: false);
        }

        geometry.Freeze();
        drawingContext.DrawGeometry(null, pen, geometry);
    }

    private void DrawArrow(DrawingContext drawingContext, Point control2, Point end, Brush brush, double length)
    {
        var direction = end - control2;
        if (direction.LengthSquared < 0.01)
        {
            direction = new Vector(1, 0);
        }

        direction.Normalize();
        var normal = new Vector(-direction.Y, direction.X);
        double halfWidth = length * 0.52;

        Point basePoint = end - direction * length;
        var geometry = new StreamGeometry();
        using (StreamGeometryContext context = geometry.Open())
        {
            context.BeginFigure(end, isFilled: true, isClosed: true);
            context.LineTo(basePoint + normal * halfWidth, isStroked: true, isSmoothJoin: false);
            context.LineTo(basePoint - normal * halfWidth, isStroked: true, isSmoothJoin: false);
        }

        geometry.Freeze();
        drawingContext.DrawGeometry(brush, null, geometry);
    }

    private static bool TryGetPoints(
        IReadOnlyDictionary<string, WorkflowNodeViewModel> byId,
        WorkflowEdgeViewModel edge,
        out Point start,
        out Point end)
    {
        if (byId.TryGetValue(edge.From, out WorkflowNodeViewModel? from) &&
            byId.TryGetValue(edge.To, out WorkflowNodeViewModel? to))
        {
            start = OutputPoint(from);
            end = InputPoint(to);
            return true;
        }

        start = default;
        end = default;
        return false;
    }

    private static Point OutputPoint(WorkflowNodeViewModel node)
    {
        return new Point(node.OutputPortX, node.OutputPortY);
    }

    private static Point InputPoint(WorkflowNodeViewModel node)
    {
        return new Point(node.InputPortX, node.InputPortY);
    }

    private static (Point Control1, Point Control2) ControlPoints(Point start, Point end)
    {
        double dx = Math.Clamp(Math.Abs(end.X - start.X) * 0.5, 56, 240);
        return (new Point(start.X + dx, start.Y), new Point(end.X - dx, end.Y));
    }

    private static double DistanceToBezier(Point point, Point p0, Point p1, Point p2, Point p3)
    {
        const int steps = 28;
        Point previous = p0;
        double best = double.MaxValue;
        for (int i = 1; i <= steps; i++)
        {
            double t = i / (double)steps;
            double u = 1 - t;
            var current = new Point(
                u * u * u * p0.X + 3 * u * u * t * p1.X + 3 * u * t * t * p2.X + t * t * t * p3.X,
                u * u * u * p0.Y + 3 * u * u * t * p1.Y + 3 * u * t * t * p2.Y + t * t * t * p3.Y);
            best = Math.Min(best, DistanceToSegment(point, previous, current));
            previous = current;
        }

        return best;
    }

    private static double DistanceToSegment(Point point, Point a, Point b)
    {
        var ab = b - a;
        double lengthSquared = ab.LengthSquared;
        if (lengthSquared < 0.000001)
        {
            return (point - a).Length;
        }

        Vector ap = point - a;
        double dot = ap.X * ab.X + ap.Y * ab.Y;
        double t = Math.Clamp(dot / lengthSquared, 0, 1);
        Point projection = a + ab * t;
        return (point - projection).Length;
    }

    private void EnsureThemeResources()
    {
        if (_edgePen is not null && string.Equals(_themeId, ThemeService.ResolvedThemeId, StringComparison.Ordinal))
        {
            return;
        }

        _themeId = ThemeService.ResolvedThemeId;
        _accentBrush = ThemeService.Brush("AccentBrush");
        _dangerBrush = ThemeService.Brush("DangerBrush");
        Brush secondary = ThemeService.Brush("AccentSecondaryBrush");
        Brush arrow = ThemeService.Brush("TextSecondaryBrush");
        Brush sourceDot = ThemeService.Brush("TextTertiaryBrush");

        Color accentColor = ExtractColor(_accentBrush, Color.FromRgb(0x22, 0xD3, 0xEE));
        Color secondaryColor = ExtractColor(secondary, Color.FromRgb(0x8B, 0x5C, 0xF6));
        Color dangerColor = ExtractColor(_dangerBrush, Color.FromRgb(0xF8, 0x71, 0x71));

        Brush gradient = Freeze(new LinearGradientBrush(
            accentColor,
            secondaryColor,
            new Point(0, 0),
            new Point(1, 0)));

        Brush glow = Freeze(new SolidColorBrush(WithAlpha(accentColor, 0x38)));
        Brush selectedGlow = Freeze(new SolidColorBrush(WithAlpha(accentColor, 0x5A)));
        Brush pending = Freeze(new SolidColorBrush(accentColor));
        Brush invalid = Freeze(new SolidColorBrush(dangerColor));

        _edgePen = CreatePen(gradient, 2.2);
        _edgeGlowPen = CreatePen(glow, 7.5);
        _selectedPen = CreatePen(_accentBrush, 2.8);
        _selectedGlowPen = CreatePen(selectedGlow, 11);
        _pendingPen = CreateDashedPen(pending, 2.0);
        _invalidPen = CreateDashedPen(invalid, 2.2);
        _arrowBrush = arrow;
        _sourceDotBrush = sourceDot;
    }

    private static Color ExtractColor(Brush brush, Color fallback)
    {
        return brush is SolidColorBrush solid ? solid.Color : fallback;
    }

    private static Color WithAlpha(Color color, byte alpha)
    {
        return Color.FromArgb(alpha, color.R, color.G, color.B);
    }

    private static Pen CreatePen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }

    private static Pen CreateDashedPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            DashStyle = new DashStyle([4.5, 3], 0)
        };
        pen.Freeze();
        return pen;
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
