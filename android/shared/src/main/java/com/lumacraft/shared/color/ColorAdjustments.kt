package com.lumacraft.shared.color

import java.util.concurrent.CancellationException
import kotlin.math.pow

/**
 * 专业调色参数（全局）。
 *
 * 数值范围约定（构造后由 [sanitized] 统一钳制，UI 可直接把滑杆值传进来）：
 * - [exposure] -5..5（EV）；
 * - [contrast] / [highlights] / [shadows] / [temperature] / [tint] /
 *   [saturation] / [vibrance] / [clarity] / [vignette] 均为 -1..1；
 * - [grain] 0..1；
 * - [pivot] 0.05..0.95，对比度轴心。
 *
 * 边界说明：首版按 sRGB/Rec.709 近似处理，不做 HDR/P3/色彩管理，不承诺与商业软件逐像素一致。
 */
data class ColorAdjustments(
    val exposure: Float = 0f,
    val contrast: Float = 0f,
    val highlights: Float = 0f,
    val shadows: Float = 0f,
    val temperature: Float = 0f,
    val tint: Float = 0f,
    val saturation: Float = 0f,
    val vibrance: Float = 0f,
    val clarity: Float = 0f,
    val vignette: Float = 0f,
    val grain: Float = 0f,
    val pivot: Float = 0.5f
) {

    /** 钳制到合法范围；NaN/Inf 回退到中性值。 */
    fun sanitized(): ColorAdjustments = ColorAdjustments(
        exposure = finite(exposure, 0f).coerceIn(-5f, 5f),
        contrast = finite(contrast, 0f).coerceIn(-1f, 1f),
        highlights = finite(highlights, 0f).coerceIn(-1f, 1f),
        shadows = finite(shadows, 0f).coerceIn(-1f, 1f),
        temperature = finite(temperature, 0f).coerceIn(-1f, 1f),
        tint = finite(tint, 0f).coerceIn(-1f, 1f),
        saturation = finite(saturation, 0f).coerceIn(-1f, 1f),
        vibrance = finite(vibrance, 0f).coerceIn(-1f, 1f),
        clarity = finite(clarity, 0f).coerceIn(-1f, 1f),
        vignette = finite(vignette, 0f).coerceIn(-1f, 1f),
        grain = finite(grain, 0f).coerceIn(0f, 1f),
        pivot = finite(pivot, 0.5f).coerceIn(0.05f, 0.95f)
    )

    /** 是否所有调整均为中性（pivot 只在 contrast 非零时有意义）。 */
    fun isIdentity(): Boolean =
        exposure == 0f && contrast == 0f && highlights == 0f && shadows == 0f &&
            temperature == 0f && tint == 0f && saturation == 0f && vibrance == 0f &&
            clarity == 0f && vignette == 0f && grain == 0f

    private fun finite(value: Float, fallback: Float): Float =
        if (value.isFinite()) value else fallback

    companion object {

        /** 每处理多少行检查一次取消，兼顾响应速度与循环开销。 */
        private const val CANCEL_CHECK_ROWS = 32

        /**
         * 对 ARGB_8888 像素数组原地应用全局调色，并返回同一个数组。
         *
         * 处理顺序：白平衡 → 曝光 → 阴影/高光 → 对比度 → 饱和度/自然饱和度 → 曲线 →
         * 清晰度 → 暗角 → 颗粒。顺序是产品约定，修改时需同步更新文档与测试。
         *
         * @param width/height 用于暗角坐标与邻域清晰度；必须与 pixels.size 严格匹配。
         * @param curves RGB/亮度曲线，可为 null；恒等曲线会自动跳过。
         * @param isCancelled 取消检查回调；长任务（全分辨率烘焙）应传入并在返回 true 时抛
         *   [CancellationException]，由协程取消机制统一处理。
         * @throws IllegalArgumentException 尺寸非法或像素数量不匹配。
         * @throws CancellationException 取消回调返回 true。
         */
        fun applyToPixels(
            pixels: IntArray,
            width: Int,
            height: Int,
            adjustments: ColorAdjustments,
            curves: CurveSet? = null,
            isCancelled: (() -> Boolean)? = null
        ): IntArray {
            require(width > 0 && height > 0) { "宽高必须大于 0：${width}x$height" }
            require(pixels.size == width * height) {
                "像素数量 ${pixels.size} 与尺寸 ${width}x$height 不匹配"
            }
            val safe = adjustments.sanitized()
            val curveLuts = if (curves != null && !curves.isIdentity()) curves.buildLuts() else null
            if (safe.isIdentity() && curveLuts == null) return pixels

            val exposureFactor = 2f.pow(safe.exposure)
            val wbR = (1f + 0.22f * safe.temperature) * (1f + 0.05f * safe.tint)
            val wbG = 1f - 0.15f * safe.tint
            val wbB = (1f - 0.22f * safe.temperature) * (1f + 0.05f * safe.tint)
            val contrastFactor = if (safe.contrast >= 0f) {
                1f + safe.contrast
            } else {
                1f + safe.contrast * 0.8f
            }
            val pivot = safe.pivot
            val clarity = safe.clarity
            val useClarity = clarity != 0f
            val vignette = safe.vignette
            val grain = safe.grain

            // 清晰度只额外保留两行原始像素：上一行与当前行。相比复制整张图，12MP 下节省约 48MB。
            val rowA: IntArray? = if (useClarity) IntArray(width) else null
            val rowB: IntArray? = if (useClarity) IntArray(width) else null
            var currentRow: IntArray? = rowA
            var previousRow: IntArray? = rowB
            var hasPrevious = false

            val curveOut = if (curveLuts != null) FloatArray(3) else null

            for (y in 0 until height) {
                if ((y % CANCEL_CHECK_ROWS) == 0 && isCancelled != null && isCancelled()) {
                    throw CancellationException("调色处理已取消")
                }
                val rowStart = y * width
                if (useClarity) {
                    val row = currentRow!!
                    for (x in 0 until width) row[x] = pixels[rowStart + x]
                }

                for (x in 0 until width) {
                    val index = rowStart + x
                    val color = if (useClarity) currentRow!![x] else pixels[index]
                    val alpha = (color ushr 24) and 0xFF
                    var r = ((color ushr 16) and 0xFF) * (1f / 255f)
                    var g = ((color ushr 8) and 0xFF) * (1f / 255f)
                    var b = (color and 0xFF) * (1f / 255f)

                    // 白平衡 + 曝光：亮度按倍率放大，超出范围直接钳制（首版不做高光恢复）。
                    r = ColorMath.clamp01(r * wbR * exposureFactor)
                    g = ColorMath.clamp01(g * wbG * exposureFactor)
                    b = ColorMath.clamp01(b * wbB * exposureFactor)

                    var luma = ColorMath.luma(r, g, b)
                    if (safe.shadows != 0f) {
                        val mask = (1f - luma).let { it * it }
                        val delta = safe.shadows * 0.35f * mask
                        r += delta * (1f - r)
                        g += delta * (1f - g)
                        b += delta * (1f - b)
                    }
                    if (safe.highlights != 0f) {
                        val mask = luma * luma
                        val factor = 1f + safe.highlights * 0.5f * mask
                        r *= factor
                        g *= factor
                        b *= factor
                    }
                    r = ColorMath.clamp01(r)
                    g = ColorMath.clamp01(g)
                    b = ColorMath.clamp01(b)

                    r = (r - pivot) * contrastFactor + pivot
                    g = (g - pivot) * contrastFactor + pivot
                    b = (b - pivot) * contrastFactor + pivot
                    r = ColorMath.clamp01(r)
                    g = ColorMath.clamp01(g)
                    b = ColorMath.clamp01(b)

                    if (safe.saturation != 0f || safe.vibrance != 0f) {
                        luma = ColorMath.luma(r, g, b)
                        val maxC = maxOf(r, g, b)
                        val minC = minOf(r, g, b)
                        val chroma = (maxC - minC).coerceIn(0f, 1f)
                        val satFactor = (1f + safe.saturation + safe.vibrance * (1f - chroma) * 0.5f)
                            .coerceIn(0f, 2.5f)
                        r = ColorMath.clamp01(luma + (r - luma) * satFactor)
                        g = ColorMath.clamp01(luma + (g - luma) * satFactor)
                        b = ColorMath.clamp01(luma + (b - luma) * satFactor)
                    }

                    if (curveLuts != null && curveOut != null) {
                        curveLuts.applyToRgb(r, g, b, curveOut)
                        r = curveOut[0]
                        g = curveOut[1]
                        b = curveOut[2]
                    }

                    if (useClarity) {
                        // 邻域使用原始像素（上一行/当前行副本/下一行未处理），避免已写回结果污染梯度。
                        luma = ColorMath.luma(r, g, b)
                        var sum = 0f
                        var count = 0
                        for (dy in -1..1) {
                            for (dx in -1..1) {
                                val sample = neighborColor(
                                    pixels, width, height, previousRow, currentRow!!, x, y, dx, dy
                                )
                                sum += colorLuma(sample)
                                count++
                            }
                        }
                        val average = if (count == 0) luma else sum / count
                        val detail = (luma - average) * clarity * 0.8f
                        r += detail
                        g += detail
                        b += detail
                    }

                    if (vignette != 0f) {
                        val radius = ColorMath.normalizedRadius(x, y, width, height)
                        val mask = ColorMath.smoothStep(0.55f, 1f, radius)
                        val factor = 1f + vignette * 0.6f * mask
                        r *= factor
                        g *= factor
                        b *= factor
                    }

                    if (grain > 0f) {
                        val noise = ColorMath.hashNoise(x, y) * grain * 0.08f
                        r += noise
                        g += noise
                        b += noise
                    }

                    pixels[index] = ColorMath.packArgb(alpha, r, g, b)
                }

                if (useClarity) {
                    // 交换两行缓冲：当前行变成下一轮的“上一行”。
                    val temp = currentRow
                    currentRow = previousRow
                    previousRow = temp
                    hasPrevious = true
                }
            }
            // hasPrevious 仅用于说明缓冲语义；编译器可能提示未使用，保留以备后续扩展邻域。
            check(!useClarity || hasPrevious)
            return pixels
        }

        private fun colorLuma(color: Int): Float {
            val r = ((color ushr 16) and 0xFF) * (1f / 255f)
            val g = ((color ushr 8) and 0xFF) * (1f / 255f)
            val b = (color and 0xFF) * (1f / 255f)
            return ColorMath.luma(r, g, b)
        }

        private fun neighborColor(
            pixels: IntArray,
            width: Int,
            height: Int,
            previousRow: IntArray?,
            currentRow: IntArray,
            x: Int,
            y: Int,
            dx: Int,
            dy: Int
        ): Int {
            val nx = (x + dx).coerceIn(0, width - 1)
            val ny = (y + dy).coerceIn(0, height - 1)
            return when {
                ny < y -> previousRow?.get(nx) ?: pixels[ny * width + nx]
                ny == y -> currentRow[nx]
                else -> pixels[ny * width + nx]
            }
        }
    }
}
