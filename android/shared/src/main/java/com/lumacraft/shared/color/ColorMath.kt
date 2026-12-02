package com.lumacraft.shared.color

import kotlin.math.abs
import kotlin.math.max
import kotlin.math.pow
import kotlin.math.sqrt

/**
 * 颜色数学工具。
 *
 * 所有函数均为纯 Kotlin 浮点运算，不依赖 android.graphics，便于在 JVM 单测中验证；
 * 输入统一按 sRGB/Rec.709 的 0..1 归一化值处理，非法值（NaN/Inf）一律钳制到安全范围，
 * 保证上层像素烘焙不会因为一个坏像素而崩溃或产生脏数据。
 */
object ColorMath {

    const val LUMA_R = 0.2126f
    const val LUMA_G = 0.7152f
    const val LUMA_B = 0.0722f

    /** Rec.709 亮度；用于饱和度/局部调整等需要感知亮度的场景。 */
    fun luma(r: Float, g: Float, b: Float): Float = LUMA_R * r + LUMA_G * g + LUMA_B * b

    /** 钳制到 [0,1]；NaN 按 0 处理（宁可不变色，也不让 NaN 扩散到整张图）。 */
    fun clamp01(value: Float): Float = when {
        value.isNaN() -> 0f
        value <= 0f -> 0f
        value >= 1f -> 1f
        else -> value
    }

    fun clamp(value: Float, min: Float, max: Float): Float = when {
        value.isNaN() -> min
        value < min -> min
        value > max -> max
        else -> value
    }

    fun lerp(a: Float, b: Float, t: Float): Float = a + (b - a) * t

    /**
     * 平滑阶跃。edge0 与 edge1 相等时退化为硬阈值，避免除零。
     * 支持 edge1 < edge0（反向渐变），内部自动交换。
     */
    fun smoothStep(edge0: Float, edge1: Float, x: Float): Float {
        if (x.isNaN()) return 0f
        if (edge0 == edge1) return if (x >= edge1) 1f else 0f
        val lo = minOf(edge0, edge1)
        val hi = maxOf(edge0, edge1)
        val t = clamp01((x - lo) / (hi - lo))
        val smooth = t * t * (3f - 2f * t)
        return if (edge1 >= edge0) smooth else 1f - smooth
    }

    /** Rec.709 电光转换（线性光 → 编码值），用于 Log 还原到显示空间。 */
    fun rec709Encode(linear: Float): Float {
        val v = clamp01(linear)
        if (v >= 1f) return 1f
        if (v <= 0f) return 0f
        return if (v <= 0.0031308f) {
            v * 12.92f
        } else {
            (1.055f * v.pow(1f / 2.4f) - 0.055f).coerceIn(0f, 1f)
        }
    }

    /** 8 位量化；四舍五入并防御越界。 */
    fun toByte(value: Float): Int = (clamp01(value) * 255f + 0.5f).toInt().coerceIn(0, 255)

    fun packArgb(alpha: Int, r: Float, g: Float, b: Float): Int {
        val a = alpha.coerceIn(0, 255)
        return (a shl 24) or (toByte(r) shl 16) or (toByte(g) shl 8) or toByte(b)
    }

    /**
     * YIQ 色相旋转。相比 HSV 往返转换，YIQ 是线性矩阵运算，适合逐像素处理且不会产生
     * 色相断崖；角度单位为度。输出写入调用方提供的 out（至少 3 个元素）以复用数组。
     */
    fun applyHueRotation(r: Float, g: Float, b: Float, degrees: Float, out: FloatArray) {
        require(out.size >= 3) { "out 至少需要 3 个元素" }
        val radians = degrees * (Math.PI / 180.0)
        val cosA = kotlin.math.cos(radians).toFloat()
        val sinA = kotlin.math.sin(radians).toFloat()
        val y = 0.299f * r + 0.587f * g + 0.114f * b
        val i = 0.596f * r - 0.274f * g - 0.322f * b
        val q = 0.211f * r - 0.523f * g + 0.312f * b
        val i2 = i * cosA - q * sinA
        val q2 = i * sinA + q * cosA
        out[0] = clamp01(y + 0.956f * i2 + 0.621f * q2)
        out[1] = clamp01(y - 0.272f * i2 - 0.647f * q2)
        out[2] = clamp01(y - 1.106f * i2 + 1.703f * q2)
    }

    /** RGB → HSL 色相（0..360）；无彩色（delta≈0）返回 -1，调用方应视为无有效色相。 */
    fun hueDegrees(r: Float, g: Float, b: Float): Float {
        val maxC = maxOf(r, g, b)
        val minC = minOf(r, g, b)
        val delta = maxC - minC
        if (delta <= 1e-6f) return -1f
        val hue = when (maxC) {
            r -> 60f * (((g - b) / delta) % 6f)
            g -> 60f * (((b - r) / delta) + 2f)
            else -> 60f * (((r - g) / delta) + 4f)
        }
        return ((hue % 360f) + 360f) % 360f
    }

    /** HSV 饱和度（0..1）；用于颜色范围掩膜。 */
    fun saturation(r: Float, g: Float, b: Float): Float {
        val maxC = maxOf(r, g, b)
        val minC = minOf(r, g, b)
        if (maxC <= 1e-6f) return 0f
        return ((maxC - minC) / maxC).coerceIn(0f, 1f)
    }

    /** 两个色相角之间的最短距离（0..180）。 */
    fun hueDistance(a: Float, b: Float): Float {
        val diff = abs(a - b) % 360f
        return if (diff > 180f) 360f - diff else diff
    }

    /** 用于颗粒的确定性噪声：相同坐标始终得到相同值，便于单测与逐帧稳定。 */
    fun hashNoise(x: Int, y: Int): Float {
        var h = x * 374761393 + y * 668265263
        h = (h xor (h ushr 13)) * 1274126177
        val bits = (h xor (h ushr 16)) and 0xFFFF
        return bits / 32767.5f - 1f
    }

    /** 归一化半径（像素中心到画面中心），用于暗角；结果约 0（中心）..1（角落）。 */
    fun normalizedRadius(x: Int, y: Int, width: Int, height: Int): Float {
        if (width <= 0 || height <= 0) return 0f
        val dx = (x + 0.5f) / width * 2f - 1f
        val dy = (y + 0.5f) / height * 2f - 1f
        return sqrt(dx * dx + dy * dy) / sqrt(2f)
    }
}
