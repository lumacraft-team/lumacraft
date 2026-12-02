package com.lumacraft.shared.local

import com.lumacraft.shared.color.ColorMath
import java.util.concurrent.CancellationException
import kotlin.math.PI
import kotlin.math.cos
import kotlin.math.pow
import kotlin.math.sin
import kotlin.math.sqrt

/** 局部掩膜形状。 */
enum class MaskType(val displayName: String) {
    RADIAL("径向"),
    LINEAR("线性"),
    LUMA_RANGE("亮度范围"),
    COLOR_RANGE("颜色范围")
}

/** 颜色范围目标。天空/绿植/肤色使用启发式阈值（无端侧模型），CUSTOM 使用自定义色相。 */
enum class ColorRangeTarget(val displayName: String) {
    SKY("天空"),
    GREENS("绿植"),
    SKIN("肤色"),
    CUSTOM("自定义")
}

/**
 * 局部调色参数。
 *
 * 掩膜支持：
 * - [MaskType.RADIAL]：可旋转椭圆，[centerX]/[centerY]/[radiusX]/[radiusY]/[angleDegrees]；
 * - [MaskType.LINEAR]：从 [startX]/[startY] 到 [endX]/[endY] 的线性渐变；
 * - [MaskType.LUMA_RANGE]：亮度在 [lumaMin]..[lumaMax] 区间；
 * - [MaskType.COLOR_RANGE]：天空/绿植/肤色/自定义色相范围。
 *
 * [feather] 0..1 控制边缘羽化；[invert] 反转掩膜；[strength] 为局部效果总强度。
 * 局部参数与全局 [com.lumacraft.shared.color.ColorAdjustments] 组合使用：
 * 先全局调色，再按掩膜叠加局部曝光/对比/饱和/白平衡。
 *
 * 性能说明：全分辨率掩膜会分配 width*height 个 Float（12MP 约 48MB）。UI 预览建议在
 * 降采样图上调用 [generateMaskPreview]/[applyToPixels]，保存时再对全分辨率烘焙；
 * 两个函数均分块并支持取消。
 */
data class LocalAdjustment(
    val maskType: MaskType = MaskType.RADIAL,
    // 径向
    val centerX: Float = 0.5f,
    val centerY: Float = 0.5f,
    val radiusX: Float = 0.35f,
    val radiusY: Float = 0.35f,
    val angleDegrees: Float = 0f,
    // 线性
    val startX: Float = 0.5f,
    val startY: Float = 0f,
    val endX: Float = 0.5f,
    val endY: Float = 1f,
    // 亮度范围
    val lumaMin: Float = 0.25f,
    val lumaMax: Float = 0.75f,
    // 颜色范围
    val colorTarget: ColorRangeTarget = ColorRangeTarget.SKY,
    val customHueCenter: Float = 200f,
    val customHueRange: Float = 30f,
    // 掩膜控制
    val feather: Float = 0.2f,
    val invert: Boolean = false,
    val strength: Float = 1f,
    // 局部参数
    val exposure: Float = 0f,
    val contrast: Float = 0f,
    val saturation: Float = 0f,
    val temperature: Float = 0f,
    val tint: Float = 0f
) {

    fun sanitized(): LocalAdjustment {
        val low = minOf(finite(lumaMin, 0.25f), finite(lumaMax, 0.75f)).coerceIn(0f, 1f)
        val high = maxOf(finite(lumaMin, 0.25f), finite(lumaMax, 0.75f)).coerceIn(0f, 1f)
        return copy(
            centerX = finite(centerX, 0.5f).coerceIn(0f, 1f),
            centerY = finite(centerY, 0.5f).coerceIn(0f, 1f),
            radiusX = finite(radiusX, 0.35f).coerceIn(0.01f, 2f),
            radiusY = finite(radiusY, 0.35f).coerceIn(0.01f, 2f),
            angleDegrees = finite(angleDegrees, 0f).coerceIn(-180f, 180f),
            startX = finite(startX, 0.5f).coerceIn(0f, 1f),
            startY = finite(startY, 0f).coerceIn(0f, 1f),
            endX = finite(endX, 0.5f).coerceIn(0f, 1f),
            endY = finite(endY, 1f).coerceIn(0f, 1f),
            lumaMin = low,
            lumaMax = high,
            customHueCenter = ((finite(customHueCenter, 200f) % 360f) + 360f) % 360f,
            customHueRange = finite(customHueRange, 30f).coerceIn(1f, 180f),
            feather = finite(feather, 0.2f).coerceIn(0f, 1f),
            strength = finite(strength, 1f).coerceIn(0f, 1f),
            exposure = finite(exposure, 0f).coerceIn(-5f, 5f),
            contrast = finite(contrast, 0f).coerceIn(-1f, 1f),
            saturation = finite(saturation, 0f).coerceIn(-1f, 1f),
            temperature = finite(temperature, 0f).coerceIn(-1f, 1f),
            tint = finite(tint, 0f).coerceIn(-1f, 1f)
        )
    }

    /** 强度为 0 或所有局部参数为 0 时无需生成掩膜/烘焙。 */
    fun isIdentity(): Boolean =
        strength <= 0f ||
            (exposure == 0f && contrast == 0f && saturation == 0f &&
                temperature == 0f && tint == 0f)

    private fun finite(value: Float, fallback: Float): Float =
        if (value.isFinite()) value else fallback

    companion object {

        private const val CANCEL_CHECK_ROWS = 64

        /**
         * 生成掩膜（0..1 的几何权重，已应用 [LocalAdjustment.invert]，但不乘 strength）。
         *
         * @param pixels 原始 ARGB 像素；颜色范围/亮度范围掩膜依赖像素内容。
         * @throws IllegalArgumentException 尺寸非法或像素数量不匹配。
         * @throws CancellationException 取消回调返回 true。
         */
        fun generateMask(
            pixels: IntArray,
            width: Int,
            height: Int,
            adjustment: LocalAdjustment,
            isCancelled: (() -> Boolean)? = null
        ): FloatArray {
            require(width > 0 && height > 0) { "宽高必须大于 0：${width}x$height" }
            require(pixels.size == width * height) {
                "像素数量 ${pixels.size} 与尺寸 ${width}x$height 不匹配"
            }
            val safe = adjustment.sanitized()
            val mask = FloatArray(width * height)
            val feather = safe.feather
            val cosAngle = cos(safe.angleDegrees * PI / 180.0).toFloat()
            val sinAngle = sin(safe.angleDegrees * PI / 180.0).toFloat()
            val lineX = safe.endX - safe.startX
            val lineY = safe.endY - safe.startY
            val lineLengthSquared = lineX * lineX + lineY * lineY
            var index = 0

            for (y in 0 until height) {
                if ((y % CANCEL_CHECK_ROWS) == 0 && isCancelled != null && isCancelled()) {
                    throw CancellationException("局部掩膜生成已取消")
                }
                val py = (y + 0.5f) / height
                for (x in 0 until width) {
                    val px = (x + 0.5f) / width
                    val base = when (safe.maskType) {
                        MaskType.RADIAL -> radialWeight(px, py, safe, cosAngle, sinAngle, feather)
                        MaskType.LINEAR -> {
                            if (lineLengthSquared <= 1e-6f) {
                                0.5f
                            } else {
                                val t = ((px - safe.startX) * lineX +
                                    (py - safe.startY) * lineY) / lineLengthSquared
                                val half = (feather * 0.5f).coerceAtLeast(0.0005f)
                                ColorMath.smoothStep(0.5f - half, 0.5f + half, t)
                            }
                        }
                        MaskType.LUMA_RANGE -> {
                            val color = pixels[index]
                            val luma = pixelLuma(color)
                            val soft = feather * 0.25f
                            lowerWeight(luma, safe.lumaMin, soft) *
                                upperWeight(luma, safe.lumaMax, soft)
                        }
                        MaskType.COLOR_RANGE -> colorRangeWeight(pixels[index], safe, feather)
                    }
                    mask[index] = if (safe.invert) 1f - base else base
                    index++
                }
            }
            return mask
        }

        /**
         * 生成掩膜预览：灰度 ARGB（白色=选中，黑色=未选中），便于 UI 叠加显示。
         * 不乘 strength，保持与 [generateMask] 一致的几何可视化。
         */
        fun generateMaskPreview(
            pixels: IntArray,
            width: Int,
            height: Int,
            adjustment: LocalAdjustment,
            isCancelled: (() -> Boolean)? = null
        ): IntArray {
            val mask = generateMask(pixels, width, height, adjustment, isCancelled)
            val preview = IntArray(mask.size)
            for (i in mask.indices) {
                val gray = (ColorMath.clamp01(mask[i]) * 255f + 0.5f).toInt().coerceIn(0, 255)
                preview[i] = (0xFF shl 24) or (gray shl 16) or (gray shl 8) or gray
            }
            return preview
        }

        /**
         * 按掩膜应用局部调色（全分辨率烘焙或降采样预览均可）。
         *
         * @param maskOverride 预计算的掩膜；null 时内部生成。长度必须等于 width*height。
         * @throws CancellationException 取消回调返回 true。
         */
        fun applyToPixels(
            pixels: IntArray,
            width: Int,
            height: Int,
            adjustment: LocalAdjustment,
            maskOverride: FloatArray? = null,
            isCancelled: (() -> Boolean)? = null
        ): IntArray {
            require(width > 0 && height > 0) { "宽高必须大于 0：${width}x$height" }
            require(pixels.size == width * height) {
                "像素数量 ${pixels.size} 与尺寸 ${width}x$height 不匹配"
            }
            val safe = adjustment.sanitized()
            if (safe.isIdentity()) return pixels

            val mask = maskOverride ?: generateMask(pixels, width, height, safe, isCancelled)
            require(mask.size == width * height) {
                "掩膜数量 ${mask.size} 与尺寸 ${width}x$height 不匹配"
            }

            val exposureFactor = 2f.pow(safe.exposure)
            val wbR = (1f + 0.22f * safe.temperature) * (1f + 0.05f * safe.tint)
            val wbG = 1f - 0.15f * safe.tint
            val wbB = (1f - 0.22f * safe.temperature) * (1f + 0.05f * safe.tint)
            val contrastFactor = if (safe.contrast >= 0f) {
                1f + safe.contrast
            } else {
                1f + safe.contrast * 0.8f
            }
            val satFactor = (1f + safe.saturation).coerceIn(0f, 2f)
            val strength = safe.strength

            for (y in 0 until height) {
                if ((y % CANCEL_CHECK_ROWS) == 0 && isCancelled != null && isCancelled()) {
                    throw CancellationException("局部调色已取消")
                }
                val rowStart = y * width
                for (x in 0 until width) {
                    val index = rowStart + x
                    val blend = mask[index] * strength
                    if (blend <= 0f || blend.isNaN()) continue

                    val color = pixels[index]
                    val alpha = (color ushr 24) and 0xFF
                    val originalR = ((color ushr 16) and 0xFF) * (1f / 255f)
                    val originalG = ((color ushr 8) and 0xFF) * (1f / 255f)
                    val originalB = (color and 0xFF) * (1f / 255f)

                    var r = ColorMath.clamp01(originalR * wbR * exposureFactor)
                    var g = ColorMath.clamp01(originalG * wbG * exposureFactor)
                    var b = ColorMath.clamp01(originalB * wbB * exposureFactor)

                    r = ColorMath.clamp01((r - 0.5f) * contrastFactor + 0.5f)
                    g = ColorMath.clamp01((g - 0.5f) * contrastFactor + 0.5f)
                    b = ColorMath.clamp01((b - 0.5f) * contrastFactor + 0.5f)

                    if (safe.saturation != 0f) {
                        val luma = ColorMath.luma(r, g, b)
                        r = ColorMath.clamp01(luma + (r - luma) * satFactor)
                        g = ColorMath.clamp01(luma + (g - luma) * satFactor)
                        b = ColorMath.clamp01(luma + (b - luma) * satFactor)
                    }

                    val outR = ColorMath.clamp01(originalR + (r - originalR) * blend)
                    val outG = ColorMath.clamp01(originalG + (g - originalG) * blend)
                    val outB = ColorMath.clamp01(originalB + (b - originalB) * blend)
                    pixels[index] = ColorMath.packArgb(alpha, outR, outG, outB)
                }
            }
            return pixels
        }

        /** 对 Bitmap 全分辨率烘焙的便捷别名（保持 API 语义清晰）。 */
        fun bake(
            pixels: IntArray,
            width: Int,
            height: Int,
            adjustment: LocalAdjustment,
            isCancelled: (() -> Boolean)? = null
        ): IntArray = applyToPixels(pixels, width, height, adjustment, null, isCancelled)

        // ------------------------------------------------------------------
        // 掩膜数学
        // ------------------------------------------------------------------

        private fun radialWeight(
            px: Float,
            py: Float,
            safe: LocalAdjustment,
            cosAngle: Float,
            sinAngle: Float,
            feather: Float
        ): Float {
            val dx = (px - safe.centerX) / safe.radiusX
            val dy = (py - safe.centerY) / safe.radiusY
            val rotatedX = dx * cosAngle + dy * sinAngle
            val rotatedY = -dx * sinAngle + dy * cosAngle
            val distance = sqrt(rotatedX * rotatedX + rotatedY * rotatedY)
            return if (feather <= 0.001f) {
                if (distance <= 1f) 1f else 0f
            } else {
                1f - ColorMath.smoothStep(1f - feather, 1f, distance)
            }
        }

        private fun lowerWeight(value: Float, min: Float, feather: Float): Float {
            if (value >= min) return 1f
            if (feather <= 0.0001f) return 0f
            return ColorMath.smoothStep(min - feather, min, value)
        }

        private fun upperWeight(value: Float, max: Float, feather: Float): Float {
            if (value <= max) return 1f
            if (feather <= 0.0001f) return 0f
            return 1f - ColorMath.smoothStep(max, max + feather, value)
        }

        private fun bandWeight(value: Float, min: Float, max: Float, soft: Float): Float {
            val low = if (soft <= 0.0001f) {
                if (value >= min) 1f else 0f
            } else {
                ColorMath.smoothStep(min - soft, min + soft, value)
            }
            val high = if (soft <= 0.0001f) {
                if (value <= max) 1f else 0f
            } else {
                1f - ColorMath.smoothStep(max - soft, max + soft, value)
            }
            return low * high
        }

        private fun hueWeight(hue: Float, center: Float, halfRange: Float, featherDegrees: Float): Float {
            if (hue < 0f) return 0f
            val distance = ColorMath.hueDistance(hue, center)
            if (distance <= halfRange) return 1f
            if (featherDegrees <= 0.0001f) return 0f
            return 1f - ColorMath.smoothStep(halfRange, halfRange + featherDegrees, distance)
        }

        private fun colorRangeWeight(color: Int, safe: LocalAdjustment, feather: Float): Float {
            val r = ((color ushr 16) and 0xFF) * (1f / 255f)
            val g = ((color ushr 8) and 0xFF) * (1f / 255f)
            val b = (color and 0xFF) * (1f / 255f)
            val hue = ColorMath.hueDegrees(r, g, b)
            val saturation = ColorMath.saturation(r, g, b)
            val luma = ColorMath.luma(r, g, b)
            val hueFeather = feather * 60f
            return when (safe.colorTarget) {
                ColorRangeTarget.SKY -> {
                    val white = ColorMath.smoothStep(0f, 0.03f + feather * 0.1f, b - r)
                    hueWeight(hue, 220f, 40f, hueFeather) *
                        ColorMath.smoothStep(0.10f - feather * 0.08f, 0.10f, saturation) *
                        lowerWeight(luma, 0.08f, feather * 0.2f) *
                        white
                }
                ColorRangeTarget.GREENS -> {
                    val dominance = ColorMath.smoothStep(0f, 0.03f + feather * 0.1f, g - b)
                    hueWeight(hue, 120f, 55f, hueFeather) *
                        ColorMath.smoothStep(0.10f - feather * 0.08f, 0.10f, saturation) *
                        lowerWeight(luma, 0.05f, feather * 0.2f) *
                        dominance
                }
                ColorRangeTarget.SKIN -> {
                    val r255 = r * 255f
                    val g255 = g * 255f
                    val b255 = b * 255f
                    val cb = 128f - 0.168736f * r255 - 0.331264f * g255 + 0.5f * b255
                    val cr = 128f + 0.5f * r255 - 0.418688f * g255 - 0.081312f * b255
                    val y = 0.299f * r255 + 0.587f * g255 + 0.114f * b255
                    val soft = feather * 35f
                    bandWeight(cb, 77f, 127f, soft) *
                        bandWeight(cr, 133f, 173f, soft) *
                        lowerWeight(y / 255f, 0.12f, feather * 0.25f) *
                        upperWeight(y / 255f, 0.98f, feather * 0.05f)
                }
                ColorRangeTarget.CUSTOM -> {
                    hueWeight(hue, safe.customHueCenter, safe.customHueRange, hueFeather) *
                        ColorMath.smoothStep(0.08f - feather * 0.08f, 0.08f, saturation)
                }
            }
        }

        private fun pixelLuma(color: Int): Float {
            val r = ((color ushr 16) and 0xFF) * (1f / 255f)
            val g = ((color ushr 8) and 0xFF) * (1f / 255f)
            val b = (color and 0xFF) * (1f / 255f)
            return ColorMath.luma(r, g, b)
        }
    }
}
