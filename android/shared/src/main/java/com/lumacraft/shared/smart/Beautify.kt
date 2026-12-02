package com.lumacraft.shared.smart

import com.lumacraft.shared.color.ColorMath
import java.util.concurrent.CancellationException
import kotlin.math.max
import kotlin.math.min

/**
 * 人像美化参数。
 *
 * 全部强度按 0..1 归一化；[strength] 是总开关强度（0 = 完全不处理），
 * [smoothing] / [brighten] / [warm] 是三个分项（内部再乘总强度）。
 * 默认值刻意保守，避免“塑料脸”；UI 应默认关闭或低强度，由用户主动开启。
 */
data class BeautifyOptions(
    val enabled: Boolean = true,
    /** 总强度 0..1；0 时直接返回原像素，保证可做“关闭”开关。 */
    val strength: Float = 0.6f,
    /** 柔肤平滑强度 0..1。 */
    val smoothing: Float = 0.6f,
    /** 肤色提亮强度 0..1。 */
    val brighten: Float = 0.15f,
    /** 暖肤强度 0..1。 */
    val warm: Float = 0.15f,
    /** 盒式模糊半径（像素），1..[MAX_BLUR_RADIUS]；实际半径还会受图像尺寸限制。 */
    val blurRadius: Int = 2
) {
    /** 清洗非法值：NaN/Inf 归零，越界钳制，半径限制在安全范围。 */
    fun sanitized(): BeautifyOptions = BeautifyOptions(
        enabled = enabled,
        strength = clamp01(strength),
        smoothing = clamp01(smoothing),
        brighten = clamp01(brighten),
        warm = clamp01(warm),
        blurRadius = blurRadius.coerceIn(1, MAX_BLUR_RADIUS)
    )

    /** 是否完全不需要处理（调用方可据此跳过像素烘焙）。 */
    val isIdentity: Boolean
        get() = !enabled || strength <= 0f ||
            (smoothing <= 0f && brighten <= 0f && warm <= 0f)

    companion object {
        /** 模糊半径上限：更大的核在手机全分辨率上收益有限，反而拖慢处理。 */
        const val MAX_BLUR_RADIUS = 8

        private fun clamp01(value: Float): Float = when {
            value.isNaN() -> 0f
            value <= 0f -> 0f
            value >= 1f -> 1f
            else -> value
        }
    }
}

/**
 * 轻量人像美化：YCbCr 肤色软掩膜 + 盒式模糊混合 + 提亮/暖肤。
 *
 * 实现要点：
 * - 只对肤色区域生效，非肤色像素逐字节保持不变，避免整张图“发灰”；
 * - 平滑使用可分离盒式模糊（先行后列、滑动窗口），复杂度 O(像素数)，只额外保留
 *   2r+1 行模糊数据与 3 个列和数组，12MP 原图也不会一次性复制整图；
 * - 输出行在垂直窗口凑齐后立即写回原数组，无需第二份全尺寸像素数组；
 * - 每 [CANCEL_CHECK_ROWS] 行检查一次取消回调，协程取消时抛 [CancellationException]；
 * - 全链路 float + 钳制，NaN/越界输入不会污染输出；alpha 原样保留。
 *
 * 已知限制：没有做人脸检测，亮肤色背景/木质暖色可能被误判为肤色；这是端侧轻量启发式，
 * 与文档中“不做换脸/不改变五官结构”的边界一致。
 */
object Beautify {

    /** 每处理多少行检查一次取消。 */
    private const val CANCEL_CHECK_ROWS = 16

    /**
     * 对 ARGB_8888 像素数组原地美化并返回同一数组。
     *
     * @param isCancelled 取消回调；长任务（全分辨率烘焙）应传入协程取消状态。
     * @throws IllegalArgumentException 宽高非法或像素数量不匹配。
     * @throws CancellationException 取消回调返回 true。
     */
    fun applyToPixels(
        pixels: IntArray,
        width: Int,
        height: Int,
        options: BeautifyOptions = BeautifyOptions(),
        isCancelled: (() -> Boolean)? = null
    ): IntArray {
        require(width > 0 && height > 0) { "宽高必须大于 0：${width}x$height" }
        require(pixels.size == width * height) {
            "像素数量 ${pixels.size} 与尺寸 ${width}x$height 不匹配"
        }
        val safe = options.sanitized()
        if (!safe.enabled || safe.strength <= 0f) return pixels
        if (isCancelled != null && isCancelled()) {
            throw CancellationException("美化处理已取消")
        }

        val totalStrength = safe.strength
        val smoothing = safe.smoothing * totalStrength
        val brighten = safe.brighten * totalStrength
        val warm = safe.warm * totalStrength
        if (smoothing <= 1e-4f && brighten <= 1e-4f && warm <= 1e-4f) return pixels

        val radius = min(safe.blurRadius.coerceIn(1, BeautifyOptions.MAX_BLUR_RADIUS), max(1, min(width, height) / 2))
        val hasBlur = smoothing > 1e-4f
        if (!hasBlur) {
            // 只做提亮/暖肤时无需模糊缓冲，逐行处理即可。
            for (y in 0 until height) {
                if (y % CANCEL_CHECK_ROWS == 0 && isCancelled != null && isCancelled()) {
                    throw CancellationException("美化处理已取消")
                }
                val rowStart = y * width
                for (x in 0 until width) {
                    applyToneOnly(pixels, rowStart + x, brighten, warm)
                }
            }
            return pixels
        }

        val window = radius * 2 + 1
        // ring 只保留最近 window 行的水平模糊结果；scratch 与旧槽位交换复用，避免每行分配。
        val ring = Array(window) { IntArray(width) }
        val sumR = IntArray(width)
        val sumG = IntArray(width)
        val sumB = IntArray(width)
        var scratch = IntArray(width)

        horizontalBlurRow(pixels, width, 0, radius, scratch)
        val firstOld = ring[0]
        ring[0] = scratch
        scratch = firstOld
        // 初始窗口：顶部边界把第 0 行重复 window 次（等价于坐标钳制）。
        repeat(window) { addRow(ring[0], sumR, sumG, sumB) }

        for (y in 1 until height) {
            if (y % CANCEL_CHECK_ROWS == 0 && isCancelled != null && isCancelled()) {
                throw CancellationException("美化处理已取消")
            }
            horizontalBlurRow(pixels, width, y, radius, scratch)
            val slot = y % window
            val old = ring[slot]
            if (y >= window) {
                // 旧槽位恰好是即将移出窗口的第 y-window 行。
                subtractRow(old, sumR, sumG, sumB)
            } else {
                // 顶部边界：钳制后移出的是第 0 行的重复副本。
                subtractRow(ring[0], sumR, sumG, sumB)
            }
            addRow(scratch, sumR, sumG, sumB)
            ring[slot] = scratch
            scratch = old
            val center = y - radius
            if (center >= 0) {
                emitBlurredRow(
                    pixels, width, center, sumR, sumG, sumB, window,
                    smoothing, brighten, warm
                )
            }
        }

        // 底部边界：用最后一行重复补齐垂直窗口，输出剩余的 radius 行。
        val lastRow = ring[(height - 1) % window]
        for (step in 1..radius) {
            if (isCancelled != null && isCancelled()) {
                throw CancellationException("美化处理已取消")
            }
            val y = height - 1 + step
            val slot = y % window
            if (y >= window) {
                subtractRow(ring[slot], sumR, sumG, sumB)
            } else {
                subtractRow(ring[0], sumR, sumG, sumB)
            }
            addRow(lastRow, sumR, sumG, sumB)
            ring[slot] = lastRow
            val center = y - radius
            if (center in 0 until height) {
                emitBlurredRow(
                    pixels, width, center, sumR, sumG, sumB, window,
                    smoothing, brighten, warm
                )
            }
        }
        return pixels
    }

    /** 只应用提亮/暖肤（无模糊）；非肤色像素直接跳过。 */
    private fun applyToneOnly(
        pixels: IntArray,
        index: Int,
        brighten: Float,
        warm: Float
    ) {
        val color = pixels[index]
        val r = ((color ushr 16) and 0xFF) / 255f
        val g = ((color ushr 8) and 0xFF) / 255f
        val b = (color and 0xFF) / 255f
        val mask = SkinToneDetector.mask(r, g, b)
        if (mask <= 0.001f) return
        var outR = r
        var outG = g
        var outB = b
        if (brighten > 0f) {
            // 向白点抬升而不是直接加常数，避免肤色高光死白。
            val lift = brighten * mask * 0.5f
            outR += (1f - outR) * lift
            outG += (1f - outG) * lift
            outB += (1f - outB) * lift
        }
        if (warm > 0f) {
            outR += warm * mask * 0.10f
            outG += warm * mask * 0.02f
            outB -= warm * mask * 0.10f
        }
        val alpha = (color ushr 24) and 0xFF
        pixels[index] = ColorMath.packArgb(alpha, outR, outG, outB)
    }

    /** 把垂直窗口的平均颜色与原始肤色像素混合，再叠加提亮/暖肤。 */
    private fun emitBlurredRow(
        pixels: IntArray,
        width: Int,
        center: Int,
        sumR: IntArray,
        sumG: IntArray,
        sumB: IntArray,
        window: Int,
        smoothing: Float,
        brighten: Float,
        warm: Float
    ) {
        val rowStart = center * width
        val invWindow = 1f / window
        for (x in 0 until width) {
            val index = rowStart + x
            val color = pixels[index]
            val r = ((color ushr 16) and 0xFF) / 255f
            val g = ((color ushr 8) and 0xFF) / 255f
            val b = (color and 0xFF) / 255f
            val mask = SkinToneDetector.mask(r, g, b)
            if (mask <= 0.001f) continue

            val blurMix = smoothing * mask
            var outR = r
            var outG = g
            var outB = b
            if (blurMix > 0f) {
                val blurR = sumR[x] * invWindow / 255f
                val blurG = sumG[x] * invWindow / 255f
                val blurB = sumB[x] * invWindow / 255f
                outR += (blurR - outR) * blurMix
                outG += (blurG - outG) * blurMix
                outB += (blurB - outB) * blurMix
            }
            if (brighten > 0f) {
                val lift = brighten * mask * 0.5f
                outR += (1f - outR) * lift
                outG += (1f - outG) * lift
                outB += (1f - outB) * lift
            }
            if (warm > 0f) {
                outR += warm * mask * 0.10f
                outG += warm * mask * 0.02f
                outB -= warm * mask * 0.10f
            }
            val alpha = (color ushr 24) and 0xFF
            pixels[index] = ColorMath.packArgb(alpha, outR, outG, outB)
        }
    }

    /** 单行水平盒式模糊（边界坐标钳制），输出打包为 8 位 RGB 的 Int 数组。 */
    private fun horizontalBlurRow(
        pixels: IntArray,
        width: Int,
        y: Int,
        radius: Int,
        out: IntArray
    ) {
        val rowStart = y * width
        val window = radius * 2 + 1
        var sumR = 0
        var sumG = 0
        var sumB = 0
        for (offset in -radius..radius) {
            val color = pixels[rowStart + offset.coerceIn(0, width - 1)]
            sumR += (color ushr 16) and 0xFF
            sumG += (color ushr 8) and 0xFF
            sumB += color and 0xFF
        }
        for (x in 0 until width) {
            out[x] = ((sumR / window) shl 16) or ((sumG / window) shl 8) or (sumB / window)
            val addColor = pixels[rowStart + (x + radius + 1).coerceIn(0, width - 1)]
            val subColor = pixels[rowStart + (x - radius).coerceIn(0, width - 1)]
            sumR += ((addColor ushr 16) and 0xFF) - ((subColor ushr 16) and 0xFF)
            sumG += ((addColor ushr 8) and 0xFF) - ((subColor ushr 8) and 0xFF)
            sumB += (addColor and 0xFF) - (subColor and 0xFF)
        }
    }

    private fun addRow(row: IntArray, sumR: IntArray, sumG: IntArray, sumB: IntArray) {
        for (x in row.indices) {
            val color = row[x]
            sumR[x] += (color ushr 16) and 0xFF
            sumG[x] += (color ushr 8) and 0xFF
            sumB[x] += color and 0xFF
        }
    }

    private fun subtractRow(row: IntArray, sumR: IntArray, sumG: IntArray, sumB: IntArray) {
        for (x in row.indices) {
            val color = row[x]
            sumR[x] -= (color ushr 16) and 0xFF
            sumG[x] -= (color ushr 8) and 0xFF
            sumB[x] -= color and 0xFF
        }
    }
}

/**
 * YCbCr 肤色检测（与自动调色分析共用同一阈值，保证“人像场景”判定与美化掩膜一致）。
 *
 * 阈值来自常见人脸肤色经验范围：Cb 77..127、Cr 133..173、Y ≥ 45；边缘用 smoothstep 羽化，
 * 避免肤色掩膜在边界出现生硬色块。输入 RGB 为 0..255 整数；[mask] 接受 0..1 归一化值。
 */
object SkinToneDetector {

    const val CB_MIN = 77f
    const val CB_MAX = 127f
    const val CR_MIN = 133f
    const val CR_MAX = 173f
    const val MIN_LUMA = 45f

    private const val CB_FEATHER = 8f
    private const val CR_FEATHER = 10f
    private const val LUMA_FADE_LOW = 30f
    private const val LUMA_FADE_HIGH = 60f

    /** 归一化 RGB（0..1）→ 0..1 肤色掩膜。 */
    fun mask(r: Float, g: Float, b: Float): Float {
        if (!r.isFinite() || !g.isFinite() || !b.isFinite()) return 0f
        return mask8(
            (r * 255f).toInt().coerceIn(0, 255),
            (g * 255f).toInt().coerceIn(0, 255),
            (b * 255f).toInt().coerceIn(0, 255)
        )
    }

    /** 8 位 RGB → 0..1 肤色掩膜。 */
    fun mask8(r: Int, g: Int, b: Int): Float {
        val rf = r.coerceIn(0, 255).toFloat()
        val gf = g.coerceIn(0, 255).toFloat()
        val bf = b.coerceIn(0, 255).toFloat()
        val y = 0.299f * rf + 0.587f * gf + 0.114f * bf
        val cb = 128f - 0.168736f * rf - 0.331264f * gf + 0.5f * bf
        val cr = 128f + 0.5f * rf - 0.418688f * gf - 0.081312f * bf
        val cbScore = bandMask(cb, CB_MIN, CB_MAX, CB_FEATHER)
        val crScore = bandMask(cr, CR_MIN, CR_MAX, CR_FEATHER)
        val lumaScore = ColorMath.smoothStep(LUMA_FADE_LOW, LUMA_FADE_HIGH, y)
        return minOf(cbScore, crScore, lumaScore)
    }

    fun isSkin(r: Int, g: Int, b: Int): Boolean = mask8(r, g, b) >= 0.5f

    private fun bandMask(value: Float, low: Float, high: Float, feather: Float): Float {
        val enter = ColorMath.smoothStep(low, low + feather, value)
        val exit = 1f - ColorMath.smoothStep(high - feather, high, value)
        return minOf(enter, exit)
    }
}
