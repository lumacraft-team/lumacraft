using System.Windows;
using System.Windows.Controls;
using LumaCraft.Studio.Views.Controls;

namespace LumaCraft.Studio.Views.Pages;

/// <summary>对比工作区页面骨架：多图布局容器，同步平移/缩放与差值/混合为后续项。</summary>
public partial class ComparePage : UserControl
{
    public ComparePage()
    {
        InitializeComponent();
    }

    public CompareWorkspaceView CompareWorkspace => Workspace;

    /// <summary>中心列变窄时隐藏右侧提示，避免与标题重叠。</summary>
    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (CompareHint is null)
        {
            return;
        }

        CompareHint.Visibility = e.NewSize.Width >= 720 ? Visibility.Visible : Visibility.Collapsed;
    }
}
