using LumaCraft.Core.Lut;

namespace LumaCraft.Core.Grading;

/// <summary>
/// 大师场景预设：把专业拍摄/调色教程里的场景参数映射到调色页状态。
///
/// 参考思路（不复制任何第三方 LUT 或课程素材）：
/// - 大疆 Pocket 3 / Action 5 Pro 社区常用的 7 类场景（自然光人像、室内、暖色美食、
///   冷白皮、清透韩系、车内自拍、室外冷调风景）的曝光/白平衡/高光/阴影/饱和度取向；
/// - 影视飓风一级调色流程：先校正曝光与白平衡，再对比度/饱和度，最后套风格 LUT 并微调。
///
/// 所有数值都归一化到界面滑杆范围；应用预设只覆盖主调色、高光/阴影/清晰度、锐化与
/// LUT，保留用户已调的色轮、曲线与局部节点，方便继续做二级调色。
/// </summary>
public sealed record SceneLookPreset(
    string Id,
    string DisplayName,
    string Description,
    float Exposure,
    float Contrast,
    float Highlights,
    float Shadows,
    float Saturation,
    float Temperature,
    float Tint,
    float Clarity,
    float Sharpen,
    string Lut,
    float LutStrength)
{
    /// <summary>把场景参数写入现有调色状态；色轮、曲线、局部调整保持不变。</summary>
    public GradeState Apply(GradeState current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return current with
        {
            Primaries = current.Primaries with
            {
                Exposure = Exposure,
                Contrast = Contrast,
                Saturation = Saturation,
                Temperature = Temperature,
                Tint = Tint
            },
            Adjustments = current.Adjustments with
            {
                Highlights = Highlights,
                Shadows = Shadows,
                Clarity = Clarity
            },
            Sharpen = Sharpen,
            Lut = Lut,
            LutStrength = LutStrength
        };
    }
}

/// <summary>内置大师场景配方。名称均为功能描述，不复制第三方付费预设名称。</summary>
public static class SceneLookPresets
{
    public static IReadOnlyList<SceneLookPreset> All { get; } =
    [
        new(
            "natural-portrait", "自然光人像",
            "大疆自然光人像取向：轻提曝光与阴影，保留肤色，轻微暖调",
            Exposure: 0.3f, Contrast: 0.07f, Highlights: 0.06f, Shadows: 0.17f,
            Saturation: 0.05f, Temperature: -0.02f, Tint: 0.02f,
            Clarity: 0.10f, Sharpen: 0.2f,
            Lut: "ai-natural", LutStrength: 0.35f),

        new(
            "indoor", "室内自然人像",
            "室内 4600K 取向：提暗部、降清晰度，避免室内硬光与噪点被放大",
            Exposure: 0f, Contrast: 0.02f, Highlights: 0f, Shadows: 0.08f,
            Saturation: 0.02f, Temperature: 0.04f, Tint: 0f,
            Clarity: -0.05f, Sharpen: 0f,
            Lut: "ai-natural", LutStrength: 0.30f),

        new(
            "warm-food", "暖色美食",
            "暖色食物取向：曝光 +0.7、5600–6000K 暖调，强化食物质感与颜色",
            Exposure: 0.7f, Contrast: 0.10f, Highlights: -0.05f, Shadows: 0.08f,
            Saturation: 0.18f, Temperature: 0.16f, Tint: 0.03f,
            Clarity: 0.08f, Sharpen: 0.15f,
            Lut: "ai-vivid", LutStrength: 0.40f),

        new(
            "cool-portrait", "冷白皮人像",
            "冷白皮取向：4700K、轻提曝光与阴影，降低清晰度保护皮肤",
            Exposure: 0.3f, Contrast: 0.02f, Highlights: 0.05f, Shadows: 0.12f,
            Saturation: 0.04f, Temperature: -0.10f, Tint: -0.02f,
            Clarity: -0.08f, Sharpen: 0f,
            Lut: "ai-portrait", LutStrength: 0.35f),

        new(
            "korean-clear", "清透韩系",
            "清透韩系取向：曝光 +0.7、压高光、提阴影，低清晰度柔化皮肤",
            Exposure: 0.7f, Contrast: -0.05f, Highlights: -0.15f, Shadows: 0.20f,
            Saturation: 0.08f, Temperature: -0.03f, Tint: 0.02f,
            Clarity: -0.15f, Sharpen: 0.05f,
            Lut: "ai-natural", LutStrength: 0.30f),

        new(
            "car-selfie", "车内自拍",
            "车内 4600K 取向：提暗部、降锐度与清晰度，弱化车窗反光和噪点",
            Exposure: 0.3f, Contrast: 0.02f, Highlights: 0f, Shadows: 0.12f,
            Saturation: 0.04f, Temperature: 0.05f, Tint: 0.02f,
            Clarity: -0.12f, Sharpen: -0.2f,
            Lut: "ai-portrait", LutStrength: 0.30f),

        new(
            "outdoor-cool", "室外冷调风景",
            "室外冷调取向：压高光、提暗部、冷白平衡，强化天空与植被层次",
            Exposure: 0.3f, Contrast: 0.18f, Highlights: -0.18f, Shadows: 0.10f,
            Saturation: 0.14f, Temperature: -0.12f, Tint: 0f,
            Clarity: 0.20f, Sharpen: 0.3f,
            Lut: "ai-landscape", LutStrength: 0.45f)
    ];

    public static SceneLookPreset? Find(string? nameOrId)
    {
        if (string.IsNullOrWhiteSpace(nameOrId))
        {
            return null;
        }

        string trimmed = nameOrId.Trim();
        return All.FirstOrDefault(preset =>
            string.Equals(preset.DisplayName, trimmed, StringComparison.CurrentCultureIgnoreCase) ||
            string.Equals(preset.Id, trimmed, StringComparison.OrdinalIgnoreCase));
    }
}
