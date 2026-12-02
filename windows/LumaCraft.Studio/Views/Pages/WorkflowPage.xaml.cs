using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LumaCraft.Studio.ViewModels;
using LumaCraft.Studio.Workflow;

namespace LumaCraft.Studio.Views.Pages;

/// <summary>
/// ComfyUI 风格工作流工作区：左侧可搜索节点库 + 中间画布 + 右侧壳层检查器，
/// 底部显示真实的运行队列状态与最近引擎日志。
/// </summary>
public partial class WorkflowPage : UserControl
{
    private const double PaletteWidth = 232;
    private const double PaletteRailWidth = 44;
    private const double AutoCollapseWidth = 840;

    private Point _palettePressPoint;
    private NodePaletteItemViewModel? _palettePressItem;
    private bool _paletteDragging;
    private string _lastAddedType = string.Empty;
    private DateTime _lastAddedAt = DateTime.MinValue;

    /// <summary>窗口宽度足够时自动展开；用户手动折叠/展开后不再自动改变。</summary>
    private bool _paletteAuto = true;

    public WorkflowPage()
    {
        InitializeComponent();
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_paletteAuto)
        {
            SetPaletteExpanded(e.NewSize.Width >= AutoCollapseWidth);
        }
    }

    private void CollapsePalette_Click(object sender, RoutedEventArgs e)
    {
        _paletteAuto = false;
        SetPaletteExpanded(false);
    }

    private void ExpandPalette_Click(object sender, RoutedEventArgs e)
    {
        _paletteAuto = false;
        SetPaletteExpanded(true);
    }

    private void SetPaletteExpanded(bool expanded)
    {
        PaletteColumn.Width = new GridLength(expanded ? PaletteWidth : PaletteRailWidth);
        PalettePanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        PaletteRail.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ClearRunLogs_Click(object sender, RoutedEventArgs e)
    {
        ViewModel?.Canvas.ClearRunLogs();
    }

    private void PaletteItem_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: NodePaletteItemViewModel item })
        {
            return;
        }

        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        _palettePressItem = item;
        _palettePressPoint = e.GetPosition(this);
        _paletteDragging = false;
        e.Handled = false;
    }

    private void PaletteItem_MouseMove(object sender, MouseEventArgs e)
    {
        if (_palettePressItem is null || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        Point current = e.GetPosition(this);
        if (Math.Abs(current.X - _palettePressPoint.X) < 6 &&
            Math.Abs(current.Y - _palettePressPoint.Y) < 6)
        {
            return;
        }

        NodePaletteItemViewModel item = _palettePressItem;
        _paletteDragging = true;

        if (!item.IsAvailable)
        {
            ViewModel?.ReportNodeUnavailable(item.Type, item.AvailabilityReason);
            ResetPalettePress();
            return;
        }

        if (sender is not FrameworkElement source)
        {
            ResetPalettePress();
            return;
        }

        var data = new DataObject(NodePaletteViewModel.DragDataFormat, item.Type);
        DragDrop.DoDragDrop(source, data, DragDropEffects.Copy);
        ResetPalettePress();
    }

    private void PaletteItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: NodePaletteItemViewModel item })
        {
            ResetPalettePress();
            return;
        }

        if (e.ChangedButton != MouseButton.Left || _paletteDragging)
        {
            ResetPalettePress();
            return;
        }

        // DoDragDrop 返回后 press 状态已清空，避免拖放结束后误添加节点
        if (_palettePressItem is null)
        {
            return;
        }

        Point current = e.GetPosition(this);
        bool isClick = Math.Abs(current.X - _palettePressPoint.X) < 6 &&
                       Math.Abs(current.Y - _palettePressPoint.Y) < 6;
        ResetPalettePress();
        if (!isClick)
        {
            return;
        }

        // 双击的第二下不重复添加：第一次点击已经在视口中心放置节点
        if (string.Equals(_lastAddedType, item.Type, StringComparison.Ordinal) &&
            DateTime.UtcNow - _lastAddedAt < TimeSpan.FromMilliseconds(350))
        {
            return;
        }

        if (!item.IsAvailable)
        {
            ViewModel?.ReportNodeUnavailable(item.Type, item.AvailabilityReason);
            return;
        }

        _lastAddedType = item.Type;
        _lastAddedAt = DateTime.UtcNow;
        CanvasView.AddNodeAtViewportCenter(item.Type);
    }

    private void ResetPalettePress()
    {
        _palettePressItem = null;
        _paletteDragging = false;
    }
}
