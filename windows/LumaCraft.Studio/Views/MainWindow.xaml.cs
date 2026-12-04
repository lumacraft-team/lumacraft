using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LumaCraft.Studio.Docking;
using LumaCraft.Studio.Services;
using LumaCraft.Studio.ViewModels;
using LumaCraft.Studio.Views.Dialogs;
using LumaCraft.Studio.Views.Pages;
using Microsoft.Win32;

namespace LumaCraft.Studio.Views;

/// <summary>
/// 主窗口壳层：
/// - 标题栏 52 / 标签栏 40 / 可折叠图库 272 / 中心页面 / 检查器 360 / 状态栏 32；
/// - 日志抽屉默认隐藏，位于状态栏上方，可调高 136–280 且保证主内容 ≥360；
/// - 页面标签使用 ContentControl 承载页面实例，标签条与内容分离，切换标签不重建页面状态；
/// - 图库/检查器/日志由 DockHost 支持浮动与召回；布局写入 %LOCALAPPDATA%/LumaCraft/ui-layout.json。
/// 首版边界：不做任意标签撕裂/嵌套 Dock；线程规则保持 ViewModel 既有约束（UI 线程只改可见状态）。
/// </summary>
public partial class MainWindow : Window
{
    private static readonly string[] PageOrder =
    {
        "gallery", "grade", "compare", "interpolate", "batch", "cv", "workflow", "gpu", "models",
    };

    private readonly Dictionary<string, TabItem> _tabs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UIElement> _pages = new(StringComparer.Ordinal);
    private readonly HashSet<string> _closedTabs = new(StringComparer.Ordinal);
    private readonly LayoutStore _layoutStore = new();

    private MainViewModel? _viewModel;
    private bool _closeConfirmed;
    private bool _layoutLoaded;
    private string _activePageKey = "gallery";

    private DockHost? _dockHost;
    private ComparePage? _comparePage;
    private GradePage? _gradePage;
    private PhoneSyncWindow? _phoneSyncWindow;

    private double _libraryWidth = 272;
    private double _inspectorWidth = 360;
    private double _logHeight = 176;
    private int _lastCompareCount;

    public MainWindow()
    {
        InitializeComponent();
        BuildPages();
        RegisterTabs();
        DataContextChanged += OnDataContextChanged;
        // 外部删除文件后，重新切回窗口时自动清理失效缩略图。
        Activated += (_, _) => Vm?.CleanMissingImages();

        // 首屏选中图库；SelectionChanged 会同步内容与检查器
        PageTabs.SelectedIndex = 0;
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void BuildPages()
    {
        var gallery = new GalleryPage();
        gallery.OpenGradeRequested += (_, image) => OpenImageInGrade(image);
        gallery.SelectionChangedByUser += (_, images) => SyncCompareImages(images);
        _pages["gallery"] = gallery;

        _gradePage = new GradePage();
        _pages["grade"] = _gradePage;

        _comparePage = new ComparePage();
        _pages["compare"] = _comparePage;

        _pages["workflow"] = new WorkflowPage();

        var batch = new BatchPage();
        batch.OpenBatchRequested += (_, _) => OpenBatch();
        _pages["batch"] = batch;

        var models = new ModelsPage();
        models.OpenModelsRequested += (_, _) => OpenModelManager();
        _pages["models"] = models;

        _pages["cv"] = new CvPage();
        _pages["interpolate"] = new InterpolatePage();
        _pages["gpu"] = new GpuPage();
    }

    private void RegisterTabs()
    {
        _tabs["gallery"] = TabGallery;
        _tabs["grade"] = TabGrade;
        _tabs["compare"] = TabCompare;
        _tabs["workflow"] = TabWorkflow;
        _tabs["batch"] = TabBatch;
        _tabs["models"] = TabModels;
        _tabs["cv"] = TabCv;
        _tabs["interpolate"] = TabInterpolate;
        _tabs["gpu"] = TabGpu;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UnhookViewModel();
        if (e.NewValue is MainViewModel viewModel)
        {
            _viewModel = viewModel;
            viewModel.Logs.CollectionChanged += OnLogsChanged;
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void UnhookViewModel()
    {
        if (_viewModel is not null)
        {
            _viewModel.Logs.CollectionChanged -= OnLogsChanged;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel = null;
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null && DataContext is MainViewModel viewModel)
        {
            _viewModel = viewModel;
            viewModel.Logs.CollectionChanged += OnLogsChanged;
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }

        InitializeDockHost();

        // 220ms 入场：淡入 + 轻微上移；Motion 在系统关闭动画时直接落到终态。
        Motion.FadeInSlideUp(RootLayout, 10, 220);

        ApplySavedLayout();
        UpdateLogVisibility();
        UpdateResponsiveChrome();
        ScrollLogToEnd();
    }

    private void InitializeDockHost()
    {
        if (_dockHost is not null)
        {
            return;
        }

        _dockHost = new DockHost(this);
        _dockHost.Register(LibraryHost);
        _dockHost.Register(InspectorHost);
        _dockHost.Register(LogHost);
        _dockHost.FloatingChanged += SaveLayout;

        LibraryHost.CollapseRequested += (_, _) => CollapseLibrary();
        InspectorHost.CollapseRequested += (_, _) => CollapseInspector();
        LogHost.CollapseRequested += (_, _) =>
        {
            if (_viewModel is not null)
            {
                _viewModel.IsLogVisible = false;
            }
        };
    }

    private void ApplySavedLayout()
    {
        UiLayoutState state;
        try
        {
            state = _layoutStore.Load();
        }
        catch (Exception ex)
        {
            AppLog.Error("加载布局失败，使用默认布局", ex);
            state = new UiLayoutState();
        }

        // 窗口位置/尺寸：已由 LayoutStore.Normalize 夹到虚拟桌面范围
        Width = Math.Max(MinWidth, state.Window.Width);
        Height = Math.Max(MinHeight, state.Window.Height);
        if (double.IsFinite(state.Window.Left) && double.IsFinite(state.Window.Top))
        {
            Left = state.Window.Left;
            Top = state.Window.Top;
        }

        _libraryWidth = Math.Clamp(state.LibraryWidth, 208, 420);
        _inspectorWidth = Math.Clamp(state.InspectorWidth, 296, 440);
        _logHeight = Math.Clamp(state.LogHeight, 136, 280);

        LibraryColumn.Width = new GridLength(_libraryWidth);
        InspectorColumn.Width = new GridLength(_inspectorWidth);

        if (!state.LibraryVisible)
        {
            CollapseLibrary(applyWidth: false);
        }

        if (!state.InspectorVisible)
        {
            CollapseInspector(applyWidth: false);
        }

        _layoutLoaded = true;

        // 标签页最后恢复，确保页面实例已创建
        if (!string.IsNullOrWhiteSpace(state.ActiveTab))
        {
            ActivatePage(state.ActiveTab, selectTab: true);
        }

        if (string.Equals(state.Window.State, "Maximized", StringComparison.OrdinalIgnoreCase))
        {
            WindowState = WindowState.Maximized;
        }

        // 浮动面板在窗口显示后再恢复；quiet 避免启动即写盘
        try
        {
            _dockHost?.RestoreFloating(state);
        }
        catch (Exception ex)
        {
            AppLog.Error("恢复浮动面板失败", ex);
        }

        if (state.LogVisible && _viewModel is not null)
        {
            _viewModel.IsLogVisible = true;
        }

        UpdateLogVisibility();
    }

    private void SaveLayout()
    {
        if (!_layoutLoaded || _dockHost is null)
        {
            return;
        }

        try
        {
            Rect bounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Math.Max(Width, MinWidth), Math.Max(Height, MinHeight))
                : RestoreBounds;

            var state = new UiLayoutState
            {
                SchemaVersion = 1,
                Window = new WindowLayout
                {
                    Left = bounds.Left,
                    Top = bounds.Top,
                    Width = bounds.Width,
                    Height = bounds.Height,
                    State = WindowState == WindowState.Maximized ? "Maximized" : "Normal",
                },
                LibraryWidth = _libraryWidth,
                InspectorWidth = _inspectorWidth,
                LibraryVisible = LibraryHost.Visibility == Visibility.Visible,
                InspectorVisible = InspectorHost.Visibility == Visibility.Visible,
                LogVisible = _viewModel?.IsLogVisible == true,
                LogHeight = _logHeight,
                ActiveTab = _activePageKey,
            };

            _dockHost.SaveLayout(state);
        }
        catch (Exception ex)
        {
            AppLog.Error("保存布局失败", ex);
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closeConfirmed)
        {
            return;
        }

        MainViewModel? viewModel = Vm;
        if (viewModel is null)
        {
            return;
        }

        if (viewModel.IsRunning)
        {
            MessageBoxResult result = MessageBox.Show(
                this,
                "工作流正在运行，关闭窗口将取消当前任务。\n\n确定关闭？",
                "LumaCraft Studio",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (result != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }

        // 先保存设置策略，再处理工作流草稿；两者独立，保存失败会阻止关闭。
        if (!EnsureWorkflowSavedBeforeClose())
        {
            e.Cancel = true;
            return;
        }

        SaveLayout();
        _dockHost?.Dispose();
        _dockHost = null;

        viewModel.Shutdown();
        UnhookViewModel();
        _closeConfirmed = true;
    }

    // ============================ 标签页 ============================

    private void PageTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PageContentHost is null || PageTabs.SelectedItem is not TabItem tab ||
            tab.Tag is not string key || !_pages.TryGetValue(key, out UIElement? page))
        {
            return;
        }

        _activePageKey = key;
        PageContentHost.Content = page;
        UpdateInspectorForPage(key);

        // 规范 2.5：内容 180ms 淡入 + 8 DIP 上移；壳层不移动。
        Motion.FadeInSlideUp(PageContentHost, 8, 180);
    }

    private void CloseTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key })
        {
            return;
        }

        CloseTab(key);
        e.Handled = true;
    }

    /// <summary>
    /// 关闭指定标签：图库固定不可关闭；工作流脏时先走保存/不保存/取消流程。
    /// 关闭活动标签后优先选择右侧邻居，其次左侧，最后回到图库。
    /// </summary>
    private void CloseTab(string key)
    {
        if (key == "gallery" || !_tabs.TryGetValue(key, out TabItem? tab))
        {
            return;
        }

        if (key == "workflow" && !EnsureWorkflowSavedBeforeClose())
        {
            return;
        }

        bool wasActive = ReferenceEquals(PageTabs.SelectedItem, tab);
        tab.Visibility = Visibility.Collapsed;
        _closedTabs.Add(key);

        if (!wasActive)
        {
            return;
        }

        TabItem? next = null;
        int index = PageTabs.Items.IndexOf(tab);
        for (int i = index + 1; i < PageTabs.Items.Count; i++)
        {
            if (PageTabs.Items[i] is TabItem candidate && candidate.Visibility == Visibility.Visible)
            {
                next = candidate;
                break;
            }
        }

        if (next is null)
        {
            for (int i = index - 1; i >= 0; i--)
            {
                if (PageTabs.Items[i] is TabItem candidate && candidate.Visibility == Visibility.Visible)
                {
                    next = candidate;
                    break;
                }
            }
        }

        PageTabs.SelectedItem = next ?? TabGallery;
    }

    /// <summary>
    /// 未保存工作流退出保护（规范 10.4 / GAP-UNSAVED-01）：
    /// 依次遵循用户记住的策略；ask 时弹出三选一对话框，保存失败则保持页面打开。
    /// </summary>
    private bool EnsureWorkflowSavedBeforeClose()
    {
        MainViewModel? viewModel = Vm;
        if (viewModel is null || !viewModel.Canvas.IsDirty)
        {
            return true;
        }

        string policy = UnsavedWorkflowPolicies.Normalize(viewModel.UnsavedWorkflowPolicy);
        if (policy == UnsavedWorkflowPolicies.Save)
        {
            return viewModel.SaveWorkflow();
        }

        if (policy == UnsavedWorkflowPolicies.Discard)
        {
            return true;
        }

        var dialog = new UnsavedChangesDialog(
            "未保存的工作流",
            $"工作流“{viewModel.Canvas.Name}”有未保存的修改。保存后继续，或放弃这些修改。",
            "保存并继续",
            showRemember: true)
        {
            Owner = this,
        };

        dialog.ShowDialog();
        if (dialog.Choice == UnsavedChoice.Cancel)
        {
            return false;
        }

        if (dialog.Remember)
        {
            viewModel.UnsavedWorkflowPolicy = dialog.Choice == UnsavedChoice.Save
                ? UnsavedWorkflowPolicies.Save
                : UnsavedWorkflowPolicies.Discard;
        }

        if (dialog.Choice == UnsavedChoice.Save)
        {
            return viewModel.SaveWorkflow();
        }

        return true;
    }

    private void ReopenTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string key })
        {
            ActivatePage(key, selectTab: true);
        }
    }

    private void ActivatePage(string key, bool selectTab)
    {
        if (!_tabs.TryGetValue(key, out TabItem? tab))
        {
            return;
        }

        tab.Visibility = Visibility.Visible;
        _closedTabs.Remove(key);

        if (selectTab)
        {
            PageTabs.SelectedItem = tab;
        }
    }

    private void UpdateInspectorForPage(string key)
    {
        if (InspectorWorkflow is null)
        {
            return;
        }

        bool workflow = key == "workflow";
        InspectorWorkflow.Visibility = workflow ? Visibility.Visible : Visibility.Collapsed;
        InspectorGeneric.Visibility = workflow ? Visibility.Collapsed : Visibility.Visible;

        (PageContextTitle.Text, PageContextNote.Text) = key switch
        {
            "gallery" => ("图库", "选中图片信息；多选 2–4 张可进入对比。"),
            "grade" => ("调色", "手动调色参数与曲线；视频预览直接嵌在本页，按当前工作流逐节点处理全部帧。"),
            "compare" => ("对比", "对比布局骨架：1×2 / 2×2 / 主+辅；同步缩放/差值/混合/截图待接入。"),
            "workflow" => ("工作流", "参数/节点/运行面板复用现有工作流检查器。"),
            "batch" => ("批量", "批量页骨架：完整来源/扫描/冲突策略仍在模态窗口。"),
            "models" => ("模型", "模型页骨架：安装/校验/详情见模型管理窗口（Ctrl+M）。"),
            "cv" => ("CV 工具箱", "任务配置、队列与日志待接入；FFmpeg 服务已存在于 Core。"),
            "interpolate" => ("视频补帧", "RIFE 模型可按需下载；GPU 门控与补帧页已接入，CUDA 不可用时自动回退 CPU。"),
            "gpu" => ("GPU 能力", "只展示真实 CUDA 摘要，不伪造档位/显存；DLSS 5 明确不可用。"),
            _ => ("检查器", string.Empty),
        };
    }

    // ============================ 图库与对比 ============================

    private void LibraryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = LibraryList.SelectedItems
            .OfType<ImageItemViewModel>()
            .ToList();
        SyncCompareImages(selected);
    }

    /// <summary>左栏双击：视频进入调色页播放；图片双击也直接进入调色页。</summary>
    private void LibraryList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        if (ItemsControl.ContainerFromElement(LibraryList, source) is ListBoxItem
            { DataContext: ImageItemViewModel image })
        {
            OpenImageInGrade(image);
            e.Handled = true;
        }
    }

    private void SyncCompareImages(IReadOnlyList<ImageItemViewModel> images)
    {
        try
        {
            var stills = images.Where(item => !item.IsVideo).ToList();
            _lastCompareCount = stills.Count;
            _comparePage?.CompareWorkspace.SetImages(stills);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"同步对比工作区失败：{ex.Message}");
        }
    }

    private void OpenImageInGrade(ImageItemViewModel image)
    {
        if (image.IsVideo)
        {
            // 调色页第一次显示前不继承 DataContext：先切页，等布局完成后再打开视频，
            // 否则 OpenVideo 会因为 DataContext 为空直接返回，只剩一个空白预览。
            ActivatePage("grade", selectTab: true);
            Dispatcher.BeginInvoke(
                new Action(() => _gradePage?.OpenVideo(image.FilePath)),
                DispatcherPriority.Loaded);
            return;
        }

        _gradePage?.ExitVideoMode();
        if (_viewModel is not null)
        {
            _viewModel.SelectedImage = image;
        }

        ActivatePage("grade", selectTab: true);
    }

    // ============================ 折叠/浮动/布局 ============================

    private void CollapseLibrary(bool applyWidth = true)
    {
        if (_dockHost?.IsFloating("library") == true)
        {
            _dockHost.Redock("library", quiet: true);
        }

        double width = LibraryColumn.ActualWidth > 60 ? LibraryColumn.ActualWidth : _libraryWidth;
        _libraryWidth = Math.Clamp(width, 208, 420);
        LibraryColumn.Width = new GridLength(48);
        LibraryHost.Visibility = Visibility.Collapsed;
        LibraryRail.Visibility = Visibility.Visible;
        LibrarySplitter.Visibility = Visibility.Collapsed;
        if (applyWidth)
        {
            SaveLayout();
        }
    }

    private void LibraryExpand_Click(object sender, RoutedEventArgs e)
    {
        LibraryColumn.Width = new GridLength(Math.Clamp(_libraryWidth, 208, 420));
        LibraryHost.Visibility = Visibility.Visible;
        LibraryRail.Visibility = Visibility.Collapsed;
        LibrarySplitter.Visibility = Visibility.Visible;
        SaveLayout();
    }

    private void CollapseInspector(bool applyWidth = true)
    {
        if (_dockHost?.IsFloating("inspector") == true)
        {
            _dockHost.Redock("inspector", quiet: true);
        }

        double width = InspectorColumn.ActualWidth > 60 ? InspectorColumn.ActualWidth : _inspectorWidth;
        _inspectorWidth = Math.Clamp(width, 296, 440);
        InspectorColumn.Width = new GridLength(44);
        InspectorHost.Visibility = Visibility.Collapsed;
        InspectorRail.Visibility = Visibility.Visible;
        InspectorSplitter.Visibility = Visibility.Collapsed;
        if (applyWidth)
        {
            SaveLayout();
        }
    }

    private void InspectorExpand_Click(object sender, RoutedEventArgs e)
    {
        InspectorColumn.Width = new GridLength(Math.Clamp(_inspectorWidth, 296, 440));
        InspectorHost.Visibility = Visibility.Visible;
        InspectorRail.Visibility = Visibility.Collapsed;
        InspectorSplitter.Visibility = Visibility.Visible;
        SaveLayout();
    }

    private void LibrarySplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _libraryWidth = Math.Clamp(LibraryColumn.ActualWidth, 208, 420);
        LibraryColumn.Width = new GridLength(_libraryWidth);
        SaveLayout();
    }

    private void InspectorSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _inspectorWidth = Math.Clamp(InspectorColumn.ActualWidth, 296, 440);
        InspectorColumn.Width = new GridLength(_inspectorWidth);
        SaveLayout();
    }

    private void LogSplitter_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (LogHost.Visibility != Visibility.Visible)
        {
            return;
        }

        // 主内容不得低于 360 DIP：按窗口实际高度计算日志上限
        double available = RootLayout.ActualHeight - 52 - 40 - 32 - 8 - 360;
        double max = Math.Max(136, Math.Min(280, available));
        _logHeight = Math.Clamp(LogRow.Height.Value - e.VerticalChange, 136, max);
        LogRow.Height = new GridLength(_logHeight);
        e.Handled = true;
    }

    private void LogSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        SaveLayout();
    }

    private void UpdateLogVisibility()
    {
        if (LogHost is null)
        {
            return;
        }

        bool visible = _viewModel?.IsLogVisible == true;
        if (!visible && _dockHost?.IsFloating("log") == true)
        {
            _dockHost.Redock("log", quiet: true);
        }

        if (visible)
        {
            LogSplitterRow.Height = new GridLength(8);
            LogRow.Height = new GridLength(Math.Clamp(_logHeight, 136, 280));
            LogSplitter.Visibility = Visibility.Visible;
            LogHost.Visibility = Visibility.Visible;
            Motion.FadeIn(LogHost, 180);
        }
        else
        {
            LogSplitterRow.Height = new GridLength(0);
            LogRow.Height = new GridLength(0);
            LogSplitter.Visibility = Visibility.Collapsed;
            LogHost.Visibility = Visibility.Collapsed;
            LogHost.Opacity = 1;
        }
    }

    private void ResetLayout_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _dockHost?.RedockAll();
            _libraryWidth = 272;
            _inspectorWidth = 360;
            _logHeight = 176;
            LibraryColumn.Width = new GridLength(_libraryWidth);
            InspectorColumn.Width = new GridLength(_inspectorWidth);
            LibraryHost.Visibility = Visibility.Visible;
            InspectorHost.Visibility = Visibility.Visible;
            LibraryRail.Visibility = Visibility.Collapsed;
            InspectorRail.Visibility = Visibility.Collapsed;
            LibrarySplitter.Visibility = Visibility.Visible;
            InspectorSplitter.Visibility = Visibility.Visible;

            if (_viewModel is not null)
            {
                _viewModel.IsLogVisible = false;
            }

            UpdateLogVisibility();
            ActivatePage("gallery", selectTab: true);
            SaveLayout();
            AppLog.Info("壳层布局已重置为默认值。");
        }
        catch (Exception ex)
        {
            AppLog.Error("重置布局失败", ex);
        }
    }

    private void LayoutPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string preset })
        {
            ApplyLayoutPreset(preset);
        }
    }

    /// <summary>
    /// 布局预设（规范 2.11）：只调整布局与页面，不关闭标签、不丢数据、不重置画布内容。
    /// </summary>
    private void ApplyLayoutPreset(string preset)
    {
        try
        {
            _dockHost?.RedockAll();
            switch (preset)
            {
                case "grade":
                    ActivatePage("grade", selectTab: true);
                    ShowLibrary(248);
                    ShowInspector(360);
                    HideLog();
                    break;

                case "workflow":
                    ActivatePage("workflow", selectTab: true);
                    CollapseLibrary(applyWidth: false);
                    ShowInspector(380);
                    HideLog();
                    break;

                case "compare":
                    ActivatePage("compare", selectTab: true);
                    ShowLibrary(248);
                    ShowInspector(304);
                    HideLog();
                    break;

                case "minimal":
                    CollapseLibrary(applyWidth: false);
                    CollapseInspector(applyWidth: false);
                    HideLog();
                    break;
            }

            UpdateLogVisibility();
            SaveLayout();
            AppLog.Info($"已应用布局预设：{preset}");
        }
        catch (Exception ex)
        {
            AppLog.Error("应用布局预设失败", ex);
        }
    }

    private void HideLog()
    {
        if (_viewModel is not null)
        {
            _viewModel.IsLogVisible = false;
        }
    }

    private void ShowLibrary(double width)
    {
        _libraryWidth = Math.Clamp(width, 208, 420);
        LibraryColumn.Width = new GridLength(_libraryWidth);
        LibraryHost.Visibility = Visibility.Visible;
        LibraryRail.Visibility = Visibility.Collapsed;
        LibrarySplitter.Visibility = Visibility.Visible;
    }

    private void ShowInspector(double width)
    {
        _inspectorWidth = Math.Clamp(width, 296, 440);
        InspectorColumn.Width = new GridLength(_inspectorWidth);
        InspectorHost.Visibility = Visibility.Visible;
        InspectorRail.Visibility = Visibility.Collapsed;
        InspectorSplitter.Visibility = Visibility.Visible;
    }

    // ============================ 键盘与窗口 ============================

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        MainViewModel? viewModel = Vm;
        if (viewModel is null)
        {
            return;
        }

        ModifierKeys modifiers = Keyboard.Modifiers;
        bool control = (modifiers & ModifierKeys.Control) != 0;
        bool shift = (modifiers & ModifierKeys.Shift) != 0;
        bool alt = (modifiers & ModifierKeys.Alt) != 0;

        // 布局预设：Ctrl+Alt+1..4（必须先于 Ctrl+1..9 处理，否则 Alt 组合会被页面切换吞掉）
        if (control && alt && e.Key is >= Key.D1 and <= Key.D4)
        {
            string[] presets = { "grade", "workflow", "compare", "minimal" };
            ApplyLayoutPreset(presets[e.Key - Key.D1]);
            e.Handled = true;
            return;
        }

        if (control && alt && e.Key is >= Key.NumPad1 and <= Key.NumPad4)
        {
            string[] presets = { "grade", "workflow", "compare", "minimal" };
            ApplyLayoutPreset(presets[e.Key - Key.NumPad1]);
            e.Handled = true;
            return;
        }

        if (control && e.Key is >= Key.D1 and <= Key.D9)
        {
            ActivatePage(PageOrder[e.Key - Key.D1], selectTab: true);
            e.Handled = true;
            return;
        }

        if (control && e.Key is >= Key.NumPad1 and <= Key.NumPad9)
        {
            ActivatePage(PageOrder[e.Key - Key.NumPad1], selectTab: true);
            e.Handled = true;
            return;
        }

        if (control && e.Key == Key.O)
        {
            OpenImagesFromKeyboard();
            e.Handled = true;
            return;
        }

        // 手机同步：Ctrl+Shift+P（普通 Ctrl+P 留给未来的打印/命令面板）
        if (control && shift && e.Key == Key.P)
        {
            OpenPhoneSync();
            e.Handled = true;
            return;
        }

        if (control && e.Key == Key.S)
        {
            if (viewModel.SaveWorkflowCommand.CanExecute(null))
            {
                viewModel.SaveWorkflowCommand.Execute(null);
            }

            e.Handled = true;
            return;
        }

        if (control && e.Key == Key.M)
        {
            OpenModelManager();
            e.Handled = true;
            return;
        }

        if (control && e.Key == Key.B)
        {
            if (shift)
            {
                OpenBatchFolder();
            }
            else
            {
                OpenBatch();
            }

            e.Handled = true;
            return;
        }

        if (control && e.Key == Key.L)
        {
            viewModel.IsLogVisible = !viewModel.IsLogVisible;
            e.Handled = true;
            return;
        }

        if (control && e.Key == Key.OemComma)
        {
            OpenSettingsWindow();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F5)
        {
            if (viewModel.RunCommand.CanExecute(null))
            {
                viewModel.RunCommand.Execute(null);
            }

            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && viewModel.IsRunning)
        {
            if (viewModel.CancelCommand.CanExecute(null))
            {
                viewModel.CancelCommand.Execute(null);
            }

            e.Handled = true;
            return;
        }

        if (e.Key == Key.C && modifiers == ModifierKeys.None && !IsTextEditing())
        {
            // 图库多选 2–4 张 → 进入对比；调色页 → 单图前后模式循环
            if (_activePageKey == "grade")
            {
                _gradePage?.Viewer.CycleCompareMode();
                e.Handled = true;
            }
            else if (_lastCompareCount is >= 2 and <= 4)
            {
                ActivatePage("compare", selectTab: true);
                e.Handled = true;
            }

            return;
        }

        // 视频模式：空格键播放 / 暂停（和普通播放器一致）
        if (e.Key == Key.Space && modifiers == ModifierKeys.None && !IsTextEditing() &&
            _activePageKey == "grade" && _gradePage?.Viewer.IsVideoMode == true)
        {
            _gradePage.Viewer.ToggleVideoPlayback();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F1)
        {
            OpenShortcutHelp();
            e.Handled = true;
        }
    }

    private void ShortcutHelp_Click(object sender, RoutedEventArgs e)
    {
        OpenShortcutHelp();
    }

    private void OpenShortcutHelp()
    {
        try
        {
            var help = new ShortcutHelpWindow { Owner = this };
            help.ShowDialog();
        }
        catch (Exception ex)
        {
            AppLog.Error("打开快捷键总表失败", ex);
        }
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (MaxButton is not null)
        {
            MaxButton.Content = WindowState == WindowState.Maximized ? "" : "";
            MaxButton.ToolTip = WindowState == WindowState.Maximized ? "还原" : "最大化";
        }
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveChrome();
    }

    private void UpdateResponsiveChrome()
    {
        if (BrandSubtitle is null || ModelsButton is null)
        {
            return;
        }

        // 总宽 <1320 隐藏品牌副标题；<1240 把“模型/手机”收进项目菜单（TAB 与关闭按钮不隐藏）
        BrandSubtitle.Visibility = ActualWidth < 1320 ? Visibility.Collapsed : Visibility.Visible;
        Visibility compact = ActualWidth < 1240 ? Visibility.Collapsed : Visibility.Visible;
        ModelsButton.Visibility = compact;
        PhoneSyncButton.Visibility = compact;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || HasButtonAncestor(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // 鼠标已提前释放时 DragMove 会抛异常，忽略即可
        }
    }

    private void Project_Click(object sender, RoutedEventArgs e)
    {
        if (ProjectButton.ContextMenu is null)
        {
            return;
        }

        ProjectButton.ContextMenu.PlacementTarget = ProjectButton;
        ProjectButton.ContextMenu.Placement = PlacementMode.Bottom;
        ProjectButton.ContextMenu.IsOpen = true;
    }

    private void GpuBadge_Click(object sender, RoutedEventArgs e)
    {
        ActivatePage("gpu", selectTab: true);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        ToggleMaximize();
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void Library_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Library_Drop(object sender, DragEventArgs e)
    {
        MainViewModel? viewModel = Vm;
        if (viewModel is null || !e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            return;
        }

        try
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            {
                await viewModel.ImportFilesAsync(paths);
            }
        }
        catch (Exception ex)
        {
            viewModel.ShowBanner("拖拽导入失败", ex.Message, ex.ToString(), true);
            AppLog.Error("拖拽导入失败", ex);
        }
    }

    private async void OpenImage_Click(object sender, RoutedEventArgs e)
    {
        await ShowOpenImagesDialogAsync();
    }

    private void OpenImagesFromKeyboard()
    {
        _ = ShowOpenImagesDialogAsync();
    }

    private async Task ShowOpenImagesDialogAsync()
    {
        MainViewModel? viewModel = Vm;
        if (viewModel is null)
        {
            return;
        }

        try
        {
            var dialog = new OpenFileDialog
            {
                Title = "打开图片/视频（也可直接输入文件夹路径）",
                Multiselect = true,
                // 关闭路径校验：允许直接输入/选择文件夹，由 ImportFilesAsync 自动判断。
                CheckFileExists = false,
                ValidateNames = false,
                Filter =
                    "图片和视频|*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.tif;*.tiff;" +
                    "*.mp4;*.mov;*.mkv;*.avi;*.webm;*.m4v;*.wmv|" +
                    "图片文件|*.jpg;*.jpeg;*.png;*.webp;*.bmp;*.tif;*.tiff|" +
                    "视频文件|*.mp4;*.mov;*.mkv;*.avi;*.webm;*.m4v;*.wmv|" +
                    "所有文件|*.*"
            };

            string last = viewModel.LastImageDirectory;
            if (!string.IsNullOrWhiteSpace(last) && Directory.Exists(last))
            {
                dialog.InitialDirectory = last;
            }

            bool? result = dialog.ShowDialog(this);
            if (result != true || dialog.FileNames.Length == 0)
            {
                return;
            }

            string firstPath = dialog.FileNames[0];
            string? directory = Directory.Exists(firstPath)
                ? firstPath
                : Path.GetDirectoryName(firstPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                viewModel.LastImageDirectory = directory;
            }

            string[] videoExtensions =
                [".mp4", ".mov", ".mkv", ".avi", ".webm", ".m4v", ".wmv"];
            string[] videos = dialog.FileNames
                .Where(path => videoExtensions.Contains(
                    Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                .ToArray();
            string[] images = dialog.FileNames
                .Where(path => !videoExtensions.Contains(
                    Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                .ToArray();

            // 图片和视频都进入图库；只有“纯视频”选择才自动占满调色页预览，
            // 混选时预览留给第一张图片，视频双击再打开。
            if (videos.Length > 0 && images.Length == 0)
            {
                _gradePage?.OpenVideo(videos[0]);
                ActivatePage("grade", selectTab: true);
            }
            else if (images.Length > 0)
            {
                // 之前正在播视频：加载图片时退出视频模式，别让画面被视频占着。
                _gradePage?.ExitVideoMode();
            }

            await viewModel.ImportFilesAsync(dialog.FileNames);
        }
        catch (Exception ex)
        {
            viewModel.ShowBanner("打开图片失败", ex.Message, ex.ToString(), true);
            AppLog.Error("打开图片失败", ex);
        }
    }

    private void Batch_Click(object sender, RoutedEventArgs e)
    {
        OpenBatch();
    }

    private void OpenBatch()
    {
        MainViewModel? viewModel = Vm;
        if (viewModel is null)
        {
            return;
        }

        try
        {
            var selected = LibraryList.SelectedItems
                .OfType<ImageItemViewModel>()
                .Where(item => !item.IsVideo)
                .ToList();

            // 未选择任何照片：进入文件夹批处理（无需预先选中文件夹）
            if (selected.Count == 0)
            {
                OpenBatchFolder();
                return;
            }

            // 只选 1 张：按单张处理，不打开批量队列
            if (selected.Count == 1)
            {
                viewModel.SelectedImage = selected[0];
                viewModel.ShowBanner("单张处理", "已选中 1 张照片，可在主界面直接编辑或使用手动阶段模式。", null, false);
                return;
            }

            BatchViewModel batchViewModel = viewModel.CreateBatchViewModel(selected);
            var window = new BatchWindow(batchViewModel) { Owner = this };
            window.ShowDialog();
        }
        catch (Exception ex)
        {
            viewModel.ShowBanner("打开批量处理失败", ex.Message, ex.ToString(), true);
            AppLog.Error("打开批量处理失败", ex);
        }
    }

    private void BatchFolder_Click(object sender, RoutedEventArgs e)
    {
        OpenBatchFolder();
    }

    /// <summary>
    /// 文件夹批量：选择文件夹后打开批量窗口；窗口内提供「递归子目录」复选框（默认空），
    /// 扫描与去重在后台线程执行，符号链接/目录联接不跟随。
    /// </summary>
    private void OpenBatchFolder()
    {
        MainViewModel? viewModel = Vm;
        if (viewModel is null)
        {
            return;
        }

        try
        {
            var dialog = new OpenFolderDialog
            {
                Title = "选择要批量处理的文件夹",
                Multiselect = false,
            };

            if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                return;
            }

            string folderPath = dialog.FolderName;

            // 不在弹出窗口里询问递归；文件夹与「递归子目录」复选框放在批量窗口内，
            // 复选框默认空（不递归），用户可就地切换后重新扫描。
            BatchViewModel batchViewModel = viewModel.CreateBatchViewModel(
                Array.Empty<ImageItemViewModel>(),
                folderPath);
            var window = new BatchWindow(batchViewModel) { Owner = this };
            window.ShowDialog();
        }
        catch (Exception ex)
        {
            viewModel.ShowBanner("打开文件夹批量处理失败", ex.Message, ex.ToString(), true);
            AppLog.Error("打开文件夹批量处理失败", ex);
        }
    }

    private void Models_Click(object sender, RoutedEventArgs e)
    {
        OpenModelManager();
    }

    private void OpenModelManager()
    {
        MainViewModel? viewModel = Vm;
        if (viewModel is null)
        {
            return;
        }

        try
        {
            ModelManagerViewModel modelViewModel = viewModel.CreateModelManagerViewModel();
            var window = new ModelManagerWindow(modelViewModel) { Owner = this };
            window.ShowDialog();
            viewModel.RefreshModelManager();
        }
        catch (Exception ex)
        {
            viewModel.ShowBanner("打开模型管理失败", ex.Message, ex.ToString(), true);
            AppLog.Error("打开模型管理失败", ex);
        }
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        OpenSettingsWindow();
    }

    private void PhoneSync_Click(object sender, RoutedEventArgs e)
    {
        OpenPhoneSync();
    }

    /// <summary>
    /// 打开“手机同步”窗口。同一时间只保留一个实例；关闭窗口不会停止后台服务，
    /// 再次点击会重新打开并显示当前状态。
    /// </summary>
    private void OpenPhoneSync()
    {
        MainViewModel? viewModel = Vm;
        if (viewModel is null)
        {
            return;
        }

        try
        {
            if (_phoneSyncWindow is { IsLoaded: true } existing)
            {
                if (existing.WindowState == WindowState.Minimized)
                {
                    existing.WindowState = WindowState.Normal;
                }

                existing.Activate();
                return;
            }

            var window = new PhoneSyncWindow(viewModel.PhoneSync) { Owner = this };
            window.Closed += (_, _) => _phoneSyncWindow = null;
            _phoneSyncWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            viewModel.ShowBanner("打开手机同步失败", ex.Message, ex.ToString(), true);
            AppLog.Error("打开手机同步窗口失败", ex);
        }
    }

    private void OpenSettingsWindow()
    {
        MainViewModel? viewModel = Vm;
        if (viewModel is null)
        {
            return;
        }

        try
        {
            SettingsViewModel settingsViewModel = viewModel.CreateSettingsViewModel();
            var window = new SettingsWindow(settingsViewModel) { Owner = this };
            window.ShowDialog();
            viewModel.RefreshFromSettings();
        }
        catch (Exception ex)
        {
            viewModel.ShowBanner("打开设置失败", ex.Message, ex.ToString(), true);
            AppLog.Error("打开设置失败", ex);
        }
    }

    // ============================ 日志 ============================

    private void OnLogsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && Vm?.AutoScrollLogs == true)
        {
            Dispatcher.BeginInvoke(new Action(ScrollLogToEnd), DispatcherPriority.Background);
        }
    }

    private void LogFilterAll_Click(object sender, RoutedEventArgs e) => SetLogFilter("all");

    private void LogFilterInfo_Click(object sender, RoutedEventArgs e) => SetLogFilter("info");

    private void LogFilterWarning_Click(object sender, RoutedEventArgs e) => SetLogFilter("warning");

    private void LogFilterError_Click(object sender, RoutedEventArgs e) => SetLogFilter("error");

    private void SetLogFilter(string filter)
    {
        Vm?.SetLogFilter(filter);
        LogFilterAll.IsChecked = filter == "all";
        LogFilterInfo.IsChecked = filter == "info";
        LogFilterWarning.IsChecked = filter == "warning";
        LogFilterError.IsChecked = filter == "error";
    }

    private void LogList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // 用户手动向上滚动时关闭自动滚动，避免新日志把阅读位置拽回底部。
        if (e.Delta > 0 && Vm is { AutoScrollLogs: true } viewModel)
        {
            viewModel.AutoScrollLogs = false;
        }
    }

    private void LastLog_Click(object sender, MouseButtonEventArgs e)
    {
        MainViewModel? viewModel = Vm;
        if (viewModel is null)
        {
            return;
        }

        viewModel.IsLogVisible = true;
        viewModel.AutoScrollLogs = true;
        Dispatcher.BeginInvoke(new Action(ScrollLogToEnd), DispatcherPriority.Background);
        e.Handled = true;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsLogVisible))
        {
            UpdateLogVisibility();
            if (Vm?.IsLogVisible == true)
            {
                Dispatcher.BeginInvoke(new Action(ScrollLogToEnd), DispatcherPriority.Background);
            }
        }
    }

    private void ScrollLogToEnd()
    {
        try
        {
            if (LogList.Items.Count > 0)
            {
                LogList.ScrollIntoView(LogList.Items[LogList.Items.Count - 1]);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"日志滚动失败：{ex.Message}");
        }
    }

    private static bool IsTextEditing()
    {
        return Keyboard.FocusedElement is TextBoxBase or ComboBox or ComboBoxItem;
    }

    private static bool HasButtonAncestor(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ButtonBase)
            {
                return true;
            }

            try
            {
                source = VisualTreeHelper.GetParent(source);
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        return false;
    }
}
