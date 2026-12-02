using System.Windows;
using System.Windows.Input;
using LumaCraft.Studio.Services;
using LumaCraft.Studio.ViewModels;
using Microsoft.Win32;

namespace LumaCraft.Studio.Views;

/// <summary>批量处理窗口：队列状态、输出目录与运行/取消。</summary>
public partial class BatchWindow : Window
{
    private readonly BatchViewModel _viewModel;

    public BatchWindow(BatchViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = viewModel;
        Loaded += async (_, _) =>
        {
            try
            {
                // 从主界面「批量文件夹」进入时先按默认（不递归）扫描一次；
                // 递归复选框就在窗口内，用户勾选后可重新扫描。
                if (_viewModel.HasFolder && _viewModel.Items.Count == 0)
                {
                    await _viewModel.ScanFolderAsync();
                }

                if (_viewModel.Items.Count > 0)
                {
                    _viewModel.ValidateBeforeRun();
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("批量处理预检失败", ex);
                _viewModel.Banner.Show("预检失败", ex.Message, ex.ToString(), true);
            }
        };
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // 鼠标提前释放时忽略
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private async void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new OpenFolderDialog
            {
                Title = "选择要批量处理的文件夹",
                Multiselect = false,
            };

            if (!string.IsNullOrWhiteSpace(_viewModel.FolderPath))
            {
                try
                {
                    dialog.InitialDirectory = _viewModel.FolderPath;
                }
                catch (Exception)
                {
                    // 非法初始目录忽略
                }
            }

            if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                _viewModel.FolderPath = dialog.FolderName;
                await _viewModel.ScanFolderAsync();
            }
        }
        catch (Exception ex)
        {
            _viewModel.Banner.Show("选择文件夹失败", ex.Message, ex.ToString(), true);
            AppLog.Error("选择批量文件夹失败", ex);
        }
    }

    private void BrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new OpenFolderDialog { Title = "选择批量输出目录", Multiselect = false };
            if (!string.IsNullOrWhiteSpace(_viewModel.OutputDirectory))
            {
                try
                {
                    dialog.InitialDirectory = _viewModel.OutputDirectory;
                }
                catch (Exception)
                {
                    // 非法初始目录忽略，让系统选择默认位置
                }
            }

            if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                _viewModel.OutputDirectory = dialog.FolderName;
            }
        }
        catch (Exception ex)
        {
            _viewModel.Banner.Show("选择目录失败", ex.Message, ex.ToString(), true);
            AppLog.Error("选择批量输出目录失败", ex);
        }
    }

    private void OpenOutput_Click(object sender, RoutedEventArgs e)
    {
        var result = JianyingService.OpenDirectory(_viewModel.OutputDirectory);
        if (!result.Ok)
        {
            _viewModel.Banner.Show("无法打开输出目录", result.Message, null, true);
        }
    }
}
