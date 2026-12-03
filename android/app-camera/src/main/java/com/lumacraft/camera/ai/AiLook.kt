package com.lumacraft.camera.ai

/**
 * AI 相机风格（相机 LUT 条「AI 智能」分类）。
 *
 * 1.3.0 起 AI 不再是一个设置开关，而是 LUT 里的一组可选风格：
 * 选中后实时分析取景画面（场景识别），并按画面亮度/对比度/饱和度/色温动态生成 LUT；
 * 拍摄时用成片自身的统计重新生成同一风格的 LUT，生成 `_AI` 副本（原图始终保留）。
 *
 * 每个风格只定义「底色」参数；曝光、对比、白平衡、阴影/高光等由
 * [AiAdaptiveLut] 根据每一帧/每一张照片的实际统计动态调整，避免死参数。
 *
 * @property presetId LUT 预设 id（写入拍摄元数据，可被相册/工作流识别）
 * @property displayName LUT 条显示名
 * @property description 风格说明
 * @property baseExposureEv 风格基础曝光（EV），叠加在场景自动曝光之上
 * @property contrast 基础对比度（0..0.3 的 S 曲线强度）
 * @property saturation 基础饱和度倍率
 * @property temperature 基础色温偏移（正数偏暖）
 * @property tint 色调偏移（正数偏品红）
 * @property shadowLift 基础阴影提亮
 * @property highlightRolloff 基础高光收束
 * @property fade 基础褪色
 * @property shadowTint 阴影分离色调（RGB 方向，null 表示不染色）
 * @property highlightTint 高光分离色调
 * @property skinProtection 肤色保护强度（0..1）
 * @property denoiseScale 拍摄后降噪倍率
 * @property sharpenScale 拍摄后锐化倍率
 * @property clarityScale 拍摄后清晰度倍率
 */
enum class AiLook(
    val presetId: String,
    val displayName: String,
    val description: String,
    val baseExposureEv: Float,
    val contrast: Float,
    val saturation: Float,
    val temperature: Float,
    val tint: Float,
    val shadowLift: Float,
    val highlightRolloff: Float,
    val fade: Float,
    val shadowTint: FloatArray?,
    val highlightTint: FloatArray?,
    val skinProtection: Float,
    val denoiseScale: Float,
    val sharpenScale: Float,
    val clarityScale: Float
) {
    /** 自然：只做画面需要的微调，尽量看不出“滤镜”。 */
    NATURAL(
        "ai-natural", "AI 自然", "按画面亮度/对比/色彩自动微调，保留真实观感",
        baseExposureEv = 0f, contrast = 0.10f, saturation = 1.04f,
        temperature = 0.02f, tint = 0f, shadowLift = 0.03f,
        highlightRolloff = 0.16f, fade = 0.01f,
        shadowTint = null, highlightTint = null, skinProtection = 0.55f,
        denoiseScale = 1f, sharpenScale = 1f, clarityScale = 1f
    ),

    /** 人像：柔和高光、暖肤色、低清晰度，保护皮肤纹理。 */
    PORTRAIT(
        "ai-portrait", "AI 人像", "柔和高光与暖肤色，自动保护皮肤质感",
        baseExposureEv = -0.02f, contrast = 0.07f, saturation = 1.02f,
        temperature = 0.10f, tint = 0.02f, shadowLift = 0.04f,
        highlightRolloff = 0.24f, fade = 0.02f,
        shadowTint = floatArrayOf(0.30f, 0.18f, 0.10f),
        highlightTint = floatArrayOf(0.35f, 0.22f, 0.12f),
        skinProtection = 0.75f,
        denoiseScale = 1.05f, sharpenScale = 0.82f, clarityScale = 0.55f
    ),

    /** 风光：压高光、提暗部、强化自然饱和度与层次。 */
    LANDSCAPE(
        "ai-landscape", "AI 风光", "压高光提暗部，强化天空与植被的层次",
        baseExposureEv = 0.02f, contrast = 0.16f, saturation = 1.12f,
        temperature = -0.02f, tint = 0f, shadowLift = 0.06f,
        highlightRolloff = 0.24f, fade = 0f,
        shadowTint = floatArrayOf(0.02f, 0.16f, 0.20f),
        highlightTint = floatArrayOf(0.16f, 0.10f, 0.02f),
        skinProtection = 0f,
        denoiseScale = 1f, sharpenScale = 1.12f, clarityScale = 1.35f
    ),

    /** 电影：青橙分离、轻度褪色，兼顾城市与人物。 */
    CINEMATIC(
        "ai-cinematic", "AI 电影", "青橙分离与轻褪色，电影级冷暖对比",
        baseExposureEv = 0f, contrast = 0.18f, saturation = 1.02f,
        temperature = 0f, tint = 0f, shadowLift = 0.05f,
        highlightRolloff = 0.18f, fade = 0.05f,
        shadowTint = floatArrayOf(0.0f, 0.38f, 0.45f),
        highlightTint = floatArrayOf(0.55f, 0.28f, 0.08f),
        skinProtection = 0.35f,
        denoiseScale = 1f, sharpenScale = 1f, clarityScale = 1.1f
    ),

    /** 胶片：低饱和、暖高光、轻微绿阴影与褪色。 */
    FILM(
        "ai-film", "AI 胶片", "低饱和暖调与轻微褪色，胶片般的柔和层次",
        baseExposureEv = 0f, contrast = 0.08f, saturation = 0.94f,
        temperature = 0.12f, tint = 0.02f, shadowLift = 0.06f,
        highlightRolloff = 0.18f, fade = 0.12f,
        shadowTint = floatArrayOf(0.10f, 0.28f, 0.16f),
        highlightTint = floatArrayOf(0.45f, 0.32f, 0.14f),
        skinProtection = 0.45f,
        denoiseScale = 1f, sharpenScale = 0.95f, clarityScale = 0.85f
    ),

    /** 鲜艳：高饱和高对比，适合社交媒体直出。 */
    VIVID(
        "ai-vivid", "AI 鲜艳", "高饱和高对比，适合社交平台直接分享",
        baseExposureEv = 0.01f, contrast = 0.15f, saturation = 1.22f,
        temperature = 0.03f, tint = 0f, shadowLift = 0.03f,
        highlightRolloff = 0.20f, fade = 0f,
        shadowTint = null,
        highlightTint = floatArrayOf(0.30f, 0.16f, 0.04f),
        skinProtection = 0.35f,
        denoiseScale = 1f, sharpenScale = 1.08f, clarityScale = 1.1f
    ),

    /** 夜景：提暗部、稳高光、冷调夜景氛围，降噪优先。 */
    NIGHT(
        "ai-night", "AI 夜景", "提亮暗部与抑制噪点，保留夜景灯光氛围",
        baseExposureEv = 0.06f, contrast = 0.10f, saturation = 1.06f,
        temperature = -0.10f, tint = 0f, shadowLift = 0.10f,
        highlightRolloff = 0.26f, fade = 0.02f,
        shadowTint = floatArrayOf(0.02f, 0.10f, 0.30f),
        highlightTint = floatArrayOf(0.35f, 0.25f, 0.08f),
        skinProtection = 0.25f,
        denoiseScale = 1.25f, sharpenScale = 0.85f, clarityScale = 0.75f
    );

    val isAi: Boolean get() = true

    companion object {
        fun fromPresetId(id: String?): AiLook? {
            val normalized = id?.trim()?.takeIf { it.isNotEmpty() } ?: return null
            return entries.firstOrNull {
                it.presetId == normalized || it.presetId == normalized.substringAfterLast(':')
            }
        }
    }
}
