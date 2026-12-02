package com.lumacraft.camera.capture

import android.content.Context
import android.media.ExifInterface
import android.net.Uri
import android.os.Environment
import android.util.Log
import org.json.JSONObject
import java.io.File

/** 拍摄位置；仅在原图 EXIF 已包含 GPS 时回填，本应用不主动申请定位权限。 */
data class GpsLocation(val latitude: Double, val longitude: Double)

/**
 * 拍摄元数据，写入 EXIF UserComment 的 `LC_META:{JSON}`。
 *
 * 字段与 docs/architecture.md 8.3 对齐；所有字段均可空，缺失时解析端退回标准 EXIF。
 * 本类不依赖相机对象，便于相册/Windows 端按同一 JSON 结构复用。
 */
data class CaptureMetadata(
    val version: Int = VERSION,
    val capturedAt: Long = System.currentTimeMillis(),
    val device: String = "",
    val lens: String = "",
    val iso: Int? = null,
    val shutterNs: Long? = null,
    val aperture: Float? = null,
    val focalLengthMm: Float? = null,
    val zoomRatio: Float? = null,
    val whiteBalanceKelvin: Int? = null,
    val exposureCompensation: Float? = null,
    val flash: Boolean = false,
    val focusDistance: Float? = null,
    val width: Int = 0,
    val height: Int = 0,
    val orientation: Int = 0,
    val gps: GpsLocation? = null,
    val lut: String? = null,
    val flatProfile: Boolean = false,
    val gyroCsv: String? = null,
    val app: String = APP_NAME
) {

    fun toJson(): JSONObject {
        val json = JSONObject()
        json.put("version", version)
        json.put("capturedAt", capturedAt.coerceAtLeast(0L))
        json.put("device", device.take(160))
        json.put("lens", lens.take(32))
        iso?.takeIf { it in 1..1_000_000 }?.let { json.put("iso", it) }
        putPositive(json, "shutterNs", shutterNs)
        putFinite(json, "aperture", aperture?.toDouble(), 0.0, 100.0)
        putFinite(json, "focalLengthMm", focalLengthMm?.toDouble(), 0.0, 5000.0)
        putFinite(json, "zoomRatio", zoomRatio?.toDouble(), 0.0, 1000.0)
        whiteBalanceKelvin?.takeIf { it in 1000..40000 }?.let {
            json.put("whiteBalanceKelvin", it)
        }
        putFinite(json, "exposureCompensation", exposureCompensation?.toDouble(), -30.0, 30.0)
        json.put("flash", flash)
        putFinite(json, "focusDistance", focusDistance?.toDouble(), 0.0, 1_000_000.0)
        json.put("width", width.coerceIn(0, 100_000))
        json.put("height", height.coerceIn(0, 100_000))
        json.put("orientation", normalizeOrientation(orientation))
        gps?.takeIf { isValidGps(it) }?.let {
            json.put(
                "gps",
                JSONObject()
                    .put("lat", it.latitude)
                    .put("lon", it.longitude)
            )
        }
        if (!lut.isNullOrBlank()) json.put("lut", lut.take(120))
        json.put("flatProfile", flatProfile)
        if (!gyroCsv.isNullOrBlank()) json.put("gyroCsv", gyroCsv.take(160))
        json.put("app", app)
        return json
    }

    fun toJsonString(): String = toJson().toString()

    /**
     * EXIF UserComment 部分设备/解析器按字节处理；把非 ASCII 字符转成 JSON `\uXXXX`，
     * 保证写入的字节流始终为 ASCII，同时 JSON 解析后仍能还原中文机型名。
     */
    fun toAsciiJsonString(): String {
        val raw = toJsonString()
        val builder = StringBuilder(raw.length + 16)
        for (ch in raw) {
            if (ch.code in 0x20..0x7E) {
                builder.append(ch)
            } else {
                builder.append("\\u")
                builder.append(ch.code.toString(16).padStart(4, '0'))
            }
        }
        return builder.toString()
    }

    companion object {
        const val VERSION = 1
        const val APP_NAME = "LumaCamera 1.0"

        fun fromJson(json: JSONObject?): CaptureMetadata? {
            if (json == null) return null
            if (json.optInt("version", -1) != VERSION) return null
            return try {
                val gpsObj = json.optJSONObject("gps")
                val gps = gpsObj?.let {
                    val lat = it.optDouble("lat", Double.NaN)
                    val lon = it.optDouble("lon", Double.NaN)
                    if (lat.isFinite() && lon.isFinite()) GpsLocation(lat, lon) else null
                }?.takeIf { isValidGps(it) }

                CaptureMetadata(
                    version = VERSION,
                    capturedAt = json.optLong("capturedAt", 0L).coerceAtLeast(0L),
                    device = json.optString("device", "").take(160),
                    lens = json.optString("lens", "").take(32),
                    iso = json.optInt("iso", -1).takeIf { it in 1..1_000_000 },
                    shutterNs = json.optLong("shutterNs", -1L).takeIf { it > 0L },
                    aperture = json.optDouble("aperture", Double.NaN)
                        .takeIf { it.isFinite() && it in 0.0..100.0 }?.toFloat(),
                    focalLengthMm = json.optDouble("focalLengthMm", Double.NaN)
                        .takeIf { it.isFinite() && it in 0.0..5000.0 }?.toFloat(),
                    zoomRatio = json.optDouble("zoomRatio", Double.NaN)
                        .takeIf { it.isFinite() && it in 0.0..1000.0 }?.toFloat(),
                    whiteBalanceKelvin = json.optDouble("whiteBalanceKelvin", Double.NaN)
                        .takeIf { it.isFinite() && it in 1000.0..40000.0 }?.toInt(),
                    exposureCompensation = json.optDouble("exposureCompensation", Double.NaN)
                        .takeIf { it.isFinite() && it in -30.0..30.0 }?.toFloat(),
                    flash = json.optBoolean("flash", false),
                    focusDistance = json.optDouble("focusDistance", Double.NaN)
                        .takeIf { it.isFinite() && it in 0.0..1_000_000.0 }?.toFloat(),
                    width = json.optInt("width", 0).coerceIn(0, 100_000),
                    height = json.optInt("height", 0).coerceIn(0, 100_000),
                    orientation = normalizeOrientation(json.optInt("orientation", 0)),
                    gps = gps,
                    lut = json.optString("lut", "").takeIf { it.isNotBlank() }?.take(120),
                    flatProfile = json.optBoolean("flatProfile", false),
                    gyroCsv = json.optString("gyroCsv", "").takeIf { it.isNotBlank() }?.take(160),
                    app = json.optString("app", APP_NAME).take(64)
                )
            } catch (e: Exception) {
                null
            }
        }

        fun fromJsonString(raw: String?): CaptureMetadata? {
            if (raw.isNullOrBlank() || raw.length > MAX_JSON_CHARS) return null
            return try {
                fromJson(JSONObject(raw))
            } catch (e: Exception) {
                null
            }
        }

        private const val MAX_JSON_CHARS = 16 * 1024

        private fun putFinite(
            json: JSONObject,
            key: String,
            value: Double?,
            min: Double = 0.0,
            max: Double = Double.MAX_VALUE
        ) {
            val v = value ?: return
            if (!v.isFinite() || v < min || v > max) return
            json.put(key, v)
        }

        private fun putPositive(json: JSONObject, key: String, value: Long?) {
            val v = value ?: return
            if (v <= 0L || v > Long.MAX_VALUE / 2) return
            json.put(key, v)
        }

        private fun normalizeOrientation(value: Int): Int = when (value) {
            90, 180, 270 -> value
            else -> 0
        }

        private fun isValidGps(gps: GpsLocation): Boolean {
            return gps.latitude.isFinite() && gps.longitude.isFinite() &&
                gps.latitude in -90.0..90.0 && gps.longitude in -180.0..180.0 &&
                !(gps.latitude == 0.0 && gps.longitude == 0.0)
        }
    }
}

/**
 * `LC_META` 的 EXIF 读写。
 *
 * - 写入使用 `android.media.ExifInterface(FileDescriptor)`（API 24+），在 MediaStore 返回的
 *   seekable FD 上原地写 UserComment，保留相机 HAL 产生的标准 EXIF；
 * - 任何失败（非 JPEG、FD 不可写、OEM Exif 实现异常）都只记录日志/旁车，绝不影响成片；
 * - 不申请定位权限，GPS 仅从原图已有 EXIF 回填。
 *
 * TODO：部分 OEM 的 ExifInterface 会重写整个 EXIF 段，可能在极少数机型上丢失厂商私有标签；
 * 已在真机上无法逐机型验证，失败时会保留应用外部目录中的 `.meta.json` 旁车。
 */
object ExifMetaStore {

    private const val TAG = "ExifMetaStore"
    const val PREFIX = "LC_META:"

    fun write(context: Context, uri: Uri, metadata: CaptureMetadata): Boolean {
        return try {
            val mime = try {
                context.contentResolver.getType(uri)
            } catch (e: Exception) {
                null
            }
            if (mime != null && !mime.equals("image/jpeg", ignoreCase = true)) {
                Log.w(TAG, "跳过 EXIF 写入：非 JPEG（$mime）")
                return false
            }
            val pfd = context.contentResolver.openFileDescriptor(uri, "rw") ?: return false
            pfd.use { descriptor ->
                val exif = ExifInterface(descriptor.fileDescriptor)
                exif.setAttribute(ExifInterface.TAG_USER_COMMENT, PREFIX + metadata.toAsciiJsonString())
                exif.saveAttributes()
            }
            true
        } catch (e: Exception) {
            Log.w(TAG, "写入 LC_META 失败（不影响成片）", e)
            false
        } catch (oom: OutOfMemoryError) {
            Log.w(TAG, "写入 LC_META 内存不足", oom)
            false
        }
    }

    fun read(context: Context, uri: Uri): CaptureMetadata? {
        return try {
            context.contentResolver.openInputStream(uri)?.use { stream ->
                val exif = ExifInterface(stream)
                val raw = exif.getAttribute(ExifInterface.TAG_USER_COMMENT) ?: return null
                val index = raw.indexOf(PREFIX)
                if (index < 0) return null
                CaptureMetadata.fromJsonString(raw.substring(index + PREFIX.length))
            }
        } catch (e: Exception) {
            Log.w(TAG, "读取 LC_META 失败", e)
            null
        } catch (oom: OutOfMemoryError) {
            Log.w(TAG, "读取 LC_META 内存不足", oom)
            null
        }
    }

    /** 照片旁车：应用外部文件目录 Pictures/LumaCraft。 */
    fun writePhotoSidecar(
        context: Context,
        baseName: String,
        metadata: CaptureMetadata
    ): File? {
        val root = context.getExternalFilesDir(Environment.DIRECTORY_PICTURES) ?: context.filesDir
        return writeSidecar(File(root, "LumaCraft"), baseName, metadata)
    }

    /** 视频旁车：应用外部文件目录 Movies/LumaCraft。 */
    fun writeVideoSidecar(
        context: Context,
        baseName: String,
        metadata: CaptureMetadata
    ): File? {
        val root = context.getExternalFilesDir(Environment.DIRECTORY_MOVIES) ?: context.filesDir
        return writeSidecar(File(root, "LumaCraft"), baseName, metadata)
    }

    private fun writeSidecar(directory: File, baseName: String, metadata: CaptureMetadata): File? {
        return try {
            if (!directory.exists() && !directory.mkdirs()) {
                Log.w(TAG, "无法创建旁车目录：${directory.absolutePath}")
                return null
            }
            val safeName = sanitizeBaseName(baseName)
            val target = File(directory, "$safeName.meta.json")
            val temp = File(directory, "$safeName.meta.json.${System.nanoTime()}.tmp")
            temp.writeText(metadata.toJsonString(), Charsets.UTF_8)
            if (!temp.renameTo(target)) {
                target.delete()
                if (!temp.renameTo(target)) {
                    temp.delete()
                    return null
                }
            }
            target
        } catch (e: Exception) {
            Log.w(TAG, "写入元数据旁车失败", e)
            null
        }
    }

    private fun sanitizeBaseName(raw: String): String {
        val cleaned = raw.substringBeforeLast('.', raw)
            .replace(Regex("[^A-Za-z0-9_\\-]"), "_")
            .trim('_')
            .take(80)
        return if (cleaned.isBlank()) "LumaCraft_${System.currentTimeMillis()}" else cleaned
    }
}
