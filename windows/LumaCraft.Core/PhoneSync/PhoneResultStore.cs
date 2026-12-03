using System.Text.Json;

namespace LumaCraft.Core.PhoneSync;

/// <summary>电脑侧已保存的处理结果（可供手机稍后重新下载）。</summary>
public sealed record PhoneResultInfo(
    string Id,
    string FileName,
    long Size,
    string Sha256,
    string WorkflowId,
    long CreatedAtMs);

/// <summary>
/// 电脑处理结果的持久化目录：{同步目录}/电脑处理结果。
///
/// 处理完成即把结果从临时目录复制到这里，并写一个 {jobId}.json 元数据文件。
/// 手机当时不在线或回传失败，之后可通过 LIST_RESULTS/GET_RESULT 重新下载。
/// </summary>
public static class PhoneResultStore
{
    public const string FolderName = "电脑处理结果";

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    public static string DirectoryFor(string syncDirectory) =>
        Path.Combine(syncDirectory, FolderName);

    /// <summary>保存一份结果副本；失败返回 null（不阻断正常回传）。</summary>
    public static PhoneProcessingResult? Save(
        string syncDirectory,
        string sourcePath,
        string sourceName,
        string workflowId,
        string jobId,
        string sha256)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(syncDirectory) ||
                string.IsNullOrWhiteSpace(sourcePath) ||
                !File.Exists(sourcePath) ||
                jobId.Length < 16)
            {
                return null;
            }

            string directory = DirectoryFor(syncDirectory);
            Directory.CreateDirectory(directory);

            string extension = Path.GetExtension(sourcePath);
            if (extension.Length == 0 || extension.Length > 10)
            {
                extension = ".jpg";
            }

            string stem = UploadFileName.Sanitize(Path.GetFileNameWithoutExtension(sourceName));
            if (stem.Length == 0)
            {
                stem = "lumacraft";
            }

            string workflow = UploadFileName.Sanitize(workflowId);
            if (workflow.Length == 0)
            {
                workflow = "workflow";
            }

            string fileName = $"{stem}_{workflow}_{jobId[..8]}{extension}";
            string destination = UniquePath(directory, fileName);
            File.Copy(sourcePath, destination, overwrite: false);

            var info = new PhoneResultInfo(
                jobId,
                Path.GetFileName(destination),
                new FileInfo(destination).Length,
                sha256,
                workflowId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            File.WriteAllText(
                Path.Combine(directory, jobId + ".json"),
                JsonSerializer.Serialize(info, JsonOptions));

            return new PhoneProcessingResult(
                jobId, destination, info.FileName, info.Size, sha256);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or ArgumentException or NotSupportedException
                                       or PathTooLongException)
        {
            return null;
        }
    }

    public static IReadOnlyList<PhoneResultInfo> List(string syncDirectory, int max)
    {
        string directory = DirectoryFor(syncDirectory);
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var results = new List<PhoneResultInfo>();
        try
        {
            foreach (string metaPath in Directory.EnumerateFiles(
                         directory, "*.json", SearchOption.TopDirectoryOnly))
            {
                PhoneResultInfo? info = TryReadMeta(metaPath);
                if (info is null)
                {
                    continue;
                }

                if (!File.Exists(Path.Combine(directory, info.FileName)))
                {
                    continue;
                }

                results.Add(info);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return results;
        }

        return results
            .OrderByDescending(static item => item.CreatedAtMs)
            .Take(Math.Max(1, max))
            .ToArray();
    }

    public static PhoneProcessingResult? Find(string syncDirectory, string id)
    {
        if (id.Length != 32 || !P2PKeyDerivation.IsHex(id, 32))
        {
            return null;
        }

        string directory = DirectoryFor(syncDirectory);
        string metaPath = Path.Combine(directory, id.ToLowerInvariant() + ".json");
        PhoneResultInfo? info = TryReadMeta(metaPath);
        if (info is null)
        {
            return null;
        }

        string filePath = Path.Combine(directory, info.FileName);
        if (!File.Exists(filePath))
        {
            return null;
        }

        return new PhoneProcessingResult(
            info.Id, filePath, info.FileName, info.Size, info.Sha256);
    }

    private static PhoneResultInfo? TryReadMeta(string metaPath)
    {
        try
        {
            if (!File.Exists(metaPath) || new FileInfo(metaPath).Length > 16 * 1024)
            {
                return null;
            }

            PhoneResultInfo? info = JsonSerializer.Deserialize<PhoneResultInfo>(
                File.ReadAllText(metaPath), JsonOptions);
            if (info is null ||
                info.Id.Length != 32 ||
                !P2PKeyDerivation.IsHex(info.Id, 32) ||
                string.IsNullOrWhiteSpace(info.FileName) ||
                info.FileName.Contains('/') ||
                info.FileName.Contains('\\') ||
                info.Size <= 0)
            {
                return null;
            }

            return info;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or JsonException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string UniquePath(string directory, string fileName)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string extension = Path.GetExtension(fileName);
        string path = Path.Combine(directory, fileName);
        for (int index = 1; File.Exists(path) && index < 1000; index++)
        {
            path = Path.Combine(directory, $"{stem}_{index}{extension}");
        }

        return path;
    }
}
