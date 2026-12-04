using System.Diagnostics;
using System.IO;
using System.Text;
using LumaCraft.Core.Config;

namespace LumaCraft.Core.Ffmpeg;

/// <summary>FFmpeg 进程运行选项。</summary>
public sealed class FfmpegOptions
{
    /// <summary>单次调用总超时（含转码/抽帧）；默认 2 小时。</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromHours(2);

    /// <summary>stderr 环形缓冲保留的最大行数（用于错误提示，防止内存无限增长）。</summary>
    public int MaxStderrLines { get; init; } = 200;

    /// <summary>日志回调（在后台线程调用，异常会被吞掉）。</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>FFmpeg 调用结果（仅在退出码为 0 时返回）。</summary>
public sealed record FfmpegResult(
    int ExitCode,
    string ArgumentsDisplay,
    IReadOnlyList<string> StderrTail,
    TimeSpan Duration);

/// <summary>
/// FFmpeg 外部进程封装。
///
/// 关键约束：
/// - 参数通过 <see cref="ProcessStartInfo.ArgumentList"/> 传入，绝不经过 shell，中文/空格路径安全；
/// - 强制使用 <c>-progress pipe:1</c> + <c>-nostats</c> 解析进度，stderr 仅做有界日志；
/// - 支持超时与取消（终止整个进程树）；退出码非零抛出带 stderr 尾部的异常；
/// - 抽帧/转码/图片转换入口会校验输出路径，拒绝覆盖源文件。
/// </summary>
public sealed class FfmpegService
{
    public const string ExecutableName = "ffmpeg.exe";

    private readonly FfmpegOptions _options;

    public FfmpegService(string executablePath, FfmpegOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new ArgumentException("FFmpeg 可执行文件路径不能为空。", nameof(executablePath));
        }

        try
        {
            ExecutablePath = Path.GetFullPath(executablePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FfmpegNotFoundException($"FFmpeg 路径非法：{executablePath}（{ex.Message}）", ex);
        }

        if (!File.Exists(ExecutablePath))
        {
            throw new FfmpegNotFoundException($"FFmpeg 可执行文件不存在：{ExecutablePath}");
        }

        _options = options ?? new FfmpegOptions();
        ValidateOptions(_options);
    }

    /// <summary>FFmpeg 可执行文件绝对路径。</summary>
    public string ExecutablePath { get; }

    /// <summary>运行选项。</summary>
    public FfmpegOptions Options => _options;

    /// <summary>运行任意参数列表（调用方负责参数安全，仍建议使用 ArgumentBuilder）。</summary>
    public async Task<FfmpegResult> RunAsync(
        IReadOnlyList<string> arguments,
        IProgress<FfmpegProgressSnapshot>? progress = null,
        double? expectedDurationSeconds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Count == 0)
        {
            throw new ArgumentException("FFmpeg 参数不能为空。", nameof(arguments));
        }

        cancellationToken.ThrowIfCancellationRequested();

        string display = FfmpegArgumentBuilder.FormatForLog(arguments);
        var startInfo = new ProcessStartInfo
        {
            FileName = ExecutablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(ExecutablePath) ?? Environment.CurrentDirectory
        };

        foreach (string argument in arguments)
        {
            if (argument is null)
            {
                throw new ArgumentException("FFmpeg 参数不能包含 null。", nameof(arguments));
            }

            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var stderrTail = new BoundedLineBuffer(_options.MaxStderrLines);
        var parser = new FfmpegProgressParser(expectedDurationSeconds);
        var stopwatch = Stopwatch.StartNew();

        try
        {
            if (!process.Start())
            {
                throw new FfmpegException($"无法启动 FFmpeg：{ExecutablePath}");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                                       or IOException)
        {
            throw new FfmpegException($"无法启动 FFmpeg（{ExecutablePath}）：{ex.Message}", ex);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.Timeout);

        Task stdoutTask = PumpStdoutAsync(process.StandardOutput, parser, progress, timeoutCts.Token);
        Task stderrTask = PumpStderrAsync(process.StandardError, stderrTail);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            await WaitForPumpAsync(stdoutTask, stderrTask).ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("FFmpeg 调用已取消。", cancellationToken);
            }

            throw new FfmpegTimeoutException(
                $"FFmpeg 执行超时（上限 {_options.Timeout}）。参数：{display}");
        }

        await WaitForPumpAsync(stdoutTask, stderrTask).ConfigureAwait(false);
        stopwatch.Stop();

        // 结束时补发一次进度，避免最后一块未到 progress=end
        SafeReport(progress, parser.Snapshot);

        int exitCode = process.ExitCode;
        IReadOnlyList<string> stderr = stderrTail.Snapshot();
        if (exitCode != 0)
        {
            string detail = stderr.Count == 0 ? "（无 stderr 输出）" : string.Join(Environment.NewLine, stderr);
            throw new FfmpegException(
                $"FFmpeg 退出码 {exitCode}。参数：{display}{Environment.NewLine}stderr：{detail}");
        }

        return new FfmpegResult(exitCode, display, stderr, stopwatch.Elapsed);
    }

    /// <summary>视频 → 帧序列。成功后验证至少生成了一帧。</summary>
    public async Task<FfmpegResult> ExtractFramesAsync(
        FfmpegFrameOptions options,
        IProgress<FfmpegProgressSnapshot>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        IReadOnlyList<string> arguments = FfmpegArgumentBuilder.BuildFrameExtraction(options);

        string outputDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.OutputDirectory));
        try
        {
            Directory.CreateDirectory(outputDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new FfmpegException($"无法创建输出目录“{outputDirectory}”：{ex.Message}", ex);
        }

        long startedUtcTicks = DateTime.UtcNow.AddSeconds(-2).Ticks;
        FfmpegResult result = await RunAsync(
            arguments, progress, options.DurationSeconds, cancellationToken).ConfigureAwait(false);

        string extension = options.Format == FrameImageFormat.Png ? "*.png" : "*.jpg";
        bool produced = false;
        try
        {
            foreach (string file in Directory.EnumerateFiles(outputDirectory, extension, SearchOption.TopDirectoryOnly))
            {
                if (File.GetLastWriteTimeUtc(file).Ticks >= startedUtcTicks)
                {
                    produced = true;
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 目录枚举失败时不直接判定失败，交给调用方检查输出
        }

        if (!produced)
        {
            throw new FfmpegException(
                $"FFmpeg 已结束但未在“{outputDirectory}”生成帧文件，请检查时间范围/编码参数。");
        }

        return result;
    }

    /// <summary>视频转码。成功后验证输出文件非空。</summary>
    public async Task<FfmpegResult> TranscodeAsync(
        FfmpegTranscodeOptions options,
        IProgress<FfmpegProgressSnapshot>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        IReadOnlyList<string> arguments = FfmpegArgumentBuilder.BuildTranscode(options);

        string outputPath = Path.GetFullPath(options.OutputPath);
        if (!options.OverwriteExisting && File.Exists(outputPath))
        {
            throw new FfmpegException($"输出文件已存在且未允许覆盖：{outputPath}");
        }

        EnsureParentDirectory(outputPath);
        FfmpegResult result = await RunAsync(
            arguments, progress, options.DurationSeconds, cancellationToken).ConfigureAwait(false);
        VerifyOutputFile(outputPath);
        return result;
    }

    /// <summary>图片序列（PNG/JPG）→ 视频；可选把原视频音轨复制到输出。</summary>
    public async Task<FfmpegResult> EncodeImageSequenceAsync(
        FfmpegImageSequenceOptions options,
        IProgress<FfmpegProgressSnapshot>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        IReadOnlyList<string> arguments = FfmpegArgumentBuilder.BuildImageSequenceToVideo(options);
        string outputPath = Path.GetFullPath(options.OutputPath);
        if (!options.OverwriteExisting && File.Exists(outputPath))
        {
            throw new FfmpegException($"输出文件已存在且未允许覆盖：{outputPath}");
        }

        EnsureParentDirectory(outputPath);
        FfmpegResult result = await RunAsync(arguments, progress, null, cancellationToken)
            .ConfigureAwait(false);
        VerifyOutputFile(outputPath);
        return result;
    }

    /// <summary>单张图片转换（TIFF/BMP 等由 FFmpeg 编码）。</summary>
    public async Task<FfmpegResult> ConvertImageAsync(
        FfmpegImageConvertOptions options,
        IProgress<FfmpegProgressSnapshot>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        IReadOnlyList<string> arguments = FfmpegArgumentBuilder.BuildImageConversion(options);

        string outputPath = Path.GetFullPath(options.OutputPath);
        if (!options.OverwriteExisting && File.Exists(outputPath))
        {
            throw new FfmpegException($"输出文件已存在且未允许覆盖：{outputPath}");
        }

        EnsureParentDirectory(outputPath);
        FfmpegResult result = await RunAsync(arguments, progress, null, cancellationToken).ConfigureAwait(false);
        VerifyOutputFile(outputPath);
        return result;
    }

    /// <summary>探测 FFmpeg 版本（用于设置页/定位器校验）；失败返回 null。</summary>
    public static async Task<string?> TryGetVersionAsync(
        string executablePath,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return null;
        }

        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(5))
        {
            timeout = TimeSpan.FromSeconds(10);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = Path.GetFullPath(executablePath),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-version");

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                return null;
            }

            string? firstLine = stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            return string.IsNullOrWhiteSpace(firstLine) ? "ffmpeg（版本未知）" : firstLine;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException
                                       or System.ComponentModel.Win32Exception or InvalidOperationException
                                       or ArgumentException)
        {
            return null;
        }
        finally
        {
            // 超时/取消后必须终止进程，避免遗留 ffmpeg.exe
            TryKill(process);
        }
    }

    private static async Task PumpStdoutAsync(
        StreamReader reader,
        FfmpegProgressParser parser,
        IProgress<FfmpegProgressSnapshot>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                FfmpegProgressSnapshot? snapshot = parser.FeedLine(line);
                if (snapshot is not null)
                {
                    SafeReport(progress, snapshot);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 进程被终止时读循环取消属于正常路径
        }
        catch (Exception)
        {
            // 进程结束后流被关闭；任何读取异常都不应影响最终退出码判断
        }
    }

    private async Task PumpStderrAsync(StreamReader reader, BoundedLineBuffer buffer)
    {
        try
        {
            while (true)
            {
                string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                buffer.Add(line);
                if (_options.Log is { } log)
                {
                    try
                    {
                        log(line);
                    }
                    catch
                    {
                        // 日志回调异常不得影响进程
                    }
                }
            }
        }
        catch (Exception)
        {
            // 忽略进程结束后的流异常；真正的失败由退出码与 stderr 尾部负责
        }
    }

    private static async Task WaitForPumpAsync(params Task[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 读取任务未在限期内结束不阻塞主流程；进程已被终止时流会自行关闭
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException
                                       or System.ComponentModel.Win32Exception)
        {
            // 进程可能已退出或被系统回收
        }
    }

    private static void VerifyOutputFile(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            throw new FfmpegException($"FFmpeg 未生成输出文件：{path}");
        }

        if (info.Length <= 0)
        {
            throw new FfmpegException($"FFmpeg 生成的输出文件为空：{path}");
        }
    }

    private static void EnsureParentDirectory(string outputPath)
    {
        string? directory = Path.GetDirectoryName(outputPath);
        if (string.IsNullOrEmpty(directory))
        {
            throw new FfmpegException($"无法确定输出目录：{outputPath}");
        }

        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new FfmpegException($"无法创建输出目录“{directory}”：{ex.Message}", ex);
        }
    }

    private static void SafeReport(IProgress<FfmpegProgressSnapshot>? progress, FfmpegProgressSnapshot snapshot)
    {
        try
        {
            progress?.Report(snapshot);
        }
        catch
        {
            // UI 进度回调异常不得中断 FFmpeg 调用
        }
    }

    private static void ValidateOptions(FfmpegOptions options)
    {
        if (options.Timeout <= TimeSpan.Zero || options.Timeout > TimeSpan.FromDays(7))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "FFmpeg 超时必须位于 0..7 天。");
        }

        if (options.MaxStderrLines is < 10 or > 2000)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxStderrLines 必须位于 10..2000。");
        }
    }

    /// <summary>有界行缓冲：只保留最后 N 行，避免 FFmpeg 长任务日志吃满内存。</summary>
    private sealed class BoundedLineBuffer
    {
        private readonly int _capacity;
        private readonly Queue<string> _lines;
        private readonly object _sync = new();

        public BoundedLineBuffer(int capacity)
        {
            _capacity = capacity;
            _lines = new Queue<string>(capacity);
        }

        public void Add(string line)
        {
            lock (_sync)
            {
                if (_lines.Count >= _capacity)
                {
                    _lines.Dequeue();
                }

                _lines.Enqueue(line);
            }
        }

        public IReadOnlyList<string> Snapshot()
        {
            lock (_sync)
            {
                return _lines.ToArray();
            }
        }
    }
}
