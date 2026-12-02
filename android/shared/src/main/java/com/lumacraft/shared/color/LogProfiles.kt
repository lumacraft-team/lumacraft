package com.lumacraft.shared.color

import com.lumacraft.shared.lut.Lut3D
import kotlin.math.pow

/**
 * 支持的 Log/HLG 曲线类型。
 *
 * 仅用于「近似还原」：把编码值按厂商公开公式逐通道反解到场景线性，再套 Rec.709 OETF。
 * 不做色域矩阵、白点适配或官方 LUT 查表，因此不等于厂商色彩科学；视频素材的元数据
 * （如 ARRI 的 EI/白点）也未参与计算。UI 必须标注「近似还原，非官方」。
 */
enum class LogProfile(val displayName: String) {
    NONE("无"),
    S_LOG3("S-Log3"),
    V_LOG("V-Log"),
    LOG_C("LogC"),
    HLG("HLG")
}

/**
 * Log 曲线工具：解析 + 33³ 还原 LUT 生成。
 *
 * 公式参考（均为公开资料整理，非官方实现）：
 * - Sony S-Log3：Sony 官方白皮书中的编码公式反解；
 * - Panasonic V-Log：公开的 log 编码公式反解；
 * - ARRI LogC（EI 800）：ARRI 公开的 LogC3 编码参数反解；
 * - HLG：BT.2100 HLG OETF 反解 + 1.2 系统伽马近似 SDR 显示。
 */
object LogProfiles {

    const val DEFAULT_LUT_SIZE = 33

    private const val S_LOG3_CUT_CODE = 171.5f
    private const val S_LOG3_BLACK_CODE = 95f
    private const val S_LOG3_CUT_LINEAR = 0.01125f
    private const val V_LOG_CUT = 0.181f
    private const val LOG_C_CUT = 0.149658f

    /**
     * 把单个编码通道（0..1）还原为 Rec.709 显示值（0..1）。
     * 输入 NaN/越界会被钳制；[NONE] 原样返回。
     */
    fun toRec709(profile: LogProfile, encoded: Float): Float {
        if (profile == LogProfile.NONE) return ColorMath.clamp01(encoded)
        val linear = decodeToLinear(profile, encoded)
        return ColorMath.rec709Encode(linear)
    }

    /**
     * 编码值 → 场景线性（0..1，近似）。逐通道独立处理，不做去饱和/矩阵校正。
     */
    fun decodeToLinear(profile: LogProfile, encoded: Float): Float {
        val value = ColorMath.clamp01(encoded)
        val linear = when (profile) {
            LogProfile.NONE -> value
            LogProfile.S_LOG3 -> decodeSLog3(value)
            LogProfile.V_LOG -> decodeVLog(value)
            LogProfile.LOG_C -> decodeLogC(value)
            LogProfile.HLG -> decodeHlg(value)
        }
        return if (linear.isFinite()) linear.coerceIn(0f, 1f) else 0f
    }

    /**
     * 生成还原 LUT。可配合 [Lut3D.applyToPixels] 的 strength 参数做强度混合：
     * `lut.applyToPixels(pixels, strength)`。
     */
    fun generateLut(profile: LogProfile, size: Int = DEFAULT_LUT_SIZE): Lut3D {
        require(Lut3D.isSupportedSize(size)) { "不支持的 LUT 尺寸 $size" }
        if (profile == LogProfile.NONE) return Lut3D.identity(size)
        val data = FloatArray(Lut3D.expectedValueCount(size))
        val denominator = (size - 1).toFloat()
        // 每个通道的映射函数相同，预计算一维轴表，避免对每个格点重复求幂/对数。
        val axis = FloatArray(size) { toRec709(profile, it / denominator) }
        var index = 0
        for (b in 0 until size) {
            val bv = axis[b]
            for (g in 0 until size) {
                val gv = axis[g]
                for (r in 0 until size) {
                    data[index++] = axis[r]
                    data[index++] = gv
                    data[index++] = bv
                }
            }
        }
        return Lut3D(size, data)
    }

    /** 是否为可还原的 Log 曲线。 */
    fun isLog(profile: LogProfile): Boolean = profile != LogProfile.NONE

    // ------------------------------------------------------------------
    // 各厂商公式反解（全部为近似实现，见类注释）
    // ------------------------------------------------------------------

    private fun decodeSLog3(value: Float): Float {
        // 归一化编码 0..1 → 10bit code 0..1023。
        val code = value * 1023f
        return if (code >= S_LOG3_CUT_CODE) {
            // lin = 10^((code - 420) / 261.5) * 0.19 - 0.01
            10f.pow((code - 420f) / 261.5f) * 0.19f - 0.01f
        } else {
            // 线性段：black code 95 → 0，cut code 171.5 → 0.01125。
            // 官方公开公式中低段的常数存在多种写法，这里采用连续化处理，避免拐点处亮度跳变。
            (code - S_LOG3_BLACK_CODE) * S_LOG3_CUT_LINEAR /
                (S_LOG3_CUT_CODE - S_LOG3_BLACK_CODE)
        }
    }

    private fun decodeVLog(value: Float): Float {
        return if (value >= V_LOG_CUT) {
            // V = 0.241514 * log10(lin + 0.00873) + 0.598206
            10f.pow((value - 0.598206f) / 0.241514f) - 0.00873f
        } else {
            // 线性段：V = 5.6 * lin + 0.125
            (value - 0.125f) / 5.6f
        }
    }

    private fun decodeLogC(value: Float): Float {
        return if (value >= LOG_C_CUT) {
            // y = 0.247190 * log10(5.555556 * x + 0.052272) + 0.385537
            (10f.pow((value - 0.385537f) / 0.247190f) - 0.052272f) / 5.555556f
        } else {
            // 线性段：y = 5.367655 * x + 0.092809
            (value - 0.092809f) / 5.367655f
        }
    }

    private fun decodeHlg(value: Float): Float {
        // BT.2100 HLG OETF 的反函数：E = (exp((v - c) / a) + b) / 12，v > 0.5
        val scene = if (value <= 0.5f) {
            value * value / 3f
        } else {
            val exponent = (value - 0.55991073f) / 0.17883277f
            (kotlin.math.exp(exponent) + 0.28466892f) / 12f
        }
        // HLG 参考显示采用约 1.2 的系统伽马；这里映射到 SDR 近似亮度。
        return if (scene <= 0f) 0f else scene.coerceIn(0f, 1f).pow(1.2f)
    }

    /** 仅用于文档/调试：显示某个 profile 的线性段拐点（编码值）。 */
    fun cutPoint(profile: LogProfile): Float? = when (profile) {
        LogProfile.S_LOG3 -> S_LOG3_CUT_CODE / 1023f
        LogProfile.V_LOG -> V_LOG_CUT
        LogProfile.LOG_C -> LOG_C_CUT
        LogProfile.HLG -> 0.5f
        LogProfile.NONE -> null
    }

    /** 计算相邻采样点的最大单调性误差，供单测/诊断使用（越小越接近单调）。 */
    internal fun maxMonotonicityError(profile: LogProfile, samples: Int = 256): Float {
        if (samples < 2) return 0f
        var previous = toRec709(profile, 0f)
        var maxDrop = 0f
        for (i in 1 until samples) {
            val current = toRec709(profile, i / (samples - 1f))
            val drop = previous - current
            if (drop > maxDrop) maxDrop = drop
            previous = current
        }
        return maxDrop
    }
}
