package com.lumacraft.gallery.editor

import org.json.JSONObject
import kotlin.math.abs

/**
 * 专业调色参数（均为 UI 滑杆语义）：
 * - exposure：EV，-2..2；
 * - contrast/highlights/shadows/temperature/tint/saturation/vibrance：-100..100；
 * - clarity/vignette/grain：0..100。
 *
 * 所有数值在校验/渲染时再次钳制，配方文件被手工修改也不会产生脏像素。
 */
data class AdjustmentSettings(
    val exposure: Float = 0f,
    val contrast: Float = 0f,
    val highlights: Float = 0f,
    val shadows: Float = 0f,
    val temperature: Float = 0f,
    val tint: Float = 0f,
    val saturation: Float = 0f,
    val vibrance: Float = 0f,
    val clarity: Float = 0f,
    val vignette: Float = 0f,
    val grain: Float = 0f
) {

    fun isIdentity(): Boolean =
        abs(exposure) < 0.001f && abs(contrast) < 0.5f && abs(highlights) < 0.5f &&
            abs(shadows) < 0.5f && abs(temperature) < 0.5f && abs(tint) < 0.5f &&
            abs(saturation) < 0.5f && abs(vibrance) < 0.5f && abs(clarity) < 0.5f &&
            abs(vignette) < 0.5f && abs(grain) < 0.5f

    fun sanitized(): AdjustmentSettings = copy(
        exposure = safe(exposure, -2f, 2f),
        contrast = safe(contrast, -100f, 100f),
        highlights = safe(highlights, -100f, 100f),
        shadows = safe(shadows, -100f, 100f),
        temperature = safe(temperature, -100f, 100f),
        tint = safe(tint, -100f, 100f),
        saturation = safe(saturation, -100f, 100f),
        vibrance = safe(vibrance, -100f, 100f),
        clarity = safe(clarity, 0f, 100f),
        vignette = safe(vignette, 0f, 100f),
        grain = safe(grain, 0f, 100f)
    )

    fun toJson(): JSONObject = JSONObject().apply {
        put("exposure", exposure.toDouble())
        put("contrast", contrast.toDouble())
        put("highlights", highlights.toDouble())
        put("shadows", shadows.toDouble())
        put("temperature", temperature.toDouble())
        put("tint", tint.toDouble())
        put("saturation", saturation.toDouble())
        put("vibrance", vibrance.toDouble())
        put("clarity", clarity.toDouble())
        put("vignette", vignette.toDouble())
        put("grain", grain.toDouble())
    }

    companion object {
        private fun safe(value: Float, min: Float, max: Float): Float =
            if (!value.isFinite()) 0f else value.coerceIn(min, max)

        fun fromJson(json: JSONObject?): AdjustmentSettings {
            if (json == null) return AdjustmentSettings()
            fun read(key: String, fallback: Float): Float {
                val value = json.optDouble(key, fallback.toDouble())
                return if (!value.isFinite()) fallback else value.toFloat()
            }
            return AdjustmentSettings(
                exposure = read("exposure", 0f),
                contrast = read("contrast", 0f),
                highlights = read("highlights", 0f),
                shadows = read("shadows", 0f),
                temperature = read("temperature", 0f),
                tint = read("tint", 0f),
                saturation = read("saturation", 0f),
                vibrance = read("vibrance", 0f),
                clarity = read("clarity", 0f),
                vignette = read("vignette", 0f),
                grain = read("grain", 0f)
            ).sanitized()
        }
    }
}

/** 人像美化参数：柔肤/提亮/暖肤，均为 0..100，0 表示关闭。 */
data class BeautifySettings(
    val smoothing: Float = 0f,
    val brighten: Float = 0f,
    val warmth: Float = 0f
) {
    fun isIdentity(): Boolean =
        smoothing < 0.01f && brighten < 0.01f && warmth < 0.01f

    fun sanitized(): BeautifySettings = BeautifySettings(
        smoothing = if (smoothing.isFinite()) smoothing.coerceIn(0f, 100f) else 0f,
        brighten = if (brighten.isFinite()) brighten.coerceIn(0f, 100f) else 0f,
        warmth = if (warmth.isFinite()) warmth.coerceIn(0f, 100f) else 0f
    )

    fun toJson(): JSONObject = JSONObject().apply {
        put("smoothing", smoothing.toDouble())
        put("brighten", brighten.toDouble())
        put("warmth", warmth.toDouble())
    }

    companion object {
        fun fromJson(json: JSONObject?): BeautifySettings {
            if (json == null) return BeautifySettings()
            fun read(key: String): Float {
                val value = json.optDouble(key, 0.0)
                return if (value.isFinite()) value.toFloat() else 0f
            }
            return BeautifySettings(read("smoothing"), read("brighten"), read("warmth"))
                .sanitized()
        }
    }
}

/** Log 还原类型（近似曲线，非厂商官方管线）。 */
enum class LogProfile(val displayName: String) {
    NONE("关闭"),
    S_LOG3("S-Log3"),
    V_LOG("V-Log"),
    LOGC("LogC"),
    HLG("HLG")
}
