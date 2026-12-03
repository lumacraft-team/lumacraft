using LumaCraft.Core.Imaging;

namespace LumaCraft.Core.Lut;

/// <summary>
/// 代码生成的 33³ LUT 预设，与 Android 端 LutPresets 的命名保持一致。
/// 为什么用代码生成：预设不依赖二进制资源，仓库更小、许可证更清晰，
/// 也便于双端按同一套公式保持调色一致。
/// </summary>
public static class LutPresets
{
    /// <summary>预设统一尺寸。</summary>
    public const int PresetSize = 33;

    private static readonly string[] PresetNames =
    [
        "identity",
        "film",
        "teal-orange",
        "bw",
        "sunset",
        "cool",
        "ai-natural",
        "ai-portrait",
        "ai-landscape",
        "ai-cinematic",
        "ai-film",
        "ai-vivid",
        "ai-night"
    ];

    private static readonly IReadOnlyDictionary<string, string> AiDisplayNames =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ai-natural"] = "AI 自然",
            ["ai-portrait"] = "AI 人像",
            ["ai-landscape"] = "AI 风光",
            ["ai-cinematic"] = "AI 电影",
            ["ai-film"] = "AI 胶片",
            ["ai-vivid"] = "AI 鲜艳",
            ["ai-night"] = "AI 夜景"
        };

    /// <summary>AI 相机风格的界面显示名；非 AI 预设返回原 id。</summary>
    public static string DisplayName(string name)
    {
        string normalized = NormalizeName(name);
        return AiDisplayNames.TryGetValue(normalized, out string? display) ? display : name;
    }

    /// <summary>是否为本机 AI 相机风格（手机同名风格的电脑强化版）。</summary>
    public static bool IsAiLook(string name) => AiDisplayNames.ContainsKey(NormalizeName(name));

    /// <summary>全部预设名称（用于 UI 列表）。</summary>
    public static IReadOnlyList<string> Names => PresetNames;

    /// <summary>按名称创建预设；未知名称抛出 <see cref="ArgumentException"/>。</summary>
    public static Lut3D Create(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("LUT 预设名称不能为空。", nameof(name));
        }

        string normalized = NormalizeName(name);
        return normalized switch
        {
            "identity" => Lut3D.CreateIdentity(PresetSize),
            "film" => Lut3D.Create(PresetSize, Film),
            "teal-orange" => Lut3D.Create(PresetSize, TealOrange),
            "bw" => Lut3D.Create(PresetSize, BlackAndWhite),
            "sunset" => Lut3D.Create(PresetSize, Sunset),
            "cool" => Lut3D.Create(PresetSize, Cool),
            "ai-natural" => Lut3D.Create(PresetSize, AiNatural),
            "ai-portrait" => Lut3D.Create(PresetSize, AiPortrait),
            "ai-landscape" => Lut3D.Create(PresetSize, AiLandscape),
            "ai-cinematic" => Lut3D.Create(PresetSize, AiCinematic),
            "ai-film" => Lut3D.Create(PresetSize, AiFilm),
            "ai-vivid" => Lut3D.Create(PresetSize, AiVivid),
            "ai-night" => Lut3D.Create(PresetSize, AiNight),
            _ => throw new ArgumentException(
                $"未知 LUT 预设“{name}”，可用预设：{string.Join('、', PresetNames)}。", nameof(name))
        };
    }

    /// <summary>尝试按名称创建预设，不抛异常（供 UI 探测使用）。</summary>
    public static bool TryCreate(string name, out Lut3D? lut)
    {
        try
        {
            lut = Create(name);
            return true;
        }
        catch (ArgumentException)
        {
            lut = null;
            return false;
        }
    }

    private static string NormalizeName(string name)
    {
        string normalized = name.Trim().ToLowerInvariant()
            .Replace('_', '-')
            .Replace(' ', '-');

        return normalized switch
        {
            "tealorange" => "teal-orange",
            "teal" => "teal-orange",
            "black-white" or "blackwhite" or "mono" or "grayscale" => "bw",
            "ai自然" or "ai-自然" or "ai 自然" => "ai-natural",
            "ai人像" or "ai-人像" or "ai 人像" => "ai-portrait",
            "ai风光" or "ai-风光" or "ai 风光" => "ai-landscape",
            "ai电影" or "ai-电影" or "ai 电影" => "ai-cinematic",
            "ai胶片" or "ai-胶片" or "ai 胶片" => "ai-film",
            "ai鲜艳" or "ai-鲜艳" or "ai 鲜艳" => "ai-vivid",
            "ai夜景" or "ai-夜景" or "ai 夜景" => "ai-night",
            _ => normalized
        };
    }

    // 以下变换均输入/输出 0..1；Lut3D.Create 会统一 clamp，避免越界值进入 LUT

    private static (float R, float G, float B) Film(float r, float g, float b)
    {
        // 胶片：轻微 S 曲线、提亮暗部、阴影偏青、高光偏暖
        float luma = Luma(r, g, b);
        float shadow = SmoothStep(1f - luma);
        float highlight = SmoothStep(luma);

        float rr = SCurve(r) * 1.04f + 0.015f - 0.030f * shadow + 0.035f * highlight;
        float gg = SCurve(g) * 1.01f + 0.012f + 0.012f * shadow + 0.010f * highlight;
        float bb = SCurve(b) * 0.97f + 0.018f + 0.045f * shadow - 0.025f * highlight;
        return (rr, gg, bb);
    }

    private static (float R, float G, float B) TealOrange(float r, float g, float b)
    {
        // 青橙：暗部推向青绿，高光推向橙黄，是电影调色的经典对比
        float luma = Luma(r, g, b);
        float shadow = SmoothStep(1f - luma);
        float highlight = SmoothStep(luma);

        float rr = SCurve(r) * 1.02f + 0.10f * highlight - 0.08f * shadow;
        float gg = g * 1.01f + 0.04f * highlight + 0.035f * shadow;
        float bb = SCurve(b) * 1.01f + 0.10f * shadow - 0.06f * highlight;
        return (rr, gg, bb);
    }

    private static (float R, float G, float B) BlackAndWhite(float r, float g, float b)
    {
        // Rec.709 亮度权重，叠加轻微 S 曲线提升反差
        float value = SCurve(Luma(r, g, b)) * 1.02f + 0.005f;
        return (value, value, value);
    }

    private static (float R, float G, float B) Sunset(float r, float g, float b)
    {
        // 日落：暖橙高光、洋红阴影、压低蓝色
        float luma = Luma(r, g, b);
        float shadow = SmoothStep(1f - luma);
        float highlight = SmoothStep(luma);

        float rr = SCurve(r) * 1.06f + 0.05f * highlight + 0.02f * shadow;
        float gg = g * 1.02f + 0.02f * highlight - 0.02f * shadow;
        float bb = b * 0.92f - 0.02f * highlight + 0.03f * shadow;
        return (rr, gg, bb);
    }

    private static (float R, float G, float B) Cool(float r, float g, float b)
    {
        // 冷调：整体偏蓝青，高光更明显，阴影略压低红
        float luma = Luma(r, g, b);
        float shadow = SmoothStep(1f - luma);
        float highlight = SmoothStep(luma);

        float rr = r * 0.95f - 0.015f * highlight + 0.005f * shadow;
        float gg = g * 1.00f + 0.01f * highlight;
        float bb = SCurve(b) * 1.06f + 0.04f * highlight + 0.02f * shadow;
        return (rr, gg, bb);
    }

    private static (float R, float G, float B) AiNatural(float r, float g, float b) =>
        AiLook(r, g, b, contrast: 0.30f, saturation: 0.06f, temperature: 0.03f, tint: 0f,
            fade: 0.01f, shadowLift: 0.02f, highlightRolloff: 0.08f,
            shadowR: 0f, shadowG: 0f, shadowB: 0f,
            highlightR: 0f, highlightG: 0f, highlightB: 0f);

    private static (float R, float G, float B) AiPortrait(float r, float g, float b) =>
        AiLook(r, g, b, contrast: 0.20f, saturation: 0.02f, temperature: 0.10f, tint: 0.02f,
            fade: 0.03f, shadowLift: 0.04f, highlightRolloff: 0.14f,
            shadowR: 0.03f, shadowG: 0.02f, shadowB: 0.01f,
            highlightR: 0.05f, highlightG: 0.03f, highlightB: 0.01f);

    private static (float R, float G, float B) AiLandscape(float r, float g, float b) =>
        AiLook(r, g, b, contrast: 0.42f, saturation: 0.24f, temperature: -0.03f, tint: 0f,
            fade: 0f, shadowLift: 0.05f, highlightRolloff: 0.12f,
            shadowR: 0f, shadowG: 0.04f, shadowB: 0.06f,
            highlightR: 0.04f, highlightG: 0.02f, highlightB: 0f);

    private static (float R, float G, float B) AiCinematic(float r, float g, float b) =>
        AiLook(r, g, b, contrast: 0.45f, saturation: 0.08f, temperature: 0f, tint: 0f,
            fade: 0.10f, shadowLift: 0.04f, highlightRolloff: 0.10f,
            shadowR: 0f, shadowG: 0.09f, shadowB: 0.12f,
            highlightR: 0.14f, highlightG: 0.06f, highlightB: 0f);

    private static (float R, float G, float B) AiFilm(float r, float g, float b) =>
        AiLook(r, g, b, contrast: 0.22f, saturation: -0.10f, temperature: 0.08f, tint: 0.02f,
            fade: 0.18f, shadowLift: 0.06f, highlightRolloff: 0.12f,
            shadowR: 0.02f, shadowG: 0.06f, shadowB: 0.03f,
            highlightR: 0.10f, highlightG: 0.07f, highlightB: 0.02f);

    private static (float R, float G, float B) AiVivid(float r, float g, float b) =>
        AiLook(r, g, b, contrast: 0.50f, saturation: 0.30f, temperature: 0.02f, tint: 0f,
            fade: 0f, shadowLift: 0.02f, highlightRolloff: 0.08f,
            shadowR: 0f, shadowG: 0f, shadowB: 0f,
            highlightR: 0.06f, highlightG: 0.02f, highlightB: 0f);

    private static (float R, float G, float B) AiNight(float r, float g, float b) =>
        AiLook(r, g, b, contrast: 0.25f, saturation: 0.10f, temperature: -0.08f, tint: 0f,
            fade: 0.02f, shadowLift: 0.10f, highlightRolloff: 0.18f,
            shadowR: 0f, shadowG: 0.03f, shadowB: 0.08f,
            highlightR: 0.09f, highlightG: 0.05f, highlightB: 0.01f);

    /// <summary>
    /// AI 相机风格的电脑强化版：在手机底色上加大对比/饱和/分离色调，
    /// 并保留高光收束与暗部提亮，避免“滤镜感”变成死白或死黑。
    /// </summary>
    private static (float R, float G, float B) AiLook(
        float r,
        float g,
        float b,
        float contrast,
        float saturation,
        float temperature,
        float tint,
        float fade,
        float shadowLift,
        float highlightRolloff,
        float shadowR,
        float shadowG,
        float shadowB,
        float highlightR,
        float highlightG,
        float highlightB)
    {
        float luma = Luma(r, g, b);
        float shadow = SmoothStep(1f - luma);
        float highlight = SmoothStep(luma);

        // 对比曲线，强度明显高于手机底色
        float curve = Math.Clamp(contrast, 0f, 0.8f);
        r = Mix(r, SCurve(r), curve);
        g = Mix(g, SCurve(g), curve);
        b = Mix(b, SCurve(b), curve);

        // 白平衡
        r = ColorMath.Clamp01(r * (1f + 0.12f * temperature + 0.03f * tint));
        g = ColorMath.Clamp01(g * (1f - 0.04f * tint));
        b = ColorMath.Clamp01(b * (1f - 0.12f * temperature + 0.03f * tint));

        // 饱和度
        float sat = Math.Clamp(1f + saturation, 0f, 2.2f);
        r = ColorMath.Clamp01(luma + (r - luma) * sat);
        g = ColorMath.Clamp01(luma + (g - luma) * sat);
        b = ColorMath.Clamp01(luma + (b - luma) * sat);

        // 暗部提亮与高光收束
        r = ColorMath.Clamp01(r + shadowLift * shadow * 0.5f - highlightRolloff * highlight * 0.10f);
        g = ColorMath.Clamp01(g + shadowLift * shadow * 0.5f - highlightRolloff * highlight * 0.10f);
        b = ColorMath.Clamp01(b + shadowLift * shadow * 0.5f - highlightRolloff * highlight * 0.10f);

        // 褪色：抬黑位，保留白位
        float lift = Math.Clamp(fade, 0f, 1f) * 0.16f;
        r = ColorMath.Clamp01(lift + r * (1f - lift * 0.55f));
        g = ColorMath.Clamp01(lift + g * (1f - lift * 0.55f));
        b = ColorMath.Clamp01(lift + b * (1f - lift * 0.55f));

        // 分离色调
        r = ColorMath.Clamp01(r + shadowR * shadow + highlightR * highlight);
        g = ColorMath.Clamp01(g + shadowG * shadow + highlightG * highlight);
        b = ColorMath.Clamp01(b + shadowB * shadow + highlightB * highlight);
        return (r, g, b);
    }

    private static float Mix(float a, float b, float t) => a + (b - a) * Math.Clamp(t, 0f, 1f);

    private static float Luma(float r, float g, float b) => 0.2126f * r + 0.7152f * g + 0.0722f * b;

    private static float SCurve(float value)
    {
        // 平滑 S 曲线：保留端点、增强中间调对比；与纯 smoothstep 混合避免过度压缩
        float x = Math.Clamp(value, 0f, 1f);
        float smooth = x * x * (3f - 2f * x);
        return x * 0.7f + smooth * 0.3f;
    }

    private static float SmoothStep(float value)
    {
        float x = Math.Clamp(value, 0f, 1f);
        return x * x * (3f - 2f * x);
    }
}
