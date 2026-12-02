using System.Windows;
using System.Windows.Controls;
using LumaCraft.Studio.ViewModels;

namespace LumaCraft.Studio.Views.Controls;

/// <summary>右侧工作流面板：预设、节点列表、参数编辑、运行队列/日志与运行控制。</summary>
public partial class WorkflowPanelView : UserControl
{
    public WorkflowPanelView()
    {
        InitializeComponent();
    }

    private void ClearRunLogs_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.Canvas.ClearRunLogs();
        }
    }
}
