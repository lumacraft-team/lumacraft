using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using LumaCraft.Core.Imaging;
using SkiaSharp;

namespace LumaCraft.Core.Experimental;

/// <summary>video2dlssnr 外部工具调用失败（配置/进程/输出）时抛出；节点侧通常转换为回退结果。</summary>
public sealed class DlssNrToolException : Exception
{
    public DlssNrToolException(string message) : base(message) { }

    public DlssNrToolException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>单张图片的 DLSS NR 滤镜请求。</summary>
public sealed record DlssNrImageRequest
{
    /// <summary>输入图片路径（PNG/JPG 等，必须存在）。</summary>
    public string InputPath { get; init; } = string.Empty;

    /// <summary>输出目录（不存在时创建）；结果文件为 <c>&lt;输入文件名&gt;_nr.png</c>。</summary>
    public string OutputDirectory { get; init; } = string.Empty;

    /// <summary>可选的 NR 放大倍率（1–4）；null 表示使用工具默认值。</summary>
    public int? Scale { get; init; }

    /// <summary>是否让工具额外输出原图（--nr-orig）。</summary>
    public bool KeepOriginal { get; init; }

    /// <summary>是否让工具额外输出差异图（--nr-diff）。</summary>
    public bool ProduceDiff { get; init; }

    /// <summary>目标文件已存在时是否覆盖；默认 false（不静默覆盖）。</summary>
    public bool OverwriteExisting { get; init; }
}

/// <summary>一次外部进程调用的参数（可注入测试运行器）。</summary>
public sealed record DlssNrProcessInvocation(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string TemporaryOutputDirectory,
    string ExpectedOutputFileName);

/// <summary>外部进程返回结果。</summary>
public sealed record DlssNrProcessOutcome(
    int ExitCode,
    string StandardOutput,
    string StandardError);

/// <summary>DLSS NR 工具选项。</summary>
public sealed record DlssNrToolOptions
{
    /// <summary>单张图片处理超时；默认 10 分钟。</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>保留的 stderr 行数上限。</summary>
    public int MaxStderrLines { get; init; } = 200;

    /// <summary>日志回调（后台线程调用，异常会被吞掉）。</summary>
    public Action<string>? Log { get; init; }

    /// <summary>
    /// 进程运行器覆盖：为单测提供假外部进程；为 null 时使用真实进程。
    /// 生产实现必须在取消时终止子进程并抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    public Func<DlssNrProcessInvocation, IProgress<double>?, CancellationToken, Task<DlssNrProcessOutcome>>?
        ProcessRunner { get; init; }
}

/// <summary>DLSS NR 调用结果；失败时 <see cref="FallbackToOriginal"/> 为 true。</summary>
public sealed record DlssNrResult(
    bool Success,
    string? OutputPath,
    int ExitCode,
    string ArgumentsDisplay,
    IReadOnlyList<string> StderrTail,
    TimeSpan Duration,
    string? Error,
    bool TimedOut)
{
    /// <summary>失败时调用方应回退原图/开源模型。</summary>
    public bool FallbackToOriginal => !Success;
}

/// <summary>
/// video2dlssnr.exe 外部图片滤镜适配器（实验性、非官方、不随仓库分发二进制/模型）。
///
/// 设计要点：
/// - 只通过 <see cref="ProcessStartInfo.ArgumentList"/> 传参，支持空格/中文路径，不经过 shell；
/// - 需求驱动：用户在设置中指定 exe 路径，默认关闭；未配置/缺失时返回清晰错误，不崩溃；
/// - 输出先写输出目录下的私有临时子目录，校验 `<name>_nr.png` 存在且可解码后才移动到目标位置，
///   失败/取消/超时不会留下半成品，也不会覆盖已有文件（除非显式允许）；
/// - 超时、取消、退出码、stderr 尾部、输出缺失/损坏均有明确处理与中文提示。
/// </summary>
public sealed class DlssNrExternalTool
{
    /// <summary>外部工具可执行文件名。</summary>
    public const string ExecutableName = "video2dlssnr.exe";

    /// <summary>安装与合规提示（UI/日志共用）。</summary>
    public const string Guidance =
        "video2dlssnr 为实验性外部工具（MIT 封装，内部依赖 NVIDIA NGX/DLSS 专有组件，受 NVIDIA 条款约束）；" +
        "LumaCraft 不打包其二进制或模型。请自行安装支持图片模式的版本（需要 RTX 显卡与驱动 616.56+），" +
        "并在设置中指定 video2dlssnr.exe 路径。";

    private static readonly Regex PercentRegex = new(
        @"(\d{1,3}(?:\.\d+)?)\s*%",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly string _executablePath;
    private readonly DlssNrToolOptions _options;

    public DlssNrExternalTool(string? executablePath, DlssNrToolOptions? options = null)
    {
        _executablePath = NormalizePath(executablePath);
        _options = options ?? new DlssNrToolOptions();
        ValidateOptions(_options);
    }

    /// <summary>是否已配置路径（不检查文件是否存在）。</summary>
    public bool IsConfigured => _executablePath.Length > 0;

    /// <summary>工具是否可用（路径存在且是非空 .exe）。</summary>
    public bool IsAvailable
    {
        get
        {
            if (!IsConfigured)
            {
                return false;
            }

            try
            {
                var info = new FileInfo(_executablePath);
                return info.Exists && info.Length > 0 &&
                       (!OperatingSystem.IsWindows() ||
                        _executablePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                           or PathTooLongException or IOException
                                           or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>不可用原因（UI 可直接展示）；可用时为空字符串。</summary>
    public string UnavailableReason
    {
        get
        {
            if (!IsConfigured)
            {
                return "尚未指定 video2dlssnr.exe 路径。" + Guidance;
            }

            if (!IsAvailable)
            {
                return $"指定的 video2dlssnr.exe 不存在或不可用：{_executablePath}。" + Guidance;
            }

            return string.Empty;
        }
    }

    /// <summary>
    /// 对单张图片执行 NR 滤镜。失败返回结果（不抛出），用户取消抛 <see cref="OperationCanceledException"/>。
    /// </summary>
    public async Task<DlssNrResult> RunImageFilterAsync(
        DlssNrImageRequest request,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stopwatch = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(request.InputPath))
        {
            throw new ArgumentException("输入图片路径不能为空。", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.OutputDirectory))
        {
            throw new ArgumentException("输出目录不能为空。", nameof(request));
        }

        if (request.Scale is int scale && (scale < 1 || scale > 4))
        {
            throw new ArgumentOutOfRangeException(nameof(request), "NR 倍率必须位于 1..4。");
        }

        string executable = _executablePath;
        if (!IsAvailable)
        {
            return Failure(UnavailableReason, -1, string.Empty, string.Empty, stopwatch);
        }

        string inputPath;
        string outputDirectory;
        try
        {
            inputPath = Path.GetFullPath(request.InputPath);
            outputDirectory = Path.GetFullPath(request.OutputDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Failure($"输入/输出路径非法：{ex.Message}", -1, string.Empty, string.Empty, stopwatch);
        }

        if (!File.Exists(inputPath))
        {
            return Failure($"输入图片不存在：{inputPath}", -1, string.Empty, string.Empty, stopwatch);
        }

        try
        {
            Directory.CreateDirectory(outputDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Failure($"输出目录不可用：{outputDirectory}（{ex.Message}）", -1, string.Empty, string.Empty, stopwatch);
        }

        string outputFileName = Path.GetFileNameWithoutExtension(inputPath) + "_nr.png";
        string finalOutputPath = Path.Combine(outputDirectory, outputFileName);
        if (!request.OverwriteExisting && File.Exists(finalOutputPath))
        {
            return Failure($"输出文件已存在且未允许覆盖：{finalOutputPath}", -1, string.Empty, string.Empty, stopwatch);
        }

        string temporaryOutputDirectory = Path.Combine(
            outputDirectory, ".dlssnr-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temporaryOutputDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Failure($"无法创建临时输出目录：{ex.Message}", -1, string.Empty, string.Empty, stopwatch);
        }

        IReadOnlyList<string> arguments = BuildArguments(
            inputPath,
            temporaryOutputDirectory,
            request.Scale,
            request.KeepOriginal,
            request.ProduceDiff);
        string argumentsDisplay = FormatArgumentsForLog(arguments);
        string workingDirectory = Path.GetDirectoryName(executable) ?? outputDirectory;
        var invocation = new DlssNrProcessInvocation(
            executable,
            arguments,
            workingDirectory,
            temporaryOutputDirectory,
            outputFileName);

        Func<DlssNrProcessInvocation, IProgress<double>?, CancellationToken, Task<DlssNrProcessOutcome>> runner =
            _options.ProcessRunner ?? RunProcessAsync;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_options.Timeout);

        DlssNrProcessOutcome outcome;
        try
        {
            outcome = await runner(invocation, progress, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDeleteDirectory(temporaryOutputDirectory);
            throw;
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            TryDeleteDirectory(temporaryOutputDirectory);
            return Failure(
                $"video2dlssnr 执行超时（上限 {_options.Timeout}），已回退原图。",
                -1,
                argumentsDisplay,
                string.Empty,
                stopwatch,
                timedOut: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            stopwatch.Stop();
            TryDeleteDirectory(temporaryOutputDirectory);
            return Failure(
                $"无法运行 video2dlssnr：{ex.Message}。{Guidance}",
                -1,
                argumentsDisplay,
                string.Empty,
                stopwatch);
        }

        try
        {
            stopwatch.Stop();
            IReadOnlyList<string> stderrTail = SplitStderrTail(outcome.StandardError);

            if (outcome.ExitCode != 0)
            {
                string detail = stderrTail.Count == 0
                    ? "（无 stderr 输出）"
                    : string.Join(Environment.NewLine, stderrTail);
                return Failure(
                    $"video2dlssnr 退出码 {outcome.ExitCode}：{detail}",
                    outcome.ExitCode,
                    argumentsDisplay,
                    outcome.StandardError,
                    stopwatch,
                    stderrTail: stderrTail);
            }

            cancellationToken.ThrowIfCancellationRequested();

            string expectedPath = Path.Combine(temporaryOutputDirectory, outputFileName);
            string? validationError = ValidateOutputImage(expectedPath);
            if (validationError is not null)
            {
                return Failure(
                    validationError,
                    outcome.ExitCode,
                    argumentsDisplay,
                    outcome.StandardError,
                    stopwatch,
                    stderrTail: stderrTail);
            }

            try
            {
                File.Move(expectedPath, finalOutputPath, overwrite: request.OverwriteExisting);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Failure(
                    $"无法写入输出文件“{finalOutputPath}”：{ex.Message}",
                    outcome.ExitCode,
                    argumentsDisplay,
                    outcome.StandardError,
                    stopwatch,
                    stderrTail: stderrTail);
            }

            // 可选的原图/差异图：尽力移动，不影响主结果
            if (request.KeepOriginal)
            {
                MoveOptionalOutput(
                    temporaryOutputDirectory,
                    outputDirectory,
                    Path.GetFileNameWithoutExtension(inputPath) + "_orig.png",
                    request.OverwriteExisting);
            }

            if (request.ProduceDiff)
            {
                MoveOptionalOutput(
                    temporaryOutputDirectory,
                    outputDirectory,
                    Path.GetFileNameWithoutExtension(inputPath) + "_diff.png",
                    request.OverwriteExisting);
            }

            return new DlssNrResult(
                true,
                finalOutputPath,
                outcome.ExitCode,
                argumentsDisplay,
                stderrTail,
                stopwatch.Elapsed,
                null,
                false);
        }
        finally
        {
            TryDeleteDirectory(temporaryOutputDirectory);
        }
    }

    /// <summary>
    /// 构建图片滤镜参数：
    /// <c>--nr-run --in &lt;path&gt; --out &lt;dir&gt; [--nr-scale N] [--nr-orig] [--nr-diff]</c>。
    /// 路径原样作为单独参数，空格/中文安全。
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(
        string inputPath,
        string outputDirectory,
        int? scale,
        bool keepOriginal,
        bool produceDiff)
    {
        if (string.IsNullOrWhiteSpace(inputPath))
        {
            throw new ArgumentException("输入图片路径不能为空。", nameof(inputPath));
        }

        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("输出目录不能为空。", nameof(outputDirectory));
        }

        if (scale is int scaleValue && (scaleValue < 1 || scaleValue > 4))
        {
            throw new ArgumentOutOfRangeException(nameof(scale), "NR 倍率必须位于 1..4。");
        }

        var arguments = new List<string>(9)
        {
            "--nr-run",
            "--in",
            inputPath,
            "--out",
            outputDirectory
        };

        if (scale is int value)
        {
            arguments.Add("--nr-scale");
            arguments.Add(value.ToString(CultureInfo.InvariantCulture));
        }

        if (keepOriginal)
        {
            arguments.Add("--nr-orig");
        }

        if (produceDiff)
        {
            arguments.Add("--nr-diff");
        }

        return arguments;
    }

    /// <summary>生成用于日志展示的安全字符串（仅展示，绝不作为命令行复用）。</summary>
    public static string FormatArgumentsForLog(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var builder = new StringBuilder();
        foreach (string argument in arguments)
        {
            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            if (argument.Length == 0 || argument.Contains(' ') || argument.Contains('"'))
            {
                builder.Append('"')
                    .Append(argument.Replace("\"", "\\\"", StringComparison.Ordinal))
                    .Append('"');
            }
            else
            {
                builder.Append(argument);
            }
        }

        return builder.ToString();
    }

    private async Task<DlssNrProcessOutcome> RunProcessAsync(
        DlssNrProcessInvocation invocation,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = invocation.ExecutablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Directory.Exists(invocation.WorkingDirectory)
                ? invocation.WorkingDirectory
                : Environment.CurrentDirectory
        };
        foreach (string argument in invocation.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                throw new DlssNrToolException($"无法启动 video2dlssnr：{invocation.ExecutablePath}");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                                       or IOException)
        {
            throw new DlssNrToolException(
                $"无法启动 video2dlssnr（{invocation.ExecutablePath}）：{ex.Message}。{Guidance}", ex);
        }

        var stderrBuffer = new BoundedLineBuffer(_options.MaxStderrLines);
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task stderrTask = PumpStderrAsync(process.StandardError, stderrBuffer, progress);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            await WaitForPumpAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (!process.HasExited)
            {
                TryKill(process);
            }
        }

        await WaitForPumpAsync(stdoutTask, stderrTask).ConfigureAwait(false);
        string stdout = await SafeReadAsync(stdoutTask).ConfigureAwait(false);
        return new DlssNrProcessOutcome(process.ExitCode, stdout, string.Join(Environment.NewLine, stderrBuffer.Snapshot()));
    }

    private async Task PumpStderrAsync(
        StreamReader reader,
        BoundedLineBuffer buffer,
        IProgress<double>? progress)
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
                try
                {
                    _options.Log?.Invoke(line);
                }
                catch
                {
                    // 日志回调异常不得影响外部进程
                }

                Match match = PercentRegex.Match(line);
                if (match.Success &&
                    double.TryParse(match.Groups[1].Value, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out double percent))
                {
                    try
                    {
                        progress?.Report(Math.Clamp(percent / 100d, 0, 1));
                    }
                    catch
                    {
                        // 进度回调异常不得影响外部进程
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 进程结束后流关闭属于正常路径
        }
    }

    private static async Task WaitForPumpAsync(params Task[] tasks)
    {
        try
        {
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 读取任务未在限期内结束不阻塞最终结果
        }
    }

    private static async Task<string> SafeReadAsync(Task<string> task)
    {
        try
        {
            return await task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return string.Empty;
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
            // 进程可能已退出
        }
    }

    private static string? ValidateOutputImage(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return $"video2dlssnr 未生成预期输出文件：{Path.GetFileName(path)}。";
        }

        if (info.Length <= 0)
        {
            return $"video2dlssnr 生成的输出文件为空：{Path.GetFileName(path)}。";
        }

        try
        {
            using SKBitmap? bitmap = SkiaImageCodec.DecodeFile(path);
            if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0)
            {
                return $"video2dlssnr 输出图片无法解码（可能已损坏）：{Path.GetFileName(path)}。";
            }
        }
        catch (Exception ex) when (ex is ImageCodecException or ArgumentException
                                       or IOException or UnauthorizedAccessException)
        {
            return $"video2dlssnr 输出图片损坏：{Path.GetFileName(path)}（{ex.Message}）。";
        }

        return null;
    }

    private static void MoveOptionalOutput(
        string temporaryDirectory,
        string outputDirectory,
        string fileName,
        bool overwrite)
    {
        try
        {
            string source = Path.Combine(temporaryDirectory, fileName);
            if (!File.Exists(source))
            {
                return;
            }

            string destination = Path.Combine(outputDirectory, fileName);
            File.Move(source, destination, overwrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 可选输出移动失败不影响主结果
        }
    }

    private static IReadOnlyList<string> SplitStderrTail(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
        {
            return [];
        }

        return stderr
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .TakeLast(200)
            .ToArray();
    }

    private static DlssNrResult Failure(
        string message,
        int exitCode,
        string argumentsDisplay,
        string stderr,
        Stopwatch stopwatch,
        bool timedOut = false,
        IReadOnlyList<string>? stderrTail = null)
    {
        return new DlssNrResult(
            false,
            null,
            exitCode,
            argumentsDisplay,
            stderrTail ?? SplitStderrTail(stderr),
            stopwatch.Elapsed,
            message,
            timedOut);
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string trimmed = path.Trim();
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return trimmed;
        }
    }

    private static void ValidateOptions(DlssNrToolOptions options)
    {
        if (options.Timeout < TimeSpan.FromSeconds(1) || options.Timeout > TimeSpan.FromHours(6))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "DLSS NR 超时必须位于 1 秒..6 小时。");
        }

        if (options.MaxStderrLines is < 10 or > 2000)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "stderr 行数上限必须位于 10..2000。");
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响结果
        }
    }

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
