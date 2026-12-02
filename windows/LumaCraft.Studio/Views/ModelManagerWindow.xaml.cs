using System.Windows;
using System.Windows.Input;
using LumaCraft.Studio.Services;
using LumaCraft.Studio.ViewModels;
using Microsoft.Win32;

namespace LumaCraft.Studio.Views;

/// <summary>模型管理窗口：卡片安装/取消/删除/校验、本地导入与 CUDA 驱动探测。</summary>
public partial class ModelManagerWindow : Window
{
    private readonly ModelManagerViewModel _viewModel;

    public ModelManagerWindow(ModelManagerViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = viewModel;

        Loaded += async (_, _) =>
        {
            try
            {
                await _viewModel.InitializeAsync();
            }
            catch (Exception ex)
            {
                AppLog.Error("模型管理初始化失败", ex);
                _viewModel.Banner.Show("模型管理初始化失败", ex.Message, ex.ToString(), true);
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

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element ||
            element.DataContext is not ModelItemViewModel item)
        {
            return;
        }

        try
        {
            var dialog = new OpenFileDialog
            {
                Title = $"导入本地 ONNX 模型：{item.DisplayName}",
                CheckFileExists = true,
                Filter = "ONNX 模型|*.onnx|所有文件|*.*"
            };

            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            await item.ImportAsync(dialog.FileName);
        }
        catch (Exception ex)
        {
            AppLog.Error("导入模型失败", ex);
            _viewModel.Banner.Show("导入模型失败", ex.Message, ex.ToString(), true);
        }
    }
}
