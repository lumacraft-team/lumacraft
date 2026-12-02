package com.lumacraft.gallery.util

import java.text.SimpleDateFormat
import java.util.Calendar
import java.util.Date
import java.util.Locale
import kotlin.math.abs

/** 日期/大小/快门格式化工具，全部做了非法值兜底，UI 调用无需 try/catch。 */
object Formatters {

    private const val DAY_MS = 24L * 60L * 60L * 1000L

    /** 当天 0 点的时间戳；非法输入返回 0（显示为"未知日期"）。 */
    fun dayStart(timeMs: Long): Long {
        if (timeMs <= 0L) return 0L
        return try {
            val calendar = Calendar.getInstance()
            calendar.timeInMillis = timeMs
            calendar.set(Calendar.HOUR_OF_DAY, 0)
            calendar.set(Calendar.MINUTE, 0)
            calendar.set(Calendar.SECOND, 0)
            calendar.set(Calendar.MILLISECOND, 0)
            calendar.timeInMillis
        } catch (e: Exception) {
            0L
        }
    }

    fun dayTitle(dayStartMs: Long): String {
        if (dayStartMs <= 0L) return "未知日期"
        val today = dayStart(System.currentTimeMillis())
        val yesterday = today - DAY_MS
        return when (dayStartMs) {
            today -> "今天"
            yesterday -> "昨天"
            else -> try {
                SimpleDateFormat("M月d日 EEEE", Locale.CHINA).format(Date(dayStartMs))
            } catch (e: Exception) {
                "未知日期"
            }
        }
    }

    fun dateTime(timeMs: Long): String {
        if (timeMs <= 0L) return "时间未知"
        return try {
            SimpleDateFormat("yyyy年M月d日 HH:mm", Locale.CHINA).format(Date(timeMs))
        } catch (e: Exception) {
            "时间未知"
        }
    }

    fun time(timeMs: Long): String {
        if (timeMs <= 0L) return ""
        return try {
            SimpleDateFormat("HH:mm", Locale.CHINA).format(Date(timeMs))
        } catch (e: Exception) {
            ""
        }
    }

    fun bytes(size: Long): String {
        if (size <= 0L) return "—"
        val kb = 1024.0
        val mb = kb * 1024
        val gb = mb * 1024
        return when {
            size >= gb -> String.format(Locale.US, "%.2f GB", size / gb)
            size >= mb -> String.format(Locale.US, "%.1f MB", size / mb)
            size >= kb -> String.format(Locale.US, "%.0f KB", size / kb)
            else -> "$size B"
        }
    }

    fun shutter(seconds: Double?): String {
        if (seconds == null || !seconds.isFinite() || seconds <= 0.0) return "—"
        return if (seconds >= 1.0) {
            String.format(Locale.US, "%.1f s", seconds)
        } else {
            val denominator = (1.0 / seconds).toInt()
            "1/$denominator s"
        }
    }

    fun aperture(fNumber: Double?): String {
        if (fNumber == null || !fNumber.isFinite() || fNumber <= 0.0) return "—"
        return String.format(Locale.US, "f/%.1f", fNumber)
    }

    fun iso(value: Int?): String =
        if (value == null || value <= 0) "—" else "ISO $value"

    fun focalLength(mm: Double?): String {
        if (mm == null || !mm.isFinite() || mm <= 0.0) return "—"
        return String.format(Locale.US, "%.1f mm", mm)
    }

    fun gps(latitude: Double?, longitude: Double?): String {
        if (latitude == null || longitude == null) return "—"
        if (!latitude.isFinite() || !longitude.isFinite()) return "—"
        if (abs(latitude) > 90.0 || abs(longitude) > 180.0) return "—"
        return String.format(Locale.US, "%.5f, %.5f", latitude, longitude)
    }

    /** 百分比展示：0..1 → 0..100，非法值按 0。 */
    fun percent(value: Float): Int {
        if (!value.isFinite()) return 0
        return (value.coerceIn(0f, 1f) * 100f + 0.5f).toInt()
    }
}
