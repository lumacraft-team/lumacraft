using System.Collections.ObjectModel;
using LumaCraft.Core.Workflow;
using LumaCraft.Studio.MVVM;

namespace LumaCraft.Studio.Workflow;

/// <summary>节点面板中的一条节点类型。</summary>
public sealed class NodePaletteItemViewModel
{
    public NodePaletteItemViewModel(NodeTypeDescriptor descriptor, bool isAvailable, string availabilityReason)
    {
        Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        IsAvailable = isAvailable;
        AvailabilityReason = availabilityReason ?? string.Empty;
    }

    public NodeTypeDescriptor Descriptor { get; }

    public string Type => Descriptor.Type;
    public string DisplayName => Descriptor.DisplayName;
    public string Description => Descriptor.Description;
    public string Glyph => Descriptor.Glyph;
    public string AccentColor => Descriptor.AccentColor;
    public bool IsAvailable { get; }
    public string AvailabilityReason { get; }

    public string ToolTip => IsAvailable
        ? $"{DisplayName}（{Type}）\n{Description}\n\n单击添加到视口中心，或拖到画布指定位置。"
        : $"{DisplayName}（{Type}）\n{Description}\n\n不可用：{AvailabilityReason}";
}

/// <summary>节点面板中的一个分类（可折叠组由视图决定）。</summary>
public sealed class NodePaletteCategoryViewModel : ObservableObject
{
    private int _count;

    public NodePaletteCategoryViewModel(string name)
    {
        Name = name;
        Items = [];
    }

    public string Name { get; }

    public ObservableCollection<NodePaletteItemViewModel> Items { get; }

    public int Count => _count;

    public bool HasItems => _count > 0;

    internal void SetItems(IReadOnlyList<NodePaletteItemViewModel> items)
    {
        Items.Clear();
        foreach (NodePaletteItemViewModel item in items)
        {
            Items.Add(item);
        }

        if (_count != items.Count)
        {
            _count = items.Count;
            OnPropertyChanged(nameof(Count));
            OnPropertyChanged(nameof(HasItems));
        }
    }
}

/// <summary>
/// ComfyUI 风格节点库：按分类展示 NodeTypeSchema 中所有可编辑节点，
/// 支持按中文名、类型 id、描述与分类搜索；可用性由 Core 注册表实时判定。
/// </summary>
public sealed class NodePaletteViewModel : ObservableObject
{
    /// <summary>拖放数据格式：值为节点类型 id。</summary>
    public const string DragDataFormat = "LumaCraft.WorkflowNodeType";

    private static readonly string[] CategoryOrder =
    [
        "输入",
        "图像处理",
        "调色",
        "局部",
        "AI 增强",
        "输出",
        "其它"
    ];

    private readonly NodeRegistry _registry;
    private readonly List<NodePaletteItemViewModel> _all = [];
    private readonly Dictionary<string, NodePaletteCategoryViewModel> _byCategory =
        new(StringComparer.Ordinal);
    private string _searchText = string.Empty;
    private int _visibleCount;

    public NodePaletteViewModel(NodeRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));

        foreach (string category in CategoryOrder)
        {
            var group = new NodePaletteCategoryViewModel(category);
            _byCategory[category] = group;
            Categories.Add(group);
        }

        foreach (NodeTypeDescriptor descriptor in NodeTypeSchema.All)
        {
            if (!_byCategory.ContainsKey(descriptor.Category))
            {
                // 未知分类统一归入“其它”，避免节点被悄悄隐藏
                if (!_byCategory.TryGetValue("其它", out NodePaletteCategoryViewModel? fallback))
                {
                    fallback = new NodePaletteCategoryViewModel("其它");
                    _byCategory["其它"] = fallback;
                    Categories.Add(fallback);
                }
            }

            bool available = _registry.IsRegistered(descriptor.Type);
            string reason = available ? string.Empty : "Core 节点注册表中不存在该类型。";
            _all.Add(new NodePaletteItemViewModel(descriptor, available, reason));
        }

        ApplyFilter();
    }

    public ObservableCollection<NodePaletteCategoryViewModel> Categories { get; } = [];

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value ?? string.Empty))
            {
                ApplyFilter();
            }
        }
    }

    public int VisibleCount => _visibleCount;

    public bool HasResults => _visibleCount > 0;

    public string ResultsText => _visibleCount == 0
        ? "没有匹配的节点"
        : $"{_visibleCount} 个节点";

    private void ApplyFilter()
    {
        string filter = (_searchText ?? string.Empty).Trim();
        var filtered = new Dictionary<string, List<NodePaletteItemViewModel>>(StringComparer.Ordinal);

        foreach (NodePaletteItemViewModel item in _all)
        {
            if (!Matches(item, filter))
            {
                continue;
            }

            string category = _byCategory.ContainsKey(item.Descriptor.Category)
                ? item.Descriptor.Category
                : "其它";
            if (!filtered.TryGetValue(category, out List<NodePaletteItemViewModel>? list))
            {
                list = [];
                filtered[category] = list;
            }

            list.Add(item);
        }

        int visible = 0;
        foreach (NodePaletteCategoryViewModel category in Categories)
        {
            filtered.TryGetValue(category.Name, out List<NodePaletteItemViewModel>? items);
            items ??= [];
            visible += items.Count;
            category.SetItems(items);
        }

        _visibleCount = visible;
        OnPropertyChanged(nameof(VisibleCount));
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ResultsText));
    }

    private static bool Matches(NodePaletteItemViewModel item, string filter)
    {
        if (filter.Length == 0)
        {
            return true;
        }

        return item.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
               item.Type.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
               item.Description.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
               item.Descriptor.Category.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }
}
