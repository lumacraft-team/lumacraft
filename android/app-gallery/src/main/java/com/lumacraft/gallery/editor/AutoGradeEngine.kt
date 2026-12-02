package com.lumacraft.gallery.editor

import android.graphics.Bitmap
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.sqrt

/**
 * 端侧「小 AI」自动调色建议（启发式，不宣称大模型）。
 *
 * 分析降采样图的直方图分位、裁切、对比度、饱和度、色偏与肤色占比，
 * 结合风格规则给出 3 条建议（名称/理由/置信度/参数）。不读取原图上传，
 * 全部在本机完成。
 */
data class AutoGradeSuggestion(
    val styleId: String,
    val name: String,
    val reason: String,
    val confidence: Float,
    val adjustments: AdjustmentSettings,
    val lutId: String? = null
)

object AutoGradeEngine {

    private const val MAX_SAMPLES = 200_000

    suspend fun analyze(bitmap: Bitmap): List<AutoGradeSuggestion> =
        withContext(Dispatchers.Default) {
            if (bitmap.isRecycled || bitmap.width <= 0 || bitmap.height <= 0) return@withContext emptyList()
            val stats = computeStats(bitmap) ?: return@withContext emptyList()

            val exposure = ((0.5f - stats.medianLuma) * 1.4f).coerceIn(-0.7f, 0.9f)
            val shadowLift = if (stats.p5 < 0.08f) 20f else 9f
            val highlightPull = if (stats.highClip > 0.08f) -22f else -8f

            val candidates = ArrayList<Pair<Float, AutoGradeSuggestion>>(6)

            val naturalScore = 0.55f +
                (if (stats.contrast < 0.16f) 0.20f else 0f) +
                (if (stats.highClip + stats.lowClip > 0.12f) 0.10f else 0f)
            candidates.add(
                naturalScore to AutoGradeSuggestion(
                    styleId = "natural",
                    name = "自然通透",
                    reason = "中位亮度 ${(stats.medianLuma * 100).toInt()}%，" +
                        "对比度 ${(stats.contrast * 100).toInt()}%；提亮暗部并压回高光，保留自然色彩",
                    confidence = 0f,
                    adjustments = AdjustmentSettings(
                        exposure = exposure.coerceIn(-0.4f, 0.5f),
                        contrast = 8f,
                        highlights = highlightPull,
                        shadows = max(shadowLift, 10f),
                        saturation = 3f,
                        vibrance = 12f,
                        clarity = 6f
                    )
                )
            )

            val portraitScore = 0.20f + stats.skinRatio * 3.6f +
                (if (stats.medianLuma in 0.35f..0.75f) 0.12f else 0f)
            candidates.add(
                portraitScore to AutoGradeSuggestion(
                    styleId = "portrait",
                    name = "人像柔和",
                    reason = "肤色区域约 ${(stats.skinRatio * 100).toInt()}%；降低对比、柔化高光，肤色更干净",
                    confidence = 0f,
                    adjustments = AdjustmentSettings(
                        exposure = 0.10f,
                        contrast = -4f,
                        highlights = -12f,
                        shadows = 14f,
                        temperature = 7f,
                        saturation = -4f,
                        vibrance = 8f
                    ),
                    lutId = "portrait-soft"
                )
            )

            val landscapeScore = 0.30f +
                (if (stats.saturation > 0.22f) 0.22f else 0f) +
                stats.greenRatio * 0.8f +
                (if (stats.contrast > 0.2f) 0.10f else 0f)
            candidates.add(
                landscapeScore to AutoGradeSuggestion(
                    styleId = "landscape",
                    name = "风光鲜明",
                    reason = "饱和度 ${(stats.saturation * 100).toInt()}%，绿色占比 ${(stats.greenRatio * 100).toInt()}%；增强层次与色彩",
                    confidence = 0f,
                    adjustments = AdjustmentSettings(
                        exposure = exposure.coerceIn(-0.3f, 0.4f),
                        contrast = 14f,
                        highlights = -10f,
                        shadows = 8f,
                        saturation = 10f,
                        vibrance = 20f,
                        clarity = 16f
                    ),
                    lutId = "vivid-land"
                )
            )

            val nightScore = 0.18f +
                (if (stats.medianLuma < 0.32f) 0.62f else 0f) +
                (if (stats.highClip > 0.15f) 0.08f else 0f)
            candidates.add(
                nightScore to AutoGradeSuggestion(
                    styleId = "night",
                    name = "夜景增强",
                    reason = "画面偏暗（中位亮度 ${(stats.medianLuma * 100).toInt()}%）；提亮阴影并抑制高光溢出",
                    confidence = 0f,
                    adjustments = AdjustmentSettings(
                        exposure = max(exposure, 0.22f).coerceAtMost(0.8f),
                        contrast = 8f,
                        highlights = -16f,
                        shadows = 26f,
                        temperature = -5f,
                        vibrance = 10f
                    ),
                    lutId = "blue-night"
                )
            )

            val cast = max(abs(stats.castR), abs(stats.castB))
            val cinemaScore = 0.32f +
                (if (cast > 0.035f) 0.20f else 0f) +
                (stats.contrast * 0.4f)
            candidates.add(
                cinemaScore to AutoGradeSuggestion(
                    styleId = "cinema",
                    name = "电影青橙",
                    reason = "画面存在轻微色偏与明暗层次，适合青橙电影调",
                    confidence = 0f,
                    adjustments = AdjustmentSettings(
                        contrast = 12f,
                        highlights = -8f,
                        shadows = 6f,
                        saturation = -6f,
                        temperature = 6f,
                        vignette = 10f
                    ),
                    lutId = "teal-orange"
                )
            )

            val filmScore = 0.40f + (if (stats.saturation < 0.18f) 0.12f else 0f)
            candidates.add(
                filmScore to AutoGradeSuggestion(
                    styleId = "film",
                    name = "胶片质感",
                    reason = "中等对比与柔和色彩；降低饱和度并加入暖调颗粒，模拟胶片",
                    confidence = 0f,
                    adjustments = AdjustmentSettings(
                        contrast = 5f,
                        highlights = -6f,
                        shadows = 10f,
                        temperature = 6f,
                        saturation = -8f,
                        grain = 8f
                    ),
                    lutId = "film"
                )
            )

            candidates.sortByDescending { it.first }
            candidates.take(3).map { (score, suggestion) ->
                val confidence = (0.45f + (score.coerceIn(0f, 1.6f) / 2.4f))
                    .coerceIn(0.40f, 0.96f)
                suggestion.copy(confidence = confidence)
            }
        }

    private data class ImageStats(
        val p5: Float,
        val medianLuma: Float,
        val p95: Float,
        val highClip: Float,
        val lowClip: Float,
        val contrast: Float,
        val saturation: Float,
        val skinRatio: Float,
        val greenRatio: Float,
        val castR: Float,
        val castB: Float
    )

    private fun computeStats(bitmap: Bitmap): ImageStats? {
        val width = bitmap.width
        val height = bitmap.height
        if (width < 9 || height < 8) return null
        val totalPixels = width.toLong() * height
        val step = max(1, sqrt(totalPixels.toDouble() / MAX_SAMPLES).toInt())

        val histogram = IntArray(256)
        var count = 0L
        var sumLuma = 0.0
        var sumLumaSquares = 0.0
        var sumSaturation = 0.0
        var sumR = 0.0
        var sumG = 0.0
        var sumB = 0.0
        var skinCount = 0L
        var greenCount = 0L
        var highClipCount = 0L
        var lowClipCount = 0L

        var y = 0
        while (y < height) {
            var x = 0
            while (x < width) {
                val color = bitmap.getPixel(x, y)
                val r = (color ushr 16) and 0xFF
                val g = (color ushr 8) and 0xFF
                val b = color and 0xFF
                val luma = (0.2126f * r + 0.7152f * g + 0.0722f * b) / 255f
                val bin = (luma * 255f).toInt().coerceIn(0, 255)
                histogram[bin]++
                sumLuma += luma
                sumLumaSquares += luma.toDouble() * luma
                val maxChannel = max(r, max(g, b))
                val minChannel = min(r, min(g, b))
                sumSaturation += if (maxChannel <= 0) 0.0 else {
                    (maxChannel - minChannel).toDouble() / maxChannel
                }
                sumR += r
                sumG += g
                sumB += b
                if (luma >= 0.98f) highClipCount++
                if (luma <= 0.02f) lowClipCount++
                if (isSkin(r, g, b)) skinCount++
                if (g > r * 1.15f && g > b * 1.15f) greenCount++
                count++
                x += step
            }
            y += step
        }
        if (count == 0L) return null

        val mean = sumLuma / count
        val variance = (sumLumaSquares / count - mean * mean).coerceAtLeast(0.0)
        val meanR = (sumR / count / 255.0).toFloat()
        val meanG = (sumG / count / 255.0).toFloat()
        val meanB = (sumB / count / 255.0).toFloat()
        val neutral = (meanR + meanG + meanB) / 3f

        return ImageStats(
            p5 = percentile(histogram, count, 0.05f),
            medianLuma = percentile(histogram, count, 0.50f),
            p95 = percentile(histogram, count, 0.95f),
            highClip = highClipCount.toFloat() / count,
            lowClip = lowClipCount.toFloat() / count,
            contrast = sqrt(variance).toFloat(),
            saturation = (sumSaturation / count).toFloat(),
            skinRatio = skinCount.toFloat() / count,
            greenRatio = greenCount.toFloat() / count,
            castR = meanR - neutral,
            castB = meanB - neutral
        )
    }

    private fun percentile(histogram: IntArray, total: Long, fraction: Float): Float {
        if (total <= 0L) return 0f
        val target = (total * fraction.coerceIn(0f, 1f)).toLong()
        var cumulative = 0L
        for (index in histogram.indices) {
            cumulative += histogram[index]
            if (cumulative >= target) {
                return index / 255f
            }
        }
        return 1f
    }

    private fun isSkin(r: Int, g: Int, b: Int): Boolean {
        val cb = 128f - 0.168736f * r - 0.331264f * g + 0.5f * b
        val cr = 128f + 0.5f * r - 0.418688f * g - 0.081312f * b
        val luma = 0.299f * r + 0.587f * g + 0.114f * b
        return luma >= 45f && cb in 77f..127f && cr in 133f..173f
    }
}
