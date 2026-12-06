using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LumaCraft.Core.Ffmpeg;
using LumaCraft.Core.Grading;
using LumaCraft.Core.Lut;
using LumaCraft.Studio.Services;
using LumaCraft.Studio.ViewModels;
using Microsoft.Win32;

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
    private bool _videoStillMode;
    private bool _videoPlaying;
    private bool _isScrubbing;
    private bool _wasPlayingBeforeScrub;
    private bool _updatingSlider;

    // 实时调色播放：ffmpeg 逐帧解码 + 当前的调色参数渲染。
    private bool _liveMode;
    private bool _liveStarting;
    private bool _livePending;
    private VideoFramePlayer? _livePlayer;
    private readonly DispatcherTimer _liveRefreshTimer;
    private readonly DispatcherTimer _livePendingTimer;
    private WriteableBitmap? _liveBeforeBitmap;
    private WriteableBitmap? _liveAfterBitmap;
    private double _liveSeconds;
    private CompareMode? _pendingLiveMode;

    private readonly DispatcherTimer _videoTimer;

    public bool IsVideoMode => _videoMode;

    public CompareView()
    {
        InitializeComponent();
        _videoTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _videoTimer.Tick += (_, _) => SyncVideoPlayback();
        _liveRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(90)
        };
        _liveRefreshTimer.Tick += (_, _) =>
        {
            _liveRefreshTimer.Stop();
            _livePlayer?.RefreshCurrentFrame();
        };
        _livePendingTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _livePendingTimer.Tick += (_, _) =>
        {
            _livePendingTimer.Stop();
            // 首帧迟迟不到：释放锁，允许下次调参重新启动，而不是永久卡住。
            if (!_liveMode)
            {
                _livePending = false;
                AppLog.Warn("视频实时预览首帧超时。");
            }
        };
        Loaded += (_, _) =>
        {
            HookViewModel();
            UpdateStageSize();
            UpdateVisualMode();
            if (_liveMode && _videoPlaying)
            {
                _livePlayer?.SetPaused(false);
            }
        };
        Unloaded += (_, _) =>
        {
            // 切到别的页面时暂停实时解码，回到本页由 Loaded 恢复。
            if (_liveMode && _videoPlaying)
            {
                _livePlayer?.SetPaused(true);
            }

            UnhookViewModel();
        };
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

    /// <summary>进入视频模式：原图视频复用现有三种模式；调参后自动切实时调色播放。</summary>
    public void SetVideo(string path, string? previewPath = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        StopLivePlayback();
        _videoMode = true;
        _videoStillMode = false;
        _pendingLiveMode = null;
        BeforeVideoControl.Source = new Uri(path);
        AfterVideoControl.Source = string.IsNullOrWhiteSpace(previewPath)
            ? null
            : new Uri(previewPath);
        VideoPlayButton.Visibility = Visibility.Visible;
        VideoGradeButton.Visibility = Visibility.Visible;
        VideoWorkflowButton.Visibility = Visibility.Visible;
        VideoParallelLabel.Visibility = Visibility.Visible;
        VideoParallelCombo.Visibility = Visibility.Visible;
        VideoTransport.Visibility = Viewport.IsMouseOver ? Visibility.Visible : Visibility.Collapsed;
        VideoPositionSlider.Maximum = 1;
        VideoPositionSlider.Value = 0;
        VideoTimeText.Text = "00:00 / 00:00";
        BeforeVideoControl.Visibility = Visibility.Visible;
        AfterVideoControl.Visibility = string.IsNullOrWhiteSpace(previewPath)
            ? Visibility.Collapsed
            : Visibility.Visible;
        EmptyState.Visibility = Visibility.Collapsed;
        SetMode(string.IsNullOrWhiteSpace(previewPath) ? CompareMode.BeforeOnly : CompareMode.Split);
        PlayVideos();
    }

    public void ClearVideo()
    {
        StopLivePlayback();
        _videoMode = false;
        _videoStillMode = false;
        _videoPlaying = false;
        _pendingLiveMode = null;
        _videoTimer.Stop();
        BeforeVideoControl.Stop();
        AfterVideoControl.Stop();
        BeforeVideoControl.Source = null;
        AfterVideoControl.Source = null;
        BeforeVideoControl.Visibility = Visibility.Collapsed;
        AfterVideoControl.Visibility = Visibility.Collapsed;
        VideoPlayButton.Visibility = Visibility.Collapsed;
        VideoGradeButton.Visibility = Visibility.Collapsed;
        VideoWorkflowButton.Visibility = Visibility.Collapsed;
        VideoParallelLabel.Visibility = Visibility.Collapsed;
        VideoParallelCombo.Visibility = Visibility.Collapsed;
        VideoTransport.Visibility = Visibility.Collapsed;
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
        SetPlayButtonLabels("暂停");
        _videoTimer.Start();
    }

    private void SetPlayButtonLabels(string text)
    {
        VideoPlayButton.Content = text;
        VideoPlayInlineButton.Content = text;
    }

    private void VideoPlay_Click(object sender, RoutedEventArgs e) => ToggleVideoPlayback();

    /// <summary>空格键/播放按钮共用：在播放与暂停之间切换。</summary>
    public void ToggleVideoPlayback()
    {
        if (!_videoMode || BeforeVideoControl.Source is null)
        {
            return;
        }

        if (_liveMode)
        {
            if (_videoPlaying)
            {
                _videoPlaying = false;
                _videoTimer.Stop();
                _livePlayer?.SetPaused(true);
                SetPlayButtonLabels("播放");
                return;
            }

            double duration = VideoPositionSlider.Maximum;
            if (_liveSeconds >= duration - 0.25 && duration > 0.5)
            {
                _liveSeconds = 0;
                _livePlayer?.Seek(0, paused: false);
            }
            else
            {
                _livePlayer?.SetPaused(false);
            }

            _videoPlaying = true;
            SetPlayButtonLabels("暂停");
            _videoTimer.Start();
            return;
        }

        if (_videoPlaying)
        {
            _videoPlaying = false;
            _videoTimer.Stop();
            BeforeVideoControl.Pause();
            AfterVideoControl.Pause();
            SetPlayButtonLabels("播放");
            _ = EnterVideoStillAsync();
            return;
        }

        ExitVideoStillMode();
        if (_viewModel?.Grade.HasEdits == true)
        {
            // 已有调色参数：播放时直接走实时渲染，效果与暂停定格一致。
            _ = StartLivePlaybackAsync(BeforeVideoControl.Position.TotalSeconds, play: true);
            return;
        }

        PlayVideos();
    }

    /// <summary>暂停时抽取当前帧，接入图片调色管线，拖动参数即时出效果。</summary>
    private async Task EnterVideoStillAsync()
    {
        if (!_videoMode || _liveMode || _viewModel is null || BeforeVideoControl.Source is null)
        {
            return;
        }

        try
        {
            double seconds = BeforeVideoControl.Position.TotalSeconds;
            if (await _viewModel.PrepareVideoStillAsync(seconds))
            {
                // 抽取期间用户可能已经继续播放或切换了文件
                if (_videoPlaying || !_videoMode || _liveMode)
                {
                    return;
                }

                _videoStillMode = true;
                if (_mode == CompareMode.BeforeOnly)
                {
                    _mode = CompareMode.Split;
                }

                UpdateVisualMode();
            }
        }
        catch (Exception)
        {
            // 定格失败时保持视频画面
        }
    }

    private void ExitVideoStillMode()
    {
        if (!_videoStillMode)
        {
            return;
        }

        _videoStillMode = false;
        UpdateVisualMode();
    }

    private void Viewport_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_videoMode)
        {
            VideoTransport.Visibility = Visibility.Visible;
        }
    }

    private void Viewport_MouseLeave(object sender, MouseEventArgs e)
    {
        // 像普通播放器：鼠标移开自动隐藏进度条，移回来自动出现。
        if (_videoMode && !_isScrubbing)
        {
            VideoTransport.Visibility = Visibility.Collapsed;
        }
    }

    private void VideoBack5_Click(object sender, RoutedEventArgs e) => NudgeVideo(-5);

    private void VideoForward5_Click(object sender, RoutedEventArgs e) => NudgeVideo(5);

    private void NudgeVideo(double deltaSeconds)
    {
        if (!_videoMode || BeforeVideoControl.Source is null)
        {
            return;
        }

        double current = _liveMode ? _liveSeconds : BeforeVideoControl.Position.TotalSeconds;
        double target = Math.Clamp(
            current + deltaSeconds,
            0,
            Math.Max(0, VideoPositionSlider.Maximum));
        _updatingSlider = true;
        VideoPositionSlider.Value = target;
        _updatingSlider = false;
        SeekVideo(target);
        if (!_videoPlaying && !_liveMode)
        {
            _ = EnterVideoStillAsync();
        }
    }

    private void Video_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (_liveMode)
        {
            return;
        }

        if (ReferenceEquals(sender, BeforeVideoControl) &&
            BeforeVideoControl.NaturalDuration.HasTimeSpan)
        {
            double seconds = BeforeVideoControl.NaturalDuration.TimeSpan.TotalSeconds;
            if (seconds > 0.1)
            {
                _updatingSlider = true;
                VideoPositionSlider.Maximum = seconds;
                _updatingSlider = false;
                UpdateVideoTime(BeforeVideoControl.Position);
            }
        }

        if (!_videoPlaying)
        {
            return;
        }

        if (ReferenceEquals(sender, BeforeVideoControl) || AfterVideoControl.Source is not null)
        {
            PlayVideos();
        }
    }

    private void VideoPosition_DragStarted(object sender, DragStartedEventArgs e)
    {
        _isScrubbing = true;
        _wasPlayingBeforeScrub = _videoPlaying;
        if (_liveMode)
        {
            if (_videoPlaying)
            {
                _livePlayer?.SetPaused(true);
            }

            return;
        }

        if (_videoPlaying)
        {
            BeforeVideoControl.Pause();
            AfterVideoControl.Pause();
        }
    }

    private void VideoPosition_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _isScrubbing = false;
        if (_liveMode)
        {
            // 拖动过程中只更新时间文字，松手后从新位置重新解码一次。
            SeekVideo(VideoPositionSlider.Value);
            if (_wasPlayingBeforeScrub && _videoPlaying)
            {
                _livePlayer?.SetPaused(false);
            }

            return;
        }

        if (_wasPlayingBeforeScrub && _videoPlaying)
        {
            try
            {
                BeforeVideoControl.Play();
                if (AfterVideoControl.Source is not null)
                {
                    AfterVideoControl.Position = BeforeVideoControl.Position;
                    AfterVideoControl.Play();
                }
            }
            catch (Exception)
            {
                // 媒体尚未加载完成
            }

            return;
        }

        // 暂停状态拖动进度：定格到新位置，继续用图片管线调色
        _ = EnterVideoStillAsync();
    }

    private void VideoPosition_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_videoMode || _updatingSlider)
        {
            return;
        }

        if (_liveMode && _isScrubbing)
        {
            UpdateVideoTime(TimeSpan.FromSeconds(Math.Max(0, e.NewValue)));
            return;
        }

        SeekVideo(e.NewValue);
    }

    private void SeekVideo(double seconds)
    {
        double clamped = Math.Max(0, seconds);
        _liveSeconds = clamped;
        if (_liveMode)
        {
            // 暂停时也渲染一帧，拖动后能立即看到新位置的调色结果。
            _livePlayer?.Seek(clamped, paused: !_videoPlaying);
            UpdateVideoTime(TimeSpan.FromSeconds(clamped));
            return;
        }

        try
        {
            var target = TimeSpan.FromSeconds(clamped);
            BeforeVideoControl.Position = target;
            if (AfterVideoControl.Source is not null)
            {
                AfterVideoControl.Position = target;
            }

            UpdateVideoTime(target);
        }
        catch (Exception)
        {
            // 媒体尚未加载完成
        }
    }

    private void UpdateVideoTime(TimeSpan position)
    {
        double total = VideoPositionSlider.Maximum;
        string duration = total > 0.5 ? FormatVideoTime(total) : "00:00";
        VideoTimeText.Text = $"{FormatVideoTime(position.TotalSeconds)} / {duration}";
    }

    private static string FormatVideoTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes:00}:{time.Seconds:00}";
    }

    private void Video_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (!_videoMode || _liveMode)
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
        if (!_videoMode)
        {
            return;
        }

        if (_liveMode)
        {
            if (!_videoPlaying || _isScrubbing || VideoPositionSlider.Maximum <= 0.5)
            {
                return;
            }

            if (Math.Abs(VideoPositionSlider.Value - _liveSeconds) > 0.15)
            {
                _updatingSlider = true;
                VideoPositionSlider.Value = Math.Clamp(_liveSeconds, 0, VideoPositionSlider.Maximum);
                _updatingSlider = false;
            }

            UpdateVideoTime(TimeSpan.FromSeconds(_liveSeconds));
            return;
        }

        try
        {
            if (BeforeVideoControl.Source is not null && !_isScrubbing)
            {
                double position = BeforeVideoControl.Position.TotalSeconds;
                if (Math.Abs(VideoPositionSlider.Value - position) > 0.15)
                {
                    _updatingSlider = true;
                    VideoPositionSlider.Value = position;
                    _updatingSlider = false;
                }

                UpdateVideoTime(BeforeVideoControl.Position);
            }

            if (_videoPlaying && AfterVideoControl.Source is not null &&
                Math.Abs((AfterVideoControl.Position - BeforeVideoControl.Position).TotalMilliseconds) > 300)
            {
                AfterVideoControl.Position = BeforeVideoControl.Position;
            }
        }
        catch (Exception)
        {
            // 忽略未加载完成
        }
    }

    /// <summary>调色参数变化：播放中切入实时渲染；暂停时重渲染当前帧。</summary>
    private void OnGradeStateChanged()
    {
        if (!_videoMode || BeforeVideoControl.Source is null)
        {
            return;
        }

        if (_liveMode)
        {
            if (!_videoPlaying)
            {
                // 暂停拖参数：90ms 合并一次，避免连续拖动产生大量重渲染任务。
                _liveRefreshTimer.Stop();
                _liveRefreshTimer.Start();
            }

            return;
        }

        // 暂停定格由图片管线负责；播放中直接走实时逐帧调色。
        if (_videoStillMode)
        {
            return;
        }

        if (_videoPlaying)
        {
            _ = StartLivePlaybackAsync(BeforeVideoControl.Position.TotalSeconds, play: true);
        }
    }

    private (GradeState State, Lut3D? Lut) GetLiveGradeState()
    {
        MainViewModel? viewModel = _viewModel;
        if (viewModel is null)
        {
            return (new GradeState(), null);
        }

        return (viewModel.Grade.CurrentState, viewModel.Grade.ResolveCurrentLut());
    }

    /// <summary>启动实时调色播放：ffmpeg 解码到预览尺寸，逐帧套用当前参数。</summary>
    private async Task StartLivePlaybackAsync(double seconds, bool play)
    {
        if (!_videoMode || _viewModel is null || BeforeVideoControl.Source is null)
        {
            return;
        }

        if (_liveStarting || _livePending)
        {
            return;
        }

        int sourceWidth = BeforeVideoControl.NaturalVideoWidth;
        int sourceHeight = BeforeVideoControl.NaturalVideoHeight;
        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            return;
        }

        _liveStarting = true;
        string? ffmpeg;
        try
        {
            ffmpeg = await _viewModel.Video.ResolveFfmpegPathAsync();
        }
        catch (Exception)
        {
            ffmpeg = null;
        }
        finally
        {
            _liveStarting = false;
        }

        if (string.IsNullOrWhiteSpace(ffmpeg) || !_videoMode || BeforeVideoControl.Source is null)
        {
            return;
        }

        string path = BeforeVideoControl.Source.LocalPath;
        (int width, int height) = ComputeLiveSize(sourceWidth, sourceHeight);
        _livePlayer ??= new VideoFramePlayer(GetLiveGradeState, OnLiveFrame, OnLiveCompleted);
        _liveSeconds = Math.Max(0, seconds);
        _livePending = _livePlayer.Start(ffmpeg, path, _liveSeconds, width, height, paused: !play);
        _livePendingTimer.Stop();
        if (_livePending)
        {
            _livePendingTimer.Start();
        }

        if (play)
        {
            _videoPlaying = true;
            SetPlayButtonLabels("暂停");
            _videoTimer.Start();
        }
        else
        {
            _videoPlaying = false;
            SetPlayButtonLabels("播放");
            _videoTimer.Stop();
        }
    }

    private void OnLiveFrame(VideoLiveFrame frame)
    {
        if (!_videoMode || _viewModel is null)
        {
            return;
        }

        _livePending = false;
        _livePendingTimer.Stop();
        EnsureLiveBitmaps(frame.Width, frame.Height);
        var rect = new Int32Rect(0, 0, frame.Width, frame.Height);
        _liveBeforeBitmap!.WritePixels(rect, frame.Before, frame.Width * 4, 0);
        _liveAfterBitmap!.WritePixels(rect, frame.After, frame.Width * 4, 0);
        _liveSeconds = frame.Seconds;

        if (!_liveMode)
        {
            _liveMode = true;
            _videoStillMode = false;
            BeforeVideoControl.Pause();
            AfterVideoControl.Pause();
            if (_pendingLiveMode is { } pending)
            {
                _mode = pending;
                _pendingLiveMode = null;
            }
            else if (_mode == CompareMode.BeforeOnly)
            {
                _mode = CompareMode.Split;
            }

            UpdateVisualMode();
            EmptyState.Visibility = Visibility.Collapsed;
        }

        if (VideoPositionSlider.Maximum > 0.5 && !_isScrubbing)
        {
            _updatingSlider = true;
            VideoPositionSlider.Value = Math.Clamp(frame.Seconds, 0, VideoPositionSlider.Maximum);
            _updatingSlider = false;
        }

        UpdateVideoTime(TimeSpan.FromSeconds(frame.Seconds));
    }

    private void OnLiveCompleted()
    {
        if (!_liveMode || !_videoMode)
        {
            return;
        }

        _videoPlaying = false;
        _livePending = false;
        _livePendingTimer.Stop();
        _videoTimer.Stop();
        SetPlayButtonLabels("播放");
    }

    private void EnsureLiveBitmaps(int width, int height)
    {
        if (_liveBeforeBitmap is null ||
            _liveBeforeBitmap.PixelWidth != width ||
            _liveBeforeBitmap.PixelHeight != height)
        {
            _liveBeforeBitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            _liveAfterBitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
            LiveBeforeImageControl.Source = _liveBeforeBitmap;
            LiveAfterImageControl.Source = _liveAfterBitmap;
        }
    }

    private void StopLivePlayback()
    {
        _livePlayer?.Stop();
        _liveMode = false;
        _liveStarting = false;
        _livePending = false;
        _livePendingTimer.Stop();
        _liveRefreshTimer.Stop();
        _liveBeforeBitmap = null;
        _liveAfterBitmap = null;
        LiveBeforeImageControl.Source = null;
        LiveAfterImageControl.Source = null;
        LiveBeforeImageControl.Visibility = Visibility.Collapsed;
        LiveAfterImageControl.Visibility = Visibility.Collapsed;
        _liveSeconds = 0;
    }

    private static (int Width, int Height) ComputeLiveSize(int sourceWidth, int sourceHeight)
    {
        const int MaxLongEdge = 1280;
        double scale = Math.Min(1.0, MaxLongEdge / (double)Math.Max(sourceWidth, sourceHeight));
        int width = Math.Max(2, (int)Math.Round(sourceWidth * scale));
        int height = Math.Max(2, (int)Math.Round(sourceHeight * scale));
        width -= width % 2;
        height -= height % 2;
        return (Math.Max(2, width), Math.Max(2, height));
    }

    private async void VideoGradeExport_Click(object sender, RoutedEventArgs e)
    {
        await ExportVideoAsync(useWorkflow: false);
    }

    private async void VideoWorkflowExport_Click(object sender, RoutedEventArgs e)
    {
        await ExportVideoAsync(useWorkflow: true);
    }

    private async Task ExportVideoAsync(bool useWorkflow)
    {
        if (_viewModel is null || BeforeVideoControl.Source is null)
        {
            return;
        }

        string sourcePath = BeforeVideoControl.Source.LocalPath;
        string stem = System.IO.Path.GetFileNameWithoutExtension(sourcePath);
        var dialog = new SaveFileDialog
        {
            Title = useWorkflow ? "按工作流处理视频" : "导出调色视频",
            Filter = "MP4 视频|*.mp4|Matroska 视频|*.mkv",
            DefaultExt = ".mp4",
            AddExtension = true,
            FileName = $"{stem}_{(useWorkflow ? "workflow" : "graded")}.mp4",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        VideoContainer container = System.IO.Path
            .GetExtension(dialog.FileName)
            .Equals(".mkv", StringComparison.OrdinalIgnoreCase)
            ? VideoContainer.Mkv
            : VideoContainer.Mp4;

        try
        {
            _viewModel.Video.SetSource(sourcePath, 0);
            if (useWorkflow)
            {
                await _viewModel.Video.ProcessWorkflowAsync(dialog.FileName, container);
            }
            else
            {
                await _viewModel.Video.ExportGradeAsync(dialog.FileName, container);
            }

            _viewModel.ShowBanner(
                "视频导出完成",
                System.IO.Path.GetFileName(dialog.FileName),
                dialog.FileName,
                isError: false);
        }
        catch (OperationCanceledException)
        {
            // 用户取消
        }
        catch (Exception ex)
        {
            _viewModel.ShowBanner("视频导出失败", ex.Message, ex.ToString(), true);
        }
    }

    private void HookViewModel()
    {
        if (DataContext is MainViewModel viewModel && !ReferenceEquals(viewModel, _viewModel))
        {
            _viewModel = viewModel;
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
            viewModel.Grade.StateChanged += OnGradeStateChanged;
        }
    }

    private void UnhookViewModel()
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Grade.StateChanged -= OnGradeStateChanged;
            _viewModel = null;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_videoMode)
        {
            // 视频暂停定格：图片管线产生新效果时刷新分割线
            if (_videoStillMode &&
                e.PropertyName is nameof(MainViewModel.AfterImage)
                    or nameof(MainViewModel.BeforeImage)
                    or nameof(MainViewModel.HasAfterImage)
                    or nameof(MainViewModel.HasBeforeImage))
            {
                Dispatcher.BeginInvoke(new Action(UpdateVisualMode), DispatcherPriority.Render);
            }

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
        if (_videoMode && _liveMode)
        {
            bool liveBefore = _liveBeforeBitmap is not null;
            bool liveAfter = _liveAfterBitmap is not null;
            if (!liveAfter && _mode != CompareMode.BeforeOnly)
            {
                _mode = CompareMode.BeforeOnly;
            }

            LiveBeforeImageControl.Visibility =
                liveBefore && _mode != CompareMode.AfterOnly ? Visibility.Visible : Visibility.Collapsed;
            LiveAfterImageControl.Visibility =
                liveAfter && _mode != CompareMode.BeforeOnly ? Visibility.Visible : Visibility.Collapsed;
            BeforeImageControl.Visibility = Visibility.Collapsed;
            AfterImageControl.Visibility = Visibility.Collapsed;
            BeforeVideoControl.Visibility = Visibility.Collapsed;
            AfterVideoControl.Visibility = Visibility.Collapsed;
            DividerCanvas.Visibility =
                liveAfter && _mode == CompareMode.Split ? Visibility.Visible : Visibility.Collapsed;
            SplitModeButton.IsEnabled = liveAfter;
            AfterModeButton.IsEnabled = liveAfter;
            BeforeModeButton.IsEnabled = liveBefore || liveAfter;
            BeforeModeButton.IsChecked = _mode == CompareMode.BeforeOnly;
            SplitModeButton.IsChecked = _mode == CompareMode.Split;
            AfterModeButton.IsChecked = _mode == CompareMode.AfterOnly;
            ApplyDividerClip();
            return;
        }

        if (_videoMode && _videoStillMode)
        {
            // 暂停定格：用图片管线显示“当前帧 + 调色效果”，拖动参数即时刷新。
            bool stillBefore = _viewModel?.HasBeforeImage == true;
            bool stillAfter = _viewModel?.HasAfterImage == true;
            LiveBeforeImageControl.Visibility = Visibility.Collapsed;
            LiveAfterImageControl.Visibility = Visibility.Collapsed;
            BeforeImageControl.Visibility = stillBefore ? Visibility.Visible : Visibility.Collapsed;
            AfterImageControl.Visibility = stillAfter && _mode != CompareMode.BeforeOnly
                ? Visibility.Visible
                : Visibility.Collapsed;
            BeforeVideoControl.Visibility = Visibility.Collapsed;
            AfterVideoControl.Visibility = Visibility.Collapsed;
            DividerCanvas.Visibility = stillAfter && _mode == CompareMode.Split
                ? Visibility.Visible
                : Visibility.Collapsed;
            BeforeModeButton.IsEnabled = stillBefore || stillAfter;
            SplitModeButton.IsEnabled = stillAfter;
            AfterModeButton.IsEnabled = stillAfter;
            BeforeModeButton.IsChecked = _mode == CompareMode.BeforeOnly;
            SplitModeButton.IsChecked = _mode == CompareMode.Split;
            AfterModeButton.IsChecked = _mode == CompareMode.AfterOnly;
            ApplyDividerClip();
            return;
        }

        if (_videoMode)
        {
            bool videoBefore = BeforeVideoControl.Source is not null;
            bool videoAfter = AfterVideoControl.Source is not null;
            if (!videoAfter && _mode != CompareMode.BeforeOnly)
            {
                _mode = CompareMode.BeforeOnly;
            }

            LiveBeforeImageControl.Visibility = Visibility.Collapsed;
            LiveAfterImageControl.Visibility = Visibility.Collapsed;
            BeforeImageControl.Visibility = Visibility.Collapsed;
            AfterImageControl.Visibility = Visibility.Collapsed;
            BeforeVideoControl.Visibility =
                videoBefore && _mode != CompareMode.AfterOnly ? Visibility.Visible : Visibility.Collapsed;
            AfterVideoControl.Visibility =
                videoAfter && _mode != CompareMode.BeforeOnly ? Visibility.Visible : Visibility.Collapsed;
            DividerCanvas.Visibility =
                videoAfter && _mode == CompareMode.Split ? Visibility.Visible : Visibility.Collapsed;
            // 有调色参数时允许直接切“对比/效果”：会启动实时调色渲染。
            bool canLivePreview = _viewModel?.Grade.HasEdits == true;
            SplitModeButton.IsEnabled = videoAfter || canLivePreview;
            AfterModeButton.IsEnabled = videoAfter || canLivePreview;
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
        LiveBeforeImageControl.Visibility = Visibility.Collapsed;
        LiveAfterImageControl.Visibility = Visibility.Collapsed;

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

    private Image GetActiveReferenceImage()
    {
        if (_videoMode && _liveMode)
        {
            return LiveBeforeImageControl.Visibility == Visibility.Visible
                ? LiveBeforeImageControl
                : LiveAfterImageControl;
        }

        return BeforeImageControl.Visibility == Visibility.Visible
            ? BeforeImageControl
            : AfterImageControl;
    }

    private void ApplyDividerClip()
    {
        double stageWidth = Math.Max(1, Stage.ActualWidth > 0 ? Stage.ActualWidth : Viewport.ActualWidth);
        double stageHeight = Math.Max(1, Stage.ActualHeight > 0 ? Stage.ActualHeight : Viewport.ActualHeight);

        // 视频模式直接按舞台矩形分割；图片（含视频定格帧、实时调色帧）按实际内容矩形定位。
        bool videoStage = _videoMode && !_videoStillMode && !_liveMode;
        FrameworkElement afterElement = _liveMode
            ? LiveAfterImageControl
            : videoStage
                ? AfterVideoControl
                : AfterImageControl;
        Rect content;
        if (videoStage)
        {
            content = new Rect(0, 0, stageWidth, stageHeight);
        }
        else
        {
            // 以当前可见的参考图内容矩形定位；原图优先（对比模式下 After 也按同一屏幕坐标裁剪）。
            content = GetImageContentRect(GetActiveReferenceImage());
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
            // 分割线裁剪仅作用于当前“效果”层（视频本身 / 图片 / 实时调色帧）。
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
        // 未参与本次裁剪的层清掉旧裁剪，避免切换模式后留下半张图。
        if (!ReferenceEquals(afterElement, AfterImageControl))
        {
            AfterImageControl.Clip = null;
        }

        if (!ReferenceEquals(afterElement, AfterVideoControl))
        {
            AfterVideoControl.Clip = null;
        }

        if (!ReferenceEquals(afterElement, LiveAfterImageControl))
        {
            LiveAfterImageControl.Clip = null;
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
            bool videoStage = _videoMode && !_videoStillMode && !_liveMode;
            Rect content = videoStage
                ? new Rect(0, 0, Math.Max(1, Stage.ActualWidth), Math.Max(1, Stage.ActualHeight))
                : GetImageContentRect(GetActiveReferenceImage());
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
        if (RequestLiveMode(CompareMode.Split))
        {
            return;
        }

        SetMode(CompareMode.Split);
    }

    private void AfterMode_Click(object sender, RoutedEventArgs e)
    {
        if (RequestLiveMode(CompareMode.AfterOnly))
        {
            return;
        }

        SetMode(CompareMode.AfterOnly);
    }

    /// <summary>非实时模式下点“对比/效果”且已有调色参数：启动实时渲染后再切模式。</summary>
    private bool RequestLiveMode(CompareMode mode)
    {
        if (!_videoMode || _liveMode || _videoStillMode || !_videoPlaying ||
            _viewModel?.Grade.HasEdits != true)
        {
            return false;
        }

        _pendingLiveMode = mode;
        _ = StartLivePlaybackAsync(BeforeVideoControl.Position.TotalSeconds, play: true);
        return true;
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
