using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace LumaCraft.Studio.Views.Controls;

/// <summary>
/// 轻量固定尺寸虚拟化网格（规范 3.1 / 8.2）：
/// - 只生成视口内的卡片容器，图库 500 张时也不会一次性创建全部视觉树；
/// - 实现 IScrollInfo，配合 ScrollViewer.CanContentScroll=True 使用逻辑滚动；
/// - 卡片尺寸由 ItemWidth/ItemHeight 指定，必须与 DataTemplate 的实际外框一致。
/// 说明：这是首版自研实现，只支持均匀网格，不引入第三方 UI 框架。
/// </summary>
public sealed class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    private const double ScrollLineDelta = 24.0;

    public static readonly DependencyProperty ItemWidthProperty = DependencyProperty.Register(
        nameof(ItemWidth),
        typeof(double),
        typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(200.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(
        nameof(ItemHeight),
        typeof(double),
        typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(192.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    private Size _extent;
    private Size _viewport;
    private Point _offset;

    public double ItemWidth
    {
        get => (double)GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    public double ItemHeight
    {
        get => (double)GetValue(ItemHeightProperty);
        set => SetValue(ItemHeightProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        ItemsControl? owner = ItemsControl.GetItemsOwner(this);
        int itemCount = owner?.Items.Count ?? 0;

        double itemWidth = Math.Max(1.0, ItemWidth);
        double itemHeight = Math.Max(1.0, ItemHeight);

        // ScrollViewer 在滚动方向会传入 Infinity；用视口/回退值代替，保证只生成可见行。
        double viewportWidth = double.IsInfinity(availableSize.Width)
            ? (ScrollOwner?.ViewportWidth ?? 320)
            : availableSize.Width;
        double viewportHeight = double.IsInfinity(availableSize.Height)
            ? (ScrollOwner?.ViewportHeight ?? 600)
            : availableSize.Height;

        if (!double.IsFinite(viewportWidth) || viewportWidth <= 0)
        {
            viewportWidth = itemWidth * 4;
        }

        if (!double.IsFinite(viewportHeight) || viewportHeight <= 0)
        {
            viewportHeight = itemHeight * 3;
        }

        int columns = Math.Max(1, (int)Math.Floor(viewportWidth / itemWidth));
        int rows = itemCount == 0 ? 0 : (int)Math.Ceiling(itemCount / (double)columns);
        UpdateScrollInfo(
            new Size(columns * itemWidth, rows * itemHeight),
            new Size(viewportWidth, viewportHeight));

        if (itemCount == 0)
        {
            CleanUpItems(0, -1);
            return new Size(viewportWidth, viewportHeight);
        }

        int firstRow = Math.Max(0, (int)Math.Floor(_offset.Y / itemHeight));
        int firstIndex = Math.Min(itemCount - 1, firstRow * columns);
        int visibleRows = (int)Math.Ceiling(viewportHeight / itemHeight) + 1;
        int lastIndex = Math.Min(itemCount - 1, (firstRow + visibleRows) * columns - 1);

        CleanUpItems(firstIndex, lastIndex);

        IItemContainerGenerator generator = ItemContainerGenerator;
        GeneratorPosition startPosition = generator.GeneratorPositionFromIndex(firstIndex);
        int childIndex = startPosition.Offset == 0 ? startPosition.Index : startPosition.Index + 1;

        using (generator.StartAt(startPosition, GeneratorDirection.Forward, true))
        {
            for (int itemIndex = firstIndex; itemIndex <= lastIndex; itemIndex++, childIndex++)
            {
                var child = generator.GenerateNext(out bool newlyRealized) as UIElement;
                if (child is null)
                {
                    continue;
                }

                if (newlyRealized)
                {
                    if (childIndex >= InternalChildren.Count)
                    {
                        AddInternalChild(child);
                    }
                    else
                    {
                        InsertInternalChild(childIndex, child);
                    }

                    generator.PrepareItemContainer(child);
                }

                child.Measure(new Size(itemWidth, itemHeight));
            }
        }

        return new Size(viewportWidth, viewportHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double itemWidth = Math.Max(1.0, ItemWidth);
        double itemHeight = Math.Max(1.0, ItemHeight);
        int columns = Math.Max(1, (int)Math.Floor(finalSize.Width / itemWidth));

        for (int i = 0; i < InternalChildren.Count; i++)
        {
            UIElement child = InternalChildren[i];
            int itemIndex = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (itemIndex < 0)
            {
                continue;
            }

            int row = itemIndex / columns;
            int column = itemIndex % columns;
            child.Arrange(new Rect(
                column * itemWidth - _offset.X,
                row * itemHeight - _offset.Y,
                itemWidth,
                itemHeight));
        }

        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);

        switch (args.Action)
        {
            case NotifyCollectionChangedAction.Remove:
            case NotifyCollectionChangedAction.Replace:
            case NotifyCollectionChangedAction.Move:
                // 删除/替换后索引会平移；把对应容器一并移除，避免回收容器继续显示旧缩略图。
                // Position 是生成器位置，Offset!=0 时真实子项索引要 +1；再做边界保护。
                int childIndex = args.Position.Index;
                if (args.Position.Offset != 0)
                {
                    childIndex++;
                }

                if (args.ItemUICount > 0 && childIndex >= 0 && childIndex < InternalChildren.Count)
                {
                    RemoveInternalChildRange(
                        childIndex,
                        Math.Min(args.ItemUICount, InternalChildren.Count - childIndex));
                }

                break;
            case NotifyCollectionChangedAction.Reset:
                RemoveInternalChildRange(0, InternalChildren.Count);
                _offset = new Point();
                break;
        }

        InvalidateMeasure();
    }

    private void CleanUpItems(int minDesiredIndex, int maxDesiredIndex)
    {
        for (int i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var position = new GeneratorPosition(i, 0);
            int itemIndex = ItemContainerGenerator.IndexFromGeneratorPosition(position);
            if (itemIndex < 0)
            {
                continue;
            }

            bool outside = itemIndex < minDesiredIndex || itemIndex > maxDesiredIndex;
            if (!outside)
            {
                continue;
            }

            ItemContainerGenerator.Remove(position, 1);
            RemoveInternalChildRange(i, 1);
        }
    }

    private void UpdateScrollInfo(Size extent, Size viewport)
    {
        bool changed = !AreClose(_extent, extent) || !AreClose(_viewport, viewport);

        _extent = extent;
        _viewport = viewport;

        double maxHorizontal = Math.Max(0, _extent.Width - _viewport.Width);
        double maxVertical = Math.Max(0, _extent.Height - _viewport.Height);
        double offsetX = Math.Clamp(_offset.X, 0, maxHorizontal);
        double offsetY = Math.Clamp(_offset.Y, 0, maxVertical);
        if (Math.Abs(offsetX - _offset.X) > 0.01 || Math.Abs(offsetY - _offset.Y) > 0.01)
        {
            _offset = new Point(offsetX, offsetY);
            changed = true;
        }

        if (changed)
        {
            ScrollOwner?.InvalidateScrollInfo();
        }
    }

    private static bool AreClose(Size a, Size b)
    {
        return Math.Abs(a.Width - b.Width) < 0.01 && Math.Abs(a.Height - b.Height) < 0.01;
    }

    // ============================ IScrollInfo ============================

    public bool CanHorizontallyScroll { get; set; }

    public bool CanVerticallyScroll { get; set; } = true;

    public double ExtentWidth => _extent.Width;

    public double ExtentHeight => _extent.Height;

    public double ViewportWidth => _viewport.Width;

    public double ViewportHeight => _viewport.Height;

    public double HorizontalOffset => _offset.X;

    public double VerticalOffset => _offset.Y;

    public ScrollViewer? ScrollOwner { get; set; }

    public void LineUp() => SetVerticalOffset(_offset.Y - ScrollLineDelta);

    public void LineDown() => SetVerticalOffset(_offset.Y + ScrollLineDelta);

    public void LineLeft() => SetHorizontalOffset(_offset.X - ScrollLineDelta);

    public void LineRight() => SetHorizontalOffset(_offset.X + ScrollLineDelta);

    public void PageUp() => SetVerticalOffset(_offset.Y - _viewport.Height);

    public void PageDown() => SetVerticalOffset(_offset.Y + _viewport.Height);

    public void PageLeft() => SetHorizontalOffset(_offset.X - _viewport.Width);

    public void PageRight() => SetHorizontalOffset(_offset.X + _viewport.Width);

    public void MouseWheelUp() => SetVerticalOffset(_offset.Y - ScrollLineDelta * 3);

    public void MouseWheelDown() => SetVerticalOffset(_offset.Y + ScrollLineDelta * 3);

    public void MouseWheelLeft() => SetHorizontalOffset(_offset.X - ScrollLineDelta * 3);

    public void MouseWheelRight() => SetHorizontalOffset(_offset.X + ScrollLineDelta * 3);

    public void SetHorizontalOffset(double offset)
    {
        double value = CanHorizontallyScroll
            ? Math.Clamp(offset, 0, Math.Max(0, _extent.Width - _viewport.Width))
            : 0;
        if (Math.Abs(value - _offset.X) < 0.01)
        {
            return;
        }

        _offset.X = value;
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }

    public void SetVerticalOffset(double offset)
    {
        double value = CanVerticallyScroll
            ? Math.Clamp(offset, 0, Math.Max(0, _extent.Height - _viewport.Height))
            : 0;
        if (Math.Abs(value - _offset.Y) < 0.01)
        {
            return;
        }

        _offset.Y = value;
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (visual is null)
        {
            return Rect.Empty;
        }

        var child = visual as UIElement;
        while (child is not null && !ReferenceEquals(VisualTreeHelper.GetParent(child), this))
        {
            child = VisualTreeHelper.GetParent(child) as UIElement;
        }

        if (child is null)
        {
            return Rect.Empty;
        }

        int childIndex = InternalChildren.IndexOf(child);
        if (childIndex < 0)
        {
            return Rect.Empty;
        }

        int itemIndex = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(childIndex, 0));
        if (itemIndex < 0)
        {
            return Rect.Empty;
        }

        double itemWidth = Math.Max(1.0, ItemWidth);
        double itemHeight = Math.Max(1.0, ItemHeight);
        int columns = Math.Max(1, (int)Math.Floor(Math.Max(1.0, _viewport.Width) / itemWidth));
        int row = itemIndex / columns;
        double top = row * itemHeight;
        double bottom = top + itemHeight;

        if (top < _offset.Y)
        {
            SetVerticalOffset(top);
        }
        else if (bottom > _offset.Y + _viewport.Height)
        {
            SetVerticalOffset(bottom - _viewport.Height);
        }

        return new Rect(0, top - _offset.Y, itemWidth, itemHeight);
    }
}
