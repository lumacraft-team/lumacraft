using System.Windows.Controls;
using LumaCraft.Studio.Views.Controls;

namespace LumaCraft.Studio.Views.Pages;

/// <summary>调色页骨架：中心为单图前后对比查看器，调色工具栏为能力门控状态。</summary>
public partial class GradePage : UserControl
{
    public GradePage()
    {
        InitializeComponent();
    }

    /// <summary>供主窗口的 C 快捷键调用（原图/对比/效果循环）。</summary>
    public CompareView Viewer => CompareViewElement;
}
