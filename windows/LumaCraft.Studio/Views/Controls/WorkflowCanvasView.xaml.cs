using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LumaCraft.Studio.Services;
using LumaCraft.Studio.ViewModels;
using LumaCraft.Studio.Workflow;

namespace LumaCraft.Studio.Views.Controls;

/// <summary>
/// ComfyUI 风格工作流画布交互：
/// - 节点拖动（世界坐标，选中高亮）；端口命中区 + 端口吸附连线；
/// - 空白拖动 / 中键 / Space 平移，滚轮与 Ctrl+滚轮围绕光标缩放，适应窗口；
/// - 点击连线选中，Delete 删除连线或节点；
/// - 从节点库拖放节点到画布落点；
/// - 右下小地图显示节点与当前视口，可点击跳转。
/// 所有坐标均为世界坐标；缩放/平移只作用于 WorldCanvas 的 RenderTransform。
/// </summary>
public partial class WorkflowCanvasView : UserControl
{
    private MainViewModel? _mainViewModel;

    private WorkflowNodeViewModel? _dragNode;
    private Point _dragStart;
    private double _dragStartX;
    private double _dragStartY;

    private bool _isPanning;
    private Point _panStart;
    private double _panStartX;
    private double _panStartY;

    private bool _isConnecting;
    private string? _connectFromId;
    private WorkflowNodeViewModel? _connectTarget;

    private const double MinZoom = 0.05;
    private const double MaxZoom = 4.0;
    private const double ZoomStep = 1.2;

    private double _zoom = 1.0;
    private bool _autoFit = true;
    private bool _fitQueued;
    private int _wheelDelta;

    private readonly MiniMapLayer _miniMap;
    private readonly HashSet<WorkflowNodeViewModel> _miniMapNodes = new();

    public WorkflowCanvasView()
    {
        InitializeComponent();
        _miniMap = new MiniMapLayer(this);
        MiniMapHost.Child = _miniMap;
        ThemeService.ThemeChanged += _ =>
        {
            EdgeLayer.InvalidateVisual();
            _miniMap.InvalidateVisual();
        };
    }

    private void Canvas_Loaded(object sender, RoutedEventArgs e)
    {
        Hook();
    }

    private void Canvas_Unloaded(object sender, RoutedEventArgs e)
    {
        Unhook();
    }

    private void Hook()
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        if (!ReferenceEquals(viewModel, _mainViewModel))
        {
            Unhook();
            _mainViewModel = viewModel;
            viewModel.Canvas.GraphLoaded += OnGraphLoaded;
            viewModel.SetCanvasZoomPercent(_zoom * 100);
            viewModel.Canvas.Nodes.CollectionChanged += OnMiniMapStructureChanged;
            viewModel.Canvas.PropertyChanged += OnMiniMapPropertyChanged;
            HookMiniMapNodes(viewModel.Canvas);
        }

        _miniMap.InvalidateVisual();
        Dispatcher.BeginInvoke(new Action(FitToView), DispatcherPriority.Loaded);
    }

    private void Unhook()
    {
        if (_mainViewModel is not null)
        {
            _mainViewModel.Canvas.GraphLoaded -= OnGraphLoaded;
            _mainViewModel.Canvas.Nodes.CollectionChanged -= OnMiniMapStructureChanged;
            _mainViewModel.Canvas.PropertyChanged -= OnMiniMapPropertyChanged;
            UnhookMiniMapNodes();
            _mainViewModel = null;
        }
    }

    private void HookMiniMapNodes(WorkflowCanvasViewModel canvas)
    {
        UnhookMiniMapNodes();
        foreach (WorkflowNodeViewModel node in canvas.Nodes)
        {
            node.PropertyChanged += OnMiniMapNodeChanged;
            _miniMapNodes.Add(node);
        }
    }

    private void UnhookMiniMapNodes()
    {
        foreach (WorkflowNodeViewModel node in _miniMapNodes)
        {
            node.PropertyChanged -= OnMiniMapNodeChanged;
        }

        _miniMapNodes.Clear();
    }

    private void OnMiniMapStructureChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_mainViewModel is not null)
        {
            HookMiniMapNodes(_mainViewModel.Canvas);
            _miniMap.InvalidateVisual();
        }
    }

    private void OnMiniMapPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkflowCanvasViewModel.SelectedNode)
            or nameof(WorkflowCanvasViewModel.SelectedEdge))
        {
            _miniMap.InvalidateVisual();
        }
    }

    private void OnMiniMapNodeChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkflowNodeViewModel.X)
            or nameof(WorkflowNodeViewModel.Y)
            or nameof(WorkflowNodeViewModel.IsSelected)
            or nameof(WorkflowNodeViewModel.IsRunning)
            or nameof(WorkflowNodeViewModel.IsCompleted)
            or nameof(WorkflowNodeViewModel.IsError))
        {
            _miniMap.InvalidateVisual();
        }
    }

    private void OnGraphLoaded()
    {
        // 切换工作流时重新适应窗口，不受之前手动缩放的影响
        _autoFit = true;
        Dispatcher.BeginInvoke(new Action(FitToView), DispatcherPriority.Loaded);
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (CanvasToolbar is not null)
        {
            double width = e.NewSize.Width;
            GraphSummaryText.Visibility = width >= 880 ? Visibility.Visible : Visibility.Collapsed;
            CanvasHint.Visibility = width >= 700 ? Visibility.Visible : Visibility.Collapsed;
            BreadcrumbPanel.Visibility = width >= 620 ? Visibility.Visible : Visibility.Collapsed;
            SaveButton.Visibility = width >= 560 ? Visibility.Visible : Visibility.Collapsed;
            FitButton.Visibility = width >= 480 ? Visibility.Visible : Visibility.Collapsed;
            MiniMapCard.Visibility = width >= 620 && e.NewSize.Height >= 380
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        _miniMap.InvalidateVisual();

        if (!_autoFit || _fitQueued || Root.ActualWidth < 10 || Root.ActualHeight < 10)
        {
            return;
        }

        _fitQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _fitQueued = false;
            if (_autoFit)
            {
                FitToView();
            }
        }), DispatcherPriority.Loaded);
    }

    private void Root_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0)
        {
            return;
        }

        // Shift+滚轮：水平平移，不改变缩放
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            _autoFit = false;
            _wheelDelta = 0;
            WorldTranslate.X -= e.Delta * 0.5;
            _miniMap.InvalidateVisual();
            e.Handled = true;
            return;
        }

        // 高精度滚轮按 120 的整数倍累积后再缩放
        _wheelDelta += e.Delta;
        if (Math.Abs(_wheelDelta) < 120)
        {
            e.Handled = true;
            return;
        }

        // 普通滚轮与 Ctrl+滚轮行为一致：围绕光标缩放（触控板捏合走 Ctrl+滚轮路径）
        Point position = e.GetPosition(Root);
        double factor = Math.Pow(1.12, _wheelDelta / 120.0);
        _wheelDelta = 0;
        double newScale = Math.Clamp(_zoom * factor, MinZoom, MaxZoom);
        if (Math.Abs(newScale - _zoom) < 0.0001)
        {
            e.Handled = true;
            return;
        }

        _autoFit = false;
        double worldX = (position.X - WorldTranslate.X) / _zoom;
        double worldY = (position.Y - WorldTranslate.Y) / _zoom;
        ApplyZoom(newScale, position.X - worldX * newScale, position.Y - worldY * newScale);
        e.Handled = true;
    }

    private void Root_MouseDown(object sender, MouseButtonEventArgs e)
    {
        // 中键平移（ComfyUI / 图形编辑器常用手势）
        if (e.ChangedButton == MouseButton.Middle && !IsInsideChrome(e.OriginalSource as DependencyObject))
        {
            Focus();
            StartPan(e.GetPosition(Root));
            e.Handled = true;
        }
    }

    private void Root_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && _isPanning)
        {
            FinishPan();
            e.Handled = true;
        }
    }

    private void Root_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? source = e.OriginalSource as DependencyObject;
        if (e.ChangedButton != MouseButton.Left || HasButtonAncestor(source) || IsInsideChrome(source))
        {
            return;
        }

        Focus();

        // Space + 左键：平移，不触发选择或框选
        if (Keyboard.IsKeyDown(Key.Space))
        {
            StartPan(e.GetPosition(Root));
            e.Handled = true;
            return;
        }

        Point screen = e.GetPosition(Root);
        Point world = ScreenToWorld(screen);

        if (_mainViewModel is not null)
        {
            // 先命中连线：节点卡片内的点击已由卡片处理器拦截，
            // 这里优先选线可以让节点之间的短连线也能被选中，而不是落入节点拖拽容差。
            WorkflowEdgeViewModel? edge = EdgeLayer.HitTest(world, EdgeHitTolerance());
            if (edge is not null)
            {
                _mainViewModel.Canvas.SelectedEdge = edge;
                _miniMap.InvalidateVisual();
                e.Handled = true;
                return;
            }
        }

        WorkflowNodeViewModel? node = HitTestNode(world);
        if (node is not null && _mainViewModel is not null)
        {
            // 卡片外沿/端口的兜底命中，与卡片本身保持相同的选择+拖动行为
            _mainViewModel.Canvas.SelectedNode = node;
            BeginNodeDrag(node, world);
            e.Handled = true;
            return;
        }

        if (_mainViewModel is not null)
        {
            _mainViewModel.Canvas.SelectedNode = null;
            _mainViewModel.Canvas.SelectedEdge = null;
        }

        StartPan(screen);
        e.Handled = true;
    }

    private void Root_MouseMove(object sender, MouseEventArgs e)
    {
        if (_isConnecting && _mainViewModel is not null && _connectFromId is not null)
        {
            Point world = e.GetPosition(WorldCanvas);
            WorkflowNodeViewModel? hover = HitTestNode(world);
            if (hover is not null)
            {
                bool valid = _mainViewModel.Canvas.CanConnect(_connectFromId, hover.Id, out _);
                SetConnectTarget(hover, valid);
                _mainViewModel.Canvas.UpdatePending(
                    hover.InputPortX,
                    hover.InputPortY,
                    invalid: !valid,
                    snapped: valid);
            }
            else
            {
                ClearConnectTarget();
                _mainViewModel.Canvas.UpdatePending(world.X, world.Y, invalid: false, snapped: false);
            }

            return;
        }

        if (_dragNode is not null)
        {
            Point world = e.GetPosition(WorldCanvas);
            _dragNode.X = _dragStartX + (world.X - _dragStart.X);
            _dragNode.Y = _dragStartY + (world.Y - _dragStart.Y);
            _miniMap.InvalidateVisual();
            return;
        }

        if (_isPanning)
        {
            Point current = e.GetPosition(Root);
            WorldTranslate.X = _panStartX + (current.X - _panStart.X);
            WorldTranslate.Y = _panStartY + (current.Y - _panStart.Y);
            _miniMap.InvalidateVisual();
        }
    }

    private void Root_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isConnecting && _mainViewModel is not null && _connectFromId is not null)
        {
            string fromId = _connectFromId;
            _isConnecting = false;
            _connectFromId = null;
            ClearConnectTarget();

            Point world = e.GetPosition(WorldCanvas);
            WorkflowNodeViewModel? target = HitTestNode(world);
            if (target is null)
            {
                _mainViewModel.Canvas.ClearPending();
            }
            else if (_mainViewModel.Canvas.TryConnect(fromId, target.Id, out string reason))
            {
                _mainViewModel.Canvas.ClearPending();
            }
            else
            {
                _mainViewModel.Canvas.ShowRejectedConnection(target.InputPortX, target.InputPortY);
                _mainViewModel.ShowBanner("无法连接", reason, null, true);
            }
        }

        _dragNode = null;

        if (_isPanning)
        {
            _isPanning = false;
        }

        if (Root.IsMouseCaptured)
        {
            Root.ReleaseMouseCapture();
        }

        Root.Cursor = Cursors.Arrow;
        _miniMap.InvalidateVisual();
    }

    private void Root_LostMouseCapture(object sender, MouseEventArgs e)
    {
        // 捕获意外丢失（切换窗口/系统弹窗）时复位交互状态，避免“粘住”的拖拽
        if (_isConnecting)
        {
            _isConnecting = false;
            _connectFromId = null;
            ClearConnectTarget();
            _mainViewModel?.Canvas.ClearPending();
        }

        _dragNode = null;
        _isPanning = false;
        Root.Cursor = Cursors.Arrow;
    }

    private void NodeCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left ||
            sender is not FrameworkElement element ||
            element.DataContext is not WorkflowNodeViewModel node ||
            _mainViewModel is null)
        {
            return;
        }

        Focus();

        if (Keyboard.IsKeyDown(Key.Space))
        {
            StartPan(e.GetPosition(Root));
            e.Handled = true;
            return;
        }

        _mainViewModel.Canvas.SelectedNode = node;
        BeginNodeDrag(node, e.GetPosition(WorldCanvas));
        e.Handled = true;
    }

    private void BeginNodeDrag(WorkflowNodeViewModel node, Point world)
    {
        _dragNode = node;
        _dragStart = world;
        _dragStartX = node.X;
        _dragStartY = node.Y;
        Root.CaptureMouse();
    }

    private void OutputPort_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left ||
            sender is not FrameworkElement element ||
            element.DataContext is not WorkflowNodeViewModel node ||
            _mainViewModel is null)
        {
            return;
        }

        Focus();
        _isConnecting = true;
        _connectFromId = node.Id;
        _mainViewModel.Canvas.BeginPending(node.Id);
        Root.CaptureMouse();
        e.Handled = true;
    }

    private void StartPan(Point screen)
    {
        _isPanning = true;
        _autoFit = false;
        _panStart = screen;
        _panStartX = WorldTranslate.X;
        _panStartY = WorldTranslate.Y;
        Root.CaptureMouse();
        Root.Cursor = Cursors.SizeAll;
    }

    private void FinishPan()
    {
        _isPanning = false;
        if (Root.IsMouseCaptured)
        {
            Root.ReleaseMouseCapture();
        }

        Root.Cursor = Cursors.Arrow;
        _miniMap.InvalidateVisual();
    }

    private void SetConnectTarget(WorkflowNodeViewModel target, bool valid)
    {
        if (ReferenceEquals(_connectTarget, target))
        {
            target.SetConnectTarget(true, valid);
            return;
        }

        _connectTarget?.ClearConnectTarget();
        _connectTarget = target;
        target.SetConnectTarget(true, valid);
    }

    private void ClearConnectTarget()
    {
        _connectTarget?.ClearConnectTarget();
        _connectTarget = null;
    }

    private void Canvas_KeyDown(object sender, KeyEventArgs e)
    {
        if (_mainViewModel is null)
        {
            return;
        }

        // 在参数输入框内输入时不拦截 Delete / Ctrl+数字
        if (e.OriginalSource is TextBoxBase)
        {
            return;
        }

        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        if (ctrl)
        {
            switch (e.Key)
            {
                case Key.OemPlus:
                case Key.Add:
                    ZoomAtCenter(ZoomStep);
                    e.Handled = true;
                    return;
                case Key.OemMinus:
                case Key.Subtract:
                    ZoomAtCenter(1 / ZoomStep);
                    e.Handled = true;
                    return;
                case Key.D0:
                case Key.NumPad0:
                    ZoomAtCenterScale(1.0);
                    e.Handled = true;
                    return;
            }
        }

        if (e.Key == Key.Delete && !_mainViewModel.IsRunning)
        {
            if (_mainViewModel.Canvas.SelectedEdge is not null)
            {
                if (_mainViewModel.Canvas.RemoveSelectedEdge())
                {
                    _miniMap.InvalidateVisual();
                    e.Handled = true;
                    return;
                }
            }

            if (_mainViewModel.Canvas.RemoveSelectedNode())
            {
                _miniMap.InvalidateVisual();
                e.Handled = true;
            }
        }

        // F：适应全部节点（画布获得焦点时生效，文本编辑已在前方排除）
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.None)
        {
            _autoFit = true;
            FitToView();
            e.Handled = true;
        }
    }

    private void Fit_Click(object sender, RoutedEventArgs e)
    {
        _autoFit = true;
        FitToView();
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e)
    {
        ZoomAtCenter(ZoomStep);
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e)
    {
        ZoomAtCenter(1 / ZoomStep);
    }

    private void ZoomReset_Click(object sender, RoutedEventArgs e)
    {
        ZoomAtCenterScale(1.0);
    }

    private void MiniMapToggle_Click(object sender, RoutedEventArgs e)
    {
        bool collapse = MiniMapBody.Visibility == Visibility.Visible;
        MiniMapBody.Visibility = collapse ? Visibility.Collapsed : Visibility.Visible;
        MiniMapToggle.Content = collapse ? "+" : "–";
        MiniMapToggle.ToolTip = collapse ? "展开小地图" : "折叠小地图";
        AutomationProperties.SetName(MiniMapToggle, collapse ? "展开小地图" : "折叠小地图");
    }

    /// <summary>以视口中心为锚点按倍率缩放（按钮 / 快捷键）。</summary>
    private void ZoomAtCenter(double factor)
    {
        ZoomAtCenterScale(_zoom * factor);
    }

    private void ZoomAtCenterScale(double targetScale)
    {
        if (Root.ActualWidth < 10 || Root.ActualHeight < 10)
        {
            return;
        }

        double newScale = Math.Clamp(targetScale, MinZoom, MaxZoom);
        if (Math.Abs(newScale - _zoom) < 0.0001)
        {
            return;
        }

        _autoFit = false;
        var center = new Point(Root.ActualWidth / 2, Root.ActualHeight / 2);
        double worldX = (center.X - WorldTranslate.X) / _zoom;
        double worldY = (center.Y - WorldTranslate.Y) / _zoom;
        ApplyZoom(newScale, center.X - worldX * newScale, center.Y - worldY * newScale);
    }

    private void FitToView()
    {
        if (_mainViewModel is null || Root.ActualWidth < 10 || Root.ActualHeight < 10)
        {
            return;
        }

        if (_mainViewModel.Canvas.Nodes.Count == 0)
        {
            ApplyZoom(1, 0, 0);
            return;
        }

        double minX = double.MaxValue;
        double minY = double.MaxValue;
        double maxX = double.MinValue;
        double maxY = double.MinValue;

        foreach (WorkflowNodeViewModel node in _mainViewModel.Canvas.Nodes)
        {
            minX = Math.Min(minX, node.X);
            minY = Math.Min(minY, node.Y);
            maxX = Math.Max(maxX, node.X + WorkflowNodeViewModel.NodeWidth);
            maxY = Math.Max(maxY, node.Y + WorkflowNodeViewModel.NodeHeight);
        }

        double width = Math.Max(1, maxX - minX);
        double height = Math.Max(1, maxY - minY);
        // fit 全程 5%–400%，只保留 48 DIP 内容边距
        double scale = Math.Min(
            (Root.ActualWidth - 96) / width,
            (Root.ActualHeight - 96) / height);
        scale = Math.Clamp(scale, MinZoom, MaxZoom);

        double panX = (Root.ActualWidth - width * scale) / 2 - minX * scale;
        double panY = (Root.ActualHeight - height * scale) / 2 - minY * scale;
        ApplyZoom(scale, panX, panY);

        _autoFit = false;
    }

    private void ApplyZoom(double scale, double panX, double panY)
    {
        _zoom = Math.Clamp(scale, MinZoom, MaxZoom);
        WorldScale.ScaleX = _zoom;
        WorldScale.ScaleY = _zoom;
        WorldTranslate.X = panX;
        WorldTranslate.Y = panY;
        ZoomLabel.Text = $"{_zoom * 100:0}%";
        ZoomOutButton.IsEnabled = _zoom > MinZoom + 0.0001;
        ZoomInButton.IsEnabled = _zoom < MaxZoom - 0.0001;
        ZoomOutButton.ToolTip = ZoomOutButton.IsEnabled ? "缩小（Ctrl+-）" : "已缩小到 5%";
        ZoomInButton.ToolTip = ZoomInButton.IsEnabled ? "放大（Ctrl+=）" : "已放大到 400%";

        _mainViewModel?.SetCanvasZoomPercent(_zoom * 100);
        _miniMap.InvalidateVisual();
    }

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(NodePaletteViewModel.DragDataFormat)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void Root_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(NodePaletteViewModel.DragDataFormat) is string type &&
            !string.IsNullOrWhiteSpace(type))
        {
            AddNodeAtScreenPoint(type, e.GetPosition(Root));
        }

        e.Handled = true;
    }

    /// <summary>在画布视口中心添加节点（节点库单击 / 双击）。</summary>
    public void AddNodeAtViewportCenter(string type)
    {
        if (_mainViewModel is null)
        {
            return;
        }

        if (Root.ActualWidth < 10 || Root.ActualHeight < 10)
        {
            _mainViewModel.AddNodeAt(type, null, null);
            return;
        }

        Point world = ScreenToWorld(new Point(Root.ActualWidth / 2, Root.ActualHeight / 2));
        _mainViewModel.AddNodeAt(
            type,
            world.X - WorkflowNodeViewModel.NodeWidth / 2,
            world.Y - WorkflowNodeViewModel.NodeHeight / 2);
        Focus();
    }

    /// <summary>在屏幕坐标（相对画布）处添加节点（拖放落点）。</summary>
    public void AddNodeAtScreenPoint(string type, Point screenPoint)
    {
        if (_mainViewModel is null)
        {
            return;
        }

        Point world = ScreenToWorld(screenPoint);
        _mainViewModel.AddNodeAt(
            type,
            world.X - WorkflowNodeViewModel.NodeWidth / 2,
            world.Y - WorkflowNodeViewModel.NodeHeight / 2);
        Focus();
    }

    private Point ScreenToWorld(Point screen)
    {
        return new Point(
            (screen.X - WorldTranslate.X) / _zoom,
            (screen.Y - WorldTranslate.Y) / _zoom);
    }

    private double EdgeHitTolerance()
    {
        return Math.Max(4, 12 / _zoom);
    }

    /// <summary>小地图点击跳转：把指定世界点移到视口中心。</summary>
    private void CenterViewOn(double worldX, double worldY)
    {
        if (Root.ActualWidth < 10 || Root.ActualHeight < 10)
        {
            return;
        }

        _autoFit = false;
        WorldTranslate.X = Root.ActualWidth / 2 - worldX * _zoom;
        WorldTranslate.Y = Root.ActualHeight / 2 - worldY * _zoom;
        _miniMap.InvalidateVisual();
    }

    private WorkflowNodeViewModel? HitTestNode(Point world)
    {
        if (_mainViewModel is null)
        {
            return null;
        }

        const double tolerance = 8;
        var nodes = _mainViewModel.Canvas.Nodes;
        for (int i = nodes.Count - 1; i >= 0; i--)
        {
            WorkflowNodeViewModel node = nodes[i];
            if (world.X >= node.X - tolerance &&
                world.X <= node.X + WorkflowNodeViewModel.NodeWidth + tolerance &&
                world.Y >= node.Y - tolerance &&
                world.Y <= node.Y + WorkflowNodeViewModel.NodeHeight + tolerance)
            {
                return node;
            }
        }

        return null;
    }

    /// <summary>点击工具栏/小地图外壳时不应触发画布平移或清除选择。</summary>
    private bool IsInsideChrome(DependencyObject? source)
    {
        return source is not null &&
               ((CanvasToolbar?.IsAncestorOf(source) ?? false) ||
                (MiniMapCard?.IsAncestorOf(source) ?? false));
    }

    private static bool HasButtonAncestor(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ButtonBase)
            {
                return true;
            }

            try
            {
                source = VisualTreeHelper.GetParent(source);
            }
            catch (InvalidOperationException)
            {
                // 非 Visual 元素（如 Run）没有可视父级，视为非按钮
                return false;
            }
        }

        return false;
    }

    /// <summary>
    /// 画布小地图：世界包围盒 → 180×108 等比映射，绘制节点状态与当前视口矩形。
    /// 点击/拖动地图可把对应世界点移到视口中心。
    /// </summary>
    private sealed class MiniMapLayer : FrameworkElement
    {
        private readonly WorkflowCanvasView _owner;
        private double _scale = 1;
        private double _offsetX;
        private double _offsetY;
        private bool _dragging;

        public MiniMapLayer(WorkflowCanvasView owner)
        {
            _owner = owner;
            ClipToBounds = true;
            Cursor = Cursors.Hand;
            MouseLeftButtonDown += OnMouseLeftButtonDown;
            MouseMove += OnMouseMove;
            MouseLeftButtonUp += OnMouseLeftButtonUp;
            LostMouseCapture += (_, _) => _dragging = false;
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);

            WorkflowCanvasViewModel? canvas = _owner._mainViewModel?.Canvas;
            if (canvas is null || ActualWidth < 10 || ActualHeight < 10)
            {
                return;
            }

            double zoom = Math.Max(0.0001, _owner._zoom);
            var viewport = new Rect(
                -_owner.WorldTranslate.X / zoom,
                -_owner.WorldTranslate.Y / zoom,
                (_owner.Root.ActualWidth <= 0 ? ActualWidth : _owner.Root.ActualWidth) / zoom,
                (_owner.Root.ActualHeight <= 0 ? ActualHeight : _owner.Root.ActualHeight) / zoom);

            Rect bounds;
            if (canvas.Nodes.Count == 0)
            {
                bounds = viewport;
            }
            else
            {
                double minX = double.MaxValue;
                double minY = double.MaxValue;
                double maxX = double.MinValue;
                double maxY = double.MinValue;
                foreach (WorkflowNodeViewModel node in canvas.Nodes)
                {
                    minX = Math.Min(minX, node.X);
                    minY = Math.Min(minY, node.Y);
                    maxX = Math.Max(maxX, node.X + WorkflowNodeViewModel.NodeWidth);
                    maxY = Math.Max(maxY, node.Y + WorkflowNodeViewModel.NodeHeight);
                }

                bounds = new Rect(minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY));
                bounds.Union(viewport);
            }

            const double padding = 7;
            _scale = Math.Min(
                (ActualWidth - padding * 2) / Math.Max(1, bounds.Width),
                (ActualHeight - padding * 2) / Math.Max(1, bounds.Height));
            _scale = Math.Max(0.0001, _scale);
            _offsetX = (ActualWidth - bounds.Width * _scale) / 2 - bounds.X * _scale;
            _offsetY = (ActualHeight - bounds.Height * _scale) / 2 - bounds.Y * _scale;

            Brush normal = ThemeService.Brush("TextTertiaryBrush");
            Brush accent = ThemeService.Brush("AccentBrush");
            Brush success = ThemeService.Brush("SuccessBrush");
            Brush danger = ThemeService.Brush("DangerBrush");
            var borderPen = new Pen(ThemeService.Brush("BorderSubtleBrush"), 1);
            borderPen.Freeze();

            foreach (WorkflowNodeViewModel node in canvas.Nodes)
            {
                var rect = new Rect(
                    node.X * _scale + _offsetX,
                    node.Y * _scale + _offsetY,
                    Math.Max(2.5, WorkflowNodeViewModel.NodeWidth * _scale),
                    Math.Max(2.5, WorkflowNodeViewModel.NodeHeight * _scale));

                Brush brush = node.IsError
                    ? danger
                    : node.IsCompleted
                        ? success
                        : node.IsSelected
                            ? accent
                            : normal;
                drawingContext.PushOpacity(node.IsSelected || node.IsError || node.IsCompleted ? 0.95 : 0.55);
                drawingContext.DrawRoundedRectangle(brush, null, rect, 1.5, 1.5);
                drawingContext.Pop();
            }

            // 当前视口矩形
            var viewRect = new Rect(
                viewport.X * _scale + _offsetX,
                viewport.Y * _scale + _offsetY,
                Math.Max(1, viewport.Width * _scale),
                Math.Max(1, viewport.Height * _scale));
            var viewPen = new Pen(accent, 1.2);
            viewPen.Freeze();
            drawingContext.DrawRectangle(null, viewPen, viewRect);

            if (canvas.Nodes.Count == 0)
            {
                drawingContext.DrawRectangle(null, borderPen, new Rect(0.5, 0.5, ActualWidth - 1, ActualHeight - 1));
            }
        }

        private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _dragging = true;
            CaptureMouse();
            JumpTo(e.GetPosition(this));
            e.Handled = true;
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (_dragging && e.LeftButton == MouseButtonState.Pressed)
            {
                JumpTo(e.GetPosition(this));
            }
        }

        private void OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            _dragging = false;
            if (IsMouseCaptured)
            {
                ReleaseMouseCapture();
            }

            e.Handled = true;
        }

        private void JumpTo(Point point)
        {
            _owner.CenterViewOn(
                (point.X - _offsetX) / _scale,
                (point.Y - _offsetY) / _scale);
        }
    }
}
