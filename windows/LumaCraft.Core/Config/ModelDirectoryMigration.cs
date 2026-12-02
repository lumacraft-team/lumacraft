using System.IO;

namespace LumaCraft.Core.Config;

/// <summary>模型目录迁移方式。</summary>
public enum ModelMigrationMode
{
    /// <summary>复制到新目录，源文件保持不动。</summary>
    Copy,

    /// <summary>移动到新目录（仅删除已成功迁移的源文件，不删除旧目录）。</summary>
    Move
}

/// <summary>单个模型的迁移结果状态。</summary>
public enum ModelMigrationItemStatus
{
    Copied,
    Moved,
    SkippedExisting,
    Conflict,
    Failed
}

/// <summary>单个模型文件的迁移记录。</summary>
public sealed record ModelMigrationItem(
    string RelativePath,
    ModelMigrationItemStatus Status,
    long SizeBytes,
    string? Error);

/// <summary>迁移进度（可按文件或字节估算百分比）。</summary>
public sealed record ModelMigrationProgress(
    string CurrentFile,
    int ProcessedFiles,
    int TotalFiles,
    long CopiedBytes,
    long TotalBytes,
    double Fraction);

/// <summary>模型目录迁移汇总。取消时已完成文件保持有效，未处理文件留在原目录。</summary>
public sealed class ModelMigrationResult
{
    public ModelMigrationResult(
        string sourceDirectory,
        string targetDirectory,
        ModelMigrationMode mode,
        bool cancelled,
        IReadOnlyList<ModelMigrationItem> items)
    {
        SourceDirectory = sourceDirectory;
        TargetDirectory = targetDirectory;
        Mode = mode;
        Cancelled = cancelled;
        Items = items;
    }

    public string SourceDirectory { get; }

    public string TargetDirectory { get; }

    public ModelMigrationMode Mode { get; }

    /// <summary>是否被用户取消。</summary>
    public bool Cancelled { get; }

    public IReadOnlyList<ModelMigrationItem> Items { get; }

    public int CopiedCount => Items.Count(static i => i.Status is ModelMigrationItemStatus.Copied);

    public int MovedCount => Items.Count(static i => i.Status is ModelMigrationItemStatus.Moved);

    public int SkippedCount => Items.Count(static i => i.Status is ModelMigrationItemStatus.SkippedExisting);

    public int ConflictCount => Items.Count(static i => i.Status is ModelMigrationItemStatus.Conflict);

    public int FailedCount => Items.Count(static i => i.Status is ModelMigrationItemStatus.Failed);

    /// <summary>未取消且没有失败/冲突时视为成功。</summary>
    public bool Success => !Cancelled && FailedCount == 0 && ConflictCount == 0;
}

/// <summary>模型目录迁移失败时抛出。</summary>
public sealed class ModelMigrationException : Exception
{
    public ModelMigrationException(string message) : base(message) { }

    public ModelMigrationException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// 模型目录迁移器（纯 Core，不依赖 UI）。
///
/// 安全约定：
/// - 先写目标目录中的临时文件，校验长度后再原子替换，绝不留下“看似完整”的半文件；
/// - 复制模式不删除任何源文件；移动模式仅删除已成功落盘的文件，不删除旧目录；
/// - 目标已存在且大小不同时默认记为冲突并跳过，避免静默覆盖用户模型；
/// - 取消时清理当前临时文件，已完成文件保持有效，未处理文件仍在原目录。
/// </summary>
public static class ModelDirectoryMigration
{
    private const int CopyBufferSize = 128 * 1024;
    private const int ProgressIntervalMs = 200;

    /// <summary>
    /// 把 <paramref name="sourceDirectory"/> 下的 .onnx 模型迁移到 <paramref name="targetDirectory"/>。
    /// 路径相同或互相嵌套时抛出 <see cref="ModelMigrationException"/>。
    /// </summary>
    public static async Task<ModelMigrationResult> MigrateAsync(
        string sourceDirectory,
        string targetDirectory,
        ModelMigrationMode mode,
        bool overwriteExisting = false,
        IProgress<ModelMigrationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory))
        {
            throw new ModelMigrationException("源模型目录不能为空。");
        }

        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            throw new ModelMigrationException("目标模型目录不能为空。");
        }

        string source = NormalizeDirectory(sourceDirectory, "源模型目录");
        string target = NormalizeDirectory(targetDirectory, "目标模型目录");

        if (AppPaths.PathsEqual(source, target))
        {
            throw new ModelMigrationException("源目录与目标目录相同，无需迁移。");
        }

        if (AppPaths.IsPathWithin(target, source) || AppPaths.IsPathWithin(source, target))
        {
            throw new ModelMigrationException("源目录与目标目录不能互相包含，请选择独立的目录。");
        }

        List<string> sourceFiles = EnumerateModelFiles(source);
        long totalBytes = 0;
        foreach (string file in sourceFiles)
        {
            try
            {
                totalBytes += new FileInfo(file).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 单个文件大小读取失败不影响后续；迁移时会给出具体错误
            }
        }

        DirectoryCheckResult targetCheck = AppPaths.CheckDirectory(
            target,
            createIfMissing: true,
            requiredFreeBytes: mode == ModelMigrationMode.Copy ? totalBytes + 16L * 1024 * 1024 : 0);
        if (!targetCheck.IsUsable)
        {
            throw new ModelMigrationException($"目标模型目录不可用：{targetCheck.Error}");
        }

        var items = new List<ModelMigrationItem>(sourceFiles.Count);
        long copiedBytes = 0;
        int processed = 0;
        bool cancelled = false;

        foreach (string sourcePath in sourceFiles)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            string relative;
            try
            {
                relative = Path.GetRelativePath(source, sourcePath);
            }
            catch (ArgumentException)
            {
                items.Add(new ModelMigrationItem(sourcePath, ModelMigrationItemStatus.Failed, 0, "无法计算相对路径。"));
                processed++;
                continue;
            }

            string targetPath;
            try
            {
                targetPath = Path.GetFullPath(Path.Combine(target, relative));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                items.Add(new ModelMigrationItem(relative, ModelMigrationItemStatus.Failed, 0, $"目标路径非法：{ex.Message}"));
                processed++;
                continue;
            }

            if (!AppPaths.IsPathWithin(targetPath, target))
            {
                items.Add(new ModelMigrationItem(relative, ModelMigrationItemStatus.Failed, 0, "目标路径越过模型目录，已拒绝。"));
                processed++;
                continue;
            }

            long size = 0;
            try
            {
                size = new FileInfo(sourcePath).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                items.Add(new ModelMigrationItem(relative, ModelMigrationItemStatus.Failed, 0, $"读取源文件失败：{ex.Message}"));
                processed++;
                continue;
            }

            if (File.Exists(targetPath))
            {
                long existingSize = 0;
                try
                {
                    existingSize = new FileInfo(targetPath).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 视为需要覆盖/冲突判断
                }

                if (!overwriteExisting)
                {
                    if (existingSize == size)
                    {
                        items.Add(new ModelMigrationItem(relative, ModelMigrationItemStatus.SkippedExisting, size, null));
                    }
                    else
                    {
                        items.Add(new ModelMigrationItem(
                            relative, ModelMigrationItemStatus.Conflict, size,
                            "目标已存在同名但大小不同的文件，已跳过（可启用覆盖后重试）。"));
                    }

                    processed++;
                    Report(progress, relative, processed, sourceFiles.Count, copiedBytes, totalBytes);
                    continue;
                }
            }

            string? parent = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrEmpty(parent))
            {
                items.Add(new ModelMigrationItem(relative, ModelMigrationItemStatus.Failed, size, "无法确定目标目录。"));
                processed++;
                continue;
            }

            string tempPath = Path.Combine(
                parent, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.migrating");
            try
            {
                Directory.CreateDirectory(parent);
                await CopyWithProgressAsync(
                    sourcePath, tempPath, relative, size, copiedBytes, totalBytes,
                    processed, sourceFiles.Count, progress, cancellationToken).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(tempPath, targetPath, overwriteExisting);

                if (mode == ModelMigrationMode.Move)
                {
                    try
                    {
                        File.Delete(sourcePath);
                        items.Add(new ModelMigrationItem(relative, ModelMigrationItemStatus.Moved, size, null));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // 目标已成功写入，源删除失败只提示，不回滚目标
                        items.Add(new ModelMigrationItem(
                            relative, ModelMigrationItemStatus.Moved, size,
                            $"已迁移到目标目录，但删除源文件失败：{ex.Message}"));
                    }
                }
                else
                {
                    items.Add(new ModelMigrationItem(relative, ModelMigrationItemStatus.Copied, size, null));
                }

                copiedBytes += size;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                TryDeleteFile(tempPath);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                           or NotSupportedException or PathTooLongException)
            {
                TryDeleteFile(tempPath);
                items.Add(new ModelMigrationItem(relative, ModelMigrationItemStatus.Failed, size, ex.Message));
            }
            finally
            {
                TryDeleteFile(tempPath);
            }

            processed++;
            Report(progress, relative, processed, sourceFiles.Count, copiedBytes, totalBytes);
        }

        return new ModelMigrationResult(source, target, mode, cancelled, items);
    }

    /// <summary>枚举模型目录中的 .onnx 文件（跳过符号链接/目录联接，避免循环）。</summary>
    public static List<string> EnumerateModelFiles(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return [];
        }

        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System,
                MatchCasing = MatchCasing.CaseInsensitive
            };

            return Directory.EnumerateFiles(directory, "*.onnx", options)
                .Select(static p => Path.GetFullPath(p))
                .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 源目录存在但无法枚举时不能静默当作“没有模型”，否则切换会丢失可见性
            throw new ModelMigrationException($"无法枚举源模型目录“{directory}”：{ex.Message}", ex);
        }
    }

    private static async Task CopyWithProgressAsync(
        string sourcePath,
        string tempPath,
        string relativeName,
        long fileSize,
        long copiedBefore,
        long totalBytes,
        int processedFiles,
        int totalFiles,
        IProgress<ModelMigrationProgress>? progress,
        CancellationToken cancellationToken)
    {
        await using var source = new FileStream(
            sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize, useAsync: true);
        await using var destination = new FileStream(
            tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferSize, useAsync: true);

        var buffer = new byte[CopyBufferSize];
        long copied = 0;
        long lastReportMs = -ProgressIntervalMs;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            copied += read;

            long now = stopwatch.ElapsedMilliseconds;
            if (now - lastReportMs >= ProgressIntervalMs)
            {
                lastReportMs = now;
                Report(progress, relativeName, processedFiles, totalFiles, copiedBefore + copied, totalBytes);
            }
        }

        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);

        if (copied != fileSize)
        {
            throw new IOException($"复制长度不一致：期望 {fileSize} 字节，实际 {copied} 字节。");
        }
    }

    private static void Report(
        IProgress<ModelMigrationProgress>? progress,
        string currentFile,
        int processedFiles,
        int totalFiles,
        long copiedBytes,
        long totalBytes)
    {
        double fraction = totalBytes > 0
            ? Math.Clamp((double)copiedBytes / totalBytes, 0, 1)
            : totalFiles > 0
                ? Math.Clamp((double)processedFiles / totalFiles, 0, 1)
                : 1;

        try
        {
            progress?.Report(new ModelMigrationProgress(
                currentFile, processedFiles, totalFiles, copiedBytes, totalBytes, fraction));
        }
        catch
        {
            // UI 进度回调异常不得中断迁移
        }
    }

    private static string NormalizeDirectory(string path, string label)
    {
        if (!AppPaths.TryNormalizeDirectory(path, out string? normalized, out string? error))
        {
            throw new ModelMigrationException($"{label}非法：{error}");
        }

        return normalized!;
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
            // 清理失败不影响主流程
        }
    }
}

/// <summary>
/// 模型目录切换：迁移完成后把新目录写入设置。旧目录及其文件不会被删除。
/// </summary>
public sealed class ModelDirectoryManager
{
    private readonly AppSettings _settings;
    private readonly SettingsStore _store;

    public ModelDirectoryManager(AppSettings settings, SettingsStore store)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>当前生效的模型目录（绝对路径）。</summary>
    public string CurrentDirectory => _settings.ResolveModelDirectory();

    /// <summary>
    /// 切换到新模型目录：先迁移，再持久化设置。
    /// 取消时不修改设置；迁移失败/冲突时也不修改设置，由调用方展示结果。
    /// </summary>
    public async Task<ModelMigrationResult> SwitchAsync(
        string targetDirectory,
        ModelMigrationMode mode,
        bool overwriteExisting = false,
        IProgress<ModelMigrationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!AppPaths.TryNormalizeDirectory(targetDirectory, out string? target, out string? error))
        {
            throw new ModelMigrationException($"目标模型目录非法：{error}");
        }

        string source = CurrentDirectory;
        ModelMigrationResult result = await ModelDirectoryMigration.MigrateAsync(
            source, target!, mode, overwriteExisting, progress, cancellationToken).ConfigureAwait(false);

        if (result.Cancelled)
        {
            return result;
        }

        if (result.FailedCount > 0 || result.ConflictCount > 0)
        {
            // 有文件未迁移成功时不切换目录，避免用户误以为模型已全部可用
            return result;
        }

        _settings.ModelDirectory = target!;
        _store.Save(_settings);
        return result;
    }
}
