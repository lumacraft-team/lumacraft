package com.lumacraft.gallery.editor

import com.lumacraft.shared.lut.Lut3D
import kotlin.math.pow

/**
 * Log 还原近似曲线（S-Log3 / V-Log / LogC / HLG → 接近 Rec.709 的显示效果）。
 *
 * 重要说明：这不是厂商官方 Log 解码，也不是从真 Log 采集还原；
 * 首版仅作为"先平后调"的风格化近似，UI 与文档均已标注。
 * 生成 33³ LUT，强度由 Lut3D.applyToPixels 的 strength 混合。
 */
object LogProfiles {

    private const val SIZE = 33

    fun generate(profile: LogProfile): Lut3D? {
        if (profile == LogProfile.NONE) return null
        val gamma: Float
        val contrast: Float
        val saturation: Float
        val warmth: Float
        when (profile) {
            LogProfile.S_LOG3 -> {
                gamma = 0.80f
                contrast = 1.18f
                saturation = 1.14f
                warmth = 0.02f
            }
            LogProfile.V_LOG -> {
                gamma = 0.78f
                contrast = 1.22f
                saturation = 1.18f
                warmth = 0.0f
            }
            LogProfile.LOGC -> {
                gamma = 0.82f
                contrast = 1.15f
                saturation = 1.10f
                warmth = 0.01f
            }
            LogProfile.HLG -> {
                gamma = 0.88f
                contrast = 1.08f
                saturation = 1.05f
                warmth = 0.0f
            }
            LogProfile.NONE -> return null
        }
        return buildLut(gamma, contrast, saturation, warmth)
    }

    private fun buildLut(
        gamma: Float,
        contrast: Float,
        saturation: Float,
        warmth: Float
    ): Lut3D {
        val size = SIZE
        val data = FloatArray(size * size * size * 3)
        val denominator = (size - 1).toFloat()
        val out = FloatArray(3)
        var index = 0
        for (b in 0 until size) {
            for (g in 0 until size) {
                for (r in 0 until size) {
                    restore(r / denominator, g / denominator, b / denominator, gamma, contrast, saturation, warmth, out)
                    data[index++] = out[0].coerceIn(0f, 1f)
                    data[index++] = out[1].coerceIn(0f, 1f)
                    data[index++] = out[2].coerceIn(0f, 1f)
                }
            }
        }
        return Lut3D(size, data)
    }

    private fun restore(
        r: Float,
        g: Float,
        b: Float,
        gamma: Float,
        contrast: Float,
        saturation: Float,
        warmth: Float,
        out: FloatArray
    ) {
        // 1) 伽马展开：Log 编码的暗部信息更多，展开到显示空间
        var rr = r.coerceIn(0f, 1f).pow(gamma)
        var gg = g.coerceIn(0f, 1f).pow(gamma)
        var bb = b.coerceIn(0f, 1f).pow(gamma)

        // 2) 对比度恢复（Log 素材通常低对比）
        rr = (rr - 0.5f) * contrast + 0.5f
        gg = (gg - 0.5f) * contrast + 0.5f
        bb = (bb - 0.5f) * contrast + 0.5f

        // 3) 饱和度恢复
        val luma = 0.2126f * rr + 0.7152f * gg + 0.0722f * bb
        rr = luma + (rr - luma) * saturation
        gg = luma + (gg - luma) * saturation
        bb = luma + (bb - luma) * saturation

        // 4) 轻微色温倾向，模拟不同 Log 曲线的白点差异
        rr += warmth
        bb -= warmth
        out[0] = rr
        out[1] = gg
        out[2] = bb
    }
}
