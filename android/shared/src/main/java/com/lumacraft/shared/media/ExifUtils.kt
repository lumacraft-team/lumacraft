package com.lumacraft.shared.media

import android.content.Context
import android.graphics.Bitmap
import android.graphics.Matrix
import android.media.ExifInterface
import android.net.Uri
import android.util.Log
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.File
import java.io.InputStream
import java.text.ParseException
import java.text.SimpleDateFormat
import java.util.Locale
import java.util.TimeZone

/**
 * 从 EXIF 读取的元数据快照。所有字段可空，缺失时不影响调用方继续展示图片。
 */
data class ExifMetadata(
    val width: Int? = null,
    val height: Int? = null,
    val orientation: Int = ExifInterface.ORIENTATION_UNDEFINED,
    val dateTakenMs: Long? = null,
    val latitude: Double? = null,
    val longitude: Double? = null,
    val make: String? = null,
    val model: String? = null,
    val iso: Int? = null,
    val exposureTimeSeconds: Double? = null,
    val fNumber: Double? = null,
    val focalLengthMm: Double? = null,
    /** WhiteBalance 标签：0=自动，1=手动；缺失为 null。 */
    val whiteBalance: Int? = null,
    /** LightSource 标签原值（EXIF 光源枚举）。 */
    val lightSource: Int? = null,
    /** Flash 标签位域：bit0 表示实际闪光。 */
    val flash: Int? = null,
    /** SceneCaptureType 标签：0=标准、1=风景、2=人像、3=夜景。 */
    val sceneCaptureType: Int? = null,
    /** 曝光补偿，单位 EV。 */
    val exposureBias: Double? = null,
    /** 最大光圈（APEX 值）。 */
    val maxAperture: Double? = null,
    /** 主体距离（米）。 */
    val subjectDistance: Double? = null,
    val digitalZoomRatio: Double? = null,
    /** 35mm 等效焦距（EXIF FocalLengthIn35mmFilm）。 */
    val focalLength35mm: Int? = null,
    val lensMake: String? = null,
    val lensModel: String? = null,
    /** 色彩空间：1=sRGB，2=Adobe RGB，0xFFFF=未校准。 */
    val colorSpace: Int? = null,
    /** EXIF 像素尺寸；部分设备只写 PixelX/YDimension 而不写 ImageWidth/Length。 */
    val pixelXDimension: Int? = null,
    val pixelYDimension: Int? = null,
    /** DateTimeOriginal 原始字符串（未解析）。 */
    val datetimeOriginal: String? = null,
    /** 是否检测到厂商 MakerNote（只记录存在性，不解析内容）。 */
    val makerNotePresent: Boolean = false
) {
    /** 是否包含相机拍摄特征；用于截图判定的辅助信号。 */
    val hasCameraExif: Boolean
        get() = make != null || model != null || iso != null ||
            exposureTimeSeconds != null || fNumber != null ||
            lensModel != null || focalLength35mm != null

    /**
     * 粗略旋转角，仅用于只需要旋转的场景。
     * 镜像方向（2/4/5/7）返回 0：单纯旋转会丢失镜像效果，必须用 [ExifUtils.applyOrientation]。
     */
    val rotationDegrees: Int
        get() = when (orientation) {
            ExifInterface.ORIENTATION_ROTATE_90 -> 90
            ExifInterface.ORIENTATION_ROTATE_180 -> 180
            ExifInterface.ORIENTATION_ROTATE_270 -> 270
            else -> 0
        }
}

/**
 * EXIF 读取与方向校正。
 *
 * 使用系统 `android.media.ExifInterface`（API 24+），不引入额外依赖；读取只发生在 IO 线程，
 * 任何损坏文件/权限问题都返回 null，绝不把异常抛给相册 UI。
 *
 * 已知限制：EXTIF 的 DateTimeOriginal 不带时区时，按设备本地时区解释；跨时区拍摄的照片
 * 时间可能偏差数小时（TODO：后续引入 EXIF OffsetTimeOriginal 缺失时的用户校正）。
 */
object ExifUtils {

    private const val TAG = "ExifUtils"
    private const val MAX_ATTRIBUTE_CHARS = 256
    private const val MAX_DEVICE_CHARS = 160
    private const val MAX_LENS_CHARS = 120
    private const val MAX_DATETIME_CHARS = 40
    private const val MAX_OFFSET_CHARS = 16
    private const val TAG_LENS_MAKE_RAW = "LensMake"
    private const val TAG_LENS_MODEL_RAW = "LensModel"

    private val DATE_FORMATS = arrayOf(
        "yyyy:MM:dd HH:mm:ss",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy:MM:dd HH:mm:ss.SSS"
    )

    private val OFFSET_REGEX = Regex("^([+-])(\\d{2}):(\\d{2})$")

    /** 从输入流读取 EXIF。流由调用方关闭。 */
    fun read(stream: InputStream): ExifMetadata? {
        return try {
            val exif = ExifInterface(stream)
            buildMetadata(exif)
        } catch (e: Exception) {
            Log.w(TAG, "读取 EXIF 失败", e)
            null
        } catch (oom: OutOfMemoryError) {
            Log.w(TAG, "读取 EXIF 内存不足", oom)
            null
        }
    }

    suspend fun readFromUri(context: Context, uri: Uri): ExifMetadata? = withContext(Dispatchers.IO) {
        try {
            context.contentResolver.openInputStream(uri)?.use { stream -> read(stream) }
        } catch (e: Exception) {
            Log.w(TAG, "从 Uri 读取 EXIF 失败：$uri", e)
            null
        }
    }

    fun readFromFile(file: File): ExifMetadata? {
        if (!file.isFile) return null
        return try {
            file.inputStream().use { stream -> read(stream) }
        } catch (e: Exception) {
            Log.w(TAG, "从文件读取 EXIF 失败：${file.name}", e)
            null
        }
    }

    /**
     * 按 EXIF 方向校正位图。
     *
     * 方向为 NORMAL/UNDEFINED 时原样返回入参（不复制，避免大图多占一份内存）；
     * 其他方向返回新 Bitmap，调用方不再需要原图时应自行 recycle。
     * 内存不足或位图已回收时返回 null。
     *
     * TODO：TRANSPOSE/TRANSVERSE（5/7）的镜像+旋转组合在不同厂商相机上需真机校验，
     * 当前实现遵循 Android 官方文档的矩阵顺序。
     */
    fun applyOrientation(source: Bitmap, orientation: Int): Bitmap? {
        if (source.isRecycled) return null
        if (source.width <= 0 || source.height <= 0) return null

        val matrix = Matrix()
        when (orientation) {
            ExifInterface.ORIENTATION_FLIP_HORIZONTAL -> matrix.setScale(-1f, 1f)
            ExifInterface.ORIENTATION_ROTATE_180 -> matrix.setRotate(180f)
            ExifInterface.ORIENTATION_FLIP_VERTICAL -> matrix.setScale(1f, -1f)
            ExifInterface.ORIENTATION_TRANSPOSE -> {
                matrix.setRotate(90f)
                matrix.postScale(-1f, 1f)
            }
            ExifInterface.ORIENTATION_ROTATE_90 -> matrix.setRotate(90f)
            ExifInterface.ORIENTATION_TRANSVERSE -> {
                matrix.setRotate(-90f)
                matrix.postScale(-1f, 1f)
            }
            ExifInterface.ORIENTATION_ROTATE_270 -> matrix.setRotate(-90f)
            else -> return source
        }

        return try {
            Bitmap.createBitmap(source, 0, 0, source.width, source.height, matrix, true)
        } catch (oom: OutOfMemoryError) {
            Log.w(TAG, "方向校正内存不足", oom)
            null
        } catch (e: Exception) {
            Log.w(TAG, "方向校正失败", e)
            null
        }
    }

    /** 旋转角；镜像方向返回 0，需用 applyOrientation 处理完整变换。 */
    fun rotationDegrees(orientation: Int): Int = when (orientation) {
        ExifInterface.ORIENTATION_ROTATE_90 -> 90
        ExifInterface.ORIENTATION_ROTATE_180 -> 180
        ExifInterface.ORIENTATION_ROTATE_270 -> 270
        else -> 0
    }

    fun isMirrored(orientation: Int): Boolean = orientation ==
        ExifInterface.ORIENTATION_FLIP_HORIZONTAL ||
        orientation == ExifInterface.ORIENTATION_FLIP_VERTICAL ||
        orientation == ExifInterface.ORIENTATION_TRANSPOSE ||
        orientation == ExifInterface.ORIENTATION_TRANSVERSE

    /**
     * 逐个标签容错读取：任何单个标签缺失/格式异常都只让该字段为 null，
     * 不影响其他字段，也不把异常抛给相册/相机 UI。
     */
    @Suppress("DEPRECATION") // TAG_ISO 在新设备上仍可能只有旧标签。
    private fun buildMetadata(exif: ExifInterface): ExifMetadata {
        val pixelXDimension = readIntTag(exif, ExifInterface.TAG_PIXEL_X_DIMENSION)
            ?.takeIf { it > 0 }
        val pixelYDimension = readIntTag(exif, ExifInterface.TAG_PIXEL_Y_DIMENSION)
            ?.takeIf { it > 0 }
        val width = readIntTag(exif, ExifInterface.TAG_IMAGE_WIDTH)
            ?.takeIf { it > 0 } ?: pixelXDimension
        val height = readIntTag(exif, ExifInterface.TAG_IMAGE_LENGTH)
            ?.takeIf { it > 0 } ?: pixelYDimension
        val orientation = readIntTag(exif, ExifInterface.TAG_ORIENTATION)
            ?: ExifInterface.ORIENTATION_UNDEFINED
        val datetimeOriginal = readStringTag(
            exif, ExifInterface.TAG_DATETIME_ORIGINAL, MAX_DATETIME_CHARS
        )
        val dateTaken = parseDateTaken(
            datetimeOriginal ?: readStringTag(exif, ExifInterface.TAG_DATETIME, MAX_DATETIME_CHARS),
            readStringTag(exif, ExifInterface.TAG_OFFSET_TIME_ORIGINAL, MAX_OFFSET_CHARS)
        )
        val gps = readGps(exif)
        val make = readStringTag(exif, ExifInterface.TAG_MAKE, MAX_DEVICE_CHARS)
        val model = readStringTag(exif, ExifInterface.TAG_MODEL, MAX_DEVICE_CHARS)
        val iso = readIntTag(exif, ExifInterface.TAG_ISO_SPEED_RATINGS)?.takeIf { it > 0 }
            ?: readIntTag(exif, ExifInterface.TAG_ISO)?.takeIf { it > 0 }
        val exposure = readDoubleTag(exif, ExifInterface.TAG_EXPOSURE_TIME)
            ?.takeIf { it > 0.0 }
        val fNumber = readDoubleTag(exif, ExifInterface.TAG_F_NUMBER)
            ?.takeIf { it > 0.0 }
        val focalLength = readDoubleTag(exif, ExifInterface.TAG_FOCAL_LENGTH)
            ?.takeIf { it > 0.0 }
        val whiteBalance = readIntTag(exif, ExifInterface.TAG_WHITE_BALANCE)
        val lightSource = readIntTag(exif, ExifInterface.TAG_LIGHT_SOURCE)
        val flash = readIntTag(exif, ExifInterface.TAG_FLASH)
        val sceneCaptureType = readIntTag(exif, ExifInterface.TAG_SCENE_CAPTURE_TYPE)
        val exposureBias = readDoubleTag(exif, ExifInterface.TAG_EXPOSURE_BIAS_VALUE)
        val maxAperture = readDoubleTag(exif, ExifInterface.TAG_MAX_APERTURE_VALUE)
            ?.takeIf { it > 0.0 }
        val subjectDistance = readDoubleTag(exif, ExifInterface.TAG_SUBJECT_DISTANCE)
            ?.takeIf { it >= 0.0 }
        val digitalZoomRatio = readDoubleTag(exif, ExifInterface.TAG_DIGITAL_ZOOM_RATIO)
            ?.takeIf { it > 0.0 }
        val focalLength35mm = readIntTag(exif, ExifInterface.TAG_FOCAL_LENGTH_IN_35MM_FILM)
            ?.takeIf { it > 0 }
        // android.media.ExifInterface 未公开 LensMake/LensModel 常量；按标准标签名尝试，
        // 平台不支持时安全返回 null（不猜测、不抛异常）。
        val lensMake = readStringTag(exif, TAG_LENS_MAKE_RAW, MAX_LENS_CHARS)
        val lensModel = readStringTag(exif, TAG_LENS_MODEL_RAW, MAX_LENS_CHARS)
        val colorSpace = readIntTag(exif, ExifInterface.TAG_COLOR_SPACE)
        val makerNotePresent = try {
            !exif.getAttribute(ExifInterface.TAG_MAKER_NOTE).isNullOrEmpty()
        } catch (e: Exception) {
            false
        }

        return ExifMetadata(
            width = width,
            height = height,
            orientation = orientation,
            dateTakenMs = dateTaken,
            latitude = gps?.first,
            longitude = gps?.second,
            make = make,
            model = model,
            iso = iso,
            exposureTimeSeconds = exposure,
            fNumber = fNumber,
            focalLengthMm = focalLength,
            whiteBalance = whiteBalance,
            lightSource = lightSource,
            flash = flash,
            sceneCaptureType = sceneCaptureType,
            exposureBias = exposureBias,
            maxAperture = maxAperture,
            subjectDistance = subjectDistance,
            digitalZoomRatio = digitalZoomRatio,
            focalLength35mm = focalLength35mm,
            lensMake = lensMake,
            lensModel = lensModel,
            colorSpace = colorSpace,
            pixelXDimension = pixelXDimension,
            pixelYDimension = pixelYDimension,
            datetimeOriginal = datetimeOriginal,
            makerNotePresent = makerNotePresent
        )
    }

    private fun readStringTag(exif: ExifInterface, tag: String, maxLength: Int): String? {
        val raw = try {
            exif.getAttribute(tag)
        } catch (e: Exception) {
            null
        } ?: return null
        val trimmed = raw.trim()
        if (trimmed.isEmpty()) return null
        return trimmed.take(maxLength)
    }

    private fun readIntTag(exif: ExifInterface, tag: String): Int? {
        // 先确认标签存在：ExifInterface 对缺失标签返回默认值 0/-1，会与真实值混淆。
        if (readStringTag(exif, tag, MAX_ATTRIBUTE_CHARS) == null) return null
        val value = try {
            exif.getAttributeInt(tag, Int.MIN_VALUE)
        } catch (e: Exception) {
            Int.MIN_VALUE
        }
        return value.takeIf { it != Int.MIN_VALUE }
    }

    private fun readDoubleTag(exif: ExifInterface, tag: String): Double? {
        if (readStringTag(exif, tag, MAX_ATTRIBUTE_CHARS) == null) return null
        val value = try {
            exif.getAttributeDouble(tag, Double.NaN)
        } catch (e: Exception) {
            Double.NaN
        }
        return value.takeIf { it.isFinite() }
    }

    private fun parseDateTaken(value: String?, offset: String?): Long? {
        if (value.isNullOrBlank()) return null
        val timeZone = parseTimeZone(offset)
        val trimmed = value.trim()
        for (pattern in DATE_FORMATS) {
            val format = SimpleDateFormat(pattern, Locale.US)
            format.isLenient = false
            if (timeZone != null) format.timeZone = timeZone
            try {
                val parsed = format.parse(trimmed) ?: continue
                return parsed.time
            } catch (e: ParseException) {
                // 尝试下一个格式。
            } catch (e: IllegalArgumentException) {
                // 格式串/时区异常，继续尝试。
            }
        }
        return null
    }

    private fun parseTimeZone(offset: String?): TimeZone? {
        if (offset.isNullOrBlank()) return null
        val trimmed = offset.trim()
        val match = OFFSET_REGEX.matchEntire(trimmed) ?: return null
        val hours = match.groupValues[2].toIntOrNull() ?: return null
        val minutes = match.groupValues[3].toIntOrNull() ?: return null
        if (hours > 14 || minutes > 59) return null
        return TimeZone.getTimeZone("GMT$trimmed")
    }

    private fun readGps(exif: ExifInterface): Pair<Double, Double>? {
        val output = FloatArray(2)
        val hasGps = try {
            exif.getLatLong(output)
        } catch (e: Exception) {
            false
        }
        if (!hasGps) return null
        val latitude = output[0].toDouble()
        val longitude = output[1].toDouble()
        if (!latitude.isFinite() || !longitude.isFinite()) return null
        if (latitude !in -90.0..90.0 || longitude !in -180.0..180.0) return null
        // 0/0 在部分相机上是"无 GPS"的占位值，按未知处理。
        if (latitude == 0.0 && longitude == 0.0) return null
        return latitude to longitude
    }
}
