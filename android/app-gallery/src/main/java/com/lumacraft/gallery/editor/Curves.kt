package com.lumacraft.gallery.editor

import org.json.JSONArray
import org.json.JSONObject
import kotlin.math.abs

/** 曲线控制点：x 为输入（0..1），y 为输出（0..1）。 */
data class CurvePoint(val x: Float, val y: Float)

/** 曲线通道。LUMA 作用于亮度并保持色相，RGB 为主通道，单通道独立作用。 */
enum class CurveChannel(val key: String) {
    LUMA("luma"),
    RGB("rgb"),
    RED("red"),
    GREEN("green"),
    BLUE("blue")
}

/**
 * 一组曲线（亮度/RGB/单通道）。未设置的通道按恒等曲线处理。
 *
 * 数据校验：点必须有限、x 递增、范围 0..1；单通道最多 [MAX_POINTS] 个点。
 * 解析配方时非法通道会被忽略，而不是让整个配方失效。
 */
data class CurveSet(val points: Map<CurveChannel, List<CurvePoint>> = emptyMap()) {

    fun pointsFor(channel: CurveChannel): List<CurvePoint> =
        sanitizePoints(points[channel] ?: IDENTITY_POINTS)

    fun withPoints(channel: CurveChannel, raw: List<CurvePoint>): CurveSet =
        CurveSet(points + (channel to sanitizePoints(raw)))

    fun isIdentity(): Boolean = CurveChannel.values().all { isIdentityPoints(pointsFor(it)) }

    fun toJson(): JSONObject = JSONObject().apply {
        for (channel in CurveChannel.values()) {
            val pts = pointsFor(channel)
            if (isIdentityPoints(pts)) continue
            put(channel.key, JSONArray().apply {
                for (p in pts) {
                    put(JSONArray().apply {
                        put(p.x.toDouble())
                        put(p.y.toDouble())
                    })
                }
            })
        }
    }

    companion object {
        const val MAX_POINTS = 12
        private const val EPS = 0.001f

        val IDENTITY_POINTS: List<CurvePoint> = listOf(CurvePoint(0f, 0f), CurvePoint(1f, 1f))

        fun isIdentityPoints(points: List<CurvePoint>): Boolean {
            if (points.size != 2) return false
            val first = points[0]
            val second = points[1]
            return abs(first.x) < EPS && abs(first.y) < EPS &&
                abs(second.x - 1f) < EPS && abs(second.y - 1f) < EPS
        }

        /** 清洗控制点：钳制到 0..1、按 x 排序、去重、保留至少 2 个点。 */
        fun sanitizePoints(raw: List<CurvePoint>): List<CurvePoint> {
            if (raw.isEmpty()) return IDENTITY_POINTS
            val cleaned = raw.asSequence()
                .filter { it.x.isFinite() && it.y.isFinite() }
                .map { CurvePoint(it.x.coerceIn(0f, 1f), it.y.coerceIn(0f, 1f)) }
                .sortedBy { it.x }
                .toMutableList()
            // 同一 x 只保留后一个，避免插值除零。
            var i = 1
            while (i < cleaned.size) {
                if (abs(cleaned[i].x - cleaned[i - 1].x) < 0.002f) {
                    cleaned[i - 1] = cleaned[i]
                    cleaned.removeAt(i)
                } else {
                    i++
                }
            }
            while (cleaned.size > MAX_POINTS) cleaned.removeAt(cleaned.size / 2)
            if (cleaned.size < 2) return IDENTITY_POINTS
            return cleaned
        }

        /** 从配方 JSON 解析；未知通道/非法数组跳过。 */
        fun fromJson(json: JSONObject?): CurveSet {
            if (json == null) return CurveSet()
            val result = HashMap<CurveChannel, List<CurvePoint>>()
            for (channel in CurveChannel.values()) {
                val array = json.optJSONArray(channel.key) ?: continue
                val list = ArrayList<CurvePoint>()
                val count = minOf(array.length(), MAX_POINTS)
                for (index in 0 until count) {
                    val pair = array.optJSONArray(index) ?: continue
                    if (pair.length() < 2) continue
                    val x = pair.optDouble(0, Double.NaN)
                    val y = pair.optDouble(1, Double.NaN)
                    if (!x.isFinite() || !y.isFinite()) continue
                    list.add(CurvePoint(x.toFloat(), y.toFloat()))
                }
                if (list.size >= 2) result[channel] = sanitizePoints(list)
            }
            return CurveSet(result)
        }
    }
}

/**
 * 单调三次 Hermite 插值（Fritsch-Carlson 斜率限制），避免曲线过冲导致色阶反转。
 *
 * 输入点已保证 x 递增；x 超出首尾点时输出首/尾 y（不外推）。
 */
object CurveInterpolator {

    fun buildLookup(points: List<CurvePoint>, size: Int = 256): IntArray {
        val safeSize = size.coerceIn(2, 1024)
        val sorted = CurveSet.sanitizePoints(points)
        val lut = IntArray(safeSize)
        for (i in 0 until safeSize) {
            val x = i.toFloat() / (safeSize - 1)
            val y = evaluate(sorted, x)
            lut[i] = (y.coerceIn(0f, 1f) * 255f + 0.5f).toInt().coerceIn(0, 255)
        }
        return lut
    }

    fun evaluate(points: List<CurvePoint>, x: Float): Float {
        if (points.isEmpty()) return x
        if (points.size == 1) return points[0].y
        val xs = FloatArray(points.size) { points[it].x }
        val ys = FloatArray(points.size) { points[it].y }
        if (x <= xs[0]) return ys[0]
        if (x >= xs[xs.size - 1]) return ys[ys.size - 1]

        val n = xs.size
        val h = FloatArray(n - 1) { xs[it + 1] - xs[it] }
        val delta = FloatArray(n - 1) {
            if (h[it] <= 1e-6f) 0f else (ys[it + 1] - ys[it]) / h[it]
        }
        val slope = FloatArray(n)
        slope[0] = delta[0]
        slope[n - 1] = delta[n - 2]
        for (i in 1 until n - 1) {
            if (delta[i - 1] * delta[i] <= 0f) {
                slope[i] = 0f
            } else {
                val w1 = 2f * h[i] + h[i - 1]
                val w2 = h[i] + 2f * h[i - 1]
                slope[i] = (w1 + w2) / (w1 / delta[i - 1] + w2 / delta[i])
            }
        }

        var segment = 0
        for (i in 0 until n - 1) {
            if (x >= xs[i] && x <= xs[i + 1]) {
                segment = i
                break
            }
        }
        val t = if (h[segment] <= 1e-6f) 0f else (x - xs[segment]) / h[segment]
        val t2 = t * t
        val t3 = t2 * t
        val h00 = 2f * t3 - 3f * t2 + 1f
        val h10 = t3 - 2f * t2 + t
        val h01 = -2f * t3 + 3f * t2
        val h11 = t3 - t2
        return h00 * ys[segment] +
            h10 * h[segment] * slope[segment] +
            h01 * ys[segment + 1] +
            h11 * h[segment] * slope[segment + 1]
    }
}
