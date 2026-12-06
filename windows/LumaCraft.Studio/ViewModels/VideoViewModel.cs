using System.Globalization;
using System.IO;
using LumaCraft.Core.Ffmpeg;
using LumaCraft.Core.Video;
using LumaCraft.Core.Workflow;
using LumaCraft.Studio.MVVM;
using LumaCraft.Studio.Services;

namespace LumaCraft.Studio.ViewModels;

/// <summary>
/// 视频页 ViewModel：
/// - 打开视频、记录时长；
/// - 用调色页当前参数生成对比预览；
/// - 导出调色视频；
/// - 用当前工作流逐节点处理全部帧（模型只加载一次，帧并行）。
/// </summary>
public sealed class VideoViewModel : ObservableObject
{
    // 视频预览禁用 AI 节点：只跑纯调色（色轮/曲线/LUT/全局），保证速度与稳定。
    private static readonly HashSet<string> PreviewSkipNodeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "upscale", "denoise", "deblur", "faceRestore", "beautify",
        "watermarkRemoval", "glareRemoval", "segmentSubject", "dlssNr",
        "modelAi", "crop"
    };

    private readonly MainViewModel _owner;
    private readonly FfmpegLocator _ffmpegLocator = new();
    private FfmpegService? _ffmpeg;

    private string _inputPath = string.Empty;
    private string _previewPath = string.Empty;
    private string _statusText = "打开视频开始";
    private double _progress;
    private bool _isBusy;
    private double _durationSeconds;
    private int _maxParallelFrames = 2;

    public VideoViewModel(MainViewModel owner)
    {
        _owner = owner ?? throw new ArgumentNullException(nameof(owner));
    }

    public string InputPath => _inputPath;

    public string InputName => string.IsNullOrWhiteSpace(_inputPath)
        ? "未打开视频"
        : Path.GetFileName(_inputPath);

    public string PreviewPath => _previewPath;

    public bool HasVideo => _inputPath.Length > 0;

    public bool HasPreview => _previewPath.Length > 0;

    public double DurationSeconds => _durationSeconds;

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value ?? string.Empty);
    }

    public double Progress
    {
        get => _progress;
        private set => SetProperty(ref _progress, Math.Clamp(value, 0, 1));
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    /// <summary>并行处理帧数；默认 2，AI 节点显存不足时调小。</summary>
    public int MaxParallelFrames
    {
        get => _maxParallelFrames;
        set
        {
            int clamped = Math.Clamp(value, 1, 8);
            if (SetProperty(ref _maxParallelFrames, clamped))
            {
                OnPropertyChanged(nameof(ParallelHint));
            }
        }
    }

    public string ParallelHint => $"{MaxParallelFrames} 帧并行";

    public IReadOnlyList<int> ParallelOptions { get; } = [1, 2, 3, 4, 6, 8];

    /// <summary>打开视频后由页面同步时长与路径。</summary>
    public void SetSource(string path, double durationSeconds)
    {
        _inputPath = path ?? string.Empty;
        _durationSeconds = durationSeconds > 0 && double.IsFinite(durationSeconds) ? durationSeconds : 0;
        _previewPath = string.Empty;
        Progress = 0;
        StatusText = _durationSeconds > 0
            ? $"{InputName} · {FormatDuration(_durationSeconds)}"
            : InputName;
        OnPropertyChanged(nameof(InputPath));
        OnPropertyChanged(nameof(InputName));
        OnPropertyChanged(nameof(HasVideo));
        OnPropertyChanged(nameof(HasPreview));
        OnPropertyChanged(nameof(DurationSeconds));
        OnPropertyChanged(nameof(PreviewPath));
    }

    /// <summary>生成前 15 秒（或完整短视频）的调色对比预览。</summary>
    public async Task<string> GeneratePreviewAsync(
        double maxSeconds,
        CancellationToken cancellationToken = default)
    {
        EnsureSource();
        WorkflowGraph graph = _owner.BuildGradeVideoGraph(Path.GetFileName(_inputPath));
        string directory = Path.Combine(Path.GetTempPath(), "LumaCraft", "video-preview");
        Directory.CreateDirectory(directory);
        string output = Path.Combine(
            directory,
            $"{Path.GetFileNameWithoutExtension(_inputPath)}_{DateTime.Now:HHmmss}_{Guid.NewGuid():N}.mp4");

        double duration = _durationSeconds > 0
            ? Math.Min(Math.Max(maxSeconds, 1), _durationSeconds)
            : Math.Max(maxSeconds, 1);
        var options = new VideoProcessingOptions
        {
            // 预览清晰度：1080p / 30fps / 高质量档；播放原始视频不受影响。
            Fps = 30,
            Width = 1920,
            DurationSeconds = duration,
            MaxParallelFrames = MaxParallelFrames,
            PreserveAudio = false,
            Crf = 18,
            Preset = "veryfast",
            SkipNodeTypes = PreviewSkipNodeTypes
        };

        await RunAsync(graph, output, VideoContainer.Mp4, options, "调色预览", cancellationToken)
            .ConfigureAwait(true);
        _previewPath = output;
        OnPropertyChanged(nameof(PreviewPath));
        OnPropertyChanged(nameof(HasPreview));
        return output;
    }

    /// <summary>抽取指定时间点的一帧（PNG），用于暂停时的即时调色预览。</summary>
    public async Task<string?> ExtractFrameAsync(double seconds, CancellationToken cancellationToken = default)
    {
        EnsureSource();
        FfmpegService ffmpeg = await EnsureFfmpegAsync(cancellationToken).ConfigureAwait(true);
        string directory = Path.Combine(Path.GetTempPath(), "LumaCraft", "video-frames");
        Directory.CreateDirectory(directory);
        string output = Path.Combine(
            directory,
            $"{Path.GetFileNameWithoutExtension(_inputPath)}_{DateTime.Now:HHmmssfff}.png");
        var arguments = new List<string>
        {
            "-y",
            "-ss", Math.Max(0, seconds).ToString("0.###", CultureInfo.InvariantCulture),
            "-i", _inputPath,
            "-frames:v", "1",
            "-update", "1",
            "-f", "image2",
            output
        };

        FfmpegResult result = await ffmpeg
            .RunAsync(arguments, progress: null, expectedDurationSeconds: null, cancellationToken)
            .ConfigureAwait(true);
        if (result.ExitCode != 0 || !File.Exists(output))
        {
            return null;
        }

        return output;
    }

    /// <summary>按调色页参数输出完整视频。</summary>
    public async Task<string> ExportGradeAsync(
        string outputPath,
        VideoContainer container,
        CancellationToken cancellationToken = default)
    {
        EnsureSource();
        WorkflowGraph graph = _owner.BuildGradeVideoGraph(Path.GetFileName(_inputPath));
        await EnsureVideoModelsAsync(graph, cancellationToken).ConfigureAwait(true);
        return await RunAsync(
            graph,
            outputPath,
            container,
            CreateFullOptions(),
            "导出调色视频",
            cancellationToken).ConfigureAwait(true);
    }

    /// <summary>按当前工作流画布处理完整视频（AI 节点按模型逐帧批处理）。</summary>
    public async Task<string> ProcessWorkflowAsync(
        string outputPath,
        VideoContainer container,
        CancellationToken cancellationToken = default)
    {
        EnsureSource();
        string outputDirectory = Path.GetDirectoryName(outputPath) ?? AppContext.BaseDirectory;
        WorkflowGraph graph = _owner.Canvas.BuildExecutionGraph(_inputPath, outputDirectory);
        await EnsureVideoModelsAsync(graph, cancellationToken).ConfigureAwait(true);
        return await RunAsync(
            graph,
            outputPath,
            container,
            CreateFullOptions(),
            "AI 工作流",
            cancellationToken).ConfigureAwait(true);
    }

    /// <summary>视频里含超分/补帧节点时，确保对应的专用模型已安装。</summary>
    private async Task EnsureVideoModelsAsync(
        WorkflowGraph graph,
        CancellationToken cancellationToken)
    {
        if (graph.Nodes.Any(static node =>
                node.Type.Equals("upscale", StringComparison.OrdinalIgnoreCase)))
        {
            await _owner.EnsureVideoUpscaleModelAsync(cancellationToken).ConfigureAwait(true);
        }

        if (graph.Nodes.Any(static node =>
                node.Type.Equals("frameInterp", StringComparison.OrdinalIgnoreCase)))
        {
            await _owner.EnsureVideoInterpolationModelAsync(cancellationToken).ConfigureAwait(true);
        }
    }

    private VideoProcessingOptions CreateFullOptions()
    {
        return new VideoProcessingOptions
        {
            Fps = null,
            Width = null,
            Height = null,
            DurationSeconds = null,
            MaxParallelFrames = MaxParallelFrames,
            PreserveAudio = true,
            Crf = 20,
            Preset = "medium"
        };
    }

    private async Task<string> RunAsync(
        WorkflowGraph graph,
        string outputPath,
        VideoContainer container,
        VideoProcessingOptions options,
        string label,
        CancellationToken cancellationToken)
    {
        if (IsBusy)
        {
            throw new InvalidOperationException("视频任务正在进行中。");
        }

        IsBusy = true;
        Progress = 0;
        StatusText = $"{label}：准备中…";
        try
        {
            FfmpegService ffmpeg = await EnsureFfmpegAsync(cancellationToken).ConfigureAwait(true);
            WorkflowServices services = _owner.CreateWorkflowServices(
                Path.GetDirectoryName(outputPath) ?? AppContext.BaseDirectory);
            var processor = new VideoWorkflowProcessor(_owner.Registry, ffmpeg);
            var progress = new Progress<VideoProcessingProgress>(OnProgress);
            Action<string> log = message => UiLog.Info(message, "视频");

            var finalOptions = options with
            {
                Container = container,
                Preset = options.Preset
            };
            VideoProcessingResult result = await processor.ProcessAsync(
                graph,
                _inputPath,
                outputPath,
                services,
                finalOptions,
                progress,
                log,
                cancellationToken).ConfigureAwait(true);

            Progress = 1;
            StatusText =
                $"{label}完成：{result.FrameCount} 帧 · {result.ProcessedNodes} 个节点 · " +
                $"{result.Elapsed:mm\\:ss}";
            return result.OutputPath;
        }
        catch (OperationCanceledException)
        {
            StatusText = "任务已取消";
            throw;
        }
        catch (Exception ex)
        {
            StatusText = $"{label}失败：{ex.Message}";
            throw;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void OnProgress(VideoProcessingProgress value)
    {
        Progress = value.Percent;
        StatusText = value.Phase switch
        {
            VideoProcessingPhase.Extracting => $"抽帧 {value.Percent * 100:0}%",
            VideoProcessingPhase.ProcessingNodes =>
                $"节点 {value.Stage} · {value.FrameIndex}/{value.FrameCount} 帧",
            VideoProcessingPhase.Encoding => $"编码视频 {value.Percent * 100:0}%",
            _ => "完成"
        };
    }

    /// <summary>实时调色播放器需要的 ffmpeg 可执行文件路径；不可用时返回 null（播放回退到原视频）。</summary>
    public async Task<string?> ResolveFfmpegPathAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            FfmpegService ffmpeg = await EnsureFfmpegAsync(cancellationToken).ConfigureAwait(true);
            return ffmpeg.ExecutablePath;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"实时视频调色不可用：{ex.Message}");
            return null;
        }
    }

    private async Task<FfmpegService> EnsureFfmpegAsync(CancellationToken cancellationToken)
    {
        if (_ffmpeg is not null)
        {
            return _ffmpeg;
        }

        FfmpegLocationResult location = await _ffmpegLocator
            .LocateWithProbeAsync(TimeSpan.FromSeconds(10), cancellationToken)
            .ConfigureAwait(true);
        if (!location.Usable || string.IsNullOrWhiteSpace(location.ExecutablePath))
        {
            throw new VideoProcessingException(
                location.Error is null ? location.Guidance : $"{location.Error}\n{location.Guidance}");
        }

        _ffmpeg = new FfmpegService(location.ExecutablePath);
        return _ffmpeg;
    }

    private void EnsureSource()
    {
        if (!HasVideo || !File.Exists(_inputPath))
        {
            throw new VideoProcessingException("请先打开一个视频文件。");
        }
    }

    private static string FormatDuration(double seconds)
    {
        TimeSpan time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes:00}:{time.Seconds:00}";
    }
}
