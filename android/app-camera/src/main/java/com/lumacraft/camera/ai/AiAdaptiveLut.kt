package com.lumacraft.camera.ai

import com.lumacraft.shared.lut.Lut3D
import kotlin.math.pow
import kotlin.math.roundToInt

/**
 * AI 动态 LUT 生成器（纯 Kotlin，无 Android 依赖，可直接 JVM 单测）。
 *
 * 与固定 LUT 的区别：同一个 [AiLook] 在不同画面下会生成不同的 LUT。
 * 输入是 [SceneAnalyzer] 统计出的亮度、对比度、饱和度、暖色/天空/肤色占比，
 * 输出 33³ 的 [Lut3D]：
 *
 * 1. 曝光：按场景目标中灰（人像 0.48、夜景 0.40、文档 0.60）动态补偿，限制 ±0.7 EV；
 * 2. 对比：画面发灰时补 S 曲线，硬光高对比时收敛；人像/文档自动降低强度；
 * 3. 白平衡：暖色占比远高于天空蓝时轻微降温，日落/美食保留暖调；
 * 4. 阴影提亮与高光收束：按暗部/亮部占比动态调整；
 * 5. 饱和度 + 分离色调 + 风格底色（[AiLook]）；
 * 6. 肤色保护：肤色像素的饱和度/色温/分离色调变化自动收敛。
 *
 * 预览端约 1.2 秒重建一次；拍摄后端用成片自身统计重建，因此 `_AI` 副本
 * 不是预览 LUT 的简单复用，而是按每一张照片重新计算。
 */
object AiAdaptiveLut {

    const val PRESET_SIZE = 33

    /** 通道曲线分辨率；1024 项足以覆盖 8-bit 输入，构建时只算一次。 */
    private const val CURVE_SIZE = 1024

    /** 无统计时的中性值：用于 LUT 选中瞬间与统计失败兜底，避免极端曝光。 */
    val NEUTRAL_STATS = SceneStats(
        meanLuma = 0.50f,
        meanSaturation = 0.25f,
        contrast = 0.18f,
        warmRatio = 0.20f,
        greenRatio = 0.15f,
        skyRatio = 0.12f,
        skinRatio = 0f,
        brightRatio = 0.08f,
        darkRatio = 0.12f,
        highLumaRatio = 0.45f,
        hueHistogram = IntArray(SceneAnalyzer.HUE_BINS)
    )

    /** 一帧/一张照片的动态调色参数（全部由统计量推导）。 */
    data class Tuning(
        val exposureEv: Float,
        val contrast: Float,
        val saturation: Float,
        val temperature: Float,
        val tint: Float,
        val shadowLift: Float,
        val highlightRolloff: Float,
        val fade: Float,
        val shadowTint: FloatArray?,
        val highlightTint: FloatArray?,
        val skinProtection: Float
    )

    /**
     * 生成风格 + 场景自适应的 3D LUT。纯 CPU 计算约数十毫秒，
     * 调用方应放在后台线程。
     */
    fun build(
        look: AiLook,
        stats: SceneStats = NEUTRAL_STATS,
        scene: SceneType = SceneType.OTHER,
        quality: ImageQualityScores? = null
    ): Lut3D {
        val tuning = tune(look, stats, scene, quality)
        val curve = buildChannelCurve(tuning)
        val size = PRESET_SIZE
        val denominator = (size - 1).toFloat()
        val data = FloatArray(size * size * size * 3)
        val out = FloatArray(3)
        var index = 0
        // 与 shared Lut3D 的索引约定一致：红通道变化最快。
        for (b in 0 until size) {
            val bv = b / denominator
            for (g in 0 until size) {
                val gv = g / denominator
                for (r in 0 until size) {
                    applyPixel(tuning, curve, r / denominator, gv, bv, out)
                    data[index++] = out[0]
                    data[index++] = out[1]
                    data[index++] = out[2]
                }
            }
        }
        return Lut3D(size, data)
    }

    /** 由统计量推导动态参数；[scene] 只影响目标亮度与保护强度。 */
    fun tune(
        look: AiLook,
        stats: SceneStats,
        scene: SceneType,
        quality: ImageQualityScores? = null
    ): Tuning {
        val safeLuma = stats.meanLuma.coerceIn(0f, 1f)
        val targetLuma = when (scene) {
            SceneType.PORTRAIT -> 0.48f
            SceneType.FOOD -> 0.50f
            SceneType.LANDSCAPE -> 0.47f
            SceneType.SUNSET -> 0.45f
            SceneType.NIGHT -> 0.40f
            SceneType.DOCUMENT -> 0.60f
            SceneType.OTHER -> 0.48f
        }
        val exposureEv = (look.baseExposureEv + (targetLuma - safeLuma) * 1.6f)
            .coerceIn(-0.70f, 0.70f)

        val contrastAdaptive = when {
            stats.contrast < 0.10f -> 0.06f
            stats.contrast < 0.16f -> 0.03f
            stats.contrast > 0.30f -> -0.04f
            stats.contrast > 0.24f -> -0.02f
            else -> 0f
        }
        val contrastCap = when (scene) {
            SceneType.PORTRAIT -> 0.26f
            SceneType.DOCUMENT -> 0.35f
            else -> 0.50f
        }
        val contrast = (look.contrast + contrastAdaptive).coerceIn(0f, contrastCap)

        val saturationAdaptive = when {
            stats.meanSaturation < 0.12f -> 1.10f
            stats.meanSaturation > 0.45f -> 0.90f
            else -> 1f
        }
        var saturation = look.saturation * saturationAdaptive
        if (scene == SceneType.PORTRAIT) saturation *= 0.98f
        // 画面里肤色面积越大，越收敛饱和度，避免“关公脸”。
        if (stats.skinRatio > 0.15f) saturation *= 0.97f
        saturation = saturation.coerceIn(0.60f, 1.60f)

        val warmth = stats.warmRatio - stats.skyRatio
        var temperature = look.temperature
        if (scene != SceneType.SUNSET && scene != SceneType.FOOD && warmth > 0.25f) {
            temperature -= 0.05f * ((warmth - 0.25f) * 4f).coerceIn(0f, 1f)
        }
        if (scene == SceneType.NIGHT) temperature -= 0.04f
        temperature = temperature.coerceIn(-0.40f, 0.40f)

        val tint = look.tint.coerceIn(-0.25f, 0.25f)

        val shadowLift = (
            look.shadowLift +
                if (stats.darkRatio > 0.50f) 0.03f else 0f +
                if (scene == SceneType.NIGHT) 0.04f else 0f
            ).coerceIn(0f, 0.24f)

        val highlightRolloff = (
            look.highlightRolloff +
                if (stats.brightRatio > 0.12f) 0.06f else 0f -
                if (scene == SceneType.DOCUMENT) 0.06f else 0f
            ).coerceIn(0.02f, 0.50f)

        val fade = (look.fade + if (stats.contrast > 0.32f) 0.02f else 0f)
            .coerceIn(0f, 0.28f)

        val skinProtection = if (stats.skinRatio > 0.08f) {
            maxOf(look.skinProtection, 0.50f)
        } else {
            look.skinProtection.coerceIn(0f, 1f)
        }

        // 端侧 NIMA 小模型辅助：技术分低说明噪声/模糊/曝光风险高，少加对比、略提暗部；
        // 审美分低时补一点对比与饱和，审美分高时收敛，避免把好画面调过头。
        var finalContrast = contrast
        var finalSaturation = saturation
        var finalShadowLift = shadowLift
        if (quality != null) {
            val aesthetic = ((quality.aesthetic - 1f) / 9f).coerceIn(0f, 1f)
            val technical = ((quality.technical - 1f) / 9f).coerceIn(0f, 1f)
            finalContrast = (finalContrast + (0.5f - aesthetic) * 0.08f)
                .coerceIn(0f, contrastCap)
            finalSaturation = (finalSaturation * (1f + (0.5f - aesthetic) * 0.12f))
                .coerceIn(0.60f, 1.60f)
            finalShadowLift = (finalShadowLift + (0.5f - technical) * 0.05f)
                .coerceIn(0f, 0.24f)
        }

        return Tuning(
            exposureEv = exposureEv,
            contrast = finalContrast,
            saturation = finalSaturation,
            temperature = temperature,
            tint = tint,
            shadowLift = finalShadowLift,
            highlightRolloff = highlightRolloff,
            fade = fade,
            shadowTint = look.shadowTint,
            highlightTint = look.highlightTint,
            skinProtection = skinProtection
        )
    }

    /**
     * 预计算通道曲线：曝光 → S 曲线 → 阴影提亮 → 高光收束 → 褪色。
     * 之后每个 LUT 格点只需查表 + 饱和度/分离色调/色温，构建成本可控。
     */
    private fun buildChannelCurve(tuning: Tuning): FloatArray {
        val gain = 2f.pow(tuning.exposureEv)
        return FloatArray(CURVE_SIZE) { index ->
            var y = ((index / (CURVE_SIZE - 1f)) * gain).coerceIn(0f, 1f)
            if (tuning.contrast > 0.0001f) {
                val smooth = y * y * (3f - 2f * y)
                y += tuning.contrast * (smooth - y)
            }
            if (tuning.shadowLift > 0.0001f) {
                y = 1f - (1f - y).pow(1f + tuning.shadowLift)
            }
            if (tuning.highlightRolloff > 0.0001f) {
                y /= 1f + tuning.highlightRolloff * y * (1f - y)
            }
            if (tuning.fade > 0.0001f) {
                y = y * (1f - tuning.fade) + 0.5f * tuning.fade
            }
            y.coerceIn(0f, 1f)
        }
    }

    private fun applyPixel(
        tuning: Tuning,
        curve: FloatArray,
        sourceR: Float,
        sourceG: Float,
        sourceB: Float,
        out: FloatArray
    ) {
        var r = curve[curveIndex(sourceR)]
        var g = curve[curveIndex(sourceG)]
        var b = curve[curveIndex(sourceB)]
        var luma = luminance(r, g, b)

        // 肤色保护：肤色像素的饱和度/色温/分离色调按保护强度收敛。
        val skin = if (tuning.skinProtection > 0.001f &&
            SceneAnalyzer.isSkinPixel(sourceR, sourceG, sourceB, saturationOf(sourceR, sourceG, sourceB))
        ) {
            tuning.skinProtection
        } else {
            0f
        }
        val saturation = 1f + (tuning.saturation - 1f) * (1f - skin)
        r = luma + (r - luma) * saturation
        g = luma + (g - luma) * saturation
        b = luma + (b - luma) * saturation
        luma = luminance(r, g, b)

        // 分离色调：阴影/高光按亮度的平方加权，避免中间调被大面积染色。
        val shadowWeight = (1f - luma) * (1f - luma)
        val highlightWeight = luma * luma
        val tintScale = 0.24f * (1f - 0.6f * skin)
        tuning.shadowTint?.let { tint ->
            r += tint[0] * shadowWeight * tintScale
            g += tint[1] * shadowWeight * tintScale
            b += tint[2] * shadowWeight * tintScale
        }
        tuning.highlightTint?.let { tint ->
            r += tint[0] * highlightWeight * tintScale
            g += tint[1] * highlightWeight * tintScale
            b += tint[2] * highlightWeight * tintScale
        }

        // 色温/色调：暗部权重更高，模拟白平衡偏移。
        val warm = tuning.temperature * (1f - 0.65f * skin) * (0.10f + 0.16f * (1f - luma))
        r += warm
        b -= warm
        val tint = tuning.tint * (1f - 0.65f * skin)
        g += tint * 0.10f
        r -= tint * 0.05f
        b -= tint * 0.05f

        out[0] = r.coerceIn(0f, 1f)
        out[1] = g.coerceIn(0f, 1f)
        out[2] = b.coerceIn(0f, 1f)
    }

    private fun curveIndex(value: Float): Int =
        (value.coerceIn(0f, 1f) * (CURVE_SIZE - 1)).roundToInt().coerceIn(0, CURVE_SIZE - 1)

    private fun luminance(r: Float, g: Float, b: Float): Float =
        0.2126f * r + 0.7152f * g + 0.0722f * b

    private fun saturationOf(r: Float, g: Float, b: Float): Float {
        val maxChannel = maxOf(r, g, b)
        val minChannel = minOf(r, g, b)
        return if (maxChannel > 0f) (maxChannel - minChannel) / maxChannel else 0f
    }
}
