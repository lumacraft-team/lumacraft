package com.lumacraft.camera.ai

import kotlin.math.sqrt

/**
 * 取景画面场景分类（纯 Kotlin，无 android.* 依赖，可直接 JVM 单测）。
 *
 * 输入为 GL 预览降采样后的 ARGB 像素，只统计数据特征：
 * - 平均亮度与亮度标准差（对比度）；
 * - 平均饱和度、亮部/暗部占比；
 * - 12 档色相直方图，以及暖色/绿色/天空蓝占比；
 * - YCbCr + RGB 双规则估计的肤色占比。
 *
 * 分类顺序刻意把“文档 → 人像 → 夜景 → 日落 → 美食 → 风光”排在前面，
 * 阈值偏保守，避免在普通室内场景里频繁切换 LUT。
 */
enum class SceneType {
    PORTRAIT,
    FOOD,
    LANDSCAPE,
    SUNSET,
    NIGHT,
    DOCUMENT,
    OTHER
}

/** 一帧预览的统计特征，全部归一到 0..1（色相直方图为计数）。 */
data class SceneStats(
    val meanLuma: Float = 0f,
    val meanSaturation: Float = 0f,
    val contrast: Float = 0f,
    val warmRatio: Float = 0f,
    val greenRatio: Float = 0f,
    val skyRatio: Float = 0f,
    val skinRatio: Float = 0f,
    val brightRatio: Float = 0f,
    val darkRatio: Float = 0f,
    /** 中高亮部占比（luma >= 0.50），用于区分日落与平坦的暖色美食画面。 */
    val highLumaRatio: Float = 0f,
    val hueHistogram: IntArray = IntArray(SceneAnalyzer.HUE_BINS)
)

/** 场景分类结果。confidence 为 0..1 的启发式置信度。 */
data class SceneResult(
    val scene: SceneType,
    val stats: SceneStats,
    val confidence: Float
)

object SceneAnalyzer {

    const val HUE_BINS = 12

    private const val MIN_VALID_PIXELS = 16

    /** 肤色规则（比人脸校验稍宽，因为预览帧包含背景与光照变化）。 */
    private const val SKIN_Y_MIN = 0.18f
    private const val SKIN_Y_MAX = 0.96f
    private const val SKIN_CB_MIN = 0.29f
    private const val SKIN_CB_MAX = 0.54f
    private const val SKIN_CR_MIN = 0.50f
    private const val SKIN_CR_MAX = 0.74f

    /**
     * 分析一帧降采样预览。输入非法时返回 [SceneType.OTHER] 与空统计，不抛异常。
     */
    fun analyze(pixels: IntArray, width: Int, height: Int): SceneResult {
        val count = width * height
        if (width <= 0 || height <= 0 || count < MIN_VALID_PIXELS || pixels.size < count) {
            return SceneResult(SceneType.OTHER, SceneStats(), 0f)
        }
        var lumaSum = 0.0
        var lumaSquareSum = 0.0
        var saturationSum = 0.0
        var warmCount = 0
        var greenCount = 0
        var skyCount = 0
        var skinCount = 0
        var brightCount = 0
        var darkCount = 0
        var highLumaCount = 0
        val hueHistogram = IntArray(HUE_BINS)
        for (index in 0 until count) {
            val color = pixels[index]
            val r = ((color ushr 16) and 0xFF) / 255f
            val g = ((color ushr 8) and 0xFF) / 255f
            val b = (color and 0xFF) / 255f
            val maxChannel = maxOf(r, g, b)
            val minChannel = minOf(r, g, b)
            val delta = maxChannel - minChannel
            val saturation = if (maxChannel > 0f) delta / maxChannel else 0f
            val luma = 0.2126f * r + 0.7152f * g + 0.0722f * b
            lumaSum += luma
            lumaSquareSum += luma.toDouble() * luma
            saturationSum += saturation
            if (luma >= 0.75f) brightCount++
            if (luma <= 0.20f) darkCount++
            if (luma >= 0.50f) highLumaCount++

            val hue = hueDegrees(r, g, b, maxChannel, delta)
            val hueBin = ((hue / 30f).toInt()).coerceIn(0, HUE_BINS - 1)
            hueHistogram[hueBin]++

            val saturatedEnough = saturation >= 0.12f && luma >= 0.10f
            if (saturatedEnough) {
                when {
                    hue < 50f || hue >= 330f -> warmCount++
                    hue in 70f..170f -> greenCount++
                    hue in 180f..260f -> {
                        if (luma >= 0.30f) skyCount++
                    }
                }
            }
            if (isSkinPixel(r, g, b, saturation)) skinCount++
        }
        val invCount = 1f / count
        val meanLuma = lumaSum.toFloat() * invCount
        val variance = (lumaSquareSum.toDouble() * invCount) - meanLuma.toDouble() * meanLuma
        val stats = SceneStats(
            meanLuma = meanLuma.coerceIn(0f, 1f),
            meanSaturation = (saturationSum.toFloat() * invCount).coerceIn(0f, 1f),
            contrast = sqrt(variance.coerceAtLeast(0.0)).toFloat().coerceIn(0f, 1f),
            warmRatio = warmCount * invCount,
            greenRatio = greenCount * invCount,
            skyRatio = skyCount * invCount,
            skinRatio = skinCount * invCount,
            brightRatio = brightCount * invCount,
            darkRatio = darkCount * invCount,
            highLumaRatio = highLumaCount * invCount,
            hueHistogram = hueHistogram
        )
        return classify(stats)
    }

    private fun classify(stats: SceneStats): SceneResult {
        // 文档：高亮、低饱和、有明显文字/边缘造成的对比度，且几乎没有肤色。
        if (stats.meanLuma >= 0.58f && stats.meanSaturation <= 0.16f &&
            stats.brightRatio >= 0.35f && stats.contrast >= 0.06f &&
            stats.skinRatio < 0.08f
        ) {
            return SceneResult(SceneType.DOCUMENT, stats, 0.80f)
        }
        // 人像：肤色占比足够高；预览中出现较大人脸/多人时最容易触发。
        if (stats.skinRatio >= 0.10f && stats.meanLuma >= 0.15f) {
            val confidence = (0.55f + stats.skinRatio * 1.8f).coerceIn(0.55f, 0.92f)
            return SceneResult(SceneType.PORTRAIT, stats, confidence)
        }
        // 夜景：整体很暗，且暗部占比高。
        if (stats.meanLuma <= 0.22f && stats.darkRatio >= 0.45f) {
            return SceneResult(SceneType.NIGHT, stats, 0.78f)
        }
        // 日落：暖色为主、整体有一定亮度，且存在中高亮部与明暗对比（区别于平坦的美食特写）。
        if (stats.warmRatio >= 0.30f && stats.meanSaturation >= 0.25f &&
            stats.meanLuma >= 0.30f && stats.highLumaRatio >= 0.10f &&
            stats.contrast >= 0.10f &&
            stats.skinRatio < 0.12f && stats.greenRatio < 0.20f
        ) {
            return SceneResult(SceneType.SUNSET, stats, 0.76f)
        }
        // 美食：暖色 + 较高饱和 + 中间亮度，通常没有大面积高光。
        if (stats.warmRatio >= 0.30f && stats.meanSaturation >= 0.24f &&
            stats.meanLuma in 0.18f..0.86f && stats.skinRatio < 0.18f
        ) {
            return SceneResult(SceneType.FOOD, stats, 0.72f)
        }
        // 风光：大面积绿色，或明亮的天空蓝；同时没有明显肤色。
        if ((stats.greenRatio >= 0.25f ||
                (stats.skyRatio >= 0.28f && stats.meanLuma >= 0.30f)) &&
            stats.skinRatio < 0.10f
        ) {
            val confidence = if (stats.greenRatio >= 0.25f) 0.74f else 0.70f
            return SceneResult(SceneType.LANDSCAPE, stats, confidence)
        }
        return SceneResult(SceneType.OTHER, stats, 0.35f)
    }

    private fun hueDegrees(
        r: Float,
        g: Float,
        b: Float,
        maxChannel: Float,
        delta: Float
    ): Float {
        if (delta <= 1e-5f) return 0f
        val hue = when (maxChannel) {
            r -> ((g - b) / delta) % 6f
            g -> (b - r) / delta + 2f
            else -> (r - g) / delta + 4f
        } * 60f
        return if (hue < 0f) hue + 360f else if (hue >= 360f) hue - 360f else hue
    }

    /** 肤色判定规则，供 AI 动态 LUT 的肤色保护复用。 */
    fun isSkinPixel(r: Float, g: Float, b: Float, saturation: Float): Boolean {
        if (saturation < 0.06f || saturation > 0.78f) return false
        val y = 0.299f * r + 0.587f * g + 0.114f * b
        if (y < SKIN_Y_MIN || y > SKIN_Y_MAX) return false
        val cb = -0.168736f * r - 0.331264f * g + 0.5f * b + 0.5f
        val cr = 0.5f * r - 0.418688f * g - 0.081312f * b + 0.5f
        return cb in SKIN_CB_MIN..SKIN_CB_MAX && cr in SKIN_CR_MIN..SKIN_CR_MAX
    }
}
