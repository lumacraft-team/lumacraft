using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LumaCraft.Studio.Services;
using LumaCraft.Studio.ViewModels;
using Microsoft.Win32;

namespace LumaCraft.Studio.Views;

/// <summary>
/// “手机同步”窗口：展示服务状态、配对码、接收数与设备列表。
/// 窗口关闭只停止倒计时，不停止后台服务（协议要求服务可在窗口关闭后继续运行）。
/// </summary>
public partial class PhoneSyncWindow : Window
{
    private readonly PhoneSyncViewModel _viewModel;

    public PhoneSyncWindow(PhoneSyncViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = viewModel;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _viewModel.Activate();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _viewModel.Deactivate();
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

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new OpenFolderDialog
            {
                Title = "选择手机同步接收文件夹",
                Multiselect = false,
            };

            string current = _viewModel.SyncDirectory;
            if (!string.IsNullOrWhiteSpace(current) && Directory.Exists(current))
            {
                dialog.InitialDirectory = current;
            }

            if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                _viewModel.SetSyncDirectory(dialog.FolderName);
            }
        }
        catch (Exception ex)
        {
            _viewModel.Banner.Show("选择同步文件夹失败", ex.Message, ex.ToString(), true);
            AppLog.Error("选择手机同步文件夹失败", ex);
        }
    }

    private void RemoveDevice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: PhoneSyncDeviceItem device })
        {
            return;
        }

        MessageBoxResult result = MessageBox.Show(
            this,
            $"确定取消与“{device.Name}”的配对？\n\n该设备的 token 将立即失效，手机端需要重新输入配对码。",
            "手机同步",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (result == MessageBoxResult.Yes)
        {
            _viewModel.RemoveDevice(device.Token);
        }

        e.Handled = true;
    }
}
