namespace LumaCraft.Core.Config;

/// <summary>
/// Core 层应用设置（JSON 持久化到 %LOCALAPPDATA%/LumaCraft/settings.json）。
///
/// 目录字段留空表示使用 <see cref="AppPaths"/> 的默认值，便于安装后直接工作；
/// 所有字段都有安全默认值，读取时逐项校验，损坏的单个字段回退默认值而不是阻断启动。
/// </summary>
public sealed class AppSettings
{
    /// <summary>当前设置结构版本。未来升级时在 SettingsStore 中做迁移。</summary>
    public const int CurrentVersion = 1;

    /// <summary>默认主题。</summary>
    public const string DefaultTheme = "dark";

    /// <summary>支持的主题标识（与 UI 主题资源对应）。</summary>
    public static readonly IReadOnlyList<string> SupportedThemes =
    [
        "dark", "light", "system", "amoled", "paper",
        "teal-orange", "film-warm", "cold-night", "morandi", "cyber", "forest", "sea-salt"
    ];

    /// <summary>路径字段最大长度，防止异常设置文件占用内存。</summary>
    public const int MaxPathLength = 4000;

    /// <summary>设置结构版本。</summary>
    public int Version { get; set; } = CurrentVersion;

    /// <summary>自定义模型目录；为空使用默认目录。</summary>
    public string ModelDirectory { get; set; } = string.Empty;

    /// <summary>FFmpeg 可执行文件或所在目录；为空时按 PATH → 本地工具目录查找。</summary>
    public string FfmpegPath { get; set; } = string.Empty;

    /// <summary>批量 / 滤镜导出目录；为空使用 %USERPROFILE%/Pictures/LumaCraft。</summary>
    public string ExportDirectory { get; set; } = string.Empty;

    /// <summary>用户工作流目录；为空使用 %LOCALAPPDATA%/LumaCraft/workflows。</summary>
    public string WorkflowDirectory { get; set; } = string.Empty;

    /// <summary>日志目录；为空使用 %LOCALAPPDATA%/LumaCraft/logs。</summary>
    public string LogDirectory { get; set; } = string.Empty;

    /// <summary>临时目录（抽帧 / 中间文件）；为空使用 %LOCALAPPDATA%/LumaCraft/temp。</summary>
    public string TempDirectory { get; set; } = string.Empty;

    /// <summary>主题标识，取值见 <see cref="SupportedThemes"/>。</summary>
    public string Theme { get; set; } = DefaultTheme;

    /// <summary>推理是否优先 CUDA（不可用时仍回退 CPU）。</summary>
    public bool PreferCuda { get; set; } = true;

    /// <summary>推理分块尺寸（像素）。</summary>
    public int TileSize { get; set; } = 256;

    /// <summary>推理分块重叠（像素）。</summary>
    public int TileOverlap { get; set; } = 16;

    /// <summary>剪映可执行文件路径（可选；仅用于启动，不注入进程）。</summary>
    public string JianyingExePath { get; set; } = string.Empty;

    /// <summary>上次打开的图片目录。</summary>
    public string LastImageDirectory { get; set; } = string.Empty;

    /// <summary>上次打开/保存的工作流文件。</summary>
    public string LastWorkflowFile { get; set; } = string.Empty;

    /// <summary>解析后的模型目录（绝对路径）。</summary>
    public string ResolveModelDirectory() => AppPaths.ResolveDirectory(ModelDirectory, AppPaths.DefaultModelsDirectory);

    /// <summary>解析后的导出目录（绝对路径）。</summary>
    public string ResolveExportDirectory() => AppPaths.ResolveDirectory(ExportDirectory, AppPaths.DefaultExportDirectory);

    /// <summary>解析后的工作流目录（绝对路径）。</summary>
    public string ResolveWorkflowDirectory() =>
        AppPaths.ResolveDirectory(WorkflowDirectory, AppPaths.DefaultWorkflowsDirectory);

    /// <summary>解析后的日志目录（绝对路径）。</summary>
    public string ResolveLogDirectory() => AppPaths.ResolveDirectory(LogDirectory, AppPaths.DefaultLogsDirectory);

    /// <summary>解析后的临时目录（绝对路径）。</summary>
    public string ResolveTempDirectory() => AppPaths.ResolveDirectory(TempDirectory, AppPaths.DefaultTempDirectory);

    /// <summary>
    /// 修正空值 / 越界值。返回是否发生了修正；调用方可据此提示“部分设置已回退默认值”。
    /// </summary>
    public bool Normalize()
    {
        bool changed = false;

        if (Version != CurrentVersion)
        {
            // 当前只支持 v1；旧版本按 v1 读取并补齐字段，未来在这里添加迁移
            Version = CurrentVersion;
            changed = true;
        }

        changed |= NormalizePath(ModelDirectory, out string modelDirectory);
        ModelDirectory = modelDirectory;
        changed |= NormalizePath(FfmpegPath, out string ffmpegPath);
        FfmpegPath = ffmpegPath;
        changed |= NormalizePath(ExportDirectory, out string exportDirectory);
        ExportDirectory = exportDirectory;
        changed |= NormalizePath(WorkflowDirectory, out string workflowDirectory);
        WorkflowDirectory = workflowDirectory;
        changed |= NormalizePath(LogDirectory, out string logDirectory);
        LogDirectory = logDirectory;
        changed |= NormalizePath(TempDirectory, out string tempDirectory);
        TempDirectory = tempDirectory;
        changed |= NormalizePath(JianyingExePath, out string jianyingExePath);
        JianyingExePath = jianyingExePath;
        changed |= NormalizePath(LastImageDirectory, out string lastImageDirectory);
        LastImageDirectory = lastImageDirectory;
        changed |= NormalizePath(LastWorkflowFile, out string lastWorkflowFile);
        LastWorkflowFile = lastWorkflowFile;

        string theme = (Theme ?? string.Empty).Trim().ToLowerInvariant();
        if (theme.Length == 0 || !SupportedThemes.Contains(theme, StringComparer.Ordinal))
        {
            theme = DefaultTheme;
            changed = true;
        }

        if (!string.Equals(Theme, theme, StringComparison.Ordinal))
        {
            Theme = theme;
            changed = true;
        }

        if (TileSize is < 32 or > 4096)
        {
            TileSize = 256;
            changed = true;
        }

        int maxOverlap = Math.Max(0, TileSize / 2 - 1);
        if (TileOverlap < 0 || TileOverlap > maxOverlap)
        {
            TileOverlap = Math.Clamp(TileOverlap, 0, maxOverlap);
            changed = true;
        }

        return changed;
    }

    /// <summary>深拷贝（设置窗口编辑本地副本时使用，取消不影响已生效设置）。</summary>
    public AppSettings Clone()
    {
        return new AppSettings
        {
            Version = Version,
            ModelDirectory = ModelDirectory,
            FfmpegPath = FfmpegPath,
            ExportDirectory = ExportDirectory,
            WorkflowDirectory = WorkflowDirectory,
            LogDirectory = LogDirectory,
            TempDirectory = TempDirectory,
            Theme = Theme,
            PreferCuda = PreferCuda,
            TileSize = TileSize,
            TileOverlap = TileOverlap,
            JianyingExePath = JianyingExePath,
            LastImageDirectory = LastImageDirectory,
            LastWorkflowFile = LastWorkflowFile
        };
    }

    private static bool NormalizePath(string? value, out string normalized)
    {
        string original = value ?? string.Empty;
        string trimmed = original.Trim();
        if (trimmed.Length > MaxPathLength)
        {
            trimmed = trimmed[..MaxPathLength];
        }

        normalized = trimmed;
        return !string.Equals(original, normalized, StringComparison.Ordinal);
    }
}
