package com.lumacraft.camera.capture

import com.lumacraft.camera.ai.AiLook
import com.lumacraft.camera.ai.SceneType
import kotlin.math.abs
import kotlin.math.pow
import kotlin.math.roundToInt

/**
 * AI 增强（`_AI` 副本）的场景自适应参数与输出曲线。
 *
 * 与 [AutoOptimizerProfile] 的分工：
 * - 后者只依赖 ISO/快门/光圈等物理量，保证 `_AUTO` 的行为可预测；
 * - 本对象额外吃 [SceneType] 与成片统计（p01/p50/p99、饱和度），
 *   为降噪、高光、白平衡、锐化、清晰度、自然饱和度提供场景化微调。
 *
 * 所有公式保持纯 Kotlin、无 Android 依赖，便于 JVM 单测。
 */
data class AiSceneTuning(
    /** 降噪强度倍率（相对 ISO/快门噪声模型）。 */
    val denoiseScale: Float,
    /** 色调曝光附加 EV。 */
    val toneEvBias: Float,
    /** 高光压缩倍率。 */
    val highlightScale: Float,
    /** 灰世界白平衡校正强度（0 保留原色温，>1 更中性）。 */
    val whiteBalanceBlend: Float,
    /** 锐化强度倍率。 */
    val sharpenScale: Float,
    /** 自然饱和度（0..1），只提升低饱和像素。 */
    val vibrance: Float,
    /** 局部对比（清晰度）强度。 */
    val clarity: Float,
    /** 输出 S 曲线对比度（负值降对比）。 */
    val contrast: Float,
    /** 阴影提亮量（0..0.3）。 */
    val shadowLift: Float,
    /** 肤色区域的保护系数：越小越保护（0..1）。 */
    val skinProtection: Float
)

object AiEnhanceProfile {

    /** 输出曲线分辨率。 */
    const val CURVE_SIZE = 256

    /**
     * 场景化参数。数值刻意保守：AI 副本必须比 `_AUTO` 更“好看”，但不能变成重口味滤镜。
     * 文档场景以可读性优先（更强去噪/锐化/对比、几乎不增饱和）；
     * 人像以肤色与柔和高光优先（降锐化、低清晰度、强肤色保护）。
     */
    fun tuningFor(scene: SceneType, look: AiLook? = null): AiSceneTuning =
        applyLook(baseTuningFor(scene), look)

    private fun baseTuningFor(scene: SceneType): AiSceneTuning = when (scene) {
        SceneType.PORTRAIT -> AiSceneTuning(
            denoiseScale = 1.05f,
            toneEvBias = -0.03f,
            highlightScale = 1.0f,
            whiteBalanceBlend = 0.75f,
            sharpenScale = 0.85f,
            vibrance = 0.05f,
            clarity = 0.05f,
            contrast = 0.06f,
            shadowLift = 0.02f,
            skinProtection = 0.45f
        )
        SceneType.FOOD -> AiSceneTuning(
            denoiseScale = 1.0f,
            toneEvBias = 0.02f,
            highlightScale = 1.0f,
            whiteBalanceBlend = 0.65f,
            sharpenScale = 1.05f,
            vibrance = 0.16f,
            clarity = 0.14f,
            contrast = 0.12f,
            shadowLift = 0.03f,
            skinProtection = 0.5f
        )
        SceneType.LANDSCAPE -> AiSceneTuning(
            // 参考大疆无人机的“干净 HDR”观感：压高光、提暗部、保留天空蓝，
            // 提高局部清晰度与自然饱和度，但不把绿色推成荧光色。
            denoiseScale = 1.0f,
            toneEvBias = 0.03f,
            highlightScale = 1.18f,
            whiteBalanceBlend = 0.70f,
            sharpenScale = 1.15f,
            vibrance = 0.22f,
            clarity = 0.30f,
            contrast = 0.18f,
            shadowLift = 0.08f,
            skinProtection = 0.0f
        )
        SceneType.SUNSET -> AiSceneTuning(
            denoiseScale = 1.0f,
            toneEvBias = 0.0f,
            highlightScale = 1.10f,
            // 日落保留暖色，灰世界只做 40% 校正。
            whiteBalanceBlend = 0.40f,
            sharpenScale = 1.0f,
            vibrance = 0.12f,
            clarity = 0.16f,
            contrast = 0.12f,
            shadowLift = 0.04f,
            skinProtection = 0.0f
        )
        SceneType.NIGHT -> AiSceneTuning(
            denoiseScale = 1.30f,
            toneEvBias = 0.12f,
            highlightScale = 1.20f,
            whiteBalanceBlend = 0.75f,
            sharpenScale = 0.80f,
            vibrance = 0.10f,
            clarity = 0.08f,
            contrast = 0.08f,
            shadowLift = 0.10f,
            skinProtection = 0.0f
        )
        SceneType.DOCUMENT -> AiSceneTuning(
            denoiseScale = 0.65f,
            toneEvBias = 0.04f,
            highlightScale = 0.95f,
            whiteBalanceBlend = 1.25f,
            sharpenScale = 1.20f,
            vibrance = 0.0f,
            clarity = 0.28f,
            contrast = 0.22f,
            shadowLift = 0.0f,
            skinProtection = 0.0f
        )
        SceneType.OTHER -> AiSceneTuning(
            denoiseScale = 1.0f,
            toneEvBias = 0.0f,
            highlightScale = 1.0f,
            whiteBalanceBlend = 1.0f,
            sharpenScale = 1.0f,
            vibrance = 0.08f,
            clarity = 0.10f,
            contrast = 0.10f,
            shadowLift = 0.04f,
            skinProtection = 0.0f
        )
    }

    /**
     * AI 智能风格的额外调参：
     * - 降噪/锐化/清晰度按风格倍率调整；
     * - 曝光、对比、阴影、饱和度由 [com.lumacraft.camera.ai.AiAdaptiveLut]
     *   按成片统计动态写入 LUT，这里清零避免重复施加。
     */
    private fun applyLook(base: AiSceneTuning, look: AiLook?): AiSceneTuning {
        if (look == null) return base
        return base.copy(
            denoiseScale = (base.denoiseScale * look.denoiseScale).coerceIn(0.5f, 1.8f),
            toneEvBias = 0f,
            sharpenScale = (base.sharpenScale * look.sharpenScale).coerceIn(0.5f, 1.6f),
            vibrance = 0f,
            clarity = (base.clarity * look.clarityScale).coerceIn(0f, 0.45f),
            contrast = 0f,
            shadowLift = 0f,
            skinProtection = maxOf(base.skinProtection, look.skinProtection)
        )
    }

    /**
     * 根据成片中位亮度自动修正曝光：偏暗提亮、偏亮压暗，限制 ±0.35 EV。
     * 人像/夜景目标略低，文档目标略高；只用于 AI 副本，不影响 _AUTO。
     */
    fun adaptiveExposureBias(p50Srgb: Float, scene: SceneType): Float {
        if (!p50Srgb.isFinite()) return 0f
        val target = when (scene) {
            SceneType.PORTRAIT -> 0.48f
            SceneType.NIGHT -> 0.36f
            SceneType.DOCUMENT -> 0.62f
            else -> 0.46f
        }
        return ((target - p50Srgb.coerceIn(0f, 1f)) * 2f).coerceIn(-0.35f, 0.35f)
    }

    /**
     * 根据直方图跨度自动增减对比度：低对比（发灰）补 S 曲线，高对比（硬光）收一点，
     * 避免每个场景都套同一条曲线。
     */
    fun adaptiveContrast(base: Float, p01: Float, p99: Float): Float {
        val safeP01 = p01.coerceIn(0f, 1f)
        val safeP99 = p99.coerceIn(0f, 1f)
        val range = (safeP99 - safeP01).coerceIn(0f, 1f)
        val adaptive = when {
            range < 0.40f -> 0.08f
            range < 0.55f -> 0.04f
            range > 0.85f -> -0.05f
            range > 0.75f -> -0.02f
            else -> 0f
        }
        return (base + adaptive).coerceIn(-0.25f, 0.35f)
    }

    /**
     * 构建输出端 S 曲线（作用于 sRGB 8-bit 码值）。
     *
     * 顺序：
     * 1. 黑/白点拉伸：`(x - black) / (white - black)`；
     * 2. 阴影提亮：`1 - (1 - y)^(1 + shadowLift)`；
     * 3. 高光收束：`y / (1 + 0.15 * y * (1 - y))`；
     * 4. smoothstep S 曲线：`y + contrast * (y²(3-2y) - y)`。
     *
     * 最后强制单调，避免量化/极端参数产生反转色阶。参数全为 0 且黑/白点为 0/1 时严格恒等。
     */
    fun buildOutputCurve(
        blackPoint: Float,
        whitePoint: Float,
        contrast: Float,
        shadowLift: Float,
        highlightRolloff: Float = 0.15f
    ): IntArray {
        val black = blackPoint.coerceIn(0f, 0.20f)
        val white = whitePoint.coerceIn(black + 0.25f, 1f)
        val safeContrast = contrast.coerceIn(-0.30f, 0.35f)
        val lift = shadowLift.coerceIn(0f, 0.30f)
        val rolloff = highlightRolloff.coerceIn(0f, 0.5f)
        val invRange = 1f / (white - black)
        val curve = IntArray(CURVE_SIZE)
        var previous = 0
        for (index in 0 until CURVE_SIZE) {
            val x = index / (CURVE_SIZE - 1f)
            var y = ((x - black) * invRange).coerceIn(0f, 1f)
            if (lift > 0.0001f) {
                y = 1f - (1f - y).pow(1f + lift)
            }
            if (rolloff > 0.0001f) {
                y /= (1f + rolloff * y * (1f - y))
            }
            if (abs(safeContrast) > 0.0001f) {
                val smooth = y * y * (3f - 2f * y)
                y += safeContrast * (smooth - y)
            }
            val quantized = (y.coerceIn(0f, 1f) * 255f).roundToInt().coerceIn(0, 255)
            val monotonic = maxOf(previous, quantized)
            curve[index] = monotonic
            previous = monotonic
        }
        return curve
    }

    /** 自然饱和度：低饱和像素提升更多，肤色按 [skinProtection] 收缩。 */
    fun vibranceBoost(
        vibrance: Float,
        saturation: Float,
        isSkin: Boolean,
        skinProtection: Float
    ): Float {
        val base = vibrance.coerceIn(0f, 0.5f)
        if (base <= 0.0001f) return 0f
        val sat = saturation.coerceIn(0f, 1f)
        val skinScale = if (isSkin) skinProtection.coerceIn(0f, 1f) else 1f
        return base * skinScale * (1f - sat * 0.7f)
    }
}
