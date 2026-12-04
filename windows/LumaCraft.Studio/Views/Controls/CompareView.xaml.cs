using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LumaCraft.Studio.ViewModels;

namespace LumaCraft.Studio.Views.Controls;

/// <summary>
/// 前后对比视图：
/// - 图像以 Uniform 方式适配窗口，Stage 尺寸等于视口，缩放/平移通过 RenderTransform 实现；
/// - 效果图用矩形裁剪到分割线右侧，拖动分割线即时更新；
/// - 鼠标滚轮围绕光标缩放，拖动空白平移，适应/1:1 快捷复位；
/// - 对 SkiaSharp → WriteableBitmap 的结果做 200ms 淡入，切换图片时先清空效果避免错位。
/// </summary>
public partial class CompareView : UserControl
{
    private enum CompareMode
    {
        BeforeOnly,
        Split,
        AfterOnly
    }

    private CompareMode _mode = CompareMode.BeforeOnly;
    private double _splitFraction = 0.5;
    private bool _draggingDivider;
    private bool _isPanning;
    private Point _panStart;
    private double _panStartX;
    private double _panStartY;
    private double _stageScale = 1.0;
    private MainViewModel? _viewModel;
    private bool _videoMode;
    private bool _videoPlaying;
    private readonly DispatcherTimer _videoTimer;

    public CompareView()
    {
        InitializeComponent();
        _videoTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _videoTimer.Tick += (_, _) => SyncVideoPlayback();
        Loaded += (_, _) =>
        {
            HookViewModel();
            UpdateStageSize();
            UpdateVisualMode();
        };
        Unloaded += (_, _) => UnhookViewModel();
        DataContextChanged += (_, _) =>
        {
            UnhookViewModel();
            HookViewModel();
            UpdateVisualMode();
        };
    }

    /// <summary>键盘快捷键 C：在原图 / 对比 / 效果之间循环。</summary>
    public void CycleCompareMode()
    {
        if (_viewModel?.HasAfterImage != true)
        {
            SetMode(CompareMode.BeforeOnly);
            return;
        }

        SetMode(_mode switch
        {
            CompareMode.BeforeOnly => CompareMode.Split,
            CompareMode.Split => CompareMode.AfterOnly,
            _ => CompareMode.BeforeOnly
        });
    }

    /// <summary>进入视频模式：原图视频与效果预览复用现有三种模式。</summary>
    public void SetVideo(string path, string? previewPath = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        _videoMode = true;
        BeforeVideoControl.Source = new Uri(path);
        AfterVideoControl.Source = string.IsNullOrWhiteSpace(previewPath)
            ? null
            : new Uri(previewPath);
        VideoPlayButton.Visibility = Visibility.Visible;
        BeforeVideoControl.Visibility = Visibility.Visible;
        AfterVideoControl.Visibility = string.IsNullOrWhiteSpace(previewPath)
            ? Visibility.Collapsed
            : Visibility.Visible;
        EmptyState.Visibility = Visibility.Collapsed;
        SetMode(string.IsNullOrWhiteSpace(previewPath) ? CompareMode.BeforeOnly : CompareMode.Split);
        PlayVideos();
    }

    /// <summary>调色预览生成后挂到“效果/对比”上。</summary>
    public void SetVideoPreview(string previewPath)
    {
        if (!_videoMode || string.IsNullOrWhiteSpace(previewPath))
        {
            return;
        }

        AfterVideoControl.Source = new Uri(previewPath);
        AfterVideoControl.Visibility = Visibility.Visible;
        if (_mode == CompareMode.BeforeOnly)
        {
            _mode = CompareMode.Split;
        }

        UpdateVisualMode();
        if (_videoPlaying)
        {
            AfterVideoControl.Position = BeforeVideoControl.Position;
            AfterVideoControl.Play();
        }
    }

    public void ClearVideo()
    {
        _videoMode = false;
        _videoPlaying = false;
        _videoTimer.Stop();
        BeforeVideoControl.Stop();
        AfterVideoControl.Stop();
        BeforeVideoControl.Source = null;
        AfterVideoControl.Source = null;
        BeforeVideoControl.Visibility = Visibility.Collapsed;
        AfterVideoControl.Visibility = Visibility.Collapsed;
        VideoPlayButton.Visibility = Visibility.Collapsed;
        BeforeVideoControl.Clip = null;
        AfterVideoControl.Clip = null;
        EmptyState.ClearValue(VisibilityProperty);
        UpdateVisualMode();
    }

    private void PlayVideos()
    {
        bool hasBefore = BeforeVideoControl.Source is not null;
        if (!hasBefore)
        {
            return;
        }

        BeforeVideoControl.Play();
        if (AfterVideoControl.Source is not null)
        {
            AfterVideoControl.Position = BeforeVideoControl.Position;
            AfterVideoControl.Play();
        }

        _videoPlaying = true;
        VideoPlayButton.Content = "暂停";
        _videoTimer.Start();
    }

    private void VideoPlay_Click(object sender, RoutedEventArgs e)
    {
        if (_videoPlaying)
        {
            _videoPlaying = false;
            _videoTimer.Stop();
            BeforeVideoControl.Pause();
            AfterVideoControl.Pause();
            VideoPlayButton.Content = "播放";
            return;
        }

        PlayVideos();
    }

    private void Video_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (!_videoPlaying)
        {
            return;
        }

        if (ReferenceEquals(sender, BeforeVideoControl) || AfterVideoControl.Source is not null)
        {
            PlayVideos();
        }
    }

    private void Video_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (!_videoMode)
        {
            return;
        }

        try
        {
            BeforeVideoControl.Position = TimeSpan.Zero;
            AfterVideoControl.Position = TimeSpan.Zero;
            PlayVideos();
        }
        catch (Exception)
        {
            // 媒体尚未加载完成
        }
    }

    private void SyncVideoPlayback()
    {
        if (!_videoMode || !_videoPlaying || AfterVideoControl.Source is null)
        {
            return;
        }

        try
        {
            if (Math.Abs((AfterVideoControl.Position - BeforeVideoControl.Position).TotalMilliseconds) > 300)
            {
                AfterVideoControl.Position = BeforeVideoControl.Position;
            }
        }
        catch (Exception)
        {
            // 忽略未加载完成
        }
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
        if (_videoMode)
        {
            return;
        }

        if (e.PropertyName is nameof(MainViewModel.AfterImage)
            or nameof(MainViewModel.BeforeImage)
            or nameof(MainViewModel.HasAfterImage)
            or nameof(MainViewModel.HasBeforeImage))
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                // 新效果产生时自动切到对比模式，便于立即看到差异
                if (_viewModel?.HasAfterImage == true && _mode == CompareMode.BeforeOnly)
                {
                    _mode = CompareMode.Split;
                }

                UpdateStageSize();
                UpdateVisualMode();
            }), DispatcherPriority.Render);
        }
    }

    private void UpdateStageSize()
    {
        double width = Math.Max(1, Viewport.ActualWidth);
        double height = Math.Max(1, Viewport.ActualHeight);

        if (double.IsNaN(Stage.Width) ||
            Math.Abs(Stage.Width - width) > 0.5 ||
            Math.Abs(Stage.Height - height) > 0.5)
        {
            Stage.Width = width;
            Stage.Height = height;
            DividerCanvas.Width = width;
            DividerCanvas.Height = height;
        }

        ApplyDividerClip();
    }

    private void UpdateVisualMode()
    {
        if (_videoMode)
        {
            bool videoBefore = BeforeVideoControl.Source is not null;
            bool videoAfter = AfterVideoControl.Source is not null;
            if (!videoAfter && _mode != CompareMode.BeforeOnly)
            {
                _mode = CompareMode.BeforeOnly;
            }

            BeforeImageControl.Visibility = Visibility.Collapsed;
            AfterImageControl.Visibility = Visibility.Collapsed;
            BeforeVideoControl.Visibility =
                videoBefore && _mode != CompareMode.AfterOnly ? Visibility.Visible : Visibility.Collapsed;
            AfterVideoControl.Visibility =
                videoAfter && _mode != CompareMode.BeforeOnly ? Visibility.Visible : Visibility.Collapsed;
            DividerCanvas.Visibility =
                videoAfter && _mode == CompareMode.Split ? Visibility.Visible : Visibility.Collapsed;
            SplitModeButton.IsEnabled = videoAfter;
            AfterModeButton.IsEnabled = videoAfter;
            BeforeModeButton.IsEnabled = videoBefore || videoAfter;
            BeforeModeButton.IsChecked = _mode == CompareMode.BeforeOnly;
            SplitModeButton.IsChecked = _mode == CompareMode.Split;
            AfterModeButton.IsChecked = _mode == CompareMode.AfterOnly;
            ApplyDividerClip();
            return;
        }

        MainViewModel? viewModel = _viewModel;
        bool hasBefore = viewModel?.HasBeforeImage == true;
        bool hasAfter = viewModel?.HasAfterImage == true;

        if (!hasAfter && _mode != CompareMode.BeforeOnly)
        {
            _mode = CompareMode.BeforeOnly;
        }

        if (!hasBefore && hasAfter)
        {
            _mode = CompareMode.AfterOnly;
        }

        if (!hasBefore && !hasAfter)
        {
            _mode = CompareMode.BeforeOnly;
        }

        BeforeImageControl.Visibility =
            hasBefore && (_mode != CompareMode.AfterOnly || !hasAfter)
                ? Visibility.Visible
                : Visibility.Collapsed;
        AfterImageControl.Visibility =
            hasAfter && _mode != CompareMode.BeforeOnly ? Visibility.Visible : Visibility.Collapsed;
        DividerCanvas.Visibility =
            hasAfter && _mode == CompareMode.Split ? Visibility.Visible : Visibility.Collapsed;

        SplitModeButton.IsEnabled = hasAfter;
        AfterModeButton.IsEnabled = hasAfter;
        BeforeModeButton.IsEnabled = hasBefore || hasAfter;

        BeforeModeButton.IsChecked = _mode == CompareMode.BeforeOnly;
        SplitModeButton.IsChecked = _mode == CompareMode.Split;
        AfterModeButton.IsChecked = _mode == CompareMode.AfterOnly;

        ApplyDividerClip();
    }

    private void SetMode(CompareMode mode)
    {
        _mode = mode;
        UpdateVisualMode();
    }

    /// <summary>
    /// 图像在 Stage 内以 Uniform 渲染后的实际内容矩形（不含黑边）。
    /// 分割线按内容矩形定位，避免窗口比例与图片不一致时看起来“偏了”。
    /// </summary>
    private Rect GetImageContentRect(Image image)
    {
        // 用 Image 自身的 ActualWidth/Height 计算 Uniform 内容矩形，再换算到 Stage 坐标。
        // 不能假设两张图尺寸/元素原点完全一致；否则对比线会与像素分界漂移。
        double viewWidth = image.ActualWidth > 0.5 ? image.ActualWidth : Stage.ActualWidth;
        double viewHeight = image.ActualHeight > 0.5 ? image.ActualHeight : Stage.ActualHeight;
        viewWidth = Math.Max(1, viewWidth);
        viewHeight = Math.Max(1, viewHeight);

        double originX = 0;
        double originY = 0;
        try
        {
            Point origin = image.TranslatePoint(new Point(0, 0), Stage);
            originX = origin.X;
            originY = origin.Y;
        }
        catch (InvalidOperationException)
        {
            // 布局尚未完成：按 (0,0) 处理。
        }

        if (image.Source is BitmapSource bitmap && bitmap.Width > 0 && bitmap.Height > 0)
        {
            double scale = Math.Min(viewWidth / bitmap.Width, viewHeight / bitmap.Height);
            double width = bitmap.Width * scale;
            double height = bitmap.Height * scale;
            return new Rect(
                originX + (viewWidth - width) / 2,
                originY + (viewHeight - height) / 2,
                width,
                height);
        }

        return new Rect(originX, originY, viewWidth, viewHeight);
    }

    private void ApplyDividerClip()
    {
        double stageWidth = Math.Max(1, Stage.ActualWidth > 0 ? Stage.ActualWidth : Viewport.ActualWidth);
        double stageHeight = Math.Max(1, Stage.ActualHeight > 0 ? Stage.ActualHeight : Viewport.ActualHeight);

        // 视频模式直接按舞台矩形分割；图片仍按实际内容矩形定位。
        FrameworkElement afterElement = _videoMode ? AfterVideoControl : AfterImageControl;
        Rect content;
        if (_videoMode)
        {
            content = new Rect(0, 0, stageWidth, stageHeight);
        }
        else
        {
            // 以当前可见的参考图内容矩形定位；原图优先（对比模式下 After 也按同一屏幕坐标裁剪）。
            Image reference = BeforeImageControl.Visibility == Visibility.Visible
                ? BeforeImageControl
                : AfterImageControl;
            content = GetImageContentRect(reference);
        }

        if (content.Width <= 0.5 || content.Height <= 0.5)
        {
            content = new Rect(0, 0, stageWidth, stageHeight);
        }

        double splitX = content.Left + Math.Clamp(_splitFraction, 0.02, 0.98) * content.Width;
        // 只有“对比”模式才需要按分割线裁剪效果图；
        // “效果”模式必须显示整张效果图，否则拖动过分割线后会被永久裁掉一块。
        if (_mode == CompareMode.Split && afterElement.Visibility == Visibility.Visible)
        {
            // Clip 使用元素本地坐标：把 Stage 的 splitX 减去 After 元素原点，
            // 这样即使两张图元素原点/尺寸不同，像素分界仍与分割线重合。
            double afterOriginX = 0;
            try
            {
                afterOriginX = afterElement.TranslatePoint(new Point(0, 0), Stage).X;
            }
            catch (InvalidOperationException)
            {
                // 布局尚未完成。
            }

            double afterWidth = afterElement.ActualWidth > 0.5
                ? afterElement.ActualWidth
                : stageWidth;
            double afterHeight = afterElement.ActualHeight > 0.5
                ? afterElement.ActualHeight
                : stageHeight;
            double localSplitX = splitX - afterOriginX;
            afterElement.Clip = new RectangleGeometry(
                new Rect(localSplitX, 0, Math.Max(0, afterWidth - localSplitX), afterHeight));
        }
        else
        {
            afterElement.Clip = null;
        }
        if (_videoMode)
        {
            AfterImageControl.Clip = null;
        }
        else
        {
            AfterVideoControl.Clip = null;
        }

        DividerLine.Height = Math.Max(1, content.Height);
        Canvas.SetLeft(DividerLine, splitX - 1);
        Canvas.SetTop(DividerLine, content.Top);
        Canvas.SetLeft(DividerGrip, splitX - 15);
        Canvas.SetTop(DividerGrip, content.Top + Math.Max(0, content.Height / 2 - 15));
    }

    private void Viewport_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateStageSize();
    }

    private void Viewport_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0)
        {
            return;
        }

        Point position = e.GetPosition(Viewport);
        double factor = e.Delta > 0 ? 1.12 : 1 / 1.12;
        double newScale = Math.Clamp(_stageScale * factor, 0.2, 12);
        if (Math.Abs(newScale - _stageScale) < 0.0001)
        {
            e.Handled = true;
            return;
        }

        double worldX = (position.X - StageTranslate.X) / _stageScale;
        double worldY = (position.Y - StageTranslate.Y) / _stageScale;
        ApplyTransform(newScale, position.X - worldX * newScale, position.Y - worldY * newScale);
        e.Handled = true;
    }

    private void Viewport_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || _draggingDivider)
        {
            return;
        }

        _isPanning = true;
        _panStart = e.GetPosition(Viewport);
        _panStartX = StageTranslate.X;
        _panStartY = StageTranslate.Y;
        Viewport.CaptureMouse();
        Viewport.Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    private void Viewport_MouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingDivider)
        {
            Rect content = _videoMode
                ? new Rect(0, 0, Math.Max(1, Stage.ActualWidth), Math.Max(1, Stage.ActualHeight))
                : GetImageContentRect(
                    BeforeImageControl.Visibility == Visibility.Visible
                        ? BeforeImageControl
                        : AfterImageControl);
            if (content.Width <= 0.5)
            {
                return;
            }

            Point position = e.GetPosition(Stage);
            // 分数按图像实际内容宽度计算，黑边区域不计入。
            _splitFraction = Math.Clamp(
                (position.X - content.Left) / content.Width, 0.02, 0.98);
            ApplyDividerClip();
            e.Handled = true;
            return;
        }

        if (_isPanning)
        {
            Point current = e.GetPosition(Viewport);
            StageTranslate.X = _panStartX + (current.X - _panStart.X);
            StageTranslate.Y = _panStartY + (current.Y - _panStart.Y);
            e.Handled = true;
        }
    }

    private void Viewport_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingDivider)
        {
            _draggingDivider = false;
            DividerGrip.ReleaseMouseCapture();
        }

        if (_isPanning)
        {
            _isPanning = false;
            Viewport.ReleaseMouseCapture();
            Viewport.Cursor = Cursors.Arrow;
        }
    }

    private void Grip_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        _draggingDivider = true;
        DividerGrip.CaptureMouse();
        e.Handled = true;
    }

    private void BeforeMode_Click(object sender, RoutedEventArgs e)
    {
        SetMode(CompareMode.BeforeOnly);
    }

    private void SplitMode_Click(object sender, RoutedEventArgs e)
    {
        SetMode(CompareMode.Split);
    }

    private void AfterMode_Click(object sender, RoutedEventArgs e)
    {
        SetMode(CompareMode.AfterOnly);
    }

    private void Fit_Click(object sender, RoutedEventArgs e)
    {
        ApplyTransform(1, 0, 0);
    }

    private void Actual_Click(object sender, RoutedEventArgs e)
    {
        MainViewModel? viewModel = _viewModel;
        if (viewModel is null)
        {
            return;
        }

        int sourceWidth = _mode == CompareMode.AfterOnly && viewModel.AfterSourceWidth > 0
            ? viewModel.AfterSourceWidth
            : viewModel.BeforeSourceWidth;
        int sourceHeight = _mode == CompareMode.AfterOnly && viewModel.AfterSourceHeight > 0
            ? viewModel.AfterSourceHeight
            : viewModel.BeforeSourceHeight;

        double viewWidth = Viewport.ActualWidth;
        double viewHeight = Viewport.ActualHeight;
        if (sourceWidth <= 0 || sourceHeight <= 0 || viewWidth <= 0 || viewHeight <= 0)
        {
            return;
        }

        double fit = Math.Min(viewWidth / sourceWidth, viewHeight / sourceHeight);
        if (!double.IsFinite(fit) || fit <= 0)
        {
            return;
        }

        double scale = Math.Clamp(1 / fit, 0.05, 30);
        double panX = viewWidth / 2 * (1 - scale);
        double panY = viewHeight / 2 * (1 - scale);
        ApplyTransform(scale, panX, panY);
    }

    private void ApplyTransform(double scale, double panX, double panY)
    {
        _stageScale = Math.Clamp(scale, 0.05, 30);
        StageScale.ScaleX = _stageScale;
        StageScale.ScaleY = _stageScale;
        StageTranslate.X = panX;
        StageTranslate.Y = panY;
        ZoomText.Text = $"{_stageScale * 100:0}%";
    }

    private void Image_TargetUpdated(object sender, DataTransferEventArgs e)
    {
        if (sender is Image image)
        {
            // 拖动色轮时预览每 50ms 更新一次；不能每帧从 0.4 淡入到 1，
            // 否则会持续闪烁。这里只保证不透明度为 1，不做逐帧动画。
            image.BeginAnimation(OpacityProperty, null);
            image.Opacity = 1;
        }
    }
}
