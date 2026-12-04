using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using LumaCraft.Core.Lut;
using LumaCraft.Studio.ViewModels;
using LumaCraft.Studio.Views.Controls;
using Microsoft.Win32;

namespace LumaCraft.Studio.Views.Pages;

/// <summary>
/// 调色页：顶部 44px 工具条 + 中心前后对比 + 右侧 340px 可折叠检查器 + 状态栏。
///
/// 交互入口：
/// - 参数全部绑定 <see cref="GradeViewModel"/>；撤销/重做/曲线通道/历史均走其命令；
/// - Ctrl+Z / Ctrl+Y / Ctrl+Shift+Z 在本页内处理（焦点在文本框时保留文本编辑撤销）；
/// - C 快捷键仍由主窗口调用 <see cref="Viewer"/>.CycleCompareMode。
/// </summary>
public partial class GradePage : UserControl
{
    private MainViewModel? _viewModel;

    public GradePage()
    {
        InitializeComponent();
        Loaded += (_, _) => HookViewModel();
        Unloaded += (_, _) => UnhookViewModel();
        DataContextChanged += (_, _) =>
        {
            UnhookViewModel();
            HookViewModel();
        };
    }

    /// <summary>供主窗口的 C 快捷键调用（原图/对比/效果循环）。</summary>
    public CompareView Viewer => CompareViewElement;

    /// <summary>退出视频模式，恢复普通图片预览（之后再加载图片时调用）。</summary>
    public void ExitVideoMode()
    {
        if (!CompareViewElement.IsVideoMode)
        {
            return;
        }

        CompareViewElement.ClearVideo();
        _viewModel?.Video.SetSource(string.Empty, 0);
    }

    private void HookViewModel()
    {
        if (DataContext is MainViewModel viewModel && !ReferenceEquals(viewModel, _viewModel))
        {
            _viewModel = viewModel;
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void UnhookViewModel()
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel = null;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 选中图片时自动离开视频模式，避免图片被视频画面“盖住”。
        if (e.PropertyName == nameof(MainViewModel.SelectedImage) &&
            _viewModel?.SelectedImage is not null)
        {
            ExitVideoMode();
        }
    }

    /// <summary>
    /// 视频直接进入调色页的“原图/对比/效果”三种模式；
    /// 效果预览在后台生成，完成后挂到同一分割线对比视图。
    /// </summary>
    public async void OpenVideo(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        // 视频成为当前输入：清掉图片选中，工作流页的运行目标才会切到视频。
        viewModel.SelectedImage = null;
        viewModel.Video.SetSource(path, 0);
        CompareViewElement.SetVideo(path);
        await Task.CompletedTask;
    }

    private void GradePage_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        ModifierKeys modifiers = Keyboard.Modifiers;
        bool control = (modifiers & ModifierKeys.Control) != 0;
        if (!control)
        {
            return;
        }

        // 文本框内保留原生撤销/重做，避免与曲线/数值输入冲突
        if (Keyboard.FocusedElement is TextBoxBase)
        {
            return;
        }

        bool shift = (modifiers & ModifierKeys.Shift) != 0;
        if (e.Key == Key.Z && shift)
        {
            if (viewModel.Grade.RedoCommand.CanExecute(null))
            {
                viewModel.Grade.RedoCommand.Execute(null);
                e.Handled = true;
            }

            return;
        }

        if (e.Key == Key.Z)
        {
            if (viewModel.Grade.UndoCommand.CanExecute(null))
            {
                viewModel.Grade.UndoCommand.Execute(null);
                e.Handled = true;
            }

            return;
        }

        if (e.Key == Key.Y)
        {
            if (viewModel.Grade.RedoCommand.CanExecute(null))
            {
                viewModel.Grade.RedoCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    private void ImportLut_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "导入 3D LUT",
            Filter = "3D LUT (*.cube;*.look)|*.cube;*.look|Adobe Cube LUT|*.cube|SpeedGrade Look|*.look|所有文件|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        bool? result = dialog.ShowDialog(Window.GetWindow(this));
        if (result != true || string.IsNullOrWhiteSpace(dialog.FileName))
        {
            return;
        }

        try
        {
            string storedPath = viewModel.Grade.ImportLut(dialog.FileName);
            viewModel.ShowBanner("LUT 已导入", $"已复制到：{storedPath}", null, false);
        }
        catch (LutFormatException ex)
        {
            viewModel.ShowBanner("LUT 格式错误", ex.Message, ex.ToString(), true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            viewModel.ShowBanner("导入 LUT 失败", ex.Message, ex.ToString(), true);
        }
    }
}
