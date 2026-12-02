using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using LumaCraft.Core.Config;

namespace LumaCraft.Core.Ffmpeg;

/// <summary>FFmpeg 的定位来源。</summary>
public enum FfmpegLocationSource
{
    NotFound,
    Configured,
    PathEnvironment,
    LocalTools,
    Downloaded
}

/// <summary>FFmpeg 定位结果。找不到时 <see cref="ExecutablePath"/> 为 null，<see cref="Guidance"/> 给出中文指引。</summary>
public sealed record FfmpegLocationResult(
    string? ExecutablePath,
    FfmpegLocationSource Source,
    string? Error,
    string Guidance,
    string? Version = null)
{
    /// <summary>是否找到可执行文件。</summary>
    public bool Found => !string.IsNullOrWhiteSpace(ExecutablePath);

    /// <summary>是否找到且没有错误（下载/探测失败时仍可能有路径但 Error 非空）。</summary>
    public bool Usable => Found && Error is null;
}

/// <summary>
/// FFmpeg 定位器。查找顺序：设置路径 → PATH → %LOCALAPPDATA%/LumaCraft/tools/ffmpeg/ffmpeg.exe。
/// 设置路径可以是 ffmpeg.exe 或所在目录。可选支持从显式 URL 下载并校验 SHA256/PE 头。
/// </summary>
public sealed class FfmpegLocator
{
    private readonly string _configuredPath;
    private readonly string _toolsDirectory;
    private readonly string? _pathEnvironment;
    private readonly object _sync = new();
    private FfmpegLocationResult? _cached;

    /// <summary>使用默认路径与系统 PATH 构造（设置可为 null）。</summary>
    public FfmpegLocator(AppSettings? settings = null)
        : this(settings?.FfmpegPath, AppPaths.FfmpegToolsDirectory, Environment.GetEnvironmentVariable("PATH"))
    {
    }

    /// <summary>可注入构造（测试用）：设置路径、本地工具目录与 PATH 字符串。</summary>
    public FfmpegLocator(string? configuredPath, string toolsDirectory, string? pathEnvironment)
    {
        _configuredPath = configuredPath?.Trim() ?? string.Empty;
        _toolsDirectory = string.IsNullOrWhiteSpace(toolsDirectory)
            ? AppPaths.FfmpegToolsDirectory
            : toolsDirectory;
        _pathEnvironment = pathEnvironment;
    }

    /// <summary>本地工具目录。</summary>
    public string ToolsDirectory => _toolsDirectory;

    /// <summary>执行定位（结果缓存；设置变化后调用 <see cref="Invalidate"/>）。</summary>
    public FfmpegLocationResult Locate()
    {
        lock (_sync)
        {
            _cached ??= LocateCore();
            return _cached;
        }
    }

    /// <summary>重新定位。</summary>
    public FfmpegLocationResult Refresh()
    {
        lock (_sync)
        {
            _cached = LocateCore();
            return _cached;
        }
    }

    /// <summary>清除缓存（设置页修改路径后调用）。</summary>
    public void Invalidate()
    {
        lock (_sync)
        {
            _cached = null;
        }
    }

    /// <summary>定位并运行 <c>ffmpeg -version</c> 验证；找不到或无法运行时给出原因。</summary>
    public async Task<FfmpegLocationResult> LocateWithProbeAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        FfmpegLocationResult location = Refresh();
        if (!location.Found)
        {
            return location;
        }

        string? version = await FfmpegService
            .TryGetVersionAsync(location.ExecutablePath!, timeout, cancellationToken)
            .ConfigureAwait(false);
        if (version is null)
        {
            return location with
            {
                Error = "找到 ffmpeg.exe 但无法运行 -version，可能文件损坏或缺少依赖。",
                Version = null
            };
        }

        var probed = location with { Version = version };
        lock (_sync)
        {
            _cached = probed;
        }

        return probed;
    }

    /// <summary>
    /// 从显式 URL 下载 ffmpeg.exe 到本地工具目录并做完整性校验。
    /// 仅接受直接指向可执行文件的地址（不支持压缩包解压）；下载失败会清理临时文件。
    /// </summary>
    public async Task<FfmpegLocationResult> DownloadAsync(
        Uri url,
        string? expectedSha256 = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (url is null || !url.IsAbsoluteUri ||
            (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
        {
            return NotFound("下载地址必须是 http/https 绝对地址。");
        }

        string? sha = expectedSha256?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(sha) && (sha.Length != 64 || !sha.All(char.IsAsciiHexDigit)))
        {
            return NotFound("SHA256 必须是 64 位十六进制字符串（或留空跳过校验）。");
        }

        try
        {
            Directory.CreateDirectory(_toolsDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return NotFound($"无法创建 FFmpeg 工具目录“{_toolsDirectory}”：{ex.Message}");
        }

        string targetPath = Path.Combine(_toolsDirectory, FfmpegService.ExecutableName);
        string partPath = targetPath + ".part";

        try
        {
            using var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(30),
                AutomaticDecompression = System.Net.DecompressionMethods.GZip
            };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("LumaCraft/1.0");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(30));

            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return NotFound($"下载失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}。");
            }

            long? total = response.Content.Headers.ContentLength;
            await using (Stream network = await response.Content
                             .ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false))
            await using (var file = new FileStream(
                             partPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            {
                var buffer = new byte[128 * 1024];
                long received = 0;
                long lastReport = -250;
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();

                while (true)
                {
                    int read = await network.ReadAsync(buffer, timeoutCts.Token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    await file.WriteAsync(buffer.AsMemory(0, read), timeoutCts.Token).ConfigureAwait(false);
                    received += read;

                    long now = stopwatch.ElapsedMilliseconds;
                    if (now - lastReport >= 250)
                    {
                        lastReport = now;
                        if (total is > 0)
                        {
                            SafeReport(progress, Math.Clamp((double)received / total.Value, 0, 1));
                        }
                    }
                }

                await file.FlushAsync(timeoutCts.Token).ConfigureAwait(false);

                if (total is long expectedTotal && received != expectedTotal)
                {
                    return DownloadFailed($"下载不完整：{received:N0}/{expectedTotal:N0} 字节。");
                }

                if (received < 64 * 1024)
                {
                    return DownloadFailed($"下载内容过小（{received:N0} 字节），可能不是 FFmpeg 可执行文件。");
                }
            }

            if (!await VerifyExecutableAsync(partPath, sha, cancellationToken).ConfigureAwait(false))
            {
                return DownloadFailed("下载的文件不是有效的 Windows 可执行文件，或 SHA256 校验失败。");
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(partPath, targetPath, overwrite: true);
            SafeReport(progress, 1);
            Invalidate();

            return new FfmpegLocationResult(
                targetPath,
                FfmpegLocationSource.Downloaded,
                null,
                BuildGuidance(),
                null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDelete(partPath);
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
                                       or OperationCanceledException)
        {
            TryDelete(partPath);
            return DownloadFailed($"下载 FFmpeg 失败：{ex.Message}");
        }
        finally
        {
            // 成功后 part 已被移动；失败路径已删除。此处再兜底一次
            if (File.Exists(partPath))
            {
                TryDelete(partPath);
            }
        }
    }

    /// <summary>缺失时的中文指引（UI 可直接展示）。</summary>
    public static string BuildGuidance()
    {
        return
            "未找到 FFmpeg。请安装 LGPL 构建的 FFmpeg，并把 ffmpeg.exe 放到 " +
            "%LOCALAPPDATA%/LumaCraft/tools/ffmpeg/，或将其所在目录加入 PATH，" +
            "也可以在设置中指定 ffmpeg.exe 路径。LumaCraft 仅以独立进程调用 FFmpeg，" +
            "不链接其代码；请从 ffmpeg.org 或可信构建源下载并自行核对许可证与校验值。";
    }

    private FfmpegLocationResult LocateCore()
    {
        string? configuredError = null;

        if (_configuredPath.Length > 0)
        {
            if (TryResolveConfigured(_configuredPath, out string? configuredExe, out string? error))
            {
                return new FfmpegLocationResult(
                    configuredExe, FfmpegLocationSource.Configured, null, BuildGuidance());
            }

            configuredError = $"设置中的 FFmpeg 路径不可用：{error}";
        }

        foreach (string directory in EnumeratePathDirectories(_pathEnvironment))
        {
            string candidate = Path.Combine(directory, FfmpegService.ExecutableName);
            if (IsExecutableFile(candidate))
            {
                return new FfmpegLocationResult(
                    Path.GetFullPath(candidate), FfmpegLocationSource.PathEnvironment, null, BuildGuidance());
            }
        }

        string localCandidate = Path.Combine(_toolsDirectory, FfmpegService.ExecutableName);
        if (IsExecutableFile(localCandidate))
        {
            return new FfmpegLocationResult(
                Path.GetFullPath(localCandidate), FfmpegLocationSource.LocalTools, null, BuildGuidance());
        }

        return new FfmpegLocationResult(
            null,
            FfmpegLocationSource.NotFound,
            configuredError,
            BuildGuidance());
    }

    private static bool TryResolveConfigured(string configured, out string? executable, out string? error)
    {
        executable = null;
        error = null;

        try
        {
            string expanded = Environment.ExpandEnvironmentVariables(configured.Trim());
            string candidate = expanded;
            if (!candidate.EndsWith(FfmpegService.ExecutableName, StringComparison.OrdinalIgnoreCase))
            {
                // 传入的是目录，或省略 .exe 的路径
                if (Directory.Exists(candidate) || candidate.EndsWith(Path.DirectorySeparatorChar) ||
                    candidate.EndsWith(Path.AltDirectorySeparatorChar) || Path.GetExtension(candidate).Length == 0)
                {
                    candidate = Path.Combine(candidate, FfmpegService.ExecutableName);
                }
            }

            if (!Path.IsPathFullyQualified(candidate))
            {
                error = $"必须是绝对路径：{candidate}";
                return false;
            }

            if (!IsExecutableFile(candidate))
            {
                error = $"文件不存在或为空：{candidate}";
                return false;
            }

            executable = Path.GetFullPath(candidate);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static IEnumerable<string> EnumeratePathDirectories(string? pathEnvironment)
    {
        if (string.IsNullOrWhiteSpace(pathEnvironment))
        {
            yield break;
        }

        foreach (string raw in pathEnvironment.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string entry = raw.Trim().Trim('"');
            if (entry.Length == 0)
            {
                continue;
            }

            // PATH 中混入不可用条目（网络路径、非法字符）时跳过而不是中断
            bool valid;
            try
            {
                valid = Path.IsPathFullyQualified(entry) && Directory.Exists(entry);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                valid = false;
            }

            if (valid)
            {
                yield return entry;
            }
        }
    }

    private static bool IsExecutableFile(string path)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            var info = new FileInfo(fullPath);
            if (!info.Exists || info.Length <= 0)
            {
                return false;
            }

            return !OperatingSystem.IsWindows() ||
                   fullPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                                       or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<bool> VerifyExecutableAsync(
        string path,
        string? expectedSha256,
        CancellationToken cancellationToken)
    {
        // 先检查 PE 头，快速排除 HTML 错误页 / 压缩包
        await using (var stream = new FileStream(
                         path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true))
        {
            var header = new byte[4];
            int read = await stream.ReadAsync(header, cancellationToken).ConfigureAwait(false);
            if (read < 2 || header[0] != (byte)'M' || header[1] != (byte)'Z')
            {
                return false;
            }
        }

        if (string.IsNullOrEmpty(expectedSha256))
        {
            // 未提供校验值：仅保证是 PE 文件，UI 应提示用户核对来源
            return true;
        }

        try
        {
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
            using var sha256 = SHA256.Create();
            byte[] hash = await sha256.ComputeHashAsync(stream, cancellationToken).ConfigureAwait(false);
            string actual = Convert.ToHexString(hash).ToLowerInvariant();
            return string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static FfmpegLocationResult NotFound(string error)
    {
        return new FfmpegLocationResult(null, FfmpegLocationSource.NotFound, error, BuildGuidance());
    }

    private static FfmpegLocationResult DownloadFailed(string error)
    {
        return new FfmpegLocationResult(
            null, FfmpegLocationSource.NotFound, error, BuildGuidance());
    }

    private static void SafeReport(IProgress<double>? progress, double value)
    {
        try
        {
            progress?.Report(value);
        }
        catch
        {
            // UI 进度回调异常不得中断下载
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响结果
        }
    }
}
