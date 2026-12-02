package com.lumacraft.shared.grading

import com.lumacraft.shared.color.ColorMath
import java.util.concurrent.CancellationException

/**
 * HSL 限定器（Qualifier）：按色相/饱和度/亮度范围生成 0..1 掩膜，用于局部调色。
 *
 * 与 [com.lumacraft.shared.local.LocalAdjustment] 的颜色范围不同，这里面向专业调色：
 * 用户可以自由指定色相中心/半宽、饱和度与亮度的上下界，并分别设置羽化。
 * 每个维度独立平滑后相乘，得到柔和的二维/三维选择区。
 *
 * 近似说明：掩膜基于 HSV/Rec.709 亮度，非感知均匀色彩空间；不承诺与 DaVinci 的
 * HSL 限定器逐像素一致。
 */
data class Qualifier(
    /** 色相中心 0..360。 */
    val hueCenter: Float = 0f,
    /** 色相半宽 0..180；180 表示全色相。 */
    val hueRange: Float = 30f,
    /** 色相羽化 0..90 度。 */
    val hueFeather: Float = 10f,
    val saturationMin: Float = 0f,
    val saturationMax: Float = 1f,
    val saturationFeather: Float = 0.05f,
    val lumaMin: Float = 0f,
    val lumaMax: Float = 1f,
    val lumaFeather: Float = 0.05f,
    val invert: Boolean = false
) {

    fun sanitized(): Qualifier {
        val satMin = minOf(finite(saturationMin, 0f), finite(saturationMax, 1f)).coerceIn(0f, 1f)
        val satMax = maxOf(finite(saturationMin, 0f), finite(saturationMax, 1f)).coerceIn(0f, 1f)
        val lumMin = minOf(finite(lumaMin, 0f), finite(lumaMax, 1f)).coerceIn(0f, 1f)
        val lumMax = maxOf(finite(lumaMin, 0f), finite(lumaMax, 1f)).coerceIn(0f, 1f)
        return copy(
            hueCenter = ((finite(hueCenter, 0f) % 360f) + 360f) % 360f,
            hueRange = finite(hueRange, 30f).coerceIn(0f, 180f),
            hueFeather = finite(hueFeather, 10f).coerceIn(0f, 90f),
            saturationMin = satMin,
            saturationMax = satMax,
            saturationFeather = finite(saturationFeather, 0.05f).coerceIn(0f, 1f),
            lumaMin = lumMin,
            lumaMax = lumMax,
            lumaFeather = finite(lumaFeather, 0.05f).coerceIn(0f, 1f)
        )
    }

    /** 全范围且无羽化时表示“选择所有像素”，通常应视为未启用限定器。 */
    fun isFullRange(): Boolean {
        val safe = sanitized()
        return safe.hueRange >= 180f &&
            safe.saturationMin <= 0f && safe.saturationMax >= 1f &&
            safe.lumaMin <= 0f && safe.lumaMax >= 1f
    }

    /**
     * 生成掩膜。像素数组不会被修改。
     *
     * @throws IllegalArgumentException 尺寸非法或像素数量不匹配。
     * @throws CancellationException 取消回调返回 true。
     */
    fun buildMask(
        pixels: IntArray,
        width: Int,
        height: Int,
        isCancelled: (() -> Boolean)? = null
    ): FloatArray {
        require(width > 0 && height > 0) { "宽高必须大于 0：${width}x$height" }
        require(pixels.size == width * height) {
            "像素数量 ${pixels.size} 与尺寸 ${width}x$height 不匹配"
        }
        val safe = sanitized()
        val mask = FloatArray(width * height)
        var index = 0
        for (y in 0 until height) {
            if ((y % CANCEL_CHECK_ROWS) == 0 && isCancelled != null && isCancelled()) {
                throw CancellationException("限定器掩膜生成已取消")
            }
            for (x in 0 until width) {
                val color = pixels[index]
                val r = ((color ushr 16) and 0xFF) * (1f / 255f)
                val g = ((color ushr 8) and 0xFF) * (1f / 255f)
                val b = (color and 0xFF) * (1f / 255f)

                val hueWeight = hueWeight(
                    ColorMath.hueDegrees(r, g, b),
                    safe.hueCenter,
                    safe.hueRange,
                    safe.hueFeather
                )
                val saturationWeight = bandWeight(
                    ColorMath.saturation(r, g, b),
                    safe.saturationMin,
                    safe.saturationMax,
                    safe.saturationFeather
                )
                val lumaWeight = bandWeight(
                    ColorMath.luma(r, g, b),
                    safe.lumaMin,
                    safe.lumaMax,
                    safe.lumaFeather
                )
                val combined = hueWeight * saturationWeight * lumaWeight
                mask[index] = if (safe.invert) 1f - combined else combined
                index++
            }
        }
        return mask
    }

    /** 把掩膜转换为灰度预览（白色=选中）。 */
    fun buildMaskPreview(
        pixels: IntArray,
        width: Int,
        height: Int,
        isCancelled: (() -> Boolean)? = null
    ): IntArray {
        val mask = buildMask(pixels, width, height, isCancelled)
        val preview = IntArray(mask.size)
        for (i in mask.indices) {
            val gray = (ColorMath.clamp01(mask[i]) * 255f + 0.5f).toInt().coerceIn(0, 255)
            preview[i] = (0xFF shl 24) or (gray shl 16) or (gray shl 8) or gray
        }
        return preview
    }

    private fun finite(value: Float, fallback: Float): Float =
        if (value.isFinite()) value else fallback

    private companion object {
        const val CANCEL_CHECK_ROWS = 64

        fun hueWeight(hue: Float, center: Float, halfRange: Float, feather: Float): Float {
            // 全色相范围应包含无彩色（灰色）；饱和度范围会另行过滤。
            if (halfRange >= 180f) return 1f
            if (hue < 0f) return 0f
            val distance = ColorMath.hueDistance(hue, center)
            if (distance <= halfRange) return 1f
            if (feather <= 0.0001f) return 0f
            return 1f - ColorMath.smoothStep(halfRange, halfRange + feather, distance)
        }

        fun bandWeight(value: Float, min: Float, max: Float, feather: Float): Float {
            // 羽化向区间外侧扩展，保证 min/max 端点本身权重为 1（否则纯色/纯白会被削半）。
            val low = if (feather <= 0.0001f) {
                if (value >= min) 1f else 0f
            } else {
                ColorMath.smoothStep(min - feather, min, value)
            }
            val high = if (feather <= 0.0001f) {
                if (value <= max) 1f else 0f
            } else {
                1f - ColorMath.smoothStep(max, max + feather, value)
            }
            return low * high
        }
    }
}
