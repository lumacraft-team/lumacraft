using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using LumaCraft.Studio.Services;
using LumaCraft.Studio.ViewModels;
using Microsoft.Win32;

namespace LumaCraft.Studio.Views.Pages;

/// <summary>
/// 模型页：真实模型目录卡片（安装/续传/取消/校验/删除/本地导入），
/// 与模型管理窗口共享同一 <see cref="ModelManagerViewModel"/>，避免两套状态分叉。
/// 支持后台刷新、搜索过滤与空/错误状态；不在目录中的模型不伪造卡片。
/// </summary>
public partial class ModelsPage : UserControl
{
    private MainViewModel? _viewModel;
    private ICollectionView? _modelsView;
    private string _filterText = string.Empty;
    private bool _hooked;

    public ModelsPage()
    {
        InitializeComponent();
        Loaded += Page_Loaded;
    }

    /// <summary>保留给主窗口的旧入口（模型页已可独立操作，弹窗仅作诊断备用）。</summary>
    public event EventHandler? OpenModelsRequested;

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        _viewModel = viewModel;

        if (_modelsView is null)
        {
            _modelsView = CollectionViewSource.GetDefaultView(viewModel.ModelManager.Models);
            _modelsView.Filter = FilterModel;
            ModelList.ItemsSource = _modelsView;
        }

        if (!_hooked)
        {
            viewModel.ModelManager.ModelsChanged += OnModelsChanged;
            _hooked = true;
        }

        try
        {
            await viewModel.ModelManager.InitializeAsync();
            viewModel.RefreshModelsSummary();
            _modelsView?.Refresh();
            UpdateSearchEmptyState();
        }
        catch (Exception ex)
        {
            AppLog.Error("模型页初始化失败", ex);
            viewModel.ModelManager.Banner.Show("模型页初始化失败", ex.Message, ex.ToString(), true);
        }
    }

    private void OnModelsChanged()
    {
        _viewModel?.RefreshModelsSummary();
    }

    /// <summary>中心列变窄时隐藏搜索框，保留刷新与主操作。</summary>
    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (SearchBox is not null)
        {
            SearchBox.Visibility = e.NewSize.Width >= 720 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        _filterText = SearchBox.Text.Trim();
        _modelsView?.Refresh();
        UpdateSearchEmptyState();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = string.Empty;
        SearchBox.Focus();
    }

    private void UpdateSearchEmptyState()
    {
        if (SearchEmpty is null)
        {
            return;
        }

        bool noMatch = _filterText.Length > 0 && _modelsView is { IsEmpty: true };
        SearchEmpty.Visibility = noMatch ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool FilterModel(object item)
    {
        if (_filterText.Length == 0 || item is not ModelItemViewModel model)
        {
            return true;
        }

        return model.DisplayName.Contains(_filterText, StringComparison.OrdinalIgnoreCase)
               || model.FileName.Contains(_filterText, StringComparison.OrdinalIgnoreCase)
               || model.License.Contains(_filterText, StringComparison.OrdinalIgnoreCase)
               || model.QualityTier.Contains(_filterText, StringComparison.OrdinalIgnoreCase)
               || model.Id.Contains(_filterText, StringComparison.OrdinalIgnoreCase);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        MainViewModel? viewModel = _viewModel ?? DataContext as MainViewModel;
        if (viewModel is null)
        {
            return;
        }

        try
        {
            await viewModel.ModelManager.InitializeAsync();
            viewModel.RefreshModelsSummary();
            _modelsView?.Refresh();
        }
        catch (Exception ex)
        {
            AppLog.Error("刷新模型页失败", ex);
            viewModel.ModelManager.Banner.Show("刷新模型失败", ex.Message, ex.ToString(), true);
        }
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
                Filter = "ONNX 模型|*.onnx|所有文件|*.*",
            };

            if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            {
                return;
            }

            await item.ImportAsync(dialog.FileName);
            _viewModel?.RefreshModelManager();
        }
        catch (Exception ex)
        {
            AppLog.Error("导入模型失败", ex);
            _viewModel?.ModelManager.Banner.Show("导入模型失败", ex.Message, ex.ToString(), true);
        }
    }

    private void OpenModels_Click(object sender, RoutedEventArgs e)
    {
        OpenModelsRequested?.Invoke(this, EventArgs.Empty);
    }
}
