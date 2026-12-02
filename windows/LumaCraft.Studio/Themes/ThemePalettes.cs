namespace LumaCraft.Studio.Themes;

/// <summary>
/// 12 套主题的语义色板（与 docs/ui-layout-spec.md 4.2/4.3 对照）。
/// 只保存原始色值；ThemeService 负责派生 hover/selected/disabled 等表面并写入资源字典。
/// “跟随系统”不是一个独立色板，Apply 时按 Windows 应用主题解析到 light/dark。
/// </summary>
public sealed record ThemePalette(
    string Id,
    string DisplayName,
    bool IsLight,
    string BgBase,
    string BgSurface,
    string BgElevated,
    string BgInset,
    string BorderSubtle,
    string BorderStrong,
    string TextPrimary,
    string TextSecondary,
    string TextTertiary,
    string AccentPrimary,
    string AccentOn,
    string AccentSecondary,
    string Success,
    string Warning,
    string Danger,
    string Info)
{
    /// <summary>用于设置页下拉的可读名称。</summary>
    public string Title => DisplayName;
}

/// <summary>内置主题清单；顺序与规范 4.1 一致。</summary>
public static class ThemePalettes
{
    public const string DefaultThemeId = "dark";
    public const string SystemThemeId = "system";

    public static IReadOnlyList<ThemePalette> All { get; } = new[]
    {
        new ThemePalette("dark", "深色", false,
            "#0F1115", "#171C26", "#141821", "#0B0D12", "#232A37", "#2E3748",
            "#E8EDF7", "#9AA7BC", "#7C8AA3",
            "#22D3EE", "#071019", "#8B5CF6", "#34D399", "#FBBF24", "#F87171", "#60A5FA"),
        new ThemePalette("light", "浅色", true,
            "#F3F5F9", "#FFFFFF", "#F8FAFC", "#EDF1F7", "#D9E0EA", "#BFC9D8",
            "#111827", "#4B5563", "#64748B",
            "#0E7490", "#FFFFFF", "#6D28D9", "#047857", "#B45309", "#B91C1C", "#1D4ED8"),
        new ThemePalette("system", "跟随系统", false,
            "#0F1115", "#171C26", "#141821", "#0B0D12", "#232A37", "#2E3748",
            "#E8EDF7", "#9AA7BC", "#7C8AA3",
            "#22D3EE", "#071019", "#8B5CF6", "#34D399", "#FBBF24", "#F87171", "#60A5FA"),
        new ThemePalette("amoled", "AMOLED 纯黑", false,
            "#000000", "#070707", "#0B0B0C", "#000000", "#1E1E21", "#34343A",
            "#F4F6FA", "#AAB2C0", "#737D8B",
            "#22D3EE", "#031116", "#A78BFA", "#34D399", "#FBBF24", "#F87171", "#60A5FA"),
        new ThemePalette("warm-paper", "暖纸", true,
            "#EFE6D7", "#FAF5EB", "#FFFCF5", "#E6DAC6", "#D6C7AE", "#C1AD8E",
            "#2B2318", "#5E4E3A", "#6B5A43",
            "#9A3412", "#FFFFFF", "#7A3E2E", "#2F6B3C", "#8A5A00", "#A02C2C", "#2C5F8A"),
        new ThemePalette("teal-orange", "青橙", false,
            "#081415", "#0F2023", "#0C1B1E", "#061011", "#1B3438", "#284B50",
            "#EAFBF7", "#A3C6C1", "#6F928D",
            "#2DD4BF", "#06201D", "#FB923C", "#4ADE80", "#FACC15", "#FB7185", "#38BDF8"),
        new ThemePalette("film-warm", "胶片暖", false,
            "#15100C", "#1F1812", "#1A140F", "#100C09", "#33271D", "#4A392A",
            "#F5EBDD", "#CDB9A0", "#95806A",
            "#E9A85C", "#211307", "#D97757", "#8FBF7A", "#F2C14E", "#E07A5F", "#8FB8D8"),
        new ThemePalette("cold-night", "冷夜", false,
            "#0A0F1C", "#101A2C", "#0D1524", "#070B14", "#21304A", "#2F4467",
            "#EEF4FF", "#B0BFD8", "#7C8CA8",
            "#60A5FA", "#07111F", "#A78BFA", "#34D399", "#FBBF24", "#F87171", "#38BDF8"),
        new ThemePalette("morandi", "莫兰迪", true,
            "#E7E2DC", "#F5F1EC", "#FCF9F5", "#DDD5CD", "#C8BDB2", "#AFA296",
            "#2E2A27", "#5F5852", "#756C64",
            "#4F625D", "#FFFFFF", "#8A6262", "#466F55", "#7D5F20", "#973F3F", "#4A6A80"),
        new ThemePalette("cyber", "赛博", false,
            "#07030F", "#130A22", "#0E0618", "#05020B", "#291641", "#402460",
            "#F5ECFF", "#CBB9E6", "#8C7AA8",
            "#E879F9", "#1A0620", "#22D3EE", "#4ADE80", "#FDE047", "#FB7185", "#60A5FA"),
        new ThemePalette("forest", "森林", false,
            "#0A120E", "#0F1A14", "#0C1610", "#060C08", "#1F3227", "#2B4636",
            "#EAF5EC", "#B4C9BB", "#7E9486",
            "#4ADE80", "#06170D", "#D4A373", "#4ADE80", "#E9C46A", "#E07A5F", "#7DD3FC"),
        new ThemePalette("sea-salt", "海盐", true,
            "#EAF2F5", "#F8FCFD", "#FFFFFF", "#DEEAEE", "#C7D9DF", "#ABC2CA",
            "#142A31", "#48606A", "#5C727A",
            "#0F766E", "#FFFFFF", "#3B6E8F", "#0F7A5A", "#9A6700", "#B42318", "#1D4ED8"),
    };

    public static bool IsKnown(string? id)
    {
        return !string.IsNullOrWhiteSpace(id) &&
               All.Any(palette => string.Equals(palette.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public static ThemePalette Get(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return All[0];
        }

        return All.FirstOrDefault(palette =>
                   string.Equals(palette.Id, id, StringComparison.OrdinalIgnoreCase))
               ?? All[0];
    }

    /// <summary>把“跟随系统”解析成实际的 dark/light 色板。</summary>
    public static ThemePalette Resolve(string? id, bool systemPrefersLight)
    {
        ThemePalette palette = Get(id);
        if (!string.Equals(palette.Id, SystemThemeId, StringComparison.OrdinalIgnoreCase))
        {
            return palette;
        }

        return Get(systemPrefersLight ? "light" : "dark");
    }
}
