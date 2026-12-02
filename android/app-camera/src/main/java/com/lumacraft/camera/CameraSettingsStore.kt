package com.lumacraft.camera

import android.content.Context
import android.content.SharedPreferences
import com.lumacraft.shared.color.LogProfile

/**
 * 相机偏好设置。全部使用 SharedPreferences 同步写入（apply），
 * 即使进程被杀/旋转重建也能恢复 LUT、辅助开关与手动参数。
 */
class CameraSettingsStore(context: Context) {

    private val prefs: SharedPreferences =
        context.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    var lutId: String
        get() = prefs.getString(KEY_LUT_ID, "identity") ?: "identity"
        set(value) = prefs.edit().putString(KEY_LUT_ID, value).apply()

    var lutStrength: Float
        get() = prefs.getFloat(KEY_LUT_STRENGTH, 1f).coerceIn(0f, 1f)
        set(value) = prefs.edit().putFloat(KEY_LUT_STRENGTH, value.coerceIn(0f, 1f)).apply()

    var gridEnabled: Boolean
        get() = prefs.getBoolean(KEY_GRID, false)
        set(value) = prefs.edit().putBoolean(KEY_GRID, value).apply()

    var levelEnabled: Boolean
        get() = prefs.getBoolean(KEY_LEVEL, true)
        set(value) = prefs.edit().putBoolean(KEY_LEVEL, value).apply()

    var histogramEnabled: Boolean
        get() = prefs.getBoolean(KEY_HISTOGRAM, false)
        set(value) = prefs.edit().putBoolean(KEY_HISTOGRAM, value).apply()

    var simpleMode: Boolean
        get() = prefs.getBoolean(KEY_SIMPLE, false)
        set(value) = prefs.edit().putBoolean(KEY_SIMPLE, value).apply()

    var peakingEnabled: Boolean
        get() = prefs.getBoolean(KEY_PEAKING, false)
        set(value) = prefs.edit().putBoolean(KEY_PEAKING, value).apply()

    var zebraEnabled: Boolean
        get() = prefs.getBoolean(KEY_ZEBRA, false)
        set(value) = prefs.edit().putBoolean(KEY_ZEBRA, value).apply()

    var flattenEnabled: Boolean
        get() = prefs.getBoolean(KEY_FLATTEN, false)
        set(value) = prefs.edit().putBoolean(KEY_FLATTEN, value).apply()

    /** 平化预览 / 还原工具使用的模拟 Log 曲线；非法值回退 S-Log3。 */
    var logProfileName: String
        get() {
            val stored = prefs.getString(KEY_LOG_PROFILE, LogProfile.S_LOG3.name)
            return runCatching { LogProfile.valueOf(stored ?: "") }
                .getOrDefault(LogProfile.S_LOG3)
                .name
        }
        set(value) {
            val normalized = runCatching { LogProfile.valueOf(value) }
                .getOrDefault(LogProfile.S_LOG3)
            prefs.edit().putString(KEY_LOG_PROFILE, normalized.name).apply()
        }

    /** 拍摄完成后是否在相机内展示 3 条端侧自动调色建议（可关闭以省电）。 */
    var autoGradeEnabled: Boolean
        get() = prefs.getBoolean(KEY_AUTO_GRADE, true)
        set(value) = prefs.edit().putBoolean(KEY_AUTO_GRADE, value).apply()

    var saveLutCopy: Boolean
        get() = prefs.getBoolean(KEY_SAVE_LUT_COPY, false)
        set(value) = prefs.edit().putBoolean(KEY_SAVE_LUT_COPY, value).apply()

    /** AI 自动滤镜开关：端侧分析预览场景并自动选择 LUT。 */
    var aiFilterEnabled: Boolean
        get() = prefs.getBoolean(KEY_AI_FILTER, true)
        set(value) = prefs.edit().putBoolean(KEY_AI_FILTER, value).apply()

    /** AI 滤镜写入照片：在保留原图的同时额外生成一份套用 AI LUT 的副本。 */
    var aiLutCopyEnabled: Boolean
        get() = prefs.getBoolean(KEY_AI_LUT_COPY, true)
        set(value) = prefs.edit().putBoolean(KEY_AI_LUT_COPY, value).apply()

    /**
     * 本地自动优化：拍照后按相机内参/EXIF 生成 `_AUTO` 副本，原图永久保留。
     * 默认开启；缺失参数时由 AutoOptimizer 跳过对应阶段。
     */
    var autoOptimizeEnabled: Boolean
        get() = prefs.getBoolean(KEY_AUTO_OPTIMIZE, true)
        set(value) = prefs.edit().putBoolean(KEY_AUTO_OPTIMIZE, value).apply()

    var peakingThresholdPercent: Int
        get() = prefs.getInt(KEY_PEAKING_THRESHOLD, 12).coerceIn(1, 40)
        set(value) = prefs.edit().putInt(KEY_PEAKING_THRESHOLD, value.coerceIn(1, 40)).apply()

    var zebraThresholdPercent: Int
        get() = prefs.getInt(KEY_ZEBRA_THRESHOLD, 95).coerceIn(80, 100)
        set(value) = prefs.edit().putInt(KEY_ZEBRA_THRESHOLD, value.coerceIn(80, 100)).apply()

    var gyroRecordingEnabled: Boolean
        get() = prefs.getBoolean(KEY_GYRO, false)
        set(value) = prefs.edit().putBoolean(KEY_GYRO, value).apply()

    var use4kVideo: Boolean
        get() = prefs.getBoolean(KEY_4K, false)
        set(value) = prefs.edit().putBoolean(KEY_4K, value).apply()

    var flashMode: Int
        get() = prefs.getInt(KEY_FLASH, 2) // 默认 AUTO，与 ImageCapture.FLASH_MODE_AUTO 对齐。
        set(value) = prefs.edit().putInt(KEY_FLASH, value).apply()

    var timerSeconds: Int
        get() = when (prefs.getInt(KEY_TIMER, 0)) {
            3, 10 -> prefs.getInt(KEY_TIMER, 0)
            else -> 0
        }
        set(value) = prefs.edit().putInt(KEY_TIMER, if (value in intArrayOf(3, 10)) value else 0).apply()

    /** 照片目标尺寸；0×0 表示让 CameraX 选择最高分辨率。 */
    var photoTargetWidth: Int
        get() = prefs.getInt(KEY_PHOTO_WIDTH, 0).coerceAtLeast(0)
        set(value) = prefs.edit().putInt(KEY_PHOTO_WIDTH, value.coerceAtLeast(0)).apply()

    var photoTargetHeight: Int
        get() = prefs.getInt(KEY_PHOTO_HEIGHT, 0).coerceAtLeast(0)
        set(value) = prefs.edit().putInt(KEY_PHOTO_HEIGHT, value.coerceAtLeast(0)).apply()

    /** 拍摄比例：original / 4_3 / 16_9 / 1_1 / 3_2；默认原画（最高）。 */
    var photoAspectKey: String
        get() = prefs.getString(KEY_PHOTO_ASPECT, "original") ?: "original"
        set(value) = prefs.edit().putString(KEY_PHOTO_ASPECT, value).apply()

    var lastMediaUri: String?
        get() = prefs.getString(KEY_LAST_MEDIA, null)
        set(value) = prefs.edit().putString(KEY_LAST_MEDIA, value).apply()

    var permissionRequestedBefore: Boolean
        get() = prefs.getBoolean(KEY_PERMISSION_REQUESTED, false)
        set(value) = prefs.edit().putBoolean(KEY_PERMISSION_REQUESTED, value).apply()

    fun loadManualSettings(): ManualSettings {
        return ManualSettings(
            exposureManual = prefs.getBoolean(KEY_EXPOSURE_MANUAL, false),
            iso = prefs.getInt(KEY_ISO, 100),
            shutterNs = prefs.getLong(KEY_SHUTTER, 16_666_667L),
            wbManual = prefs.getBoolean(KEY_WB_MANUAL, false),
            wbKelvin = prefs.getInt(KEY_WB_KELVIN, 5200),
            focusManual = prefs.getBoolean(KEY_FOCUS_MANUAL, false),
            focusPosition = prefs.getFloat(KEY_FOCUS_POSITION, 0f).coerceIn(0f, 1f),
            evIndex = prefs.getInt(KEY_EV, 0),
            antiBandingMode = if (prefs.contains(KEY_ANTIBANDING)) {
                prefs.getInt(KEY_ANTIBANDING, 0)
            } else {
                null
            },
            videoStabilizationMode = if (prefs.contains(KEY_STABILIZATION)) {
                prefs.getInt(KEY_STABILIZATION, 0)
            } else {
                null
            }
        )
    }

    fun saveManualSettings(settings: ManualSettings) {
        val editor = prefs.edit()
            .putBoolean(KEY_EXPOSURE_MANUAL, settings.exposureManual)
            .putInt(KEY_ISO, settings.iso)
            .putLong(KEY_SHUTTER, settings.shutterNs)
            .putBoolean(KEY_WB_MANUAL, settings.wbManual)
            .putInt(KEY_WB_KELVIN, settings.wbKelvin)
            .putBoolean(KEY_FOCUS_MANUAL, settings.focusManual)
            .putFloat(KEY_FOCUS_POSITION, settings.focusPosition)
            .putInt(KEY_EV, settings.evIndex)
        if (settings.antiBandingMode != null) {
            editor.putInt(KEY_ANTIBANDING, settings.antiBandingMode)
        } else {
            editor.remove(KEY_ANTIBANDING)
        }
        if (settings.videoStabilizationMode != null) {
            editor.putInt(KEY_STABILIZATION, settings.videoStabilizationMode)
        } else {
            editor.remove(KEY_STABILIZATION)
        }
        editor.apply()
    }

    fun favorites(): Set<String> {
        // getStringSet 返回的集合可能被框架复用，复制后再交给调用方。
        return prefs.getStringSet(KEY_FAVORITES, emptySet())?.toSet() ?: emptySet()
    }

    /** 返回 true 表示本次操作加入了收藏，false 表示取消了收藏。 */
    fun toggleFavorite(id: String): Boolean {
        val set = favorites().toMutableSet()
        val added = set.add(id)
        if (!added) set.remove(id)
        prefs.edit().putStringSet(KEY_FAVORITES, set).apply()
        return added
    }

    companion object {
        private const val PREFS_NAME = "lumacamera_settings"
        private const val KEY_LUT_ID = "lut_id"
        private const val KEY_LUT_STRENGTH = "lut_strength"
        private const val KEY_GRID = "grid"
        private const val KEY_LEVEL = "level"
        private const val KEY_HISTOGRAM = "histogram"
        private const val KEY_SIMPLE = "simple"
        private const val KEY_PEAKING = "peaking"
        private const val KEY_ZEBRA = "zebra"
        private const val KEY_FLATTEN = "flatten"
        private const val KEY_LOG_PROFILE = "log_profile"
        private const val KEY_AUTO_GRADE = "auto_grade"
        private const val KEY_SAVE_LUT_COPY = "save_lut_copy"
        private const val KEY_AI_FILTER = "ai_filter"
        private const val KEY_AI_LUT_COPY = "ai_lut_copy"
        private const val KEY_AUTO_OPTIMIZE = "auto_optimize"
        private const val KEY_GYRO = "gyro_record"
        private const val KEY_PEAKING_THRESHOLD = "peaking_threshold"
        private const val KEY_ZEBRA_THRESHOLD = "zebra_threshold"
        private const val KEY_4K = "video_4k"
        private const val KEY_FLASH = "flash"
        private const val KEY_TIMER = "timer"
        private const val KEY_PHOTO_WIDTH = "photo_width"
        private const val KEY_PHOTO_HEIGHT = "photo_height"
        private const val KEY_PHOTO_ASPECT = "photo_aspect"
        private const val KEY_LAST_MEDIA = "last_media_uri"
        private const val KEY_PERMISSION_REQUESTED = "permission_requested"
        private const val KEY_EXPOSURE_MANUAL = "exposure_manual"
        private const val KEY_ISO = "iso"
        private const val KEY_SHUTTER = "shutter_ns"
        private const val KEY_WB_MANUAL = "wb_manual"
        private const val KEY_WB_KELVIN = "wb_kelvin"
        private const val KEY_FOCUS_MANUAL = "focus_manual"
        private const val KEY_FOCUS_POSITION = "focus_position"
        private const val KEY_EV = "ev_index"
        private const val KEY_ANTIBANDING = "antibanding"
        private const val KEY_STABILIZATION = "stabilization"
        private const val KEY_FAVORITES = "lut_favorites"
    }
}
