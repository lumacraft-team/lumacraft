using System.IO;
using System.Windows;
using System.Windows.Controls;
using LumaCraft.Studio.Services;
using LumaCraft.Studio.ViewModels;
using Microsoft.Win32;

namespace LumaCraft.Studio.Views.Pages;

/// <summary>
/// 视频补帧页：选择/拖入视频、输出与编码参数、RIFE 模型安装、GPU 门控、
/// 真实 FrameInterpolator 运行进度、取消、失败回退与日志。
/// 视图只负责文件对话框与拖放；所有状态与线程调度在 <see cref="InterpolateViewModel"/>。
/// </summary>
public partial class InterpolatePage : UserControl
{
    private InterpolateViewModel? _viewModel;

    public InterpolatePage()
    {
        InitializeComponent();
        Loaded += Page_Loaded;
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_viewModel is null)
            {
                if (DataContext is MainViewModel main)
                {
                    _viewModel = main.CreateInterpolateViewModel();
                    DataContext = _viewModel;
                }
                else if (DataContext is InterpolateViewModel existing)
                {
                    _viewModel = existing;
                }
            }

            if (_viewModel is null)
            {
                return;
            }

            await _viewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            AppLog.Error("视频补帧页初始化失败", ex);
            UiLog.Error($"视频补帧页初始化失败：{ex.Message}", "补帧");
        }
    }

    private async void SelectVideo_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        try
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择要补帧的视频",
                CheckFileExists = true,
                Filter = "视频文件|*.mp4;*.mov;*.mkv;*.webm;*.avi|所有文件|*.*"
            };

            string current = _viewModel.InputPath;
            if (current.Length > 0 && File.Exists(current))
            {
                dialog.InitialDirectory = Path.GetDirectoryName(current) ?? string.Empty;
            }

            if (dialog.ShowDialog(Window.GetWindow(this)) == true &&
                !string.IsNullOrWhiteSpace(dialog.FileName))
            {
                await _viewModel.SetInputFileAsync(dialog.FileName);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("选择视频失败", ex);
            UiLog.Error($"选择视频失败：{ex.Message}", "补帧");
        }
    }

    private void SelectOutputDirectory_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        try
        {
            var dialog = new OpenFolderDialog
            {
                Title = "选择补帧输出目录",
                Multiselect = false
            };

            string current = _viewModel.OutputDirectory;
            if (Directory.Exists(current))
            {
                dialog.InitialDirectory = current;
            }

            if (dialog.ShowDialog(Window.GetWindow(this)) == true &&
                !string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                _viewModel.OutputDirectory = dialog.FolderName;
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("选择输出目录失败", ex);
            UiLog.Error($"选择输出目录失败：{ex.Message}", "补帧");
        }
    }

    private async void ImportModel_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        try
        {
            var dialog = new OpenFileDialog
            {
                Title = "导入本地 RIFE ONNX 模型",
                CheckFileExists = true,
                Filter = "ONNX 模型|*.onnx|所有文件|*.*"
            };

            if (dialog.ShowDialog(Window.GetWindow(this)) == true &&
                !string.IsNullOrWhiteSpace(dialog.FileName))
            {
                await _viewModel.ImportModelAsync(dialog.FileName);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("导入 RIFE 模型失败", ex);
            UiLog.Error($"导入 RIFE 模型失败：{ex.Message}", "补帧");
        }
    }

    private void DropZone_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void DropZone_Drop(object sender, DragEventArgs e)
    {
        if (_viewModel is null || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        try
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                string? file = paths.FirstOrDefault(path => File.Exists(path));
                if (file is null)
                {
                    return;
                }

                await _viewModel.SetInputFileAsync(file);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("拖入视频失败", ex);
            UiLog.Error($"拖入视频失败：{ex.Message}", "补帧");
        }
        finally
        {
            e.Handled = true;
        }
    }
}
