using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using LumaCraft.Core.Config;

namespace LumaCraft.Core.Models;

/// <summary>模型下载 / 文件操作失败时抛出。</summary>
public sealed class ModelDownloadException : Exception
{
    public ModelDownloadException(string message, bool retryable = false) : base(message)
    {
        Retryable = retryable;
    }

    public ModelDownloadException(string message, Exception innerException, bool retryable = false)
        : base(message, innerException)
    {
        Retryable = retryable;
    }

    /// <summary>是否属于可重试的瞬时错误（网络抖动、5xx、断流等）。</summary>
    public bool Retryable { get; }
}

/// <summary>下载完成但 SHA256 / 大小与目录不一致时抛出（文件已被删除，避免污染缓存）。</summary>
public sealed class ModelIntegrityException : Exception
{
    public ModelIntegrityException(string message) : base(message) { }

    public ModelIntegrityException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>磁盘剩余空间不足时抛出。</summary>
public sealed class ModelDiskSpaceException : Exception
{
    public ModelDiskSpaceException(string message) : base(message) { }
}

/// <summary>模型尚未安装（本地导入 / 推理前检查失败）。</summary>
public sealed class ModelNotFoundException : Exception
{
    public ModelNotFoundException(string message) : base(message) { }
}

/// <summary>
/// 下载进度快照。<see cref="Fraction"/> 在总大小未知时为 -1；
/// <see cref="BytesPerSecond"/> 为最近统计窗口的瞬时速度。
/// </summary>
public sealed record ModelDownloadProgress(
    string ModelId,
    long BytesReceived,
    long? TotalBytes,
    double BytesPerSecond,
    double Fraction);

/// <summary>安装状态快照（不做 SHA 校验，校验请调用 <see cref="ModelManager.VerifySha256Async"/>）。</summary>
public sealed record ModelInstallStatus(bool IsInstalled, long SizeOnDisk, bool? Sha256Verified);

/// <summary>模型管理器配置。</summary>
public sealed class ModelManagerOptions
{
    /// <summary>获取响应头的超时（创建内部 HttpClient 时使用）。</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(100);

    /// <summary>单次下载尝试的总超时；超时后保留 .part 文件并自动续传。</summary>
    public TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromHours(2);

    /// <summary>下载失败最大尝试次数（含首次）。</summary>
    public int MaxRetries { get; init; } = 3;

    /// <summary>下载前要求的额外磁盘余量。</summary>
    public long DiskSafetyMarginBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>本地导入允许的最大文件大小。</summary>
    public long MaxImportBytes { get; init; } = 20L * 1024 * 1024 * 1024;

    /// <summary>流式拷贝缓冲区大小。</summary>
    public int CopyBufferSize { get; init; } = 128 * 1024;
}

/// <summary>
/// 模型管理器：负责下载（Range 断点续传 + .part + 重试 + SHA256）、本地导入、删除与状态查询。
///
/// 关键的鲁棒性设计：
/// - 下载先写 `目标.onnx.part`，完成校验后才原子替换目标，绝不产生“看似安装成功”的半文件；
/// - 服务器忽略 Range（返回 200）时自动从头重写；416 且 .part 已完整时直接收尾；
/// - 用户取消保留 .part 以便下次续传；网络错误按指数退避重试且次数有上限；
/// - SHA256 不一致或大小不符会删除损坏文件并抛出精确异常；
/// - 同一模型并发下载通过信号量串行化，避免两个写者同时操作同一文件。
/// </summary>
public sealed class ModelManager : IDisposable
{
    private readonly ModelCatalog _catalog;
    private readonly string _modelsDirectory;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ModelManagerOptions _options;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _downloadGates =
        new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public ModelManager(
        ModelCatalog catalog,
        string modelsDirectory,
        HttpClient? httpClient = null,
        ModelManagerOptions? options = null)
        : this(catalog, modelsDirectory, httpClient, options, null)
    {
    }

    /// <summary>
    /// 从设置读取模型目录。设置目录非法或不可用时回退默认目录，
    /// 原因记录在 <see cref="DirectoryFallbackWarning"/>，由 UI 提示。
    /// </summary>
    public ModelManager(
        ModelCatalog catalog,
        AppSettings settings,
        HttpClient? httpClient = null,
        ModelManagerOptions? options = null)
        : this(
            catalog,
            ResolveModelsDirectory(
                settings ?? throw new ArgumentNullException(nameof(settings)),
                AppPaths.DefaultModelsDirectory,
                out string? warning),
            httpClient,
            options,
            warning)
    {
    }

    private ModelManager(
        ModelCatalog catalog,
        string modelsDirectory,
        HttpClient? httpClient,
        ModelManagerOptions? options,
        string? directoryFallbackWarning)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));

        if (string.IsNullOrWhiteSpace(modelsDirectory))
        {
            throw new ArgumentException("模型目录不能为空。", nameof(modelsDirectory));
        }

        DirectoryFallbackWarning = directoryFallbackWarning;
        _options = options ?? new ModelManagerOptions();
        ValidateOptions(_options);

        try
        {
            _modelsDirectory = Path.GetFullPath(modelsDirectory);
            Directory.CreateDirectory(_modelsDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new ModelDownloadException($"无法创建模型目录“{modelsDirectory}”：{ex.Message}", ex);
        }

        if (httpClient is null)
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                ConnectTimeout = TimeSpan.FromSeconds(30),
                PooledConnectionLifetime = TimeSpan.FromMinutes(10)
            };
            _httpClient = new HttpClient(handler) { Timeout = _options.RequestTimeout };
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
    }

    /// <summary>设置中的模型目录不可用而回退默认目录时的中文原因；正常为 null。</summary>
    public string? DirectoryFallbackWarning { get; }

    /// <summary>
    /// 解析设置中的模型目录：空值 → 默认目录；非法/不可写 → 默认目录并给出警告。
    /// 该静态方法不接触默认目录（便于测试注入）。
    /// </summary>
    public static string ResolveModelsDirectory(AppSettings settings, string defaultDirectory, out string? warning)
    {
        ArgumentNullException.ThrowIfNull(settings);
        warning = null;

        string configured = settings.ModelDirectory?.Trim() ?? string.Empty;
        if (configured.Length == 0)
        {
            return defaultDirectory;
        }

        if (!AppPaths.TryNormalizeDirectory(configured, out string? normalized, out string? error))
        {
            warning = $"模型目录设置无效（{error}），已回退默认目录。";
            return defaultDirectory;
        }

        DirectoryCheckResult check = AppPaths.CheckDirectory(normalized, createIfMissing: true);
        if (!check.IsUsable)
        {
            warning = $"模型目录不可用（{check.Error}），已回退默认目录。";
            return defaultDirectory;
        }

        return normalized!;
    }

    /// <summary>模型目录根路径（绝对路径）。</summary>
    public string ModelsDirectory => _modelsDirectory;

    /// <summary>关联的模型目录。</summary>
    public ModelCatalog Catalog => _catalog;

    /// <summary>计算模型文件的绝对路径，并做目录逃逸检查。</summary>
    public string GetModelPath(ModelDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        descriptor.Validate();

        string relative = descriptor.NormalizedFileName.Replace('/', Path.DirectorySeparatorChar);
        string fullPath = Path.GetFullPath(Path.Combine(_modelsDirectory, relative));
        string prefix = _modelsDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullPath.StartsWith(prefix, comparison))
        {
            throw new ModelCatalogException(
                $"模型文件路径越过模型目录（{descriptor.FileName}），已拒绝。");
        }

        return fullPath;
    }

    /// <summary>按 id 计算模型路径；未知 id 抛 <see cref="ModelCatalogException"/>。</summary>
    public string GetModelPath(string modelId) => GetModelPath(_catalog.Get(modelId));

    /// <summary>ONNX external data 权重文件的绝对路径（与主模型同目录）。</summary>
    public string GetCompanionPath(ModelDescriptor descriptor)
    {
        return GetModelPath(descriptor) + ".data";
    }

    /// <summary>查询安装状态（主文件与外部权重都存在且大小合理；不做哈希）。</summary>
    public ModelInstallStatus GetInstallStatus(ModelDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        string path = GetModelPath(descriptor);
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return new ModelInstallStatus(false, 0, null);
        }

        if (info.Length <= 0)
        {
            return new ModelInstallStatus(false, info.Length, null);
        }

        if (descriptor.SizeBytes > 0 && info.Length != descriptor.SizeBytes)
        {
            return new ModelInstallStatus(false, info.Length, null);
        }

        if (descriptor.HasCompanion && !HasValidCompanion(descriptor))
        {
            return new ModelInstallStatus(false, info.Length, null);
        }

        return new ModelInstallStatus(true, info.Length, null);
    }

    private bool HasValidCompanion(ModelDescriptor descriptor)
    {
        var companionInfo = new FileInfo(GetCompanionPath(descriptor));
        if (!companionInfo.Exists || companionInfo.Length <= 0)
        {
            return false;
        }

        return descriptor.CompanionSizeBytes <= 0 ||
            companionInfo.Length == descriptor.CompanionSizeBytes;
    }

    /// <summary>是否已安装（存在且大小合理）。</summary>
    public bool IsInstalled(ModelDescriptor descriptor) => GetInstallStatus(descriptor).IsInstalled;

    /// <summary>按 id 判断是否已安装；未知 id 返回 false。</summary>
    public bool IsInstalled(string modelId)
    {
        ModelDescriptor? descriptor = _catalog.Find(modelId);
        return descriptor is not null && IsInstalled(descriptor);
    }

    /// <summary>获取已安装模型路径；未安装返回 null。</summary>
    public string? TryGetInstalledPath(string modelId)
    {
        ModelDescriptor? descriptor = _catalog.Find(modelId);
        if (descriptor is null || !IsInstalled(descriptor))
        {
            return null;
        }

        return GetModelPath(descriptor);
    }

    /// <summary>
    /// 确保模型可用：已安装且校验通过则直接返回路径；否则下载（或续传）。
    /// 目录配置了 SHA256 时会校验；校验失败自动删除并重新下载一次流程。
    /// </summary>
    public async Task<string> EnsureModelAsync(
        string modelId,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ModelDescriptor descriptor = _catalog.Get(modelId);
        string finalPath = GetModelPath(descriptor);
        SemaphoreSlim gate = _downloadGates.GetOrAdd(descriptor.Id, static _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(finalPath))
            {
                var info = new FileInfo(finalPath);
                bool sizeOk = descriptor.SizeBytes <= 0 || info.Length == descriptor.SizeBytes;
                if (info.Length > 0 && sizeOk)
                {
                    if (!descriptor.HasSha256 &&
                        (!descriptor.HasCompanion || HasValidCompanion(descriptor)))
                    {
                        ReportFinal(progress, descriptor, info.Length);
                        return finalPath;
                    }

                    if (await VerifySha256Async(descriptor, cancellationToken).ConfigureAwait(false))
                    {
                        ReportFinal(progress, descriptor, info.Length);
                        return finalPath;
                    }

                    // 校验失败：删除损坏文件后重新下载
                    TryDeleteFile(finalPath);
                }
                else if (info.Length > 0)
                {
                    // 大小不符：旧版本或中断残留，删除后重下
                    TryDeleteFile(finalPath);
                }
            }

            await DownloadCoreAsync(descriptor, finalPath, progress, cancellationToken).ConfigureAwait(false);
            return finalPath;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 强制下载（即使已安装也重新下载）；同样先写 .part，校验通过后替换目标文件。
    /// </summary>
    public async Task<string> DownloadAsync(
        string modelId,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ModelDescriptor descriptor = _catalog.Get(modelId);
        string finalPath = GetModelPath(descriptor);
        SemaphoreSlim gate = _downloadGates.GetOrAdd(descriptor.Id, static _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await DownloadCoreAsync(descriptor, finalPath, progress, cancellationToken).ConfigureAwait(false);
            return finalPath;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 从本地导入 ONNX 模型（先复制到 .part，校验后替换）。
    /// 源文件与目标相同时只做校验。
    /// </summary>
    public async Task<string> ImportLocalAsync(
        string modelId,
        string sourcePath,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ModelDescriptor descriptor = _catalog.Get(modelId);

        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new ArgumentException("本地模型路径不能为空。", nameof(sourcePath));
        }

        string sourceFullPath;
        try
        {
            sourceFullPath = Path.GetFullPath(sourcePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ModelDownloadException($"本地模型路径非法：{sourcePath}（{ex.Message}）", ex);
        }

        var sourceInfo = new FileInfo(sourceFullPath);
        if (!sourceInfo.Exists)
        {
            throw new ModelNotFoundException($"本地模型文件不存在：{sourceFullPath}");
        }

        if (sourceInfo.Length <= 0)
        {
            throw new ModelDownloadException($"本地模型文件为空：{sourceFullPath}");
        }

        if (sourceInfo.Length > _options.MaxImportBytes)
        {
            throw new ModelDownloadException(
                $"本地模型文件过大（{FormatBytes(sourceInfo.Length)}，上限 {FormatBytes(_options.MaxImportBytes)}）：{sourceFullPath}");
        }

        if (!sourceFullPath.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase))
        {
            throw new ModelDownloadException($"仅支持导入 .onnx 模型文件：{sourceFullPath}");
        }

        string finalPath = GetModelPath(descriptor);

        if (PathsEqual(sourceFullPath, finalPath))
        {
            if (descriptor.HasSha256 &&
                !await VerifySha256Async(descriptor, cancellationToken).ConfigureAwait(false))
            {
                throw new ModelIntegrityException(
                    $"模型“{descriptor.Id}”SHA256 与目录不一致，请重新导入：{finalPath}");
            }

            ReportFinal(progress, descriptor, sourceInfo.Length);
            return finalPath;
        }

        string? parent = Path.GetDirectoryName(finalPath);
        if (string.IsNullOrEmpty(parent))
        {
            throw new ModelDownloadException($"无法确定模型目录：{finalPath}");
        }

        try
        {
            Directory.CreateDirectory(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new ModelDownloadException($"无法创建模型目录“{parent}”：{ex.Message}", ex);
        }

        string partPath = finalPath + ".part";
        try
        {
            await CopyFileWithProgressAsync(
                sourceFullPath, partPath, descriptor.Id, sourceInfo.Length, progress, cancellationToken)
                .ConfigureAwait(false);

            if (descriptor.HasSha256)
            {
                string actualHash = await ComputeHashAsync(partPath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actualHash, descriptor.NormalizedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ModelIntegrityException(
                        $"导入的模型“{descriptor.Id}”SHA256 校验失败：期望 {descriptor.NormalizedSha256}，" +
                        $"实际 {actualHash}。请确认文件来源。");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(partPath, finalPath, overwrite: true);
            ReportFinal(progress, descriptor, sourceInfo.Length);
            return finalPath;
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(partPath);
            throw;
        }
        catch
        {
            // 导入是全有或全无：失败时清理临时文件
            TryDeleteFile(partPath);
            throw;
        }
    }

    /// <summary>删除模型文件与未完成的 .part；返回是否实际删除主文件。</summary>
    public bool DeleteModel(string modelId)
    {
        ThrowIfDisposed();
        ModelDescriptor descriptor = _catalog.Get(modelId);
        string finalPath = GetModelPath(descriptor);
        string partPath = finalPath + ".part";
        SemaphoreSlim gate = _downloadGates.GetOrAdd(descriptor.Id, static _ => new SemaphoreSlim(1, 1));

        // 正在下载时拒绝删除，避免两个写者竞争同一文件
        if (!gate.Wait(TimeSpan.FromSeconds(5)))
        {
            throw new ModelDownloadException($"模型“{descriptor.Id}”正在下载，请先取消下载再删除。");
        }

        try
        {
            bool deleted = false;
            try
            {
                if (File.Exists(finalPath))
                {
                    File.Delete(finalPath);
                    deleted = true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ModelDownloadException($"无法删除模型文件“{finalPath}”：{ex.Message}", ex);
            }

            string companionPath = GetCompanionPath(descriptor);
            TryDeleteFile(companionPath);
            TryDeleteFile(companionPath + ".part");
            TryDeleteFile(partPath);
            return deleted;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>校验已安装文件的 SHA256；目录未配置 SHA256 时仅检查文件存在。</summary>
    public async Task<bool> VerifySha256Async(
        ModelDescriptor descriptor,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(descriptor);
        string path = GetModelPath(descriptor);
        if (!File.Exists(path))
        {
            return false;
        }

        if (descriptor.HasSha256)
        {
            string actual = await ComputeHashAsync(path, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actual, descriptor.NormalizedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (!descriptor.HasCompanion)
        {
            return true;
        }

        string companionPath = GetCompanionPath(descriptor);
        if (!File.Exists(companionPath))
        {
            return false;
        }

        if (descriptor.CompanionSizeBytes > 0 &&
            new FileInfo(companionPath).Length != descriptor.CompanionSizeBytes)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(descriptor.CompanionSha256))
        {
            return true;
        }

        string companionActual = await ComputeHashAsync(companionPath, cancellationToken)
            .ConfigureAwait(false);
        return string.Equals(
            companionActual,
            descriptor.CompanionSha256.Trim().ToLowerInvariant(),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>计算已安装模型的 SHA256（供 UI 展示；目录 sha256 为空时尤其有用）。</summary>
    public async Task<string> ComputeSha256Async(
        ModelDescriptor descriptor,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(descriptor);
        string path = GetModelPath(descriptor);
        if (!File.Exists(path))
        {
            throw new ModelNotFoundException($"模型“{descriptor.Id}”尚未安装：{path}");
        }

        return await ComputeHashAsync(path, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>释放自建 HttpClient。调用方提供的 HttpClient 不会被释放。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private async Task DownloadCoreAsync(
        ModelDescriptor descriptor,
        string finalPath,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(descriptor.Url))
        {
            throw new ModelDownloadException(
                $"模型“{descriptor.Id}”没有下载地址，请使用本地导入（.onnx 文件）。");
        }

        if (!Uri.TryCreate(descriptor.Url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ModelDownloadException($"模型“{descriptor.Id}”的下载地址非法：{descriptor.Url}");
        }

        EnsureFreeDiskSpace(descriptor.SizeBytes);

        string? parent = Path.GetDirectoryName(finalPath);
        if (string.IsNullOrEmpty(parent))
        {
            throw new ModelDownloadException($"无法确定模型目录：{finalPath}");
        }

        try
        {
            Directory.CreateDirectory(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new ModelDownloadException($"无法创建模型目录“{parent}”：{ex.Message}", ex);
        }

        string partPath = finalPath + ".part";
        Exception? lastError = null;
        SafeReport(progress, new ModelDownloadProgress(
            descriptor.Id, 0, descriptor.SizeBytes > 0 ? descriptor.SizeBytes : null, 0, descriptor.SizeBytes > 0 ? 0 : -1));

        for (int attempt = 1; attempt <= _options.MaxRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await DownloadPartAsync(descriptor, uri, partPath, progress, cancellationToken).ConfigureAwait(false);
                await FinalizeDownloadAsync(descriptor, partPath, finalPath, progress, cancellationToken)
                    .ConfigureAwait(false);
                await DownloadCompanionAsync(descriptor, progress, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            catch (ModelIntegrityException)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 用户取消：保留 .part，支持下次续传
                throw;
            }
            catch (ModelDownloadException ex) when (!ex.Retryable)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                lastError = new ModelDownloadException(
                    $"模型“{descriptor.Id}”下载超时（单次上限 {_options.DownloadTimeout}），将尝试续传。", ex, retryable: true);
            }
            catch (ModelDownloadException ex)
            {
                lastError = ex;
            }
            catch (HttpRequestException ex)
            {
                lastError = new ModelDownloadException(
                    $"模型“{descriptor.Id}”下载网络错误：{ex.Message}", ex, retryable: true);
            }
            catch (IOException ex)
            {
                lastError = new ModelDownloadException(
                    $"模型“{descriptor.Id}”写入磁盘失败：{ex.Message}", ex, retryable: true);
            }

            if (attempt < _options.MaxRetries)
            {
                await Task.Delay(ComputeBackoff(attempt), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new ModelDownloadException(
            $"模型“{descriptor.Id}”下载失败（已尝试 {_options.MaxRetries} 次）：{lastError?.Message ?? "未知错误"}",
            lastError ?? new InvalidOperationException("下载失败"),
            retryable: true);
    }

    /// <summary>
    /// 下载 ONNX external data 权重（如 iat_exposure.onnx.data）。
    /// 与主模型同目录、文件名固定为「主模型 + .data」，ONNX Runtime 会自动加载。
    /// </summary>
    private async Task DownloadCompanionAsync(
        ModelDescriptor descriptor,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!descriptor.HasCompanion || HasValidCompanion(descriptor))
        {
            return;
        }

        if (!Uri.TryCreate(descriptor.CompanionUrl, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ModelDownloadException(
                $"模型“{descriptor.Id}”的外部权重下载地址非法：{descriptor.CompanionUrl}");
        }

        EnsureFreeDiskSpace(descriptor.CompanionSizeBytes);
        string finalPath = GetCompanionPath(descriptor);
        string partPath = finalPath + ".part";

        // 用主模型描述符的副本承载 companion 的大小/SHA/名称，复用续传与校验逻辑。
        var companion = new ModelDescriptor
        {
            Id = descriptor.Id,
            DisplayName = descriptor.DisplayName,
            FileName = descriptor.FileName,
            Url = descriptor.CompanionUrl,
            Sha256 = descriptor.CompanionSha256,
            SizeBytes = descriptor.CompanionSizeBytes,
            License = descriptor.License,
            Description = descriptor.Description
        };

        await DownloadPartAsync(companion, uri, partPath, progress, cancellationToken)
            .ConfigureAwait(false);
        await FinalizeDownloadAsync(companion, partPath, finalPath, progress, cancellationToken)
            .ConfigureAwait(false);
        SafeReport(progress, new ModelDownloadProgress(
            descriptor.Id,
            descriptor.SizeBytes + descriptor.CompanionSizeBytes,
            descriptor.SizeBytes + descriptor.CompanionSizeBytes,
            0,
            1));
    }

    private async Task DownloadPartAsync(
        ModelDescriptor descriptor,
        Uri uri,
        string partPath,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken userToken)
    {
        long existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;

        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(userToken);
        attemptCts.CancelAfter(_options.DownloadTimeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("LumaCraft/1.0");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
            if (existing > 0)
            {
                request.Headers.Range = new RangeHeaderValue(existing, null);
            }

            using HttpResponseMessage response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attemptCts.Token)
                .ConfigureAwait(false);

            // 断点续传已完成：服务器返回 416，且 .part 长度与总大小一致
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existing > 0)
            {
                long? rangeTotal = response.Content.Headers.ContentRange?.Length;
                if ((rangeTotal is not null && rangeTotal.Value == existing) ||
                    (descriptor.SizeBytes > 0 && descriptor.SizeBytes == existing))
                {
                    SafeReport(progress, new ModelDownloadProgress(
                        descriptor.Id, existing, existing, 0, 1));
                    return;
                }

                TryDeleteFile(partPath);
                throw new ModelDownloadException(
                    "服务器拒绝断点续传且本地临时文件与远端不一致，已删除临时文件，将重新下载。",
                    retryable: true);
            }

            if (!response.IsSuccessStatusCode)
            {
                int status = (int)response.StatusCode;
                bool retryable = status is 408 or 429 or >= 500;
                string hint = status switch
                {
                    401 or 403 => "下载链接可能已过期或无访问权限。",
                    404 => "下载地址不存在，请检查 catalog.json 或模型来源。",
                    429 => "请求过于频繁，请稍后重试。",
                    _ => string.Empty
                };
                throw new ModelDownloadException(
                    $"模型“{descriptor.Id}”下载失败：HTTP {status} {response.ReasonPhrase}。{hint}",
                    retryable: retryable);
            }

            bool resumed = response.StatusCode == HttpStatusCode.PartialContent && existing > 0;
            if (resumed)
            {
                ContentRangeHeaderValue? range = response.Content.Headers.ContentRange;
                if (range?.From is long from && from != existing)
                {
                    throw new ModelDownloadException(
                        $"服务器返回的续传区间与本地不一致（请求 {existing}，返回 {from}），将重试。",
                        retryable: true);
                }
            }
            else
            {
                // 服务器忽略 Range（200）：从头覆盖写
                existing = 0;
            }

            long baseLength = existing;
            long? total = response.Content.Headers.ContentRange?.Length;
            if (total is null && response.Content.Headers.ContentLength is long contentLength)
            {
                total = baseLength + contentLength;
            }

            if (total is null && descriptor.SizeBytes > 0)
            {
                total = descriptor.SizeBytes;
            }

            FileMode mode = resumed ? FileMode.Append : FileMode.Create;
            long received = baseLength;
            var stopwatch = Stopwatch.StartNew();
            long lastReportMs = 0;
            long lastReportedBytes = received;

            await using (var fileStream = new FileStream(
                partPath, mode, FileAccess.Write, FileShare.None, _options.CopyBufferSize, useAsync: true))
            {
                await using Stream networkStream = await response.Content
                    .ReadAsStreamAsync(attemptCts.Token)
                    .ConfigureAwait(false);

                var buffer = new byte[_options.CopyBufferSize];
                while (true)
                {
                    int read = await networkStream.ReadAsync(buffer, attemptCts.Token).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), attemptCts.Token).ConfigureAwait(false);
                    received += read;

                    long nowMs = stopwatch.ElapsedMilliseconds;
                    if (nowMs - lastReportMs >= 100)
                    {
                        double seconds = Math.Max(0.001, (nowMs - lastReportMs) / 1000.0);
                        double speed = (received - lastReportedBytes) / seconds;
                        lastReportMs = nowMs;
                        lastReportedBytes = received;
                        SafeReport(progress, new ModelDownloadProgress(
                            descriptor.Id,
                            received,
                            total,
                            speed,
                            total is > 0 ? Math.Clamp((double)received / total.Value, 0, 1) : -1));
                    }
                }

                await fileStream.FlushAsync(attemptCts.Token).ConfigureAwait(false);
            }

            if (total is long expectedTotal && received < expectedTotal)
            {
                // 网络提前结束：保留 .part，下一次尝试以 Range 续传
                throw new ModelDownloadException(
                    $"下载中断（{received:N0}/{expectedTotal:N0} 字节），将自动续传。",
                    retryable: true);
            }

            double finalSpeed = received > baseLength && stopwatch.Elapsed.TotalSeconds > 0.001
                ? (received - baseLength) / stopwatch.Elapsed.TotalSeconds
                : 0;
            SafeReport(progress, new ModelDownloadProgress(
                descriptor.Id,
                received,
                total ?? received,
                finalSpeed,
                total is > 0 ? Math.Clamp((double)received / total.Value, 0, 1) : 1));
        }
        catch (OperationCanceledException) when (userToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new ModelDownloadException(
                $"模型“{descriptor.Id}”下载超时（单次上限 {_options.DownloadTimeout}）。", ex, retryable: true);
        }
    }

    private async Task FinalizeDownloadAsync(
        ModelDescriptor descriptor,
        string partPath,
        string finalPath,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var partInfo = new FileInfo(partPath);
        if (!partInfo.Exists || partInfo.Length <= 0)
        {
            throw new ModelDownloadException("下载结束但临时文件为空，请重试。", retryable: true);
        }

        if (descriptor.SizeBytes > 0 && partInfo.Length != descriptor.SizeBytes)
        {
            TryDeleteFile(partPath);
            throw new ModelIntegrityException(
                $"模型“{descriptor.Id}”大小校验失败：期望 {descriptor.SizeBytes:N0} 字节，实际 {partInfo.Length:N0} 字节。" +
                "文件已删除，请检查 catalog.json 是否过期。");
        }

        if (descriptor.HasSha256)
        {
            string actual = await ComputeHashAsync(partPath, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actual, descriptor.NormalizedSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(partPath);
                throw new ModelIntegrityException(
                    $"模型“{descriptor.Id}”SHA256 校验失败：期望 {descriptor.NormalizedSha256}，实际 {actual}。" +
                    "文件已删除，请确认模型来源可靠。");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            File.Move(partPath, finalPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ModelDownloadException(
                $"无法写入模型文件“{finalPath}”：{ex.Message}", ex, retryable: true);
        }

        ReportFinal(progress, descriptor, partInfo.Length);
    }

    private async Task CopyFileWithProgressAsync(
        string sourcePath,
        string destinationPath,
        string modelId,
        long totalBytes,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        await using var source = new FileStream(
            sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, _options.CopyBufferSize, useAsync: true);
        await using var destination = new FileStream(
            destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, _options.CopyBufferSize, useAsync: true);

        var buffer = new byte[_options.CopyBufferSize];
        long copied = 0;
        long lastReportMs = 0;
        long lastReportedBytes = 0;
        var stopwatch = Stopwatch.StartNew();

        while (true)
        {
            int read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            copied += read;

            long nowMs = stopwatch.ElapsedMilliseconds;
            if (nowMs - lastReportMs >= 100)
            {
                double seconds = Math.Max(0.001, (nowMs - lastReportMs) / 1000.0);
                double speed = (copied - lastReportedBytes) / seconds;
                lastReportMs = nowMs;
                lastReportedBytes = copied;
                SafeReport(progress, new ModelDownloadProgress(
                    modelId, copied, totalBytes, speed, totalBytes > 0 ? Math.Clamp((double)copied / totalBytes, 0, 1) : -1));
            }
        }

        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        SafeReport(progress, new ModelDownloadProgress(modelId, copied, totalBytes, 0, 1));
    }

    private static async Task<string> ComputeHashAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
            using var sha256 = SHA256.Create();
            byte[] hash = await sha256.ComputeHashAsync(stream, cancellationToken).ConfigureAwait(false);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ModelDownloadException($"无法计算文件 SHA256（{path}）：{ex.Message}", ex);
        }
    }

    private void EnsureFreeDiskSpace(long expectedSize)
    {
        long required = _options.DiskSafetyMarginBytes;
        if (expectedSize > 0)
        {
            if (expectedSize > long.MaxValue - required)
            {
                required = long.MaxValue;
            }
            else
            {
                required += expectedSize;
            }
        }

        try
        {
            string? root = Path.GetPathRoot(_modelsDirectory);
            if (string.IsNullOrEmpty(root))
            {
                return;
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                return;
            }

            if (drive.AvailableFreeSpace < required)
            {
                throw new ModelDiskSpaceException(
                    $"磁盘空间不足：下载“{expectedSize:N0} 字节”模型至少需要 {FormatBytes(required)}，" +
                    $"当前剩余 {FormatBytes(drive.AvailableFreeSpace)}。请清理磁盘后重试。");
            }
        }
        catch (ModelDiskSpaceException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // 无法探测磁盘（如网络驱动器）时跳过；真实写入失败会给出明确错误
        }
    }

    private static TimeSpan ComputeBackoff(int attempt)
    {
        double seconds = Math.Min(30, Math.Pow(2, attempt - 1));
        double jitter = Random.Shared.NextDouble() * 0.25;
        return TimeSpan.FromSeconds(seconds + jitter);
    }

    private static bool PathsEqual(string left, string right)
    {
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), comparison);
    }

    private static void ReportFinal(
        IProgress<ModelDownloadProgress>? progress,
        ModelDescriptor descriptor,
        long size)
    {
        SafeReport(progress, new ModelDownloadProgress(descriptor.Id, size, size, 0, 1));
    }

    private static void SafeReport(IProgress<ModelDownloadProgress>? progress, ModelDownloadProgress value)
    {
        try
        {
            progress?.Report(value);
        }
        catch
        {
            // UI 进度回调的异常不得中断下载流程
        }
    }

    private static void TryDeleteFile(string path)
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
            // 清理失败不影响主流程；后续下载会覆盖 .part
        }
    }

    private static void ValidateOptions(ModelManagerOptions options)
    {
        if (options.RequestTimeout <= TimeSpan.Zero || options.RequestTimeout > TimeSpan.FromDays(1))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "RequestTimeout 必须位于 0..24 小时。");
        }

        if (options.DownloadTimeout <= TimeSpan.Zero || options.DownloadTimeout > TimeSpan.FromDays(7))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "DownloadTimeout 必须位于 0..7 天。");
        }

        if (options.MaxRetries is < 1 or > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxRetries 必须位于 1..10。");
        }

        if (options.DiskSafetyMarginBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "DiskSafetyMarginBytes 不能为负。");
        }

        if (options.MaxImportBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxImportBytes 必须为正数。");
        }

        if (options.CopyBufferSize is < 16 * 1024 or > 4 * 1024 * 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "CopyBufferSize 必须位于 16 KiB..4 MiB。");
        }
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024L * 1024 => $"{bytes / 1024.0:F1} KiB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MiB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GiB"
    };

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
