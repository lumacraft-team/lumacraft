package com.lumacraft.gallery.editor

import org.json.JSONObject
import java.util.Locale

/**
 * 编辑配方：LUT + 强度 + Log 还原 + 调色 + 曲线 + 美化。
 * JSON 序列化用于保存/复用配方，版本号不匹配时拒绝加载（避免误读未来格式）。
 */
data class EditRecipe(
    val version: Int = VERSION,
    val lutId: String? = null,
    val lutStrength: Float = 1f,
    val logProfile: LogProfile = LogProfile.NONE,
    val logStrength: Float = 0.8f,
    val adjustments: AdjustmentSettings = AdjustmentSettings(),
    val curves: CurveSet = CurveSet(),
    val beautify: BeautifySettings = BeautifySettings()
) {

    fun sanitized(): EditRecipe = copy(
        version = VERSION,
        lutId = lutId?.trim()?.takeIf { it.isNotEmpty() && LUT_ID_REGEX.matches(it) },
        lutStrength = clamp01(lutStrength),
        logStrength = clamp01(logStrength),
        adjustments = adjustments.sanitized(),
        curves = curves,
        beautify = beautify.sanitized()
    )

    fun toJson(): JSONObject = JSONObject().apply {
        put("version", VERSION)
        lutId?.let { put("lut", it) }
        put("lutStrength", lutStrength.toDouble())
        put("logProfile", logProfile.name)
        put("logStrength", logStrength.toDouble())
        put("adjustments", adjustments.toJson())
        put("curves", curves.toJson())
        put("beautify", beautify.toJson())
    }

    fun toJsonString(): String = toJson().toString()

    companion object {
        const val VERSION = 1
        const val MAX_CHARS = 64 * 1024

        /** 允许内置/用户/asset LUT id；禁止空白与引号等会被误用的字符。 */
        private val LUT_ID_REGEX = Regex("^[\\p{L}\\p{N}._:/\\-]{1,96}$")

        private fun clamp01(value: Float): Float =
            if (!value.isFinite()) 0f else value.coerceIn(0f, 1f)

        fun fromJsonString(raw: String?): EditRecipe? {
            if (raw.isNullOrBlank() || raw.length > MAX_CHARS) return null
            return try {
                val json = JSONObject(raw)
                val version = json.optInt("version", -1)
                if (version <= 0 || version > VERSION) return null
                val rawLut = json.optString("lut", "").trim()
                val logProfile = try {
                    LogProfile.valueOf(
                        json.optString("logProfile", LogProfile.NONE.name).uppercase(Locale.US)
                    )
                } catch (e: Exception) {
                    LogProfile.NONE
                }
                val lutStrength = json.optDouble("lutStrength", 1.0)
                val logStrength = json.optDouble("logStrength", 0.8)
                EditRecipe(
                    lutId = rawLut.takeIf { it.isNotEmpty() },
                    lutStrength = if (lutStrength.isFinite()) lutStrength.toFloat() else 1f,
                    logProfile = logProfile,
                    logStrength = if (logStrength.isFinite()) logStrength.toFloat() else 0.8f,
                    adjustments = AdjustmentSettings.fromJson(json.optJSONObject("adjustments")),
                    curves = CurveSet.fromJson(json.optJSONObject("curves")),
                    beautify = BeautifySettings.fromJson(json.optJSONObject("beautify"))
                ).sanitized()
            } catch (e: Exception) {
                null
            }
        }
    }
}
