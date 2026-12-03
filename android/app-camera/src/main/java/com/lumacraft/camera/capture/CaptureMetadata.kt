package com.lumacraft.camera.capture

import android.content.Context
import android.media.ExifInterface
import android.net.Uri
import android.os.Environment
import android.util.Log
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import kotlin.math.abs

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
    /** 对焦距离（米），与 [focusDistance] 同义；新增显式字段便于新读取端使用。 */
    val focusDistanceMeters: Float? = null,
    /** 35mm 等效焦距；由物理焦距、传感器对角线与变焦比估算。 */
    val focalLength35mm: Float? = null,
    val sensorWidthMm: Float? = null,
    val sensorHeightMm: Float? = null,
    /** SENSOR_INFO_PIXEL_ARRAY_SIZE（仅记录，供诊断）。 */
    val sensorPixelArrayWidth: Int? = null,
    val sensorPixelArrayHeight: Int? = null,
    /**
     * LENS_INTRINSIC_CALIBRATION 的参考尺寸：SENSOR_INFO_PRE_CORRECTION_ACTIVE_ARRAY_SIZE，
     * 缺失时退回 ACTIVE_ARRAY/PIXEL_ARRAY。畸变校正按 输出尺寸/参考尺寸 缩放内参。
     */
    val intrinsicReferenceWidth: Int? = null,
    val intrinsicReferenceHeight: Int? = null,
    /**
     * 处理后的 JPEG 是否已由 HAL 做过几何畸变校正
     * （ACTIVE_ARRAY 与 PRE_CORRECTION_ACTIVE_ARRAY 不一致时为 true）。
     * 为 true 时本地不再重复校正，避免二次畸变。
     */
    val distortionAlreadyCorrected: Boolean? = null,
    val principalPointX: Float? = null,
    val principalPointY: Float? = null,
    val focalLengthPxX: Float? = null,
    val focalLengthPxY: Float? = null,
    val skew: Float? = null,
    /**
     * 畸变系数 [k1, k2, k3, p1, p2]（OpenCV/设计文档约定）。
     * Camera2 LENS_DISTORTION 为 5 项；少数 OEM 返回旧 radialDistortion 风格
     * 6 项 [κ0, k1, k2, k3, p1, p2] 时，读取端校验 κ0≈1 后去掉常数项。
     */
    val distortion: List<Float>? = null,
    val minFocusDistanceDiopters: Float? = null,
    /** 白平衡色调（绿-洋红轴）；Android 无公开 API 时为空。 */
    val wbTint: Float? = null,
    /** 拍摄瞬间 Camera2 白平衡增益（仅为诊断记录，JPEG 已应用过）。 */
    val wbGainR: Float? = null,
    val wbGainB: Float? = null,
    val sceneMode: Int? = null,
    /** `_AUTO` 副本是否已成功生成；原图元数据保持 null。 */
    val autoOptimizeApplied: Boolean? = null,
    /** `_AUTO` 副本的参数快照/跳过原因（紧凑 JSON 字符串，最多 4000 字符）。 */
    val autoOptimizeProfile: String? = null,
    /** `_AI` 增强副本是否已成功生成；原图元数据保持 null。 */
    val aiEnhanceApplied: Boolean? = null,
    /** `_AI` 副本的参数快照（场景、调参、LUT、跳过原因）。 */
    val aiEnhanceProfile: String? = null,
    val width: Int = 0,
    val height: Int = 0,
    val orientation: Int = 0,
    val gps: GpsLocation? = null,
    val lut: String? = null,
    val flatProfile: Boolean = false,
    val gyroCsv: String? = null,
    /**
     * 录像开始瞬间的 `SystemClock.elapsedRealtimeNanos()`。
     * 与 `SensorEvent.timestamp` 同一时钟，SLAM 导出据此把 IMU 对齐到视频第 0 帧。
     */
    val videoStartElapsedNs: Long? = null,
    /** 录像开始瞬间的 Unix 墙钟毫秒，用于与外部日志/其他设备对齐。 */
    val videoStartWallMs: Long? = null,
    /** 录像时长（纳秒）；来自 CameraX RecordingStats。 */
    val videoDurationNs: Long? = null,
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
        putFinite(json, "focusDistanceMeters", focusDistanceMeters?.toDouble(), 0.0, 1_000_000.0)
        putFinite(json, "focalLength35mm", focalLength35mm?.toDouble(), 0.0, 100_000.0)
        putFinite(json, "sensorWidthMm", sensorWidthMm?.toDouble(), 0.0, 1000.0)
        putFinite(json, "sensorHeightMm", sensorHeightMm?.toDouble(), 0.0, 1000.0)
        putPositiveInt(json, "sensorPixelArrayWidth", sensorPixelArrayWidth)
        putPositiveInt(json, "sensorPixelArrayHeight", sensorPixelArrayHeight)
        putPositiveInt(json, "intrinsicReferenceWidth", intrinsicReferenceWidth)
        putPositiveInt(json, "intrinsicReferenceHeight", intrinsicReferenceHeight)
        distortionAlreadyCorrected?.let { json.put("distortionAlreadyCorrected", it) }
        putFinite(json, "principalPointX", principalPointX?.toDouble(), -100_000.0, 100_000.0)
        putFinite(json, "principalPointY", principalPointY?.toDouble(), -100_000.0, 100_000.0)
        putFinite(json, "focalLengthPxX", focalLengthPxX?.toDouble(), 0.0, 1_000_000.0)
        putFinite(json, "focalLengthPxY", focalLengthPxY?.toDouble(), 0.0, 1_000_000.0)
        putFinite(json, "skew", skew?.toDouble(), -100.0, 100.0)
        putDistortion(json, distortion)
        putFinite(json, "minFocusDistanceDiopters", minFocusDistanceDiopters?.toDouble(), 0.0, 1000.0)
        putFinite(json, "wbTint", wbTint?.toDouble(), -100.0, 100.0)
        putFinite(json, "wbGainR", wbGainR?.toDouble(), 0.0, 10.0)
        putFinite(json, "wbGainB", wbGainB?.toDouble(), 0.0, 10.0)
        sceneMode?.takeIf { it >= 0 }?.let { json.put("sceneMode", it) }
        autoOptimizeApplied?.let { json.put("autoOptimizeApplied", it) }
        if (!autoOptimizeProfile.isNullOrBlank()) {
            val capped = autoOptimizeProfile.take(MAX_PROFILE_CHARS)
            // 优先写成嵌套 JSON 对象；解析失败（截断/旧格式）时退回字符串，读取端两种都接受。
            val parsed = try {
                JSONObject(capped)
            } catch (e: Exception) {
                null
            }
            json.put("autoOptimizeProfile", parsed ?: capped)
        }
        aiEnhanceApplied?.let { json.put("aiEnhanceApplied", it) }
        if (!aiEnhanceProfile.isNullOrBlank()) {
            val capped = aiEnhanceProfile.take(MAX_PROFILE_CHARS)
            val parsed = try {
                JSONObject(capped)
            } catch (e: Exception) {
                null
            }
            json.put("aiEnhanceProfile", parsed ?: capped)
        }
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
        putPositive(json, "videoStartElapsedNs", videoStartElapsedNs)
        putPositive(json, "videoStartWallMs", videoStartWallMs)
        putPositive(json, "videoDurationNs", videoDurationNs)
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
                    focusDistanceMeters = json.optDouble("focusDistanceMeters", Double.NaN)
                        .takeIf { it.isFinite() && it in 0.0..1_000_000.0 }?.toFloat(),
                    focalLength35mm = json.optDouble("focalLength35mm", Double.NaN)
                        .takeIf { it.isFinite() && it in 0.0..100_000.0 }?.toFloat(),
                    sensorWidthMm = json.optDouble("sensorWidthMm", Double.NaN)
                        .takeIf { it.isFinite() && it in 0.0..1000.0 }?.toFloat(),
                    sensorHeightMm = json.optDouble("sensorHeightMm", Double.NaN)
                        .takeIf { it.isFinite() && it in 0.0..1000.0 }?.toFloat(),
                    sensorPixelArrayWidth = json.optInt("sensorPixelArrayWidth", -1)
                        .takeIf { it in 1..100_000 },
                    sensorPixelArrayHeight = json.optInt("sensorPixelArrayHeight", -1)
                        .takeIf { it in 1..100_000 },
                    intrinsicReferenceWidth = json.optInt("intrinsicReferenceWidth", -1)
                        .takeIf { it in 1..100_000 },
                    intrinsicReferenceHeight = json.optInt("intrinsicReferenceHeight", -1)
                        .takeIf { it in 1..100_000 },
                    distortionAlreadyCorrected = if (json.has("distortionAlreadyCorrected")) {
                        json.optBoolean("distortionAlreadyCorrected", false)
                    } else {
                        null
                    },
                    principalPointX = json.optDouble("principalPointX", Double.NaN)
                        .takeIf { it.isFinite() && it in -100_000.0..100_000.0 }?.toFloat(),
                    principalPointY = json.optDouble("principalPointY", Double.NaN)
                        .takeIf { it.isFinite() && it in -100_000.0..100_000.0 }?.toFloat(),
                    focalLengthPxX = json.optDouble("focalLengthPxX", Double.NaN)
                        .takeIf { it.isFinite() && it in 0.0..1_000_000.0 }?.toFloat(),
                    focalLengthPxY = json.optDouble("focalLengthPxY", Double.NaN)
                        .takeIf { it.isFinite() && it in 0.0..1_000_000.0 }?.toFloat(),
                    skew = json.optDouble("skew", Double.NaN)
                        .takeIf { it.isFinite() && it in -100.0..100.0 }?.toFloat(),
                    distortion = parseDistortion(json.optJSONArray("distortion")),
                    minFocusDistanceDiopters = json.optDouble(
                        "minFocusDistanceDiopters", Double.NaN
                    ).takeIf { it.isFinite() && it in 0.0..1000.0 }?.toFloat(),
                    wbTint = json.optDouble("wbTint", Double.NaN)
                        .takeIf { it.isFinite() && it in -100.0..100.0 }?.toFloat(),
                    wbGainR = json.optDouble("wbGainR", Double.NaN)
                        .takeIf { it.isFinite() && it in 0.0..10.0 }?.toFloat(),
                    wbGainB = json.optDouble("wbGainB", Double.NaN)
                        .takeIf { it.isFinite() && it in 0.0..10.0 }?.toFloat(),
                    sceneMode = json.optInt("sceneMode", -1).takeIf { it >= 0 },
                    autoOptimizeApplied = if (json.has("autoOptimizeApplied")) {
                        json.optBoolean("autoOptimizeApplied", false)
                    } else {
                        null
                    },
                    autoOptimizeProfile = (
                        json.optJSONObject("autoOptimizeProfile")?.toString()
                            ?: json.optString("autoOptimizeProfile", "")
                        ).takeIf { it.isNotBlank() }?.take(MAX_PROFILE_CHARS),
                    aiEnhanceApplied = if (json.has("aiEnhanceApplied")) {
                        json.optBoolean("aiEnhanceApplied", false)
                    } else {
                        null
                    },
                    aiEnhanceProfile = (
                        json.optJSONObject("aiEnhanceProfile")?.toString()
                            ?: json.optString("aiEnhanceProfile", "")
                        ).takeIf { it.isNotBlank() }?.take(MAX_PROFILE_CHARS),
                    width = json.optInt("width", 0).coerceIn(0, 100_000),
                    height = json.optInt("height", 0).coerceIn(0, 100_000),
                    orientation = normalizeOrientation(json.optInt("orientation", 0)),
                    gps = gps,
                    lut = json.optString("lut", "").takeIf { it.isNotBlank() }?.take(120),
                    flatProfile = json.optBoolean("flatProfile", false),
                    gyroCsv = json.optString("gyroCsv", "").takeIf { it.isNotBlank() }?.take(160),
                    videoStartElapsedNs = json.optLong("videoStartElapsedNs", -1L)
                        .takeIf { it > 0L },
                    videoStartWallMs = json.optLong("videoStartWallMs", -1L)
                        .takeIf { it > 0L },
                    videoDurationNs = json.optLong("videoDurationNs", -1L)
                        .takeIf { it > 0L },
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
        private const val MAX_PROFILE_CHARS = 4000

        private fun putPositiveInt(json: JSONObject, key: String, value: Int?) {
            val v = value ?: return
            if (v <= 0 || v > 100_000) return
            json.put(key, v)
        }

        private fun putDistortion(json: JSONObject, distortion: List<Float>?) {
            val values = distortion ?: return
            if (values.size < 5) return
            val array = JSONArray()
            for (i in 0 until 5) {
                val value = values[i]
                if (!value.isFinite() || abs(value) > 100f) return
                array.put(value.toDouble())
            }
            json.put("distortion", array)
        }

        private fun parseDistortion(array: JSONArray?): List<Float>? {
            if (array == null || array.length() < 5) return null
            val values = ArrayList<Float>(5)
            for (i in 0 until 5) {
                val value = array.optDouble(i, Double.NaN)
                if (!value.isFinite() || abs(value) > 100.0) return null
                values.add(value.toFloat())
            }
            return values
        }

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
