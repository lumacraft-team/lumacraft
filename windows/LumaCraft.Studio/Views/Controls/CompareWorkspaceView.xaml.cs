using System.Windows;
using System.Windows.Controls;
using LumaCraft.Studio.Services;
using LumaCraft.Studio.ViewModels;

namespace LumaCraft.Studio.Views.Controls;

/// <summary>
/// 对比工作区（规范 3.3/3.14）：
/// - 1×2 / 2×2 / 主+辅 三种布局由代码重建 Grid 行列，窗格本身复用 XAML；
/// - 支持 2–4 张图的名字/缩略图展示与胶片条同步；
/// - 窗格先显示缩略图，随后在后台按长边 2048 懒加载预览；切换选择/离开页面会取消旧解码，
///   避免 4 张原图同时解码阻塞 UI（资源释放见 SetImages/Unloaded）；
/// - 同步缩放/平移、差值、混合、参考锁定、截图导出仍为可见控件的门控状态，未伪造处理结果。
/// </summary>
public partial class CompareWorkspaceView : UserControl
{
    private enum WorkspaceLayout
    {
        TwoColumns,
        TwoByTwo,
        MainAndAuxiliary,
    }

    private readonly List<ImageItemViewModel> _images = new();
    private WorkspaceLayout _layout = WorkspaceLayout.TwoColumns;
    private CancellationTokenSource? _previewCts;

    public CompareWorkspaceView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ApplyLayout();
            StartPreviewLoad();
        };
        Unloaded += (_, _) => CancelPreviewLoad();
        ApplyLayout();
        UpdateEmptyState();
    }

    /// <summary>由主窗口在图库选择变化时调用；最多接受 4 张。</summary>
    public void SetImages(IEnumerable<ImageItemViewModel> images)
    {
        ArgumentNullException.ThrowIfNull(images);

        CancelPreviewLoad();
        _images.Clear();
        _images.AddRange(images.Take(4));

        SetPane(0, PaneA, ImageA, NameA, InfoA, HintA, FilmA);
        SetPane(1, PaneB, ImageB, NameB, InfoB, HintB, FilmB);
        SetPane(2, PaneC, ImageC, NameC, InfoC, HintC, FilmC);
        SetPane(3, PaneD, ImageD, NameD, InfoD, HintD, FilmD);

        UpdateEmptyState();
        ApplyLayout();
        StartPreviewLoad();
    }

    /// <summary>取消并释放旧预览解码；清空当前窗格位图引用，允许 GC 回收大图。</summary>
    private void CancelPreviewLoad()
    {
        try
        {
            _previewCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放
        }

        _previewCts?.Dispose();
        _previewCts = null;
    }

    /// <summary>后台逐张加载 2048 长边预览；只对仍属于当前选择集的图片回写 UI。</summary>
    private void StartPreviewLoad()
    {
        if (_images.Count < 2 || !IsLoaded)
        {
            return;
        }

        CancelPreviewLoad();
        var cts = new CancellationTokenSource();
        _previewCts = cts;
        _ = LoadPreviewsAsync(_images.ToArray(), cts);
    }

    private async Task LoadPreviewsAsync(IReadOnlyList<ImageItemViewModel> images, CancellationTokenSource cts)
    {
        CancellationToken token = cts.Token;
        try
        {
            for (int i = 0; i < images.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                ImageItemViewModel item = images[i];
                (Image image, TextBlock info, TextBlock hint) = PaneVisuals(i);

                try
                {
                    info.Text = $"{item.DetailText} · 加载预览…";
                    DecodedPreview decoded = await Task.Run(
                        () => BitmapFactory.LoadPreviewWithInfo(item.FilePath, 2048, token),
                        token).ConfigureAwait(true);

                    if (token.IsCancellationRequested || !_images.Contains(item))
                    {
                        return;
                    }

                    image.Source = BitmapFactory.ToWriteableBitmap(decoded.Frame);
                    info.Text = $"{decoded.SourceWidth}×{decoded.SourceHeight}";
                    hint.Visibility = Visibility.Collapsed;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    // 单张解码失败不整体失败：保留缩略图并显示原因。
                    info.Text = $"无法显示此图片：{ex.Message}";
                    hint.Text = "预览不可用";
                    hint.Visibility = Visibility.Visible;
                    AppLog.Warn($"对比预览解码失败（{item.FilePath}）：{ex.Message}");
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_previewCts, cts))
            {
                _previewCts = null;
            }

            cts.Dispose();
        }
    }

    private (Image Image, TextBlock Info, TextBlock Hint) PaneVisuals(int index)
    {
        return index switch
        {
            0 => (ImageA, InfoA, HintA),
            1 => (ImageB, InfoB, HintB),
            2 => (ImageC, InfoC, HintC),
            _ => (ImageD, InfoD, HintD),
        };
    }

    private void SetPane(
        int index,
        Border pane,
        Image image,
        TextBlock name,
        TextBlock info,
        TextBlock hint,
        TextBlock film)
    {
        if (index < _images.Count)
        {
            ImageItemViewModel item = _images[index];
            image.Source = item.Thumbnail;
            name.Text = item.FileName;
            info.Text = string.IsNullOrWhiteSpace(item.DetailText) ? item.FilePath : item.DetailText;
            hint.Visibility = Visibility.Collapsed;
            film.Text = item.FileName;
            pane.ToolTip = item.FilePath;
        }
        else
        {
            image.Source = null;
            name.Text = index == 0 ? "参考图" : "—";
            info.Text = "—";
            hint.Visibility = Visibility.Visible;
            film.Text = "—";
            pane.ToolTip = null;
        }
    }

    private void UpdateEmptyState()
    {
        EmptyState.Visibility = _images.Count >= 2 ? Visibility.Collapsed : Visibility.Visible;
        StatusText.Text = _images.Count >= 2
            ? $"已载入 {_images.Count} 张 · 布局：{LayoutName()} · 模式：并排"
            : $"已载入 {_images.Count} 张（至少 2 张）· 布局：{LayoutName()}";
    }

    private string LayoutName()
    {
        return _layout switch
        {
            WorkspaceLayout.TwoColumns => "1×2",
            WorkspaceLayout.TwoByTwo => "2×2",
            _ => "主+辅",
        };
    }

    private void Layout2_Click(object sender, RoutedEventArgs e)
    {
        _layout = WorkspaceLayout.TwoColumns;
        ApplyLayout();
        UpdateLayoutStatus();
    }

    private void Layout4_Click(object sender, RoutedEventArgs e)
    {
        _layout = WorkspaceLayout.TwoByTwo;
        ApplyLayout();
        UpdateLayoutStatus();
    }

    private void LayoutMain_Click(object sender, RoutedEventArgs e)
    {
        _layout = WorkspaceLayout.MainAndAuxiliary;
        ApplyLayout();
        UpdateLayoutStatus();
    }

    /// <summary>中心列变窄时隐藏同步/参考/导出等次要控件，保留布局与模式选择。</summary>
    private void Workspace_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ToolbarRight is null)
        {
            return;
        }

        ToolbarRight.Visibility = e.NewSize.Width >= 760 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // XAML 初始化阶段 SelectedIndex=0 会先触发事件，此时后续命名字段尚未赋值
        if (StatusText is null || LockReferenceToggle is null)
        {
            return;
        }

        UpdateLayoutStatus();
    }

    private void UpdateLayoutStatus()
    {
        if (StatusText is null || LockReferenceToggle is null)
        {
            return;
        }

        string mode = (ModeCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "并排";
        string lockHint = LockReferenceToggle.IsChecked == true ? "参考已锁定" : "参考未锁定";
        StatusText.Text = $"布局：{LayoutName()} · 模式：{mode} · {lockHint} · 同步缩放/平移";
    }

    private void ApplyLayout()
    {
        if (PaneGrid is null)
        {
            return;
        }

        PaneGrid.RowDefinitions.Clear();
        PaneGrid.ColumnDefinitions.Clear();
        PaneGrid.ColumnDefinitions.Add(new ColumnDefinition());
        PaneGrid.ColumnDefinitions.Add(new ColumnDefinition());

        foreach (Border pane in new[] { PaneA, PaneB, PaneC, PaneD })
        {
            Grid.SetRow(pane, 0);
            Grid.SetColumn(pane, 0);
            Grid.SetRowSpan(pane, 1);
            Grid.SetColumnSpan(pane, 1);
            pane.Visibility = Visibility.Visible;
        }

        switch (_layout)
        {
            case WorkspaceLayout.TwoColumns:
                PaneGrid.RowDefinitions.Add(new RowDefinition());
                Grid.SetColumn(PaneA, 0);
                Grid.SetColumn(PaneB, 1);
                PaneC.Visibility = Visibility.Collapsed;
                PaneD.Visibility = Visibility.Collapsed;
                break;

            case WorkspaceLayout.TwoByTwo:
                PaneGrid.RowDefinitions.Add(new RowDefinition());
                PaneGrid.RowDefinitions.Add(new RowDefinition());
                Grid.SetRow(PaneA, 0);
                Grid.SetColumn(PaneA, 0);
                Grid.SetRow(PaneB, 0);
                Grid.SetColumn(PaneB, 1);
                Grid.SetRow(PaneC, 1);
                Grid.SetColumn(PaneC, 0);
                Grid.SetRow(PaneD, 1);
                Grid.SetColumn(PaneD, 1);
                break;

            case WorkspaceLayout.MainAndAuxiliary:
                PaneGrid.RowDefinitions.Add(new RowDefinition());
                PaneGrid.RowDefinitions.Add(new RowDefinition());
                PaneGrid.RowDefinitions.Add(new RowDefinition());
                Grid.SetRow(PaneA, 0);
                Grid.SetColumn(PaneA, 0);
                Grid.SetRowSpan(PaneA, 3);
                Grid.SetRow(PaneB, 0);
                Grid.SetColumn(PaneB, 1);
                Grid.SetRow(PaneC, 1);
                Grid.SetColumn(PaneC, 1);
                Grid.SetRow(PaneD, 2);
                Grid.SetColumn(PaneD, 1);
                break;
        }

        UpdateEmptyState();
    }
}
