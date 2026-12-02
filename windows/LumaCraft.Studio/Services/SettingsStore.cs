using System.IO;
using System.Text;
using System.Text.Json;

namespace LumaCraft.Studio.Services;

/// <summary>
/// 设置读写。写入采用“临时文件 + 原子替换”，避免断电/崩溃留下半截 JSON；
/// 读取失败一律回退默认值并写日志，不阻断应用启动。
/// </summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        PropertyNameCaseInsensitive = true
    };

    public StudioSettings Load()
    {
        try
        {
            if (!File.Exists(AppPaths.SettingsPath))
            {
                return new StudioSettings();
            }

            var info = new FileInfo(AppPaths.SettingsPath);
            if (info.Length <= 0 || info.Length > 1024 * 1024)
            {
                AppLog.Warn("设置文件大小异常，已使用默认设置。");
                return new StudioSettings();
            }

            string json = File.ReadAllText(AppPaths.SettingsPath, Encoding.UTF8);
            StudioSettings? settings = JsonSerializer.Deserialize<StudioSettings>(json, JsonOptions);
            if (settings is null)
            {
                AppLog.Warn("设置文件内容为空，已使用默认设置。");
                return new StudioSettings();
            }

            if (settings.Normalize())
            {
                AppLog.Warn("设置中存在越界值，已修正为安全值。");
            }

            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            AppLog.Error("读取设置失败，已回退默认设置", ex);
            return new StudioSettings();
        }
    }

    /// <summary>
    /// 保存设置；成功返回 true。失败时记录日志并返回 false，由调用方保留窗口/表单，
    /// 不能静默吞掉失败后仍向用户提示“已保存”。
    /// </summary>
    public bool Save(StudioSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string tempPath = AppPaths.SettingsPath + ".tmp";
        try
        {
            Directory.CreateDirectory(AppPaths.RootDirectory);
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, AppPaths.SettingsPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLog.Error("保存设置失败", ex);
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // 临时文件清理失败不影响主流程
            }

            return false;
        }
    }
}
