using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LumaCraft.Studio.ViewModels;

namespace LumaCraft.Studio.Views.Pages;

/// <summary>
/// 图库页骨架：接触表 + 工具栏 + 空状态。
/// 双击图片向上抛出事件，由 MainWindow 切换到调色页并同步选中项；
/// 多选变化也由 MainWindow 负责刷新对比工作区，页面本身不持有全局状态。
/// </summary>
public partial class GalleryPage : UserControl
{
    public GalleryPage()
    {
        InitializeComponent();
    }

    /// <summary>请求在调色页打开某张图片。</summary>
    public event EventHandler<ImageItemViewModel>? OpenGradeRequested;

    /// <summary>图库选择变化（供对比工作区同步 2–4 张）。</summary>
    public event EventHandler<IReadOnlyList<ImageItemViewModel>>? SelectionChangedByUser;

    /// <summary>中心列变窄时隐藏筛选/视图等骨架按钮，保留标题与计数。</summary>
    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ToolbarSecondary is null)
        {
            return;
        }

        ToolbarSecondary.Visibility = e.NewSize.Width >= 720 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ContactSheet_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ContactSheet.SelectedItem is ImageItemViewModel image)
        {
            OpenGradeRequested?.Invoke(this, image);
        }
    }

    private void ContactSheet_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && DataContext is MainViewModel)
        {
            RemoveSelectedImages(deleteFiles: false);
            e.Handled = true;
        }
    }

    private void RefreshGallery_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.CleanMissingImages();
        }
    }

    private void DeleteSelected_Click(object sender, RoutedEventArgs e)
    {
        // 图库只负责移除条目，不改动磁盘上的原文件。
        RemoveSelectedImages(deleteFiles: false);
    }

    private void RemoveSelectedImages(bool deleteFiles)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var selected = ContactSheet.SelectedItems
            .OfType<ImageItemViewModel>()
            .ToList();
        if (selected.Count == 0 && ContactSheet.SelectedItem is ImageItemViewModel current)
        {
            selected.Add(current);
        }

        viewModel.RemoveImages(selected, deleteFiles);
    }

    private void ContactSheet_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = ContactSheet.SelectedItems
            .OfType<ImageItemViewModel>()
            .ToList();

        // 与左栏共享同一选区：单选时同步预览，多选时用最后一个作为当前图。
        // 视频不设为当前图片（图片对比无法解码视频），双击时再进入调色页播放。
        if (selected.Count > 0 && DataContext is MainViewModel viewModel)
        {
            ImageItemViewModel last = selected[selected.Count - 1];
            if (!last.IsVideo)
            {
                viewModel.SelectedImage = last;
            }
        }

        SelectionChangedByUser?.Invoke(this, selected);
    }
}
