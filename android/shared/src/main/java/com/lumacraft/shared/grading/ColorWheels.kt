package com.lumacraft.shared.grading

import com.lumacraft.shared.color.ColorMath
import java.util.concurrent.CancellationException
import kotlin.math.pow

/**
 * 单个色轮通道：R/G/B + Master。
 *
 * 取值 -1..1，0 为中性；Master 同时作用于三通道，用于整体提亮/压暗。
 * 复制/重置由 data class 的 `copy` 与 [reset] 提供。
 */
data class ColorWheelValue(
    val red: Float = 0f,
    val green: Float = 0f,
    val blue: Float = 0f,
    val master: Float = 0f
) {
    fun sanitized(): ColorWheelValue = ColorWheelValue(
        red = finite(red),
        green = finite(green),
        blue = finite(blue),
        master = finite(master)
    )

    fun isNeutral(): Boolean = red == 0f && green == 0f && blue == 0f && master == 0f

    fun reset(): ColorWheelValue = ColorWheelValue()

    private fun finite(value: Float): Float =
        if (value.isFinite()) value.coerceIn(-1f, 1f) else 0f
}

/**
 * 四向色轮：Lift / Gamma / Gain / Offset，均含 RGB + Master。
 *
 * 近似 ASC CDL 实现（每个通道）：
 * `out = clamp(in * slope + offset, 0, 1) ^ power`
 * - Gain → slope（乘性）；
 * - Lift / Offset → offset（加性）；
 * - Gamma → power（幂次，正向提亮中间调）；
 * - Master 按权重叠加到三通道。
 *
 * 这是面向移动端的近似实现，不追求与 DaVinci/ASC CDL 逐像素一致；首版 sRGB/Rec.709，
 * 不做 HDR/P3 色彩管理。像素处理为纯 Kotlin，可取消。
 */
data class ColorWheels(
    val lift: ColorWheelValue = ColorWheelValue(),
    val gamma: ColorWheelValue = ColorWheelValue(),
    val gain: ColorWheelValue = ColorWheelValue(),
    val offset: ColorWheelValue = ColorWheelValue()
) {
    fun sanitized(): ColorWheels = ColorWheels(
        lift = lift.sanitized(),
        gamma = gamma.sanitized(),
        gain = gain.sanitized(),
        offset = offset.sanitized()
    )

    fun isIdentity(): Boolean =
        lift.isNeutral() && gamma.isNeutral() && gain.isNeutral() && offset.isNeutral()

    fun reset(): ColorWheels = ColorWheels()

    companion object {
        private const val CANCEL_CHECK_PIXELS = 1 shl 16

        /**
         * 对 ARGB 像素数组应用四向色轮。
         *
         * @param strength 0..1 与原始像素混合；0 表示完全不处理。
         * @param isCancelled 取消回调；返回 true 时抛 [CancellationException]。
         */
        fun applyToPixels(
            pixels: IntArray,
            wheels: ColorWheels,
            strength: Float = 1f,
            isCancelled: (() -> Boolean)? = null
        ): IntArray {
            if (pixels.isEmpty()) return pixels
            val safe = wheels.sanitized()
            val blend = if (strength.isNaN()) 0f else strength.coerceIn(0f, 1f)
            if (safe.isIdentity() || blend <= 0f) return pixels

            val lifted = FloatArray(3)
            for (i in pixels.indices) {
                if ((i % CANCEL_CHECK_PIXELS) == 0 && isCancelled != null && isCancelled()) {
                    throw CancellationException("色轮处理已取消")
                }
                val color = pixels[i]
                val alpha = (color ushr 24) and 0xFF
                val r = ((color ushr 16) and 0xFF) * (1f / 255f)
                val g = ((color ushr 8) and 0xFF) * (1f / 255f)
                val b = (color and 0xFF) * (1f / 255f)

                // 三通道分别做近似 CDL，再按 strength 与原像素混合。
                lifted[0] = cdlChannel(r, 0, safe)
                lifted[1] = cdlChannel(g, 1, safe)
                lifted[2] = cdlChannel(b, 2, safe)
                pixels[i] = ColorMath.packArgb(
                    alpha,
                    r + (lifted[0] - r) * blend,
                    g + (lifted[1] - g) * blend,
                    b + (lifted[2] - b) * blend
                )
            }
            return pixels
        }

        /**
         * 单通道近似 CDL。
         * 指数写成 `pow(x, 1/(1+gamma))`：正 gamma 提亮中间调，负 gamma 压暗。
         */
        internal fun cdlChannel(value: Float, channel: Int, wheels: ColorWheels): Float {
            val lift = channelValue(wheels.lift, channel)
            val gamma = channelValue(wheels.gamma, channel)
            val gain = channelValue(wheels.gain, channel)
            val offset = channelValue(wheels.offset, channel)
            val slope = 1f + gain * 0.7f
            val add = lift * 0.25f + offset * 0.15f
            val power = 1f / (1f + gamma * 0.9f)
            val scaled = (value * slope + add).coerceIn(0f, 1f)
            return scaled.pow(power)
        }

        private fun channelValue(wheel: ColorWheelValue, channel: Int): Float {
            val base = when (channel) {
                0 -> wheel.red
                1 -> wheel.green
                else -> wheel.blue
            }
            return base + wheel.master
        }
    }
}
