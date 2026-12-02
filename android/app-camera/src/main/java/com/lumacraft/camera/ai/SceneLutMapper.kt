package com.lumacraft.camera.ai

/**
 * 场景 → 已有相机 LUT 预设的映射。
 *
 * 只返回 [CameraLutCatalog] 中已存在的预设 id（见 [PRESET_IDS]），
 * 不直接依赖 Android 资源，便于 JVM 单测验证映射稳定性。
 *
 * @property presetId CameraLutCatalog 预设 id
 * @property strength 建议的 LUT 强度（0..1），避免自动套用过猛
 */
data class AiLutChoice(
    val presetId: String,
    val strength: Float,
    val scene: SceneType
)

object SceneLutMapper {

    /** 允许 AI 滤镜使用的预设 id 白名单，与 CameraLutCatalog 保持同步。 */
    val PRESET_IDS: Set<String> = setOf(
        "clear",
        "cream",
        "warm-food",
        "forest",
        "coast",
        "sunset",
        "neon",
        "nightfall"
    )

    const val MIN_STRENGTH = 0.5f
    const val MAX_STRENGTH = 0.95f

    /**
     * 为场景选择 LUT。无法可靠分类（[SceneType.OTHER]）时返回 null，
     * 保持用户当前滤镜不变，避免在普通场景里反复切换。
     */
    fun choiceFor(result: SceneResult): AiLutChoice? {
        val scene = result.scene
        val stats = result.stats
        val choice = when (scene) {
            SceneType.PORTRAIT -> AiLutChoice("clear", 0.85f, scene)
            SceneType.FOOD -> AiLutChoice("warm-food", 0.90f, scene)
            SceneType.LANDSCAPE -> if (stats.greenRatio >= stats.skyRatio) {
                AiLutChoice("forest", 0.85f, scene)
            } else {
                AiLutChoice("coast", 0.85f, scene)
            }
            SceneType.SUNSET -> AiLutChoice("sunset", 0.90f, scene)
            SceneType.NIGHT -> if (stats.meanSaturation >= 0.30f &&
                stats.brightRatio >= 0.05f
            ) {
                AiLutChoice("neon", 0.80f, scene)
            } else {
                AiLutChoice("nightfall", 0.85f, scene)
            }
            // 文档偏向干净通透，使用较轻的「清透」避免白纸偏色。
            SceneType.DOCUMENT -> AiLutChoice("clear", 0.72f, scene)
            SceneType.OTHER -> return null
        }
        require(choice.presetId in PRESET_IDS) { "未登记的 AI LUT 预设：${choice.presetId}" }
        return choice.copy(strength = choice.strength.coerceIn(MIN_STRENGTH, MAX_STRENGTH))
    }
}
