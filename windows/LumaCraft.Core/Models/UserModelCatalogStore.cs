using System.IO;
using System.Security.Cryptography;
using System.Text;
using LumaCraft.Core.Config;

namespace LumaCraft.Core.Models;

/// <summary>用户模型目录（catalog.user.json）读写失败时抛出。</summary>
public sealed class UserCatalogException : Exception
{
    public UserCatalogException(string message) : base(message) { }

    public UserCatalogException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// 用户模型目录存储：维护模型目录下的 <c>catalog.user.json</c>。
///
/// 能力：
/// - 与内置 catalog.json 按 id 合并（见 <see cref="ModelCatalog.LoadWithUserCatalog"/>）；
/// - 注册本地 ONNX：校验路径逃逸 / 文件缺失 / 明显损坏 / SHA256，并原子写回用户目录；
/// - 删除用户条目。内置条目不会被写回用户目录。
/// </summary>
public sealed class UserModelCatalogStore
{
    /// <summary>用户目录文件名。</summary>
    public const string FileName = "catalog.user.json";

    public UserModelCatalogStore(string userCatalogPath)
    {
        if (string.IsNullOrWhiteSpace(userCatalogPath))
        {
            throw new ArgumentException("用户模型目录路径不能为空。", nameof(userCatalogPath));
        }

        try
        {
            UserCatalogPath = Path.GetFullPath(userCatalogPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new UserCatalogException($"用户模型目录路径非法：{userCatalogPath}（{ex.Message}）", ex);
        }
    }

    /// <summary>catalog.user.json 的绝对路径。</summary>
    public string UserCatalogPath { get; }

    /// <summary>模型根目录（catalog.user.json 所在目录）；无法确定时为 null。</summary>
    public string? ModelsDirectory => Path.GetDirectoryName(UserCatalogPath);

    /// <summary>读取用户目录；文件不存在时返回空目录，损坏时抛出带路径的异常。</summary>
    public ModelCatalog Load()
    {
        if (!File.Exists(UserCatalogPath))
        {
            return ModelCatalog.CreateEmpty();
        }

        try
        {
            return ModelCatalog.Load(UserCatalogPath);
        }
        catch (ModelCatalogException ex)
        {
            throw new UserCatalogException(
                $"用户模型目录“{UserCatalogPath}”解析失败：{ex.Message}", ex);
        }
    }

    /// <summary>读取用户目录；文件损坏时返回空目录并通过 <paramref name="warning"/> 提示（用于 UI 降级）。</summary>
    public ModelCatalog LoadOrEmpty(out string? warning)
    {
        try
        {
            warning = null;
            return Load();
        }
        catch (UserCatalogException ex)
        {
            warning = ex.Message;
            return ModelCatalog.CreateEmpty();
        }
    }

    /// <summary>
    /// 注册本地 ONNX 模型：校验文件与路径安全，计算 SHA256/大小，替换同 id 条目并原子写入。
    /// 用户目录已损坏时抛出，避免静默覆盖用户数据。
    /// </summary>
    public async Task<ModelDescriptor> RegisterLocalModelAsync(
        ModelDescriptor descriptor,
        string localOnnxPath,
        bool computeSha256 = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        descriptor.Validate();

        try
        {
            OnnxFileValidator.Validate(localOnnxPath);
        }
        catch (ModelCatalogException ex)
        {
            throw new UserCatalogException(ex.Message, ex);
        }

        string localFullPath = Path.GetFullPath(localOnnxPath);

        // 路径逃逸校验：即使 descriptor.Validate 已拒绝 ..，仍对组合后的绝对路径兜底
        string? modelsDirectory = ModelsDirectory;
        if (!string.IsNullOrEmpty(modelsDirectory))
        {
            string relative = descriptor.NormalizedFileName.Replace('/', Path.DirectorySeparatorChar);
            string targetPath = Path.GetFullPath(Path.Combine(modelsDirectory, relative));
            if (!AppPaths.IsPathWithin(targetPath, modelsDirectory))
            {
                throw new UserCatalogException(
                    $"模型文件名越过模型目录，已拒绝：{descriptor.FileName}");
            }
        }

        var info = new FileInfo(localFullPath);
        if (!info.Exists || info.Length <= 0)
        {
            throw new UserCatalogException($"本地模型文件不存在或为空：{localFullPath}");
        }

        string sha256 = descriptor.Sha256;
        if (computeSha256)
        {
            sha256 = await ComputeSha256Async(localFullPath, cancellationToken).ConfigureAwait(false);
            if (descriptor.HasSha256 &&
                !string.Equals(sha256, descriptor.NormalizedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new UserCatalogException(
                    $"本地模型 SHA256 与登记值不一致：期望 {descriptor.NormalizedSha256}，实际 {sha256}。");
            }
        }

        ModelDescriptor stored = descriptor.WithIntegrity(sha256, info.Length);

        ModelCatalog existing = Load();
        var models = new List<ModelDescriptor>(existing.Models);
        int index = models.FindIndex(m => string.Equals(m.Id, stored.Id, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            models[index] = stored;
        }
        else
        {
            models.Add(stored);
        }

        Save(new ModelCatalog(existing.Version, models));
        return stored;
    }

    /// <summary>删除用户目录中的某个 id；不存在返回 false。内置目录条目不在此处删除。</summary>
    public bool Remove(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        ModelCatalog existing = Load();
        var models = existing.Models
            .Where(m => !string.Equals(m.Id, modelId.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (models.Count == existing.Models.Count)
        {
            return false;
        }

        Save(new ModelCatalog(existing.Version, models));
        return true;
    }

    /// <summary>原子写入用户目录（临时文件 + 替换）。</summary>
    public void Save(ModelCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        string? directory = Path.GetDirectoryName(UserCatalogPath);
        if (string.IsNullOrEmpty(directory))
        {
            throw new UserCatalogException($"无法确定用户模型目录：{UserCatalogPath}");
        }

        string tempPath = Path.Combine(directory, $".catalog.user.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            string json = catalog.ToJson();
            if (Encoding.UTF8.GetByteCount(json) > ModelCatalog.MaxCatalogBytes)
            {
                throw new UserCatalogException(
                    $"用户模型目录过大（上限 {ModelCatalog.MaxCatalogBytes:N0} 字节），未保存。");
            }

            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, UserCatalogPath, overwrite: true);
        }
        catch (UserCatalogException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new UserCatalogException($"保存用户模型目录失败（{UserCatalogPath}）：{ex.Message}", ex);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 临时文件清理失败不影响主流程
            }
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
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
            throw new UserCatalogException($"计算模型 SHA256 失败（{path}）：{ex.Message}", ex);
        }
    }
}
