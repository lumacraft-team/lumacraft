package com.lumacraft.shared.metadata

import kotlin.math.floor

/**
 * 拍摄位置。仅在 EXIF/定位已有数据时使用；本模块不主动申请定位权限。
 */
data class GpsLocation(
    val latitude: Double,
    val longitude: Double
) {
    /** 合法性校验：范围正确且不是 (0,0) 占位值。 */
    fun isValid(): Boolean =
        latitude.isFinite() && longitude.isFinite() &&
            latitude in -90.0..90.0 && longitude in -180.0..180.0 &&
            !(latitude == 0.0 && longitude == 0.0)
}

/**
 * 拍摄信息模型，对应 docs/architecture.md 8.3 的 `LC_META` 紧凑 JSON。
 *
 * 设计目标：
 * - 相机拍摄后把 Camera2/CameraX 的 ISO/快门/光圈/焦距/变焦/WB/EV/闪光/对焦距离等写入；
 * - 相册/Windows 读取后作为自动调色先验（高 ISO → 降噪策略、慢快门 → 慎用锐化）；
 * - 所有字段可空，缺失时由读取端退回标准 EXIF；
 * - JSON 编解码纯 Kotlin 实现（不依赖 org.json），因此可在 JVM 单测中验证往返与容错。
 *
 * 版本策略：当前仅 v1；读取到更高/更低版本明确失败，不猜测字段含义。
 * 时间戳 [capturedAt] 为毫秒；0 表示未知。
 */
data class CaptureMetadata(
    val version: Int = VERSION,
    val capturedAt: Long = 0L,
    val device: String = "",
    val lens: String = "",
    val iso: Int? = null,
    /** 曝光时间，单位纳秒（EXIF ExposureTime 的精确表示）。 */
    val shutterNs: Long? = null,
    val aperture: Float? = null,
    val focalLengthMm: Float? = null,
    val zoomRatio: Float? = null,
    val whiteBalanceKelvin: Int? = null,
    val exposureCompensation: Float? = null,
    val flash: Boolean = false,
    /** 对焦距离，单位米；0 表示未知/超焦距。 */
    val focusDistance: Float? = null,
    val width: Int = 0,
    val height: Int = 0,
    /** EXIF 方向 0/90/180/270；其他值归零。 */
    val orientation: Int = 0,
    val gps: GpsLocation? = null,
    /** 拍摄时使用的 LUT 稳定 id；无则为 null。 */
    val lut: String? = null,
    /** 是否使用平化 Log 模拟预览/采集。 */
    val flatProfile: Boolean = false,
    /** 陀螺仪 CSV 旁车文件名；无则为 null。 */
    val gyroCsv: String? = null,
    val app: String = DEFAULT_APP
) {

    /** 钳制所有字段到合法范围；NaN/Inf 可选字段归 null，字符串去空白并限长。 */
    fun sanitized(): CaptureMetadata = CaptureMetadata(
        version = VERSION,
        capturedAt = capturedAt.coerceAtLeast(0L),
        device = device.trim().take(MAX_DEVICE_LENGTH),
        lens = lens.trim().take(MAX_LENS_LENGTH),
        iso = iso?.takeIf { it in 1..1_000_000 },
        shutterNs = shutterNs?.takeIf { it > 0L && it <= MAX_SHUTTER_NS },
        aperture = aperture?.takeIf { it.isFinite() && it > 0f && it <= 100f },
        focalLengthMm = focalLengthMm?.takeIf { it.isFinite() && it > 0f && it <= 5000f },
        zoomRatio = zoomRatio?.takeIf { it.isFinite() && it > 0f && it <= 1000f },
        whiteBalanceKelvin = whiteBalanceKelvin?.takeIf { it in 1000..40000 },
        exposureCompensation = exposureCompensation?.takeIf { it.isFinite() && it in -30f..30f },
        flash = flash,
        focusDistance = focusDistance?.takeIf { it.isFinite() && it >= 0f && it <= 1_000_000f },
        width = width.coerceIn(0, MAX_DIMENSION),
        height = height.coerceIn(0, MAX_DIMENSION),
        orientation = normalizeOrientation(orientation),
        gps = gps?.takeIf { it.isValid() },
        lut = lut?.trim()?.take(MAX_LUT_LENGTH)?.takeIf { it.isNotEmpty() },
        flatProfile = flatProfile,
        gyroCsv = gyroCsv?.trim()?.take(MAX_GYRO_LENGTH)?.takeIf { it.isNotEmpty() },
        app = app.trim().take(MAX_APP_LENGTH).ifEmpty { DEFAULT_APP }
    )

    /** 序列化为紧凑 JSON（只输出合法字段；可选字段为 null 时省略）。 */
    fun toJsonString(): String {
        val safe = sanitized()
        val sb = StringBuilder(512)
        sb.append('{')
        sb.append("\"version\":").append(safe.version)
        sb.append(",\"capturedAt\":").append(safe.capturedAt)
        sb.append(",\"device\":").append(quote(safe.device))
        sb.append(",\"lens\":").append(quote(safe.lens))
        safe.iso?.let { sb.append(",\"iso\":").append(it) }
        safe.shutterNs?.let { sb.append(",\"shutterNs\":").append(it) }
        safe.aperture?.let { sb.append(",\"aperture\":").append(number(it)) }
        safe.focalLengthMm?.let { sb.append(",\"focalLengthMm\":").append(number(it)) }
        safe.zoomRatio?.let { sb.append(",\"zoomRatio\":").append(number(it)) }
        safe.whiteBalanceKelvin?.let { sb.append(",\"whiteBalanceKelvin\":").append(it) }
        safe.exposureCompensation?.let {
            sb.append(",\"exposureCompensation\":").append(number(it))
        }
        sb.append(",\"flash\":").append(safe.flash)
        safe.focusDistance?.let { sb.append(",\"focusDistance\":").append(number(it)) }
        sb.append(",\"width\":").append(safe.width)
        sb.append(",\"height\":").append(safe.height)
        sb.append(",\"orientation\":").append(safe.orientation)
        safe.gps?.let { gps ->
            sb.append(",\"gps\":{\"lat\":").append(number(gps.latitude))
                .append(",\"lon\":").append(number(gps.longitude)).append('}')
        }
        safe.lut?.let { sb.append(",\"lut\":").append(quote(it)) }
        sb.append(",\"flatProfile\":").append(safe.flatProfile)
        safe.gyroCsv?.let { sb.append(",\"gyroCsv\":").append(quote(it)) }
        sb.append(",\"app\":").append(quote(safe.app))
        sb.append('}')
        return sb.toString()
    }

    /**
     * EXIF UserComment 在部分设备上按 ASCII 字节解析；把非 ASCII 字符转成 JSON `\uXXXX`，
     * 保证写入字节流始终为 ASCII，同时 JSON 解析后仍能还原中文机型名。
     */
    fun toAsciiJsonString(): String {
        val raw = toJsonString()
        val sb = StringBuilder(raw.length + 16)
        for (ch in raw) {
            if (ch.code in 0x20..0x7E) {
                sb.append(ch)
            } else {
                sb.append("\\u")
                sb.append(ch.code.toString(16).padStart(4, '0'))
            }
        }
        return sb.toString()
    }

    companion object {
        const val VERSION = 1

        /** JSON 上限，防止损坏/恶意数据占满内存。 */
        const val MAX_JSON_CHARS = 16 * 1024

        const val DEFAULT_APP = "LumaCraft"

        const val MAX_DEVICE_LENGTH = 160
        const val MAX_LENS_LENGTH = 32
        const val MAX_LUT_LENGTH = 120
        const val MAX_GYRO_LENGTH = 160
        const val MAX_APP_LENGTH = 64
        const val MAX_DIMENSION = 100_000
        const val MAX_SHUTTER_NS = 3_600_000_000_000L

        /**
         * 解析 `LC_META` JSON 载荷。任何错误都以 [CaptureMetadataParseResult.Failure] 返回，
         * 不向调用方抛异常；缺失可选字段使用默认值，未知字段忽略（向前兼容）。
         */
        fun parse(text: String?): CaptureMetadataParseResult {
            if (text == null || text.isBlank()) {
                return CaptureMetadataParseResult.Failure("拍摄元数据为空")
            }
            if (text.length > MAX_JSON_CHARS) {
                return CaptureMetadataParseResult.Failure(
                    "拍摄元数据过大：${text.length} 字符，上限 $MAX_JSON_CHARS"
                )
            }
            val parsed = try {
                MetaJsonParser(text).parse()
            } catch (e: MetaJsonException) {
                return CaptureMetadataParseResult.Failure("JSON 解析失败：${e.message}")
            } catch (e: Exception) {
                // 防御性兜底：不把未预期异常抛给相册/相机 UI。
                return CaptureMetadataParseResult.Failure(
                    "JSON 解析失败：${e.javaClass.simpleName}"
                )
            }
            return try {
                CaptureMetadataParseResult.Success(buildMetadata(parsed).sanitized())
            } catch (e: MetaJsonException) {
                CaptureMetadataParseResult.Failure(e.message ?: "字段非法")
            } catch (e: Exception) {
                CaptureMetadataParseResult.Failure(
                    "字段非法：${e.message ?: e.javaClass.simpleName}"
                )
            }
        }

        /** 解析失败返回 null 的便捷重载；适用于相册信息页等只需“有/无”的场景。 */
        fun fromJsonStringOrNull(text: String?): CaptureMetadata? =
            (parse(text) as? CaptureMetadataParseResult.Success)?.metadata

        /** 与 [fromJsonStringOrNull] 等价的常用命名，便于相机/相册端迁移。 */
        fun fromJsonString(text: String?): CaptureMetadata? = fromJsonStringOrNull(text)

        private fun buildMetadata(rootValue: Any?): CaptureMetadata {
            val root = rootValue.asMetaObject("根节点")
            // 空对象没有任何信息量，视为损坏/占位数据，避免信息页显示一堆空字段。
            if (root.isEmpty()) throw MetaJsonException("拍摄元数据为空对象")
            val versionValue = root["version"]
            val version = when {
                versionValue == null -> VERSION
                versionValue is Double && versionValue.isFinite() &&
                    versionValue == floor(versionValue) &&
                    versionValue >= 0.0 && versionValue <= 1000.0 ->
                    versionValue.toInt()
                else -> throw MetaJsonException("version 必须是整数")
            }
            if (version != VERSION) {
                throw MetaJsonException("不支持的拍摄元数据版本 $version（当前支持 $VERSION）")
            }

            val gps = parseGps(root["gps"])
            return CaptureMetadata(
                version = version,
                capturedAt = optionalLong(root, "capturedAt", 0L, 9_000_000_000_000_000L)
                    ?: 0L,
                device = optionalString(root, "device", MAX_DEVICE_LENGTH).orEmpty(),
                lens = optionalString(root, "lens", MAX_LENS_LENGTH).orEmpty(),
                iso = optionalInt(root, "iso", 1, 1_000_000),
                shutterNs = optionalLong(root, "shutterNs", 1L, MAX_SHUTTER_NS),
                aperture = optionalFloat(root, "aperture", 0f, 100f)?.takeIf { it > 0f },
                focalLengthMm = optionalFloat(root, "focalLengthMm", 0f, 5000f)
                    ?.takeIf { it > 0f },
                zoomRatio = optionalFloat(root, "zoomRatio", 0f, 1000f)
                    ?.takeIf { it > 0f },
                whiteBalanceKelvin = optionalInt(root, "whiteBalanceKelvin", 1000, 40_000),
                exposureCompensation = optionalFloat(
                    root, "exposureCompensation", -30f, 30f
                ),
                flash = optionalBoolean(root, "flash", false),
                focusDistance = optionalFloat(root, "focusDistance", 0f, 1_000_000f),
                width = optionalInt(root, "width", 0, MAX_DIMENSION) ?: 0,
                height = optionalInt(root, "height", 0, MAX_DIMENSION) ?: 0,
                orientation = normalizeOrientation(
                    optionalInt(root, "orientation", Int.MIN_VALUE, Int.MAX_VALUE) ?: 0
                ),
                gps = gps,
                lut = optionalString(root, "lut", MAX_LUT_LENGTH)?.takeIf { it.isNotBlank() },
                flatProfile = optionalBoolean(root, "flatProfile", false),
                gyroCsv = optionalString(root, "gyroCsv", MAX_GYRO_LENGTH)
                    ?.takeIf { it.isNotBlank() },
                app = optionalString(root, "app", MAX_APP_LENGTH) ?: DEFAULT_APP
            )
        }

        private fun parseGps(value: Any?): GpsLocation? {
            if (value == null) return null
            val obj = value as? Map<*, *> ?: return null
            val lat = (obj["lat"] as? Double)?.takeIf { it.isFinite() } ?: return null
            val lon = (obj["lon"] as? Double)?.takeIf { it.isFinite() } ?: return null
            val gps = GpsLocation(lat, lon)
            return gps.takeIf { it.isValid() }
        }

        private fun optionalDouble(map: Map<String, Any?>, key: String): Double? =
            (map[key] as? Double)?.takeIf { it.isFinite() }

        private fun optionalInt(
            map: Map<String, Any?>,
            key: String,
            min: Int,
            max: Int
        ): Int? {
            val value = optionalDouble(map, key) ?: return null
            if (value < min.toDouble() || value > max.toDouble() || value != floor(value)) {
                return null
            }
            return value.toInt()
        }

        private fun optionalLong(
            map: Map<String, Any?>,
            key: String,
            min: Long,
            max: Long
        ): Long? {
            val value = optionalDouble(map, key) ?: return null
            if (value < min.toDouble() || value > max.toDouble() || value != floor(value)) {
                return null
            }
            return value.toLong()
        }

        private fun optionalFloat(
            map: Map<String, Any?>,
            key: String,
            min: Float,
            max: Float
        ): Float? {
            val value = optionalDouble(map, key) ?: return null
            if (value < min.toDouble() || value > max.toDouble()) return null
            return value.toFloat()
        }

        private fun optionalString(
            map: Map<String, Any?>,
            key: String,
            maxLength: Int
        ): String? {
            val value = map[key] as? String ?: return null
            val trimmed = value.trim().take(maxLength)
            return trimmed.takeIf { it.isNotEmpty() }
        }

        private fun optionalBoolean(
            map: Map<String, Any?>,
            key: String,
            default: Boolean
        ): Boolean = map[key] as? Boolean ?: default

        private fun normalizeOrientation(value: Int): Int = when (value) {
            90, 180, 270 -> value
            else -> 0
        }

        private fun number(value: Float): String =
            if (value.isFinite()) value.toString() else "0.0"

        private fun number(value: Double): String =
            if (value.isFinite()) value.toString() else "0.0"

        private fun quote(value: String): String {
            val sb = StringBuilder(value.length + 2)
            sb.append('"')
            for (ch in value) {
                when (ch) {
                    '"' -> sb.append("\\\"")
                    '\\' -> sb.append("\\\\")
                    '\n' -> sb.append("\\n")
                    '\r' -> sb.append("\\r")
                    '\t' -> sb.append("\\t")
                    '\b' -> sb.append("\\b")
                    '\u000C' -> sb.append("\\f")
                    else -> if (ch < ' ') {
                        sb.append("\\u").append(ch.code.toString(16).padStart(4, '0'))
                    } else {
                        sb.append(ch)
                    }
                }
            }
            sb.append('"')
            return sb.toString()
        }
    }
}

/** 拍摄元数据解析结果；失败消息可直接展示给用户/写入日志。 */
sealed class CaptureMetadataParseResult {
    data class Success(val metadata: CaptureMetadata) : CaptureMetadataParseResult()
    data class Failure(val message: String) : CaptureMetadataParseResult()
}

private class MetaJsonException(message: String) : Exception(message)

// ----------------------------------------------------------------------
// 极简 JSON 解析器：只依赖 Kotlin 标准库，避免单测依赖 android.jar 中的 org.json。
// 支持对象/数组/字符串/数值/布尔/null；拒绝注释、尾逗号、NaN 与超深嵌套。
// ----------------------------------------------------------------------

private class MetaJsonParser(private val text: String) {

    private var position = 0

    fun parse(): Any? {
        skipWhitespace()
        if (position >= text.length) throw MetaJsonException("内容为空")
        val value = parseValue(0)
        skipWhitespace()
        if (position != text.length) {
            throw MetaJsonException("末尾存在多余内容（位置 $position）")
        }
        return value
    }

    private fun parseValue(depth: Int): Any? {
        if (depth > MAX_DEPTH) throw MetaJsonException("JSON 嵌套过深")
        skipWhitespace()
        if (position >= text.length) throw MetaJsonException("JSON 意外结束")
        return when (val c = text[position]) {
            '{' -> parseObject(depth)
            '[' -> parseArray(depth)
            '"' -> parseString()
            't' -> parseLiteral("true", true)
            'f' -> parseLiteral("false", false)
            'n' -> parseLiteral("null", null)
            else -> if (c == '-' || c in '0'..'9') {
                parseNumber()
            } else {
                throw MetaJsonException("非法字符 '$c'（位置 $position）")
            }
        }
    }

    private fun parseObject(depth: Int): Map<String, Any?> {
        expect('{')
        val map = LinkedHashMap<String, Any?>()
        skipWhitespace()
        if (peek('}')) {
            position++
            return map
        }
        while (true) {
            skipWhitespace()
            if (!peek('"')) throw MetaJsonException("对象键必须是字符串（位置 $position）")
            val key = parseString()
            skipWhitespace()
            expect(':')
            map[key] = parseValue(depth + 1)
            if (map.size > MAX_OBJECT_KEYS) throw MetaJsonException("对象字段过多")
            skipWhitespace()
            when {
                peek(',') -> position++
                peek('}') -> {
                    position++
                    return map
                }
                else -> throw MetaJsonException("对象缺少 ',' 或 '}'（位置 $position）")
            }
        }
    }

    private fun parseArray(depth: Int): List<Any?> {
        expect('[')
        val list = ArrayList<Any?>()
        skipWhitespace()
        if (peek(']')) {
            position++
            return list
        }
        while (true) {
            list.add(parseValue(depth + 1))
            if (list.size > MAX_ARRAY_ITEMS) throw MetaJsonException("数组元素过多")
            skipWhitespace()
            when {
                peek(',') -> position++
                peek(']') -> {
                    position++
                    return list
                }
                else -> throw MetaJsonException("数组缺少 ',' 或 ']'（位置 $position）")
            }
        }
    }

    private fun parseString(): String {
        expect('"')
        val sb = StringBuilder()
        while (true) {
            if (position >= text.length) throw MetaJsonException("字符串未闭合")
            val c = text[position++]
            when (c) {
                '"' -> return sb.toString()
                '\\' -> {
                    if (position >= text.length) throw MetaJsonException("转义字符不完整")
                    when (val escaped = text[position++]) {
                        '"' -> sb.append('"')
                        '\\' -> sb.append('\\')
                        '/' -> sb.append('/')
                        'b' -> sb.append('\b')
                        'f' -> sb.append('\u000C')
                        'n' -> sb.append('\n')
                        'r' -> sb.append('\r')
                        't' -> sb.append('\t')
                        'u' -> {
                            if (position + 4 > text.length) {
                                throw MetaJsonException("\\u 转义不完整")
                            }
                            val hex = text.substring(position, position + 4)
                            val code = hex.toIntOrNull(16)
                                ?: throw MetaJsonException("非法 \\u 转义：$hex")
                            position += 4
                            sb.append(code.toChar())
                        }
                        else -> throw MetaJsonException("不支持的转义 '\\$escaped'")
                    }
                }
                else -> {
                    if (c < ' ') throw MetaJsonException("字符串包含控制字符")
                    sb.append(c)
                }
            }
        }
    }

    private fun parseNumber(): Double {
        val start = position
        if (peek('-')) position++
        while (position < text.length && text[position] in '0'..'9') position++
        if (peek('.')) {
            position++
            while (position < text.length && text[position] in '0'..'9') position++
        }
        if (peek('e') || peek('E')) {
            position++
            if (peek('+') || peek('-')) position++
            while (position < text.length && text[position] in '0'..'9') position++
        }
        val token = text.substring(start, position)
        if (!NUMBER_PATTERN.matches(token)) {
            throw MetaJsonException("非法数值 '$token'（位置 $start）")
        }
        return token.toDoubleOrNull()?.takeIf { it.isFinite() }
            ?: throw MetaJsonException("数值溢出 '$token'（位置 $start）")
    }

    private fun parseLiteral(literal: String, value: Any?): Any? {
        if (!text.startsWith(literal, position)) {
            throw MetaJsonException("非法字面量（位置 $position）")
        }
        position += literal.length
        return value
    }

    private fun expect(c: Char) {
        if (position >= text.length || text[position] != c) {
            throw MetaJsonException("期望 '$c'（位置 $position）")
        }
        position++
    }

    private fun peek(c: Char): Boolean = position < text.length && text[position] == c

    private fun skipWhitespace() {
        while (position < text.length) {
            when (text[position]) {
                ' ', '\t', '\n', '\r' -> position++
                else -> return
            }
        }
    }

    private companion object {
        const val MAX_DEPTH = 32
        const val MAX_OBJECT_KEYS = 512
        const val MAX_ARRAY_ITEMS = 1024
        val NUMBER_PATTERN = Regex("-?(0|[1-9][0-9]*)(\\.[0-9]+)?([eE][+-]?[0-9]+)?")
    }
}

@Suppress("UNCHECKED_CAST")
private fun Any?.asMetaObject(path: String): Map<String, Any?> {
    if (this !is Map<*, *>) throw MetaJsonException("$path 必须是 JSON 对象")
    return this as Map<String, Any?>
}
