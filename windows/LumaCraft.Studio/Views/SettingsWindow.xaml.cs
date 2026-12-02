using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using LumaCraft.Studio.Services;
using LumaCraft.Studio.ViewModels;
using LumaCraft.Studio.Views.Dialogs;
using Microsoft.Win32;

namespace LumaCraft.Studio.Views;

/// <summary>设置窗口：剪映衔接、推理参数、存储位置。保存由 ViewModel 校验并落盘。</summary>
public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _viewModel;
    private bool _closeApproved;

    public SettingsWindow(SettingsViewModel viewModel)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = viewModel;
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

    /// <summary>
    /// 规范 1.4/3.10：关闭时若有未保存改动，三选一；取消精确回滚实时主题预览。
    /// 保存失败（权限/磁盘）保持窗口打开，不静默丢弃。
    /// </summary>
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closeApproved || !_viewModel.IsDirty)
        {
            return;
        }

        var dialog = new UnsavedChangesDialog(
            "设置未保存",
            "设置中有未保存的更改。保存后关闭，或放弃这些更改（放弃会回滚主题预览）。",
            "保存设置",
            showRemember: false)
        {
            Owner = this,
        };

        dialog.ShowDialog();
        switch (dialog.Choice)
        {
            case UnsavedChoice.Cancel:
                e.Cancel = true;
                return;

            case UnsavedChoice.Save:
                if (!_viewModel.Save())
                {
                    e.Cancel = true;
                    return;
                }

                break;

            default:
                _viewModel.CancelPreview();
                break;
        }

        _closeApproved = true;
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.S && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            _viewModel.Save();
            e.Handled = true;
            return;
        }

        // 单行输入框内 Enter 保存；多行/下拉框不拦截。
        if (e.Key == Key.Enter && Keyboard.FocusedElement is TextBoxBase)
        {
            _viewModel.Save();
            e.Handled = true;
        }
    }

    private void BrowseBackground_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择背景图片",
            CheckFileExists = true,
            Filter = "图片文件|*.jpg;*.jpeg;*.png;*.webp;*.bmp|所有文件|*.*"
        };

        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.SetBackgroundImage(dialog.FileName);
        }
    }

    private void BrowseExport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new OpenFolderDialog { Title = "选择剪映导出目录", Multiselect = false };
            string current = _viewModel.ExportDirectory;
            if (!string.IsNullOrWhiteSpace(current) && Directory.Exists(current))
            {
                dialog.InitialDirectory = current;
            }

            if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                _viewModel.ExportDirectory = dialog.FolderName;
            }
        }
        catch (Exception ex)
        {
            _viewModel.Banner.Show("选择导出目录失败", ex.Message, ex.ToString(), true);
            AppLog.Error("选择导出目录失败", ex);
        }
    }

    private void BrowseExe_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择剪映可执行文件",
                CheckFileExists = true,
                Filter = "可执行文件|*.exe|所有文件|*.*"
            };

            string current = _viewModel.JianyingExePath;
            if (!string.IsNullOrWhiteSpace(current))
            {
                try
                {
                    dialog.InitialDirectory = Path.GetDirectoryName(current);
                }
                catch (Exception)
                {
                    // 非法初始目录忽略
                }
            }

            if (dialog.ShowDialog(this) == true)
            {
                _viewModel.JianyingExePath = dialog.FileName;
            }
        }
        catch (Exception ex)
        {
            _viewModel.Banner.Show("选择剪映路径失败", ex.Message, ex.ToString(), true);
            AppLog.Error("选择剪映路径失败", ex);
        }
    }
}
