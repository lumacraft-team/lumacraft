using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LumaCraft.Core.Ffmpeg;
using LumaCraft.Studio.ViewModels;
using Microsoft.Win32;

namespace LumaCraft.Studio.Views.Pages;

/// <summary>
/// 视频页：原片/调色预览双播放器、播放定位、调色导出与 AI 工作流处理。
/// 解码/编码全部交给 FFmpeg 外部进程；UI 只负责播放与进度。
/// </summary>
public partial class VideoPage : UserControl
{
    private readonly DispatcherTimer _positionTimer;
    private string _pendingInputPath = string.Empty;
    private bool _isPlaying;
    private bool _isBusy;
    private bool _suppressSlider;

    public VideoPage()
    {
        InitializeComponent();
        _positionTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _positionTimer.Tick += (_, _) => UpdatePlaybackPosition();
    }

    private VideoViewModel? Video => (DataContext as MainViewModel)?.Video;

    private void OpenVideo_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "打开视频",
            Filter = "视频文件|*.mp4;*.mov;*.mkv;*.avi;*.webm;*.m4v;*.wmv|所有文件|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        OpenVideo(dialog.FileName);
    }

    /// <summary>从主窗口“打开图片/视频”或视频页直接打开视频文件。</summary>
    public void OpenVideo(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        _pendingInputPath = path;
        StopPlayback();
        OriginalPlayer.Close();
        OriginalPlayer.Source = new Uri(path);
        OriginalHint.Visibility = Visibility.Visible;
        OriginalHint.Text = "正在读取视频…";
        PreviewPlayer.Close();
        PreviewHint.Visibility = Visibility.Visible;
        PreviewHint.Text = "点击“生成对比预览”后播放";
        PositionSlider.Value = 0;
        PositionSlider.Maximum = 1;
        PositionText.Text = "00:00 / 00:00";

        // MediaElement 需要 Play/Pause 触发打开；随后保持暂停。
        OriginalPlayer.Play();
        OriginalPlayer.Pause();
    }

    private void OriginalPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (Video is null)
        {
            return;
        }

        double duration = OriginalPlayer.NaturalDuration.HasTimeSpan
            ? OriginalPlayer.NaturalDuration.TimeSpan.TotalSeconds
            : 0;
        Video.SetSource(_pendingInputPath, duration);
        OriginalHint.Visibility = Visibility.Collapsed;
        PositionSlider.Maximum = Math.Max(1, duration);
        UpdatePositionText(TimeSpan.Zero, duration);
        OriginalPlayer.Position = TimeSpan.Zero;
        OriginalPlayer.Pause();
    }

    private void PreviewPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        PreviewHint.Visibility = Visibility.Collapsed;
        PreviewPlayer.IsMuted = true;
        try
        {
            PreviewPlayer.Position = OriginalPlayer.Position;
        }
        catch (Exception)
        {
            // 预览长度短于原片时可能越界，忽略。
        }
    }

    private async void GeneratePreview_Click(object sender, RoutedEventArgs e)
    {
        VideoViewModel? video = Video;
        if (video is null || !video.HasVideo || _isBusy)
        {
            return;
        }

        SetBusy(true);
        try
        {
            string path = await video.GeneratePreviewAsync(15);
            PreviewPlayer.Close();
            PreviewPlayer.Source = new Uri(path);
            PreviewPlayer.Play();
            PreviewPlayer.Pause();
            PreviewPlayer.IsMuted = true;
            PreviewPlayer.Position = OriginalPlayer.Position;
            PreviewHint.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            // 由 ViewModel 更新状态
        }
        catch (Exception)
        {
            // ViewModel 已把错误写入 StatusText，不弹窗打断播放。
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void ExportGrade_Click(object sender, RoutedEventArgs e)
    {
        VideoViewModel? video = Video;
        if (video is null || !video.HasVideo || _isBusy)
        {
            return;
        }

        (string path, VideoContainer container)? target = ChooseOutput("调色");
        if (target is null)
        {
            return;
        }

        SetBusy(true);
        try
        {
            await video.ExportGradeAsync(target.Value.path, target.Value.container);
        }
        catch (OperationCanceledException)
        {
            // 已取消
        }
        catch (Exception)
        {
            // StatusText 已显示原因
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void ProcessWorkflow_Click(object sender, RoutedEventArgs e)
    {
        VideoViewModel? video = Video;
        if (video is null || !video.HasVideo || _isBusy)
        {
            return;
        }

        (string path, VideoContainer container)? target = ChooseOutput("工作流");
        if (target is null)
        {
            return;
        }

        SetBusy(true);
        try
        {
            await video.ProcessWorkflowAsync(target.Value.path, target.Value.container);
        }
        catch (OperationCanceledException)
        {
            // 已取消
        }
        catch (Exception)
        {
            // StatusText 已显示原因
        }
        finally
        {
            SetBusy(false);
        }
    }

    private (string Path, VideoContainer Container)? ChooseOutput(string suffix)
    {
        string stem = Path.GetFileNameWithoutExtension(Video?.InputPath ?? "video");
        var dialog = new SaveFileDialog
        {
            Title = "选择视频输出位置",
            Filter = "MP4 视频|*.mp4|Matroska 视频|*.mkv",
            DefaultExt = ".mp4",
            AddExtension = true,
            FileName = $"{stem}_{suffix}.mp4",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog() != true)
        {
            return null;
        }

        string extension = Path.GetExtension(dialog.FileName);
        VideoContainer container = extension.Equals(".mkv", StringComparison.OrdinalIgnoreCase)
            ? VideoContainer.Mkv
            : VideoContainer.Mp4;
        if (container == VideoContainer.Mkv &&
            !extension.Equals(".mkv", StringComparison.OrdinalIgnoreCase))
        {
            dialog.FileName = Path.ChangeExtension(dialog.FileName, ".mkv");
        }

        return (dialog.FileName, container);
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (Video is null || !Video.HasVideo)
        {
            return;
        }

        if (_isPlaying)
        {
            StopPlayback();
            return;
        }

        try
        {
            OriginalPlayer.Play();
            if (Video.HasPreview)
            {
                PreviewPlayer.Position = OriginalPlayer.Position;
                PreviewPlayer.Play();
            }

            _isPlaying = true;
            PlayButton.Content = "暂停";
            _positionTimer.Start();
        }
        catch (Exception)
        {
            StopPlayback();
        }
    }

    private void Player_MediaEnded(object sender, RoutedEventArgs e)
    {
        StopPlayback();
    }

    private void StopPlayback()
    {
        _isPlaying = false;
        _positionTimer.Stop();
        PlayButton.Content = "播放";
        try
        {
            OriginalPlayer.Pause();
            PreviewPlayer.Pause();
        }
        catch (Exception)
        {
            // 未加载媒体时忽略
        }
    }

    private void PositionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSlider || !OriginalPlayer.NaturalDuration.HasTimeSpan)
        {
            return;
        }

        var position = TimeSpan.FromSeconds(Math.Max(0, e.NewValue));
        try
        {
            OriginalPlayer.Position = position;
            if (PreviewPlayer.Source is not null)
            {
                PreviewPlayer.Position = position;
            }
        }
        catch (Exception)
        {
            // 视频尚未加载完成
        }
    }

    private void UpdatePlaybackPosition()
    {
        if (!_isPlaying || !OriginalPlayer.NaturalDuration.HasTimeSpan)
        {
            return;
        }

        TimeSpan position = OriginalPlayer.Position;
        TimeSpan duration = OriginalPlayer.NaturalDuration.TimeSpan;
        _suppressSlider = true;
        PositionSlider.Value = Math.Clamp(position.TotalSeconds, 0, PositionSlider.Maximum);
        _suppressSlider = false;
        UpdatePositionText(position, duration.TotalSeconds);

        if (Video?.HasPreview == true && PreviewPlayer.Source is not null)
        {
            try
            {
                if (Math.Abs((PreviewPlayer.Position - position).TotalMilliseconds) > 300)
                {
                    PreviewPlayer.Position = position;
                }
            }
            catch (Exception)
            {
                // 预览长度不足
            }
        }

        if (position >= duration - TimeSpan.FromMilliseconds(150))
        {
            StopPlayback();
        }
    }

    private void UpdatePositionText(TimeSpan position, double durationSeconds)
    {
        PositionText.Text = $"{Format(position)} / {Format(TimeSpan.FromSeconds(Math.Max(0, durationSeconds)))}";
    }

    private static string Format(TimeSpan value)
    {
        return value.TotalHours >= 1
            ? $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{value.Minutes:00}:{value.Seconds:00}";
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        PreviewButton.IsEnabled = !busy;
        ExportButton.IsEnabled = !busy;
        WorkflowButton.IsEnabled = !busy;
        PlayButton.IsEnabled = !busy;
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        StopPlayback();
        try
        {
            OriginalPlayer.Close();
            PreviewPlayer.Close();
        }
        catch (Exception)
        {
            // 页面卸载时忽略媒体释放异常
        }
    }
}
