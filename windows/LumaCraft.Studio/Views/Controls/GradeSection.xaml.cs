using System.Windows;
using System.Windows.Controls;

namespace LumaCraft.Studio.Views.Controls;

/// <summary>
/// 调色页右侧可折叠分区：标题 + 小号说明文字 + 内容。
///
/// 说明文字始终显示并自动换行（不使用椭圆徽标），内容通过 IsExpanded 折叠。
/// 使用独立的 <see cref="SectionContent"/> 属性，避免与 UserControl.Content（根视觉树）冲突。
/// </summary>
public partial class GradeSection : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title),
        typeof(string),
        typeof(GradeSection),
        new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description),
        typeof(string),
        typeof(GradeSection),
        new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty IsExpandedProperty = DependencyProperty.Register(
        nameof(IsExpanded),
        typeof(bool),
        typeof(GradeSection),
        new FrameworkPropertyMetadata(
            true,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty SectionContentProperty = DependencyProperty.Register(
        nameof(SectionContent),
        typeof(object),
        typeof(GradeSection),
        new PropertyMetadata(null));

    public GradeSection()
    {
        InitializeComponent();
    }

    /// <summary>分区标题。</summary>
    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>标题下的小号说明文字（自动换行，禁止省略）。</summary>
    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    /// <summary>是否展开；默认展开。</summary>
    public bool IsExpanded
    {
        get => (bool)GetValue(IsExpandedProperty);
        set => SetValue(IsExpandedProperty, value);
    }

    /// <summary>分区内容。</summary>
    public object? SectionContent
    {
        get => GetValue(SectionContentProperty);
        set => SetValue(SectionContentProperty, value);
    }
}
