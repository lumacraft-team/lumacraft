using LumaCraft.Studio.Themes;

namespace LumaCraft.Studio.Services;

/// <summary>
/// 用户设置（JSON 持久化到 %LOCALAPPDATA%/LumaCraft/settings.json）。
/// 每个字段都有安全默认值；读取时逐项校验范围，损坏的单个字段回退默认值而不是让应用启动失败。
/// </summary>
public sealed class StudioSettings
{
    public string ExportDirectory { get; set; } = string.Empty;

    /// <summary>视频工作流输出目录；空表示沿用图片导出目录。</summary>
    public string VideoExportDirectory { get; set; } = string.Empty;

    public string JianyingExePath { get; set; } = string.Empty;
    public bool PreferCuda { get; set; } = true;
    public int TileSize { get; set; } = 256;
    public int TileOverlap { get; set; } = 16;
    public string LastImageDirectory { get; set; } = string.Empty;
    public string LastWorkflowFile { get; set; } = string.Empty;

    /// <summary>工作流 JSON 导出的自定义目录；空表示使用工作流库目录。</summary>
    public string WorkflowExportDirectory { get; set; } = string.Empty;

    /// <summary>外观主题 ID（dark/light/system/...，见 ThemePalettes）。</summary>
    public string ThemeId { get; set; } = ThemePalettes.DefaultThemeId;

    /// <summary>
    /// 自定义背景图路径（已复制到 %LOCALAPPDATA%/LumaCraft/backgrounds）。
    /// 空字符串表示使用纯主题底色。
    /// </summary>
    public string BackgroundImagePath { get; set; } = string.Empty;

    /// <summary>背景暗化蒙层强度 0–0.85；浅色主题叠加浅色蒙层，深色主题叠加深色蒙层。</summary>
    public double BackgroundDim { get; set; } = 0.40;

    /// <summary>背景模糊半径（DIP）0–40；0 表示不模糊。</summary>
    public double BackgroundBlur { get; set; }

    /// <summary>
    /// 未保存工作流退出策略：ask=每次询问（默认）、save=始终保存、discard=始终不保存。
    /// 由未保存退出对话框的“记住本次选择”写入，设置页可恢复为每次询问。
    /// </summary>
    public string UnsavedWorkflowPolicy { get; set; } = UnsavedWorkflowPolicies.Ask;

    /// <summary>把越界字段修正到安全范围，返回是否发生修正（调用方可提示）。</summary>
    public bool Normalize()
    {
        bool changed = false;

        if (TileSize is < 32 or > 4096)
        {
            TileSize = 256;
            changed = true;
        }

        if (TileOverlap < 0 || TileOverlap * 2 >= TileSize)
        {
            TileOverlap = Math.Clamp(TileOverlap, 0, Math.Max(0, TileSize / 2 - 1));
            changed = true;
        }

        ExportDirectory = ExportDirectory ?? string.Empty;
        VideoExportDirectory = VideoExportDirectory ?? string.Empty;
        JianyingExePath = JianyingExePath ?? string.Empty;
        LastImageDirectory = LastImageDirectory ?? string.Empty;
        LastWorkflowFile = LastWorkflowFile ?? string.Empty;
        WorkflowExportDirectory = WorkflowExportDirectory ?? string.Empty;
        BackgroundImagePath = BackgroundImagePath ?? string.Empty;

        if (double.IsNaN(BackgroundDim) || BackgroundDim < 0 || BackgroundDim > 0.85)
        {
            BackgroundDim = Math.Clamp(double.IsNaN(BackgroundDim) ? 0.40 : BackgroundDim, 0, 0.85);
            changed = true;
        }

        if (double.IsNaN(BackgroundBlur) || BackgroundBlur < 0 || BackgroundBlur > 40)
        {
            BackgroundBlur = Math.Clamp(double.IsNaN(BackgroundBlur) ? 0 : BackgroundBlur, 0, 40);
            changed = true;
        }

        if (!ThemePalettes.IsKnown(ThemeId))
        {
            ThemeId = ThemePalettes.DefaultThemeId;
            changed = true;
        }

        if (!UnsavedWorkflowPolicies.IsKnown(UnsavedWorkflowPolicy))
        {
            UnsavedWorkflowPolicy = UnsavedWorkflowPolicies.Ask;
            changed = true;
        }

        if (ExportDirectory.Length > 4000)
        {
            ExportDirectory = ExportDirectory[..4000];
            changed = true;
        }

        if (WorkflowExportDirectory.Length > 4000)
        {
            WorkflowExportDirectory = WorkflowExportDirectory[..4000];
            changed = true;
        }

        if (VideoExportDirectory.Length > 4000)
        {
            VideoExportDirectory = VideoExportDirectory[..4000];
            changed = true;
        }

        if (JianyingExePath.Length > 4000)
        {
            JianyingExePath = JianyingExePath[..4000];
            changed = true;
        }

        if (BackgroundImagePath.Length > 4000)
        {
            BackgroundImagePath = BackgroundImagePath[..4000];
            changed = true;
        }

        return changed;
    }

    public StudioSettings Clone()
    {
        return new StudioSettings
        {
            ExportDirectory = ExportDirectory,
            VideoExportDirectory = VideoExportDirectory,
            JianyingExePath = JianyingExePath,
            PreferCuda = PreferCuda,
            TileSize = TileSize,
            TileOverlap = TileOverlap,
            LastImageDirectory = LastImageDirectory,
            LastWorkflowFile = LastWorkflowFile,
            WorkflowExportDirectory = WorkflowExportDirectory,
            ThemeId = ThemeId,
            BackgroundImagePath = BackgroundImagePath,
            BackgroundDim = BackgroundDim,
            BackgroundBlur = BackgroundBlur,
            UnsavedWorkflowPolicy = UnsavedWorkflowPolicy
        };
    }
}

/// <summary>设置页下拉项：未保存工作流退出策略。</summary>
public sealed record ExitPolicyOption(string Id, string DisplayName);

/// <summary>未保存工作流退出策略的合法取值与显示名（设置页与对话框共用）。</summary>
public static class UnsavedWorkflowPolicies
{
    public const string Ask = "ask";
    public const string Save = "save";
    public const string Discard = "discard";

    public static IReadOnlyList<ExitPolicyOption> All { get; } = new[]
    {
        new ExitPolicyOption(Ask, "每次询问"),
        new ExitPolicyOption(Save, "始终保存并继续"),
        new ExitPolicyOption(Discard, "始终不保存"),
    };

    public static bool IsKnown(string? value)
    {
        return value is Ask or Save or Discard;
    }

    public static string Normalize(string? value)
    {
        return IsKnown(value) ? value! : Ask;
    }
}
