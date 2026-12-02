namespace LumaCraft.Core.PhoneSync;

/// <summary>
/// 原子创建不重名的目标文件：原名存在时依次尝试 `name_1.ext`、`name_2.ext`……
/// 使用 FileMode.CreateNew 而不是“先 File.Exists 再创建”，避免并发上传时覆盖别人刚写入的文件。
/// </summary>
public static class UniqueFileWriter
{
    /// <summary>最多尝试的后缀次数；超过则抛出 IO 异常由服务端返回 500。</summary>
    public const int MaxAttempts = 10_000;

    /// <summary>
    /// 在 <paramref name="directory"/> 中创建唯一文件（目录需已存在）。
    /// 成功返回已打开（异步、独占）的写入流，并通过 out 参数给出实际文件名与完整路径。
    /// </summary>
    public static FileStream CreateNew(
        string directory,
        string fileName,
        out string savedFileName,
        out string fullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        string stem = Path.GetFileNameWithoutExtension(fileName);
        string extension = Path.GetExtension(fileName);

        for (int index = 0; index < MaxAttempts; index++)
        {
            string candidate = index == 0 ? fileName : $"{stem}_{index}{extension}";
            string candidatePath = Path.Combine(directory, candidate);
            try
            {
                FileStream stream = new(
                    candidatePath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81920,
                    FileOptions.Asynchronous);
                savedFileName = candidate;
                fullPath = candidatePath;
                return stream;
            }
            catch (IOException) when (File.Exists(candidatePath))
            {
                // 重名：继续尝试下一个后缀
            }
        }

        throw new IOException($"目录“{directory}”中无法为“{fileName}”生成唯一文件名。");
    }
}
