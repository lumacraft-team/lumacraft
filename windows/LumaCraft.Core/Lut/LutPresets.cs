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
        "cool"
    ];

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
