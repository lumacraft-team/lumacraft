package com.lumacraft.shared.grading

import com.lumacraft.shared.color.ColorMath
import java.util.concurrent.CancellationException
import kotlin.math.pow

/**
 * 主调色参数：色温、色调、曝光、对比度、轴心、饱和度、色相。
 *
 * 与 [ColorWheels] 叠加使用：典型顺序为先色轮（Lift/Gamma/Gain/Offset），再主调色，
 * 最后全局 [com.lumacraft.shared.color.ColorAdjustments] 与曲线。全部为近似实现，
 * 首版 sRGB/Rec.709，不做 HDR/P3。
 */
data class Primaries(
    /** 色温 -1（冷）..1（暖），经验 RGB 增益，未逐机型标定。 */
    val temperature: Float = 0f,
    /** 色调 -1（绿）..1（品红）。 */
    val tint: Float = 0f,
    /** 曝光 EV，-5..5。 */
    val exposure: Float = 0f,
    /** 对比度 -1..1。 */
    val contrast: Float = 0f,
    /** 对比度轴心 0.05..0.95。 */
    val pivot: Float = 0.5f,
    /** 饱和度 -1..1。 */
    val saturation: Float = 0f,
    /** 色相旋转 -180..180 度。 */
    val hueDegrees: Float = 0f
) {

    fun sanitized(): Primaries = Primaries(
        temperature = finite(temperature).coerceIn(-1f, 1f),
        tint = finite(tint).coerceIn(-1f, 1f),
        exposure = finite(exposure).coerceIn(-5f, 5f),
        contrast = finite(contrast).coerceIn(-1f, 1f),
        pivot = finite(pivot, 0.5f).coerceIn(0.05f, 0.95f),
        saturation = finite(saturation).coerceIn(-1f, 1f),
        hueDegrees = finite(hueDegrees).coerceIn(-180f, 180f)
    )

    fun isIdentity(): Boolean =
        temperature == 0f && tint == 0f && exposure == 0f &&
            contrast == 0f && saturation == 0f && hueDegrees == 0f

    private fun finite(value: Float, fallback: Float = 0f): Float =
        if (value.isFinite()) value else fallback

    companion object {
        private const val CANCEL_CHECK_PIXELS = 1 shl 16

        fun applyToPixels(
            pixels: IntArray,
            primaries: Primaries,
            strength: Float = 1f,
            isCancelled: (() -> Boolean)? = null
        ): IntArray {
            if (pixels.isEmpty()) return pixels
            val safe = primaries.sanitized()
            val blend = if (strength.isNaN()) 0f else strength.coerceIn(0f, 1f)
            if (safe.isIdentity() || blend <= 0f) return pixels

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
            val rotateHue = safe.hueDegrees != 0f
            val rotated = FloatArray(3)

            for (i in pixels.indices) {
                if ((i % CANCEL_CHECK_PIXELS) == 0 && isCancelled != null && isCancelled()) {
                    throw CancellationException("主调色处理已取消")
                }
                val color = pixels[i]
                val alpha = (color ushr 24) and 0xFF
                val originalR = ((color ushr 16) and 0xFF) * (1f / 255f)
                val originalG = ((color ushr 8) and 0xFF) * (1f / 255f)
                val originalB = (color and 0xFF) * (1f / 255f)

                var r = ColorMath.clamp01(originalR * wbR * exposureFactor)
                var g = ColorMath.clamp01(originalG * wbG * exposureFactor)
                var b = ColorMath.clamp01(originalB * wbB * exposureFactor)

                r = ColorMath.clamp01((r - safe.pivot) * contrastFactor + safe.pivot)
                g = ColorMath.clamp01((g - safe.pivot) * contrastFactor + safe.pivot)
                b = ColorMath.clamp01((b - safe.pivot) * contrastFactor + safe.pivot)

                if (safe.saturation != 0f) {
                    val luma = ColorMath.luma(r, g, b)
                    r = ColorMath.clamp01(luma + (r - luma) * satFactor)
                    g = ColorMath.clamp01(luma + (g - luma) * satFactor)
                    b = ColorMath.clamp01(luma + (b - luma) * satFactor)
                }

                if (rotateHue) {
                    ColorMath.applyHueRotation(r, g, b, safe.hueDegrees, rotated)
                    r = rotated[0]
                    g = rotated[1]
                    b = rotated[2]
                }

                pixels[i] = ColorMath.packArgb(
                    alpha,
                    originalR + (r - originalR) * blend,
                    originalG + (g - originalG) * blend,
                    originalB + (b - originalB) * blend
                )
            }
            return pixels
        }
    }
}
