using System.IO;
using System.Text;
using System.Text.Json;

namespace LumaCraft.Core.Config;

/// <summary>设置读取/写入失败时抛出；消息可直接展示给用户。</summary>
public sealed class SettingsStoreException : Exception
{
    public SettingsStoreException(string message) : base(message) { }

    public SettingsStoreException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>设置加载结果：即使文件损坏也返回可用设置，并通过 <see cref="Warnings"/> 说明降级原因。</summary>
public sealed class SettingsLoadResult
{
    public SettingsLoadResult(AppSettings settings, IReadOnlyList<string> warnings, bool loadedFromFile)
    {
        Settings = settings;
        Warnings = warnings;
        LoadedFromFile = loadedFromFile;
    }

    /// <summary>可用设置（未被修正前的原始损坏值不会出现在这里）。</summary>
    public AppSettings Settings { get; }

    /// <summary>降级/修正提示（中文）。</summary>
    public IReadOnlyList<string> Warnings { get; }

    /// <summary>是否实际读取了设置文件（false 表示首次启动或文件不可读）。</summary>
    public bool LoadedFromFile { get; }

    /// <summary>是否发生了降级或字段修正。</summary>
    public bool HasWarnings => Warnings.Count > 0;
}

/// <summary>
/// 设置读写。写入采用“同目录临时文件 + 原子替换”，避免断电/崩溃留下半截 JSON；
/// 读取失败一律回退默认值并给出提示，不阻断应用启动。
/// </summary>
public sealed class SettingsStore
{
    /// <summary>设置文件大小上限（1 MiB）。</summary>
    public const int MaxSettingsBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        PropertyNameCaseInsensitive = true
    };

    public SettingsStore(string? settingsPath = null)
    {
        SettingsPath = string.IsNullOrWhiteSpace(settingsPath)
            ? AppPaths.SettingsPath
            : Path.GetFullPath(settingsPath);
    }

    /// <summary>实际读写的 settings.json 路径。</summary>
    public string SettingsPath { get; }

    /// <summary>读取设置；任何异常都被转换为警告，绝不抛出。</summary>
    public SettingsLoadResult Load()
    {
        var warnings = new List<string>();

        if (!File.Exists(SettingsPath))
        {
            return new SettingsLoadResult(new AppSettings(), warnings, loadedFromFile: false);
        }

        try
        {
            var info = new FileInfo(SettingsPath);
            if (info.Length <= 0)
            {
                warnings.Add("设置文件为空，已使用默认设置。");
                return new SettingsLoadResult(new AppSettings(), warnings, loadedFromFile: false);
            }

            if (info.Length > MaxSettingsBytes)
            {
                warnings.Add($"设置文件过大（{info.Length:N0} 字节，上限 {MaxSettingsBytes:N0}），已使用默认设置。");
                return new SettingsLoadResult(new AppSettings(), warnings, loadedFromFile: false);
            }

            string json = File.ReadAllText(SettingsPath, Encoding.UTF8);
            AppSettings? settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (settings is null)
            {
                warnings.Add("设置文件内容为空，已使用默认设置。");
                return new SettingsLoadResult(new AppSettings(), warnings, loadedFromFile: false);
            }

            if (settings.Version > AppSettings.CurrentVersion)
            {
                // 新版本设置可能包含当前程序无法正确理解的行为，直接回退比误用更安全
                warnings.Add(
                    $"设置版本 {settings.Version} 高于当前支持的 {AppSettings.CurrentVersion}，已使用默认设置。");
                return new SettingsLoadResult(new AppSettings(), warnings, loadedFromFile: true);
            }

            if (settings.Version < 1)
            {
                warnings.Add($"设置版本非法（{settings.Version}），已按当前版本读取。");
            }

            if (settings.Normalize())
            {
                warnings.Add("设置中存在缺失或越界字段，已修正为安全值。");
            }

            return new SettingsLoadResult(settings, warnings, loadedFromFile: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                       or ArgumentException or NotSupportedException)
        {
            warnings.Add($"读取设置失败，已使用默认设置：{ex.Message}");
            return new SettingsLoadResult(new AppSettings(), warnings, loadedFromFile: false);
        }
        catch (Exception ex)
        {
            // 兜底：设置读取绝不能导致进程崩溃
            warnings.Add($"读取设置发生未知错误，已使用默认设置：{ex.Message}");
            return new SettingsLoadResult(new AppSettings(), warnings, loadedFromFile: false);
        }
    }

    /// <summary>读取并返回设置；警告由调用方按需展示。</summary>
    public AppSettings LoadOrDefault() => Load().Settings;

    /// <summary>保存设置；失败抛出 <see cref="SettingsStoreException"/>。</summary>
    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Normalize();

        string? directory = Path.GetDirectoryName(SettingsPath);
        if (string.IsNullOrEmpty(directory))
        {
            throw new SettingsStoreException($"无法确定设置目录：{SettingsPath}");
        }

        string tempPath = Path.Combine(directory, $".settings.{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(directory);
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            if (Encoding.UTF8.GetByteCount(json) > MaxSettingsBytes)
            {
                throw new SettingsStoreException($"设置内容过大（上限 {MaxSettingsBytes:N0} 字节），未保存。");
            }

            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, SettingsPath, overwrite: true);
        }
        catch (SettingsStoreException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException)
        {
            throw new SettingsStoreException($"保存设置失败（{SettingsPath}）：{ex.Message}", ex);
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

    /// <summary>保存设置但不抛出异常；返回 false 时通过 <paramref name="error"/> 给出原因。</summary>
    public bool TrySave(AppSettings settings, out string? error)
    {
        try
        {
            Save(settings);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is SettingsStoreException or ArgumentException)
        {
            error = ex.Message;
            return false;
        }
    }
}
