using System.Windows;
using System.Windows.Controls;

namespace LumaCraft.Studio.Views.Pages;

/// <summary>批量页骨架：完整页面能力未接入前，提供打开现有批量窗口的入口。</summary>
public partial class BatchPage : UserControl
{
    public BatchPage()
    {
        InitializeComponent();
    }

    /// <summary>请求主窗口打开现有批量窗口（使用图库选中项）。</summary>
    public event EventHandler? OpenBatchRequested;

    /// <summary>中心列变窄时只保留页面名与主按钮。</summary>
    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (BatchSubtitle is null || BatchBadge is null)
        {
            return;
        }

        Visibility secondary = e.NewSize.Width >= 620 ? Visibility.Visible : Visibility.Collapsed;
        BatchSubtitle.Visibility = secondary;
        BatchBadge.Visibility = secondary;
    }

    private void OpenBatch_Click(object sender, RoutedEventArgs e)
    {
        OpenBatchRequested?.Invoke(this, EventArgs.Empty);
    }
}
