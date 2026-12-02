using System.IO;
using System.Text.Json;

namespace LumaCraft.Studio.Services;

/// <summary>工作流库中的一个预设（内置或用户保存）。</summary>
public sealed record PresetWorkflow(string DisplayName, string FilePath, bool IsUser)
{
    public string OriginText => IsUser ? "用户" : "内置";
}

/// <summary>
/// 扫描内置与用户工作流目录。内置预设只读，用户工作流位于
/// %LOCALAPPDATA%/LumaCraft/workflows；读取失败的单个文件会被跳过并记录，不影响其他条目。
/// </summary>
public static class WorkflowLibrary
{
    public static IReadOnlyList<PresetWorkflow> LoadAll()
    {
        var result = new List<PresetWorkflow>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Collect(AppPaths.BuiltInWorkflowsDirectory, isUser: false, result, seenPaths);
        Collect(AppPaths.WorkflowsDirectory, isUser: true, result, seenPaths);

        return result
            .OrderBy(static item => item.IsUser)
            .ThenBy(static item => item.DisplayName, StringComparer.CurrentCulture)
            .ToList();
    }

    private static void Collect(
        string directory, bool isUser, List<PresetWorkflow> result, HashSet<string> seenPaths)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return;
        }

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly).Take(500);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLog.Warn($"扫描工作流目录失败（{directory}）：{ex.Message}");
            return;
        }

        foreach (string file in files)
        {
            try
            {
                string fullPath = Path.GetFullPath(file);
                if (!seenPaths.Add(fullPath))
                {
                    continue;
                }

                string name = ReadDisplayName(fullPath);
                result.Add(new PresetWorkflow(name, fullPath, isUser));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or ArgumentException or JsonException)
            {
                AppLog.Warn($"跳过无法读取的工作流“{file}”：{ex.Message}");
            }
        }
    }

    private static string ReadDisplayName(string path)
    {
        var info = new FileInfo(path);
        string fallback = Path.GetFileNameWithoutExtension(path);

        try
        {
            if (!info.Exists || info.Length <= 0 || info.Length > 512 * 1024)
            {
                return fallback;
            }

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });

            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("name", out JsonElement nameElement) &&
                nameElement.ValueKind == JsonValueKind.String)
            {
                string? name = nameElement.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(name))
                {
                    return name.Length > 60 ? name[..59] + "…" : name;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or JsonException or ArgumentException)
        {
            // 名称解析失败时使用文件名，不阻断预设列表
        }

        return fallback;
    }
}
