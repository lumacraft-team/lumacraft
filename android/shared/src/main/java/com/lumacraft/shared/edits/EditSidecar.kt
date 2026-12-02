package com.lumacraft.shared.edits

import android.util.Log
import org.json.JSONObject
import java.io.File

/**
 * 编辑"旁车"（sidecar）：把 LUT/强度/曝光/对比度等非破坏性参数写在图片旁边的 JSON 里，
 * 首版编辑仍以"烘焙副本"保存，旁车结构预留给后续非破坏性编辑与跨端同步。
 *
 * 文件示例：
 * {"version":1,"lut":"film","strength":0.8,"exposure":0.2,"contrast":1.05}
 *
 * 健壮性：
 * - 读取前检查文件大小，避免损坏 JSON 撑爆内存；
 * - 未知/超出范围的数值钳制到安全区间，而不是让 UI 拿到非法参数；
 * - 版本高于本实现时返回 null，防止误读未来格式；
 * - 写入使用临时文件 + 重命名，避免进程被杀死留下半个文件。
 */
data class EditSidecar(
    /** 预设 id 或用户 LUT 名称；null 表示不应用 LUT。 */
    val lutId: String? = null,
    /** LUT 强度 0..1。 */
    val strength: Float = 1f,
    /** 曝光补偿（EV），-5..5。 */
    val exposure: Float = 0f,
    /** 对比度倍率，0..4，1 为原始。 */
    val contrast: Float = 1f,
    val version: Int = 1
) {

    fun toJson(): JSONObject = JSONObject().apply {
        put("version", version)
        if (!lutId.isNullOrBlank()) put("lut", lutId)
        put("strength", strength.toDouble())
        put("exposure", exposure.toDouble())
        put("contrast", contrast.toDouble())
    }

    fun toJsonString(): String = toJson().toString()

    /** 原子写入旁车文件；失败返回 false（已记录日志），不抛出异常。 */
    fun writeTo(file: File): Boolean {
        return try {
            val parent = file.parentFile
            if (parent != null && !parent.exists() && !parent.mkdirs()) {
                Log.w(TAG, "无法创建旁车目录：${parent.absolutePath}")
                return false
            }
            val temp = File(parent, "${file.name}.${System.nanoTime()}.tmp")
            temp.writeText(toJsonString(), Charsets.UTF_8)
            if (!temp.renameTo(file)) {
                // 某些文件系统不接受覆盖式 rename。
                file.delete()
                if (!temp.renameTo(file)) {
                    temp.delete()
                    return false
                }
            }
            true
        } catch (e: Exception) {
            Log.w(TAG, "写入编辑旁车失败：${file.name}", e)
            false
        }
    }

    companion object {
        private const val TAG = "EditSidecar"

        const val VERSION = 1
        const val MAX_FILE_BYTES = 64 * 1024L

        /** LUT id 仅允许字母/数字/下划线/点/连字符，长度 1..64，防止路径注入。 */
        private val LUT_ID_REGEX = Regex("^[\\p{L}\\p{N}._-]{1,64}$")

        /** 文件名清洗，避免创建越权路径。 */
        private val UNSAFE_FILE_CHARS = Regex("[\\\\/:*?\"<>|\\s]+")

        /**
         * 解析旁车 JSON。格式非法、版本过新、LUT id 非法时返回 null；
         * 数值越界会被钳制到安全范围。
         */
        fun fromJson(json: String?): EditSidecar? {
            if (json.isNullOrBlank()) return null
            if (json.length > MAX_FILE_BYTES) {
                Log.w(TAG, "旁车 JSON 过大：${json.length} 字符")
                return null
            }
            return try {
                val obj = JSONObject(json)
                val version = obj.optInt("version", -1)
                if (version <= 0 || version > VERSION) return null

                val rawLut = obj.optString("lut", "").trim()
                val lutId = if (rawLut.isEmpty()) {
                    null
                } else {
                    if (!LUT_ID_REGEX.matches(rawLut)) return null
                    rawLut
                }

                EditSidecar(
                    lutId = lutId,
                    strength = sanitize(obj.optDouble("strength", 1.0), 1.0, 0.0, 1.0),
                    exposure = sanitize(obj.optDouble("exposure", 0.0), 0.0, -5.0, 5.0),
                    contrast = sanitize(obj.optDouble("contrast", 1.0), 1.0, 0.0, 4.0),
                    version = version
                )
            } catch (e: Exception) {
                Log.w(TAG, "解析编辑旁车失败", e)
                null
            }
        }

        /** 从文件读取旁车；文件不存在、过大或解析失败返回 null。 */
        fun fromFile(file: File): EditSidecar? {
            return try {
                if (!file.isFile) return null
                val length = file.length()
                if (length <= 0L || length > MAX_FILE_BYTES) return null
                fromJson(file.readText(Charsets.UTF_8))
            } catch (e: Exception) {
                Log.w(TAG, "读取编辑旁车失败：${file.name}", e)
                null
            }
        }

        /** 图片文件对应的旁车文件：photo.jpg → photo.lumacraft.json。 */
        fun sidecarFileFor(photoFile: File): File =
            File(photoFile.parentFile, "${photoFile.nameWithoutExtension}.lumacraft.json")

        /**
         * 按保存目录 + 显示名生成旁车文件。显示名会做路径清洗，
         * 只保留基础名（去掉扩展名），防止 "../" 之类的穿越。
         */
        fun sidecarFileFor(directory: File, displayName: String): File {
            val base = displayName.substringBeforeLast('.', displayName)
                .replace(UNSAFE_FILE_CHARS, "_")
                .trim('_', '.', ' ')
                .take(80)
            val safeBase = if (base.isBlank()) "lumacraft_${System.currentTimeMillis()}" else base
            return File(directory, "$safeBase.lumacraft.json")
        }

        private fun sanitize(value: Double, fallback: Double, min: Double, max: Double): Float {
            if (!value.isFinite()) return fallback.toFloat()
            return value.coerceIn(min, max).toFloat()
        }
    }
}
