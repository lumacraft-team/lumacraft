using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LumaCraft.Core.Gpu;

/// <summary>
/// NVIDIA 显卡档位。数值直接对应系列号（30/40/50），便于比较：
/// <c>tier &gt;= GpuTier.Rtx40</c> 即“40 系及以上”。
/// <see cref="Unknown"/> 表示未探测到 NVIDIA 显卡或探测失败，<see cref="Below30"/> 表示 20 系及以下。
/// </summary>
public enum GpuTier
{
    Unknown = 0,
    Below30 = 1,
    Rtx30 = 30,
    Rtx40 = 40,
    Rtx50 = 50
}

/// <summary>档位的展示名称（中文）。</summary>
public static class GpuTierExtensions
{
    /// <summary>档位展示名，例如“50 系”“30 系以下”。</summary>
    public static string GetDisplayName(this GpuTier tier)
    {
        return tier switch
        {
            GpuTier.Rtx50 => "50 系",
            GpuTier.Rtx40 => "40 系",
            GpuTier.Rtx30 => "30 系",
            GpuTier.Below30 => "30 系以下",
            _ => "未知"
        };
    }
}

/// <summary>单块 NVIDIA 显卡的探测结果。</summary>
public sealed record GpuDeviceInfo(
    string Name,
    string DriverVersion,
    long? MemoryTotalMb,
    GpuTier Tier,
    bool IsLaptop)
{
    /// <summary>档位展示名。</summary>
    public string TierLabel => Tier.GetDisplayName();

    /// <summary>显存字节数；未知时为 null。</summary>
    public long? MemoryTotalBytes =>
        MemoryTotalMb is long mb ? mb * 1024L * 1024L : null;
}

/// <summary>
/// GPU 能力探测结果（不可变）。所有“不可用”状态都带中文原因，UI 可直接展示。
///
/// 语义约定：
/// - <see cref="CanUpscale"/> 表示图片超分是否可运行：无 NVIDIA 显卡时仍可用 CPU 推理（较慢）；
/// - <see cref="CanInterpolate"/> 表示视频补帧默认是否启用：仅 40 系及以上为 true，
///   低档位需调用方显式允许手动尝试；
/// - <see cref="DlssAvailable"/> 永远为 false：DLSS 5 是 NVIDIA 游戏/渲染专有技术，
///   本应用不实现、不冒充，只提供 ONNX 超分/补帧。
/// </summary>
public sealed record GpuCapabilityResult
{
    /// <summary>是否成功检测到 NVIDIA 显卡。</summary>
    public bool Detected { get; init; }

    /// <summary>探测失败/降级原因；成功时为 null。</summary>
    public string? Error { get; init; }

    /// <summary>nvidia-smi 是否超时。</summary>
    public bool TimedOut { get; init; }

    /// <summary>全部检测到的显卡（按档位、显存降序，主卡排第一）。</summary>
    public IReadOnlyList<GpuDeviceInfo> Devices { get; init; } = [];

    /// <summary>主显卡（档位最高、显存最大的一块）；未检测到时为 null。</summary>
    public GpuDeviceInfo? PrimaryDevice { get; init; }

    /// <summary>CUDA 驱动层是否就绪。注意：真正能否创建 CUDA EP 还取决于 CUDA/cuDNN 运行库，
    /// 由 <c>OnnxRunner</c> 在会话创建时验证并自动回退 CPU。</summary>
    public bool CudaAvailable { get; init; }

    /// <summary>图片超分是否可运行（CPU 回退时为 true，只是更慢）。</summary>
    public bool CanUpscale { get; init; } = true;

    /// <summary>视频补帧是否默认启用（仅 40/50 系为 true）。</summary>
    public bool CanInterpolate { get; init; }

    /// <summary>探测时间（UTC），用于缓存过期判断。</summary>
    public DateTimeOffset ProbedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>本次探测耗时。</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>面向用户的一行摘要。</summary>
    public string Summary { get; init; } = string.Empty;

    /// <summary>档位（无显卡时 Unknown）。</summary>
    public GpuTier Tier => PrimaryDevice?.Tier ?? GpuTier.Unknown;

    /// <summary>档位展示名。</summary>
    public string TierLabel => Tier.GetDisplayName();

    /// <summary>显卡型号；未检测到时为 null。</summary>
    public string? GpuName => PrimaryDevice?.Name;

    /// <summary>驱动版本；未知时为 null。</summary>
    public string? DriverVersion => PrimaryDevice?.DriverVersion;

    /// <summary>显存（MiB）；未知时为 null。</summary>
    public long? MemoryTotalMb => PrimaryDevice?.MemoryTotalMb;

    /// <summary>是否为 Laptop/Max-Q 移动版。</summary>
    public bool IsLaptop => PrimaryDevice?.IsLaptop ?? false;

    /// <summary>DLSS 5 永远不可用（产品边界，不是探测失败）。</summary>
    public bool DlssAvailable => false;

    /// <summary>DLSS 不可用的原因。</summary>
    public string DlssUnavailableReason => GpuCapability.DlssUnavailableReason;

    /// <summary>超分能力说明。</summary>
    public string UpscaleNote => Detected
        ? "CUDA 优先，会话创建失败自动回退 CPU。"
        : "未检测到 NVIDIA 显卡，使用 CPU 推理（较慢）。";

    /// <summary>补帧能力说明。</summary>
    public string InterpolateNote => Tier switch
    {
        GpuTier.Rtx50 => "50 系可用，建议使用最高质量设置。",
        GpuTier.Rtx40 => "40 系可用。",
        GpuTier.Rtx30 => "未达 40 系推荐门槛，默认禁用；可在设置中手动尝试，可能很慢或失败。",
        GpuTier.Below30 => "30 系以下不支持，CPU 不提供视频补帧。",
        _ => "未检测到 40 系及以上 NVIDIA 显卡，CPU 不提供视频补帧。"
    };
}

/// <summary>nvidia-smi 查询结果（内部/测试注入使用）。</summary>
public sealed record GpuSmiQueryResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut = false);

/// <summary>GPU 探测选项。可注入 <see cref="QueryOverride"/> 做单测或未来接入 NVML。</summary>
public sealed record GpuCapabilityOptions
{
    /// <summary>nvidia-smi 可执行文件名或绝对路径（默认从 PATH 查找）。</summary>
    public string ExecutablePath { get; init; } = "nvidia-smi";

    /// <summary>探测总超时；默认 3 秒，避免阻塞 UI。</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>查询参数（使用 ArgumentList 传入，不经过 shell）。</summary>
    public IReadOnlyList<string> QueryArguments { get; init; } =
    [
        "--query-gpu=name,driver_version,memory.total",
        "--format=csv,noheader"
    ];

    /// <summary>
    /// 查询委托覆盖：为单测提供假 nvidia-smi，或为后续 NVML 实现预留。
    /// 为 null 时使用真实外部进程。
    /// </summary>
    public Func<CancellationToken, Task<GpuSmiQueryResult>>? QueryOverride { get; init; }
}

/// <summary>
/// GPU 能力检测（nvidia-smi 型号/驱动/显存解析 + 档位/能力矩阵）。
///
/// 鲁棒性设计：
/// - 命令缺失、超时、退出码非零、输出为空或格式异常 → 一律返回安全的 CPU 回退结果，不抛出；
/// - 用户主动取消会抛出 <see cref="OperationCanceledException"/>，其余异常都被降级；
/// - 解析纯函数 <see cref="ParseSmiOutput"/> 可独立单测，不依赖本机显卡；
/// - 结果由 <see cref="GpuCapabilityProbe"/> 缓存，也支持强制刷新。
/// </summary>
public static class GpuCapability
{
    /// <summary>DLSS 5 不可用的固定原因（UI / 诊断共用，避免文案漂移）。</summary>
    public const string DlssUnavailableReason =
        "DLSS 5 是 NVIDIA 面向游戏/实时渲染的专有技术（需游戏引擎或 NGX 授权），" +
        "本应用不实现、不冒充；仅提供开源 ONNX 超分与 RIFE 补帧。";

    private static readonly Regex RtxModelRegex = new(
        @"\bRTX\s*(\d{4})\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex GtxModelRegex = new(
        @"\bGTX\s*(\d{3,4})\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex MemoryRegex = new(
        @"(\d+(?:\.\d+)?)\s*(MiB|MB|GiB|GB)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// 执行一次探测。除用户取消外不会抛出异常；超时/缺失/解析失败都返回 CPU 回退结果。
    /// </summary>
    public static async Task<GpuCapabilityResult> DetectAsync(
        GpuCapabilityOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        GpuCapabilityOptions effective = options ?? new GpuCapabilityOptions();
        ValidateOptions(effective);
        cancellationToken.ThrowIfCancellationRequested();

        var stopwatch = Stopwatch.StartNew();
        GpuSmiQueryResult query;
        try
        {
            query = effective.QueryOverride is not null
                ? await RunQueryOverrideAsync(effective, cancellationToken).ConfigureAwait(false)
                : await RunNvidiaSmiAsync(effective, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return CpuFallback(
                $"nvidia-smi 探测超时（上限 {effective.Timeout.TotalSeconds:0.#} 秒），已回退 CPU。",
                timedOut: true,
                duration: stopwatch.Elapsed);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            stopwatch.Stop();
            return CpuFallback(
                $"nvidia-smi 探测失败：{ex.Message}。已回退 CPU 推理。",
                duration: stopwatch.Elapsed);
        }

        stopwatch.Stop();

        if (query.TimedOut)
        {
            return CpuFallback(
                $"nvidia-smi 探测超时（上限 {effective.Timeout.TotalSeconds:0.#} 秒），已回退 CPU。",
                timedOut: true,
                duration: stopwatch.Elapsed);
        }

        if (query.ExitCode != 0)
        {
            string detail = TrimForDisplay(query.StandardError);
            string reason = detail.Length > 0
                ? $"nvidia-smi 退出码 {query.ExitCode}：{detail}"
                : $"nvidia-smi 退出码 {query.ExitCode}（无错误输出）。";
            return CpuFallback($"{reason}已回退 CPU 推理。", duration: stopwatch.Elapsed);
        }

        GpuCapabilityResult parsed = ParseSmiOutput(query.StandardOutput);
        return parsed with { Duration = stopwatch.Elapsed };
    }

    /// <summary>
    /// 解析 nvidia-smi 的 CSV 输出。每行格式：
    /// <c>NVIDIA GeForce RTX 5070 Laptop GPU, 621.01, 12282 MiB</c>。
    /// 无法解析出任何设备时返回 CPU 回退结果（不抛异常）。
    /// </summary>
    public static GpuCapabilityResult ParseSmiOutput(string? output, string? probeError = null)
    {
        var devices = new List<GpuDeviceInfo>();
        if (!string.IsNullOrWhiteSpace(output))
        {
            foreach (string rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim().TrimEnd('\r');
                if (line.Length == 0)
                {
                    continue;
                }

                IReadOnlyList<string> fields = SplitCsvLine(line);
                if (fields.Count < 3)
                {
                    continue;
                }

                string name = fields[0].Trim();
                if (name.Length == 0 ||
                    name.Equals("name", StringComparison.OrdinalIgnoreCase) ||
                    fields[^1].Contains("memory", StringComparison.OrdinalIgnoreCase))
                {
                    // 跳过表头或异常行
                    continue;
                }

                string driver = fields[1].Trim();
                if (driver.Equals("N/A", StringComparison.OrdinalIgnoreCase))
                {
                    driver = string.Empty;
                }

                long? memoryMb = ParseMemoryMb(fields[^1]);
                devices.Add(new GpuDeviceInfo(
                    name,
                    driver,
                    memoryMb,
                    ParseTier(name),
                    IsLaptopModel(name)));
            }
        }

        if (devices.Count == 0)
        {
            string reason = string.IsNullOrWhiteSpace(probeError)
                ? "无法从 nvidia-smi 输出解析出显卡型号（可能未安装 NVIDIA 驱动，或命令输出格式异常）。已回退 CPU 推理。"
                : $"{probeError.Trim()}已回退 CPU 推理。";
            return CpuFallback(reason);
        }

        List<GpuDeviceInfo> ordered = devices
            .OrderByDescending(static d => (int)d.Tier)
            .ThenByDescending(static d => d.MemoryTotalMb ?? 0)
            .ToList();
        GpuDeviceInfo primary = ordered[0];
        bool cuda = devices.Any(static d => !string.IsNullOrWhiteSpace(d.DriverVersion));
        bool canInterpolate = primary.Tier >= GpuTier.Rtx40;

        string memoryText = primary.MemoryTotalMb is long mb
            ? string.Create(CultureInfo.InvariantCulture, $"{mb / 1024.0:0.#} GB")
            : "显存未知";
        string driverText = string.IsNullOrWhiteSpace(primary.DriverVersion)
            ? "驱动未知"
            : $"驱动 {primary.DriverVersion}";
        string laptopText = primary.IsLaptop ? " · Laptop" : string.Empty;
        string multiText = devices.Count > 1
            ? $"（检测到 {devices.Count} 块 NVIDIA GPU，按最高档位展示）"
            : string.Empty;

        return new GpuCapabilityResult
        {
            Detected = true,
            Devices = ordered,
            PrimaryDevice = primary,
            CudaAvailable = cuda,
            CanUpscale = true,
            CanInterpolate = canInterpolate,
            ProbedAt = DateTimeOffset.UtcNow,
            Summary =
                $"{primary.Name}{laptopText} · {primary.TierLabel} · {driverText} · {memoryText} · " +
                $"{(cuda ? "CUDA 驱动可用" : "CUDA 不可用")}{multiText}"
        };
    }

    /// <summary>从显卡型号解析档位；无法识别时按 30 系以下保守处理。</summary>
    public static GpuTier ParseTier(string? gpuName)
    {
        if (string.IsNullOrWhiteSpace(gpuName))
        {
            return GpuTier.Unknown;
        }

        string name = gpuName.Trim();
        Match match = RtxModelRegex.Match(name);
        if (!match.Success)
        {
            match = GtxModelRegex.Match(name);
        }

        if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int modelNumber))
        {
            return GpuTier.Below30;
        }

        return modelNumber switch
        {
            >= 5000 and < 6000 => GpuTier.Rtx50,
            >= 4000 and < 5000 => GpuTier.Rtx40,
            >= 3000 and < 4000 => GpuTier.Rtx30,
            _ => GpuTier.Below30
        };
    }

    /// <summary>构造 CPU 回退结果（无 NVIDIA 显卡 / 探测失败）。</summary>
    public static GpuCapabilityResult CpuFallback(
        string reason,
        bool timedOut = false,
        TimeSpan? duration = null)
    {
        return new GpuCapabilityResult
        {
            Detected = false,
            Error = reason,
            TimedOut = timedOut,
            CudaAvailable = false,
            CanUpscale = true,
            CanInterpolate = false,
            ProbedAt = DateTimeOffset.UtcNow,
            Duration = duration ?? TimeSpan.Zero,
            Summary = "未检测到可用的 NVIDIA 显卡：超分将回退 CPU（较慢），视频补帧不可用。"
        };
    }

    private static async Task<GpuSmiQueryResult> RunQueryOverrideAsync(
        GpuCapabilityOptions options,
        CancellationToken cancellationToken)
    {
        Func<CancellationToken, Task<GpuSmiQueryResult>> query = options.QueryOverride!;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(options.Timeout);

        try
        {
            // 双重保险：即使注入的委托忽略取消令牌，也在超时后放弃等待
            return await query(timeoutCts.Token)
                .WaitAsync(options.Timeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            return new GpuSmiQueryResult(-1, string.Empty, "nvidia-smi 查询超时", TimedOut: true);
        }
        catch (OperationCanceledException)
        {
            return new GpuSmiQueryResult(-1, string.Empty, "nvidia-smi 查询超时", TimedOut: true);
        }
    }

    private static async Task<GpuSmiQueryResult> RunNvidiaSmiAsync(
        GpuCapabilityOptions options,
        CancellationToken cancellationToken)
    {
        string executable = options.ExecutablePath.Trim();
        if (executable.Length == 0)
        {
            return new GpuSmiQueryResult(-1, string.Empty, "nvidia-smi 路径为空");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in options.QueryArguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return new GpuSmiQueryResult(-1, string.Empty, "无法启动 nvidia-smi");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
                                       or IOException or ArgumentException)
        {
            return new GpuSmiQueryResult(
                -1,
                string.Empty,
                $"未找到可用的 nvidia-smi（可能未安装 NVIDIA 驱动）：{ex.Message}");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(options.Timeout);

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            string timeoutError = await SafeReadAsync(stderrTask).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(timeoutError))
            {
                timeoutError = "nvidia-smi 探测超时";
            }

            return new GpuSmiQueryResult(-1, string.Empty, timeoutError, TimedOut: true);
        }
        finally
        {
            if (!process.HasExited)
            {
                TryKill(process);
            }
        }

        string stdout = await SafeReadAsync(stdoutTask).ConfigureAwait(false);
        string stderr = await SafeReadAsync(stderrTask).ConfigureAwait(false);
        return new GpuSmiQueryResult(process.ExitCode, stdout, stderr);
    }

    private static async Task<string> SafeReadAsync(Task<string> task)
    {
        try
        {
            return await task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException
                                       or IOException or ObjectDisposedException)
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
            // 进程可能已退出或被系统回收
        }
    }

    private static long? ParseMemoryMb(string field)
    {
        string text = field.Trim();
        if (text.Length == 0 || text.Equals("N/A", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        Match match = MemoryRegex.Match(text);
        if (!match.Success ||
            !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture,
                out double value) ||
            !double.IsFinite(value) || value <= 0 || value > 10_000_000)
        {
            return null;
        }

        string unit = match.Groups[2].Value;
        double factor = unit.Equals("GiB", StringComparison.OrdinalIgnoreCase) ||
                        unit.Equals("GB", StringComparison.OrdinalIgnoreCase)
            ? 1024d
            : 1d;
        return (long)Math.Round(value * factor, MidpointRounding.AwayFromZero);
    }

    private static bool IsLaptopModel(string name)
    {
        return name.Contains("Laptop", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Max-Q", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Mobile", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>解析带引号的 CSV 行（显卡名理论上不含逗号，但驱动/区域设置可能加引号）。</summary>
    private static IReadOnlyList<string> SplitCsvLine(string line)
    {
        var fields = new List<string>(4);
        var builder = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        builder.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    builder.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ',')
            {
                fields.Add(builder.ToString());
                builder.Clear();
            }
            else
            {
                builder.Append(c);
            }
        }

        fields.Add(builder.ToString());
        return fields;
    }

    private static string TrimForDisplay(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string trimmed = text.Trim();
        const int maxLength = 500;
        if (trimmed.Length > maxLength)
        {
            trimmed = trimmed[..maxLength] + "…";
        }

        return trimmed;
    }

    private static void ValidateOptions(GpuCapabilityOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ExecutablePath))
        {
            throw new ArgumentException("nvidia-smi 可执行文件路径不能为空。", nameof(options));
        }

        if (options.Timeout < TimeSpan.FromMilliseconds(50) || options.Timeout > TimeSpan.FromMinutes(5))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "GPU 探测超时必须位于 50 毫秒..5 分钟。");
        }

        if (options.QueryArguments.Count == 0)
        {
            throw new ArgumentException("nvidia-smi 查询参数不能为空。", nameof(options));
        }
    }
}

/// <summary>
/// 带缓存的 GPU 能力探测器。同一实例内并发调用共享一次探测（single-flight），
/// 缓存默认 5 分钟；设置变化或用户点击“重新检测”时调用 <see cref="GetAsync"/> 并传 refresh=true。
/// </summary>
public sealed class GpuCapabilityProbe
{
    private readonly GpuCapabilityOptions _options;
    private readonly TimeSpan _cacheDuration;
    private readonly object _sync = new();

    private GpuCapabilityResult? _cached;
    private Task<GpuCapabilityResult>? _inflight;

    public GpuCapabilityProbe(GpuCapabilityOptions? options = null, TimeSpan? cacheDuration = null)
    {
        _options = options ?? new GpuCapabilityOptions();
        _cacheDuration = cacheDuration ?? TimeSpan.FromMinutes(5);
        if (_cacheDuration < TimeSpan.Zero || _cacheDuration > TimeSpan.FromDays(1))
        {
            throw new ArgumentOutOfRangeException(nameof(cacheDuration), "GPU 缓存时长必须位于 0..1 天。");
        }
    }

    /// <summary>最近一次成功/降级结果（不触发探测）。</summary>
    public GpuCapabilityResult? Cached
    {
        get
        {
            lock (_sync)
            {
                return _cached;
            }
        }
    }

    /// <summary>获取能力结果；缓存有效时直接返回，refresh=true 时强制重新探测。</summary>
    public async Task<GpuCapabilityResult> GetAsync(
        bool refresh = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Task<GpuCapabilityResult> task;
        lock (_sync)
        {
            if (!refresh && _cached is { } cached &&
                DateTimeOffset.UtcNow - cached.ProbedAt < _cacheDuration)
            {
                return cached;
            }

            _inflight ??= DetectAndCacheAsync();
            task = _inflight;
        }

        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // DetectAndCacheAsync 可能同步完成（例如测试注入的快速委托），
            // 此时 _inflight 的赋值会晚于其内部清空；这里兜底清除已完成的共享任务。
            lock (_sync)
            {
                if (task.IsCompleted && ReferenceEquals(_inflight, task))
                {
                    _inflight = null;
                }
            }
        }
    }

    /// <summary>清除缓存（设置变化后调用）。</summary>
    public void Invalidate()
    {
        lock (_sync)
        {
            _cached = null;
        }
    }

    private async Task<GpuCapabilityResult> DetectAndCacheAsync()
    {
        try
        {
            GpuCapabilityResult result = await GpuCapability
                .DetectAsync(_options, CancellationToken.None)
                .ConfigureAwait(false);
            lock (_sync)
            {
                _cached = result;
                _inflight = null;
            }

            return result;
        }
        catch
        {
            lock (_sync)
            {
                _inflight = null;
            }

            throw;
        }
    }
}
