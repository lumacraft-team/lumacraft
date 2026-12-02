package com.lumacraft.shared.color

import kotlin.math.abs
import kotlin.math.sqrt

/**
 * 曲线控制点。x/y 均为 0..1 归一化值。
 * 构造函数不做校验（可能来自 UI 拖拽），合法性由 [Curve.of] 统一校验。
 */
data class CurvePoint(val x: Float, val y: Float)

/**
 * 单条曲线：控制点 → 单调三次插值（Fritsch–Carlson）。
 *
 * 选择单调插值而不是普通 Catmull-Rom，是为了避免控制点之间出现“回勾”导致
 * 调色结果出现亮度反转；插值结果始终落在相邻控制点的 y 范围内，便于 UI 预测效果。
 *
 * 对象不可变、线程安全；[buildLut] 生成 256 项查找表供批量像素处理使用。
 */
class Curve private constructor(
    private val xs: FloatArray,
    private val ys: FloatArray,
    private val tangents: FloatArray
) {

    /** 对外暴露的控制点副本，供 UI 绘制/配方序列化。 */
    val controlPoints: List<CurvePoint> = List(xs.size) { CurvePoint(xs[it], ys[it]) }

    private val identityFlag: Boolean by lazy {
        // 用 65 个采样点判断是否近似恒等；恒等曲线是 UI 的默认状态，可走快速路径。
        val size = 65
        for (i in 0 until size) {
            val x = i / (size - 1f)
            if (abs(sample(x) - x) > 1e-4f) return@lazy false
        }
        true
    }

    /** 采样曲线；范围外按端点钳制，非法输入按 0 处理。 */
    fun sample(x: Float): Float {
        val t = if (x.isNaN()) 0f else x
        if (t <= xs[0]) return ys[0]
        if (t >= xs[xs.size - 1]) return ys[ys.size - 1]

        // 二分查找控制点区间，控制点数量通常 < 32，二分足够且避免线性扫描退化。
        var low = 0
        var high = xs.size - 1
        while (high - low > 1) {
            val mid = (low + high) ushr 1
            if (xs[mid] <= t) low = mid else high = mid
        }

        val h = xs[high] - xs[low]
        if (h <= 1e-6f) return ys[low]
        val u = (t - xs[low]) / h
        val u2 = u * u
        val u3 = u2 * u
        val h00 = 2f * u3 - 3f * u2 + 1f
        val h10 = u3 - 2f * u2 + u
        val h01 = -2f * u3 + 3f * u2
        val h11 = u3 - u2
        val value = h00 * ys[low] + h10 * h * tangents[low] +
            h01 * ys[high] + h11 * h * tangents[high]
        return ColorMath.clamp01(value)
    }

    /** 生成 [size] 项查找表（线性索引 0..size-1 → 采样值）。 */
    fun buildLut(size: Int = 256): FloatArray {
        require(size in 2..4096) { "曲线查找表尺寸必须在 2..4096，实际 $size" }
        val lut = FloatArray(size)
        val denominator = (size - 1).toFloat()
        for (i in 0 until size) lut[i] = sample(i / denominator)
        return lut
    }

    fun isIdentity(): Boolean = identityFlag

    override fun equals(other: Any?): Boolean {
        if (this === other) return true
        if (other !is Curve) return false
        if (xs.size != other.xs.size) return false
        for (i in xs.indices) {
            if (xs[i] != other.xs[i] || ys[i] != other.ys[i]) return false
        }
        return true
    }

    override fun hashCode(): Int = 31 * xs.contentHashCode() + ys.contentHashCode()

    override fun toString(): String = "Curve(${controlPoints.joinToString { "(${it.x},${it.y})" }})"

    companion object {
        /** 恒等曲线：y = x。 */
        val IDENTITY: Curve = Curve(
            floatArrayOf(0f, 1f),
            floatArrayOf(0f, 1f),
            floatArrayOf(1f, 1f)
        )

        /**
         * 校验并创建曲线。
         *
         * 规则：至少 2 个点；x 严格递增；x/y 必须是 0..1 内的有限数。
         * 违规抛出带中文说明的 [IllegalArgumentException]，UI 应捕获并提示。
         */
        fun of(points: List<CurvePoint>): Curve {
            require(points.size >= 2) { "曲线至少需要 2 个控制点" }
            require(points.size <= 64) { "曲线控制点不能超过 64 个" }
            val xs = FloatArray(points.size)
            val ys = FloatArray(points.size)
            var previousX = -1f
            for (i in points.indices) {
                val point = points[i]
                require(point.x.isFinite() && point.y.isFinite()) { "第 ${i + 1} 个控制点包含非有限数值" }
                require(point.x in 0f..1f) { "第 ${i + 1} 个控制点 x 必须在 0..1" }
                require(point.y in 0f..1f) { "第 ${i + 1} 个控制点 y 必须在 0..1" }
                require(point.x > previousX) { "控制点 x 必须严格递增（第 ${i + 1} 个点）" }
                previousX = point.x
                xs[i] = point.x
                ys[i] = point.y
            }
            return Curve(xs, ys, computeTangents(xs, ys))
        }

        fun of(vararg points: CurvePoint): Curve = of(points.toList())

        /** 便捷构造：Pair(x, y)。 */
        fun ofPairs(vararg points: Pair<Float, Float>): Curve =
            of(points.map { CurvePoint(it.first, it.second) })

        /**
         * Fritsch–Carlson 单调切线：先取相邻斜率平均，再限制切线长度，保证段内不过冲。
         */
        private fun computeTangents(xs: FloatArray, ys: FloatArray): FloatArray {
            val n = xs.size
            val tangents = FloatArray(n)
            val slopes = FloatArray(n - 1)
            for (i in 0 until n - 1) {
                slopes[i] = (ys[i + 1] - ys[i]) / (xs[i + 1] - xs[i])
            }
            tangents[0] = slopes[0]
            tangents[n - 1] = slopes[n - 2]
            for (i in 1 until n - 1) {
                tangents[i] = if (slopes[i - 1] * slopes[i] <= 0f) {
                    0f
                } else {
                    (slopes[i - 1] + slopes[i]) / 2f
                }
            }
            for (i in 0 until n - 1) {
                if (slopes[i] == 0f) {
                    tangents[i] = 0f
                    tangents[i + 1] = 0f
                    continue
                }
                val a = tangents[i] / slopes[i]
                val b = tangents[i + 1] / slopes[i]
                val sum = a * a + b * b
                if (sum > 9f) {
                    val scale = 3f / sqrt(sum)
                    tangents[i] = scale * a * slopes[i]
                    tangents[i + 1] = scale * b * slopes[i]
                }
            }
            return tangents
        }
    }
}

/**
 * RGB + 亮度曲线集合。RGB 曲线先逐通道作用，再按亮度曲线调整整体明暗，
 * 这样亮度曲线不会破坏色相（近似处理，文档需注明非色彩管理管线）。
 */
data class CurveSet(
    val luma: Curve = Curve.IDENTITY,
    val red: Curve = Curve.IDENTITY,
    val green: Curve = Curve.IDENTITY,
    val blue: Curve = Curve.IDENTITY
) {
    fun isIdentity(): Boolean =
        luma.isIdentity() && red.isIdentity() && green.isIdentity() && blue.isIdentity()

    fun buildLuts(size: Int = 256): CurveLuts = CurveLuts(
        luma = luma.buildLut(size),
        red = red.buildLut(size),
        green = green.buildLut(size),
        blue = blue.buildLut(size)
    )
}

/**
 * 预构建的曲线查找表。由 [CurveSet.buildLuts] 创建；批量像素处理时复用一个实例，
 * 避免每个像素重复采样曲线。
 */
class CurveLuts internal constructor(
    private val luma: FloatArray,
    private val red: FloatArray,
    private val green: FloatArray,
    private val blue: FloatArray
) {
    private val scratch = FloatArray(3)

    fun mapRed(value: Float): Float = sample(red, value)
    fun mapGreen(value: Float): Float = sample(green, value)
    fun mapBlue(value: Float): Float = sample(blue, value)
    fun mapLuma(value: Float): Float = sample(luma, value)

    /**
     * 对 RGB 依次应用通道曲线与亮度曲线，结果写入 out[0..2]。
     * 亮度曲线通过“亮度比例”作用于三通道，亮度接近 0 时改用加法，避免除零放大噪点。
     */
    fun applyToRgb(r: Float, g: Float, b: Float, out: FloatArray) {
        require(out.size >= 3) { "out 至少需要 3 个元素" }
        var rr = sample(red, r)
        var gg = sample(green, g)
        var bb = sample(blue, b)

        val oldLuma = ColorMath.luma(rr, gg, bb)
        val newLuma = sample(luma, oldLuma)
        val delta = newLuma - oldLuma
        if (abs(delta) > 1e-6f) {
            if (oldLuma > 1e-4f) {
                val factor = newLuma / oldLuma
                rr *= factor
                gg *= factor
                bb *= factor
            } else {
                rr += delta
                gg += delta
                bb += delta
            }
        }
        out[0] = ColorMath.clamp01(rr)
        out[1] = ColorMath.clamp01(gg)
        out[2] = ColorMath.clamp01(bb)
    }

    fun applyToRgb(r: Float, g: Float, b: Float): FloatArray {
        applyToRgb(r, g, b, scratch)
        return floatArrayOf(scratch[0], scratch[1], scratch[2])
    }

    private fun sample(lut: FloatArray, value: Float): Float {
        val t = ColorMath.clamp01(value)
        val position = t * (lut.size - 1)
        val index = position.toInt()
        if (index >= lut.size - 1) return lut[lut.size - 1]
        val fraction = position - index
        return lut[index] + (lut[index + 1] - lut[index]) * fraction
    }
}
