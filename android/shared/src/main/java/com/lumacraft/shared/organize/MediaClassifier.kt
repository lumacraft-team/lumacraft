package com.lumacraft.shared.organize

import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.sqrt

/** 媒体分类结果。 */
enum class MediaCategory {
    VIDEO,
    SCREENSHOT,
    DOCUMENT,
    PHOTO
}

/**
 * 图像统计特征。均由 ARGB 像素廉价计算，不引入任何端侧模型。
 * 默认值 -1 表示"未知"，不参与文档判定。
 */
data class ImageStats(
    val meanLuma: Float = -1f,
    val highLumaRatio: Float = -1f,
    val meanSaturation: Float = -1f,
    /** 绿色占优像素比例（花鸟/自然启发式）。 */
    val greenRatio: Float = -1f,
    /** 暖色占优像素比例（美食/日落启发式）。 */
    val warmRatio: Float = -1f,
    /** 暗部像素比例（夜景启发式）。 */
    val darkRatio: Float = -1f,
    /** 边缘像素比例（城市/建筑/纹理启发式）。 */
    val edgeDensity: Float = -1f,
    /** Hasler-Süsstrunk 色彩丰富度，越大越鲜艳。 */
    val colorfulness: Float = -1f,
    /** 肤色像素比例（人像辅助判断，非人脸识别）。 */
    val skinRatio: Float = -1f,
    /** 上部天空蓝像素比例（风光/日落启发式）。 */
    val skyRatio: Float = -1f,
    /** 主导色相桶 0..11（每桶 30°）；-1 表示无法判断。 */
    val dominantHue: Int = -1,
    /** 色相多样性 0..1，越大颜色越分散。 */
    val hueDiversity: Float = -1f
) {
    val isValid: Boolean
        get() = meanLuma.isFinite() && highLumaRatio.isFinite() && meanSaturation.isFinite() &&
            meanLuma in 0f..1f && highLumaRatio in 0f..1f && meanSaturation in 0f..1f

    companion object {
        val UNKNOWN = ImageStats()
    }
}

/**
 * 媒体启发式分类：视频 / 截图 / 文档白板 / 普通照片。
 *
 * 首版不依赖神经网络（无 GMS、无 ML Kit），规则均为可解释的启发式：
 * - 截图：路径/相册名含 screenshot，或"屏幕比例 + 明确无相机 EXIF"；
 * - 文档白板：高亮度占比高 + 平均饱和度低；
 * - 其余为普通照片。
 *
 * EXIF 未知（null）时不做截图兜底，避免把 16:9 照片误判为截图。
 */
object MediaClassifier {

    /** 判定文档：平均亮度下限。 */
    const val DOCUMENT_MIN_LUMA = 0.72f

    /** 判定文档：高亮像素（luma ≥ 0.80）占比下限。 */
    const val DOCUMENT_MIN_HIGH_LUMA_RATIO = 0.45f

    /** 判定文档：平均饱和度上限（0..1）。 */
    const val DOCUMENT_MAX_SATURATION = 0.12f

    /** 高亮像素阈值。 */
    const val HIGH_LUMA_THRESHOLD = 0.80f

    /** 统计采样上限：超大图只抽样，降低扫描耗时。 */
    private const val MAX_STATS_SAMPLES = 200_000

    private const val ASPECT_TOLERANCE = 0.05

    /** 常见手机/平板屏幕宽高比（长边/短边）。 */
    private val SCREEN_ASPECT_RATIOS = doubleArrayOf(
        16.0 / 9.0,
        16.0 / 10.0,
        18.0 / 9.0,
        18.5 / 9.0,
        19.0 / 9.0,
        19.5 / 9.0,
        20.0 / 9.0,
        21.0 / 9.0,
        4.0 / 3.0,
        3.0 / 2.0
    )

    fun classify(item: MediaItem, stats: ImageStats? = null): MediaCategory {
        if (item.isVideo) return MediaCategory.VIDEO
        if (isScreenshot(item)) return MediaCategory.SCREENSHOT
        if (isDocument(item, stats)) return MediaCategory.DOCUMENT
        return MediaCategory.PHOTO
    }

    fun isScreenshot(item: MediaItem): Boolean {
        if (item.isVideo) return false
        if (item.hasScreenshotPath) return true
        // 仅当明确没有相机 EXIF 时才用屏幕比例兜底；未知 EXIF 保持保守。
        return item.hasCameraExif == false && matchesScreenAspect(item.width, item.height)
    }

    fun isDocument(item: MediaItem, stats: ImageStats?): Boolean {
        if (item.isVideo || stats == null || !stats.isValid) return false
        return stats.meanLuma >= DOCUMENT_MIN_LUMA &&
            stats.highLumaRatio >= DOCUMENT_MIN_HIGH_LUMA_RATIO &&
            stats.meanSaturation <= DOCUMENT_MAX_SATURATION
    }

    /**
     * 人脸扫描的额外门槛：游戏截图/录屏即使没有 Screenshots 目录，也常满足
     * “屏幕比例 + 没有相机 EXIF”。这类图不参与人物归类，避免游戏角色/CG 被当成人脸。
     * 注意：只影响人物扫描，不影响普通照片相册；EXIF 明确为相机拍摄的图不受影响。
     */
    fun isLikelyScreenOrGameForFace(item: MediaItem): Boolean {
        if (item.isVideo) return true
        if (item.hasScreenshotPath) return true
        return item.hasCameraExif != true && matchesScreenAspect(item.width, item.height)
    }

    /** 宽高比是否接近常见屏幕比例。 */
    fun matchesScreenAspect(width: Int, height: Int): Boolean {
        if (width <= 0 || height <= 0) return false
        val ratio = max(width, height).toDouble() / min(width, height).toDouble()
        return SCREEN_ASPECT_RATIOS.any { abs(ratio - it) <= ASPECT_TOLERANCE }
    }

    /**
     * 从 ARGB 像素计算亮度/饱和度统计。透明像素按 RGB 值参与计算（截图通常不透明），
     * 超大输入按固定步长抽样，保证扫描相册时不会长时间占用 CPU。
     */
    fun computeStats(pixels: IntArray, width: Int = 0, height: Int = 0): ImageStats {
        if (pixels.isEmpty()) return ImageStats.UNKNOWN
        val step = max(1, pixels.size / MAX_STATS_SAMPLES)
        val hasDims = width > 0 && height > 0 && pixels.size >= width * height
        var count = 0
        var lumaSum = 0.0
        var highLumaCount = 0L
        var saturationSum = 0.0
        var greenCount = 0L
        var warmCount = 0L
        var darkCount = 0L
        var skinCount = 0L
        var edgeCount = 0L
        var edgeSamples = 0L
        var skyCount = 0L
        var skySamples = 0L
        var rgSum = 0.0
        var ybSum = 0.0
        var rgSquareSum = 0.0
        var ybSquareSum = 0.0
        val hueBins = IntArray(12)
        var hueSamples = 0
        var index = 0
        while (index < pixels.size) {
            val color = pixels[index]
            val r = ((color ushr 16) and 0xFF) / 255.0
            val g = ((color ushr 8) and 0xFF) / 255.0
            val b = (color and 0xFF) / 255.0
            val luma = 0.2126 * r + 0.7152 * g + 0.0722 * b
            lumaSum += luma
            if (luma >= HIGH_LUMA_THRESHOLD) highLumaCount++
            if (luma < 0.25) darkCount++
            val maxChannel = max(r, max(g, b))
            val minChannel = min(r, min(g, b))
            val saturation = if (maxChannel <= 0.0) 0.0 else (maxChannel - minChannel) / maxChannel
            saturationSum += saturation
            // 场景启发式：绿色/暖色占优；阈值保守，仅用于“实验性”智能相册。
            if (g > 0.18 && g > r * 1.12 && g > b * 1.12) greenCount++
            if (r > 0.25 && r > b * 1.15 && r >= g * 1.02) warmCount++
            if (r > 0.30 && r > g && g >= b &&
                (r - b) > 0.10 && saturation in 0.15..0.72
            ) {
                skinCount++
            }
            val rg = r - g
            val yb = 0.5 * (r + g) - b
            rgSum += rg
            ybSum += yb
            rgSquareSum += rg * rg
            ybSquareSum += yb * yb
            if (saturation > 0.12 && maxChannel > 0.08) {
                val delta = (maxChannel - minChannel).coerceAtLeast(0.0001)
                var hue = when (maxChannel) {
                    r -> 60.0 * (((g - b) / delta) % 6.0)
                    g -> 60.0 * (((b - r) / delta) + 2.0)
                    else -> 60.0 * (((r - g) / delta) + 4.0)
                }
                if (hue < 0) hue += 360.0
                val bin = (hue / 30.0).toInt().coerceIn(0, 11)
                hueBins[bin]++
                hueSamples++
            }
            if (hasDims) {
                val x = index % width
                val y = index / width
                if (y < height / 3) {
                    skySamples++
                    if (b > 0.35 && b > r * 1.05 && b > g * 0.95 && luma > 0.30) {
                        skyCount++
                    }
                }
                val rightIndex = index + step
                if (x + step < width && rightIndex < pixels.size) {
                    val rightColor = pixels[rightIndex]
                    val rr = ((rightColor ushr 16) and 0xFF) / 255.0
                    val rg = ((rightColor ushr 8) and 0xFF) / 255.0
                    val rb = (rightColor and 0xFF) / 255.0
                    val rightLuma = 0.2126 * rr + 0.7152 * rg + 0.0722 * rb
                    if (abs(luma - rightLuma) > 0.12) edgeCount++
                    edgeSamples++
                }
            }
            count++
            index += step
        }
        if (count == 0) return ImageStats.UNKNOWN
        val rgMean = rgSum / count
        val ybMean = ybSum / count
        val rgStd = sqrt(max(0.0, rgSquareSum / count - rgMean * rgMean))
        val ybStd = sqrt(max(0.0, ybSquareSum / count - ybMean * ybMean))
        val colorfulness = sqrt(rgStd * rgStd + ybStd * ybStd) +
            0.3 * sqrt(rgMean * rgMean + ybMean * ybMean)
        var dominantHue = -1
        var maxHueBin = 0
        for (i in hueBins.indices) {
            if (hueBins[i] > maxHueBin) {
                maxHueBin = hueBins[i]
                dominantHue = i
            }
        }
        val hueDiversity = if (hueSamples > 0) {
            1f - maxHueBin.toFloat() / hueSamples
        } else {
            0f
        }
        return ImageStats(
            meanLuma = (lumaSum / count).toFloat(),
            highLumaRatio = (highLumaCount.toDouble() / count).toFloat(),
            meanSaturation = (saturationSum / count).toFloat(),
            greenRatio = (greenCount.toDouble() / count).toFloat(),
            warmRatio = (warmCount.toDouble() / count).toFloat(),
            darkRatio = (darkCount.toDouble() / count).toFloat(),
            edgeDensity = if (edgeSamples > 0) {
                (edgeCount.toDouble() / edgeSamples).toFloat()
            } else {
                0f
            },
            colorfulness = colorfulness.toFloat(),
            skinRatio = (skinCount.toDouble() / count).toFloat(),
            skyRatio = if (skySamples > 0) {
                (skyCount.toDouble() / skySamples).toFloat()
            } else {
                0f
            },
            dominantHue = dominantHue,
            hueDiversity = hueDiversity
        )
    }

    /** 用于重复检测的轻量颜色签名：主导色相/饱和度/亮度打包成 Int。 */
    fun colorSignature(stats: ImageStats): Int {
        if (!stats.isValid) return 0
        val hue = if (stats.dominantHue in 0..11) stats.dominantHue else 0
        val saturation = (stats.meanSaturation.coerceIn(0f, 1f) * 255f).toInt()
        val luma = (stats.meanLuma.coerceIn(0f, 1f) * 255f).toInt()
        return (hue shl 16) or (saturation shl 8) or luma
    }

    /** 颜色签名距离：色相环形差 + 饱和度/亮度差，范围约 0..1。 */
    fun colorDistance(first: Int, second: Int): Float {
        if (first == 0 || second == 0) return 0f
        val hueA = (first ushr 16) and 0x0F
        val hueB = (second ushr 16) and 0x0F
        val hueDelta = abs(hueA - hueB)
        val hueDistance = min(hueDelta, 12 - hueDelta) / 12f
        val satDistance = abs(((first ushr 8) and 0xFF) - ((second ushr 8) and 0xFF)) / 255f
        val lumaDistance = abs((first and 0xFF) - (second and 0xFF)) / 255f
        return hueDistance * 0.5f + satDistance * 0.25f + lumaDistance * 0.25f
    }

    /** 综合质量分：清晰度、曝光、色彩丰富度；用于“保留最佳”排序。 */
    fun qualityScore(stats: ImageStats, sharpness: Float): Float {
        val sharp = if (sharpness.isFinite()) (sharpness / 400f).coerceIn(0f, 1f) else 0f
        val exposure = if (stats.isValid) {
            (1f - abs(stats.meanLuma - 0.5f) * 1.4f).coerceIn(0f, 1f)
        } else {
            0.5f
        }
        val color = if (stats.colorfulness.isFinite()) {
            (stats.colorfulness / 0.18f).coerceIn(0f, 1f)
        } else {
            0f
        }
        return sharp * 0.6f + exposure * 0.3f + color * 0.1f
    }
}
