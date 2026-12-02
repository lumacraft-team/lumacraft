using System.Windows;
using System.Windows.Controls;

namespace LumaCraft.Studio.Views.Pages;

/// <summary>GPU 能力页面骨架：只展示真实的 CUDA 摘要，不伪造档位/显存。</summary>
public partial class GpuPage : UserControl
{
    public GpuPage()
    {
        InitializeComponent();
    }

    /// <summary>中心列变窄时隐藏诊断按钮，保留 GPU 摘要。</summary>
    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (GpuActions is null)
        {
            return;
        }

        GpuActions.Visibility = e.NewSize.Width >= 620 ? Visibility.Visible : Visibility.Collapsed;
    }
}
