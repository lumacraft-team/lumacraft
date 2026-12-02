package com.lumacraft.shared.color

/**
 * 编辑配方：LUT + 全局调色 + 曲线 + Log 还原。
 *
 * 用于相册/相机的「保存配方 → 复用到其他照片 → 批量套用」场景，通过 JSON 在设备间分享。
 * 配方不包含原图与局部掩膜（局部掩膜依赖具体构图，跨图复用意义有限）。
 *
 * 版本策略：当前仅 v1；读取到更高版本会明确失败而不是猜测字段含义。
 */
data class Recipe(
    val version: Int = CURRENT_VERSION,
    val name: String = "",
    /** 内置预设 id 或用户 LUT 的稳定 id；null 表示不套 LUT。 */
    val lutId: String? = null,
    /** LUT 强度 0..1。 */
    val lutStrength: Float = 1f,
    val adjustments: ColorAdjustments = ColorAdjustments(),
    val curves: CurveSet = CurveSet(),
    val logProfile: LogProfile = LogProfile.NONE,
    /** Log 还原强度 0..1。 */
    val logStrength: Float = 1f
) {

    /** 钳制所有数值字段并清洗名称；曲线在构造时已保证合法，不做二次插值。 */
    fun sanitized(): Recipe = copy(
        version = CURRENT_VERSION,
        name = name.trim().take(MAX_NAME_LENGTH),
        lutId = lutId?.trim()?.take(MAX_LUT_ID_LENGTH)?.takeIf { it.isNotEmpty() },
        lutStrength = clamp01(lutStrength),
        adjustments = adjustments.sanitized(),
        logStrength = clamp01(logStrength)
    )

    /** 是否不做任何处理（可用于快速跳过烘焙）。 */
    fun isIdentity(): Boolean {
        val lutActive = lutId != null && lutStrength > 0f
        val logActive = logProfile != LogProfile.NONE && logStrength > 0f
        return !lutActive && !logActive && adjustments.isIdentity() && curves.isIdentity()
    }

    /** 序列化为紧凑 JSON。NaN/Inf 等异常值会先被 [sanitized] 清洗为中性值。 */
    fun toJson(): String {
        val safe = sanitized()
        val sb = StringBuilder(512)
        sb.append('{')
        sb.append("\"version\":").append(safe.version)
        sb.append(",\"name\":").append(quote(safe.name))
        sb.append(",\"lutId\":").append(if (safe.lutId == null) "null" else quote(safe.lutId))
        sb.append(",\"lutStrength\":").append(number(safe.lutStrength))

        sb.append(",\"adjustments\":{")
        val a = safe.adjustments
        sb.append("\"exposure\":").append(number(a.exposure))
        sb.append(",\"contrast\":").append(number(a.contrast))
        sb.append(",\"highlights\":").append(number(a.highlights))
        sb.append(",\"shadows\":").append(number(a.shadows))
        sb.append(",\"temperature\":").append(number(a.temperature))
        sb.append(",\"tint\":").append(number(a.tint))
        sb.append(",\"saturation\":").append(number(a.saturation))
        sb.append(",\"vibrance\":").append(number(a.vibrance))
        sb.append(",\"clarity\":").append(number(a.clarity))
        sb.append(",\"vignette\":").append(number(a.vignette))
        sb.append(",\"grain\":").append(number(a.grain))
        sb.append(",\"pivot\":").append(number(a.pivot))
        sb.append('}')

        sb.append(",\"curves\":{")
        appendCurve(sb, "luma", safe.curves.luma)
        sb.append(',')
        appendCurve(sb, "red", safe.curves.red)
        sb.append(',')
        appendCurve(sb, "green", safe.curves.green)
        sb.append(',')
        appendCurve(sb, "blue", safe.curves.blue)
        sb.append('}')

        sb.append(",\"logProfile\":").append(quote(safe.logProfile.name))
        sb.append(",\"logStrength\":").append(number(safe.logStrength))
        sb.append('}')
        return sb.toString()
    }

    companion object {
        const val CURRENT_VERSION = 1

        /** 配方 JSON 上限，防止恶意/损坏文件占满内存。 */
        const val MAX_JSON_CHARS = 256 * 1024
        const val MAX_NAME_LENGTH = 64
        const val MAX_LUT_ID_LENGTH = 128

        /**
         * 解析配方 JSON。任何错误都返回 [RecipeParseResult.Failure]，不向调用方抛异常；
         * 未知字段被忽略（向前兼容），未知版本/非法类型/非法曲线会给出字段级中文错误。
         */
        fun fromJson(text: String?): RecipeParseResult {
            if (text != null && text.length > MAX_JSON_CHARS) {
                return RecipeParseResult.Failure("配方过大：${text.length} 字符，上限 $MAX_JSON_CHARS")
            }
            if (text.isNullOrBlank()) return RecipeParseResult.Failure("配方内容为空")
            val parsed = try {
                MiniJsonParser(text).parse()
            } catch (e: RecipeJsonException) {
                return RecipeParseResult.Failure("配方 JSON 解析失败：${e.message}")
            } catch (e: Exception) {
                // 防御性兜底：不把未预期异常抛给 UI。
                return RecipeParseResult.Failure("配方 JSON 解析失败：${e.javaClass.simpleName}")
            }
            return try {
                RecipeParseResult.Success(buildRecipe(parsed).sanitized())
            } catch (e: RecipeJsonException) {
                RecipeParseResult.Failure(e.message ?: "配方字段非法")
            } catch (e: Exception) {
                RecipeParseResult.Failure("配方字段非法：${e.message ?: e.javaClass.simpleName}")
            }
        }

        /** 解析失败返回 null 的便捷重载。 */
        fun fromJsonOrNull(text: String?): Recipe? =
            (fromJson(text) as? RecipeParseResult.Success)?.recipe

        private fun buildRecipe(rootValue: Any?): Recipe {
            val root = rootValue.asObject("根节点")
            val version = optionalInt(root, "version", CURRENT_VERSION, "version")
            if (version != CURRENT_VERSION) {
                throw RecipeJsonException("不支持的配方版本 $version（当前支持 $CURRENT_VERSION）")
            }
            val name = optionalString(root, "name", "name").orEmpty()
            if (name.length > MAX_NAME_LENGTH) {
                throw RecipeJsonException("name 长度不能超过 $MAX_NAME_LENGTH")
            }
            val lutId = optionalString(root, "lutId", "lutId")
            if (lutId != null && lutId.length > MAX_LUT_ID_LENGTH) {
                throw RecipeJsonException("lutId 长度不能超过 $MAX_LUT_ID_LENGTH")
            }
            val lutStrength = optionalFloat(root, "lutStrength", 1f, "lutStrength")
            val adjustments = parseAdjustments(root["adjustments"])
            val curves = parseCurves(root["curves"])
            val logProfile = parseLogProfile(root["logProfile"])
            val logStrength = optionalFloat(root, "logStrength", 1f, "logStrength")
            return Recipe(
                version = version,
                name = name,
                lutId = lutId,
                lutStrength = lutStrength,
                adjustments = adjustments,
                curves = curves,
                logProfile = logProfile,
                logStrength = logStrength
            )
        }

        private fun parseAdjustments(value: Any?): ColorAdjustments {
            if (value == null) return ColorAdjustments()
            val map = value.asObject("adjustments")
            return ColorAdjustments(
                exposure = optionalFloat(map, "exposure", 0f, "adjustments.exposure"),
                contrast = optionalFloat(map, "contrast", 0f, "adjustments.contrast"),
                highlights = optionalFloat(map, "highlights", 0f, "adjustments.highlights"),
                shadows = optionalFloat(map, "shadows", 0f, "adjustments.shadows"),
                temperature = optionalFloat(map, "temperature", 0f, "adjustments.temperature"),
                tint = optionalFloat(map, "tint", 0f, "adjustments.tint"),
                saturation = optionalFloat(map, "saturation", 0f, "adjustments.saturation"),
                vibrance = optionalFloat(map, "vibrance", 0f, "adjustments.vibrance"),
                clarity = optionalFloat(map, "clarity", 0f, "adjustments.clarity"),
                vignette = optionalFloat(map, "vignette", 0f, "adjustments.vignette"),
                grain = optionalFloat(map, "grain", 0f, "adjustments.grain"),
                pivot = optionalFloat(map, "pivot", 0.5f, "adjustments.pivot")
            )
        }

        private fun parseCurves(value: Any?): CurveSet {
            if (value == null) return CurveSet()
            val map = value.asObject("curves")
            return CurveSet(
                luma = parseCurve(map["luma"], "curves.luma"),
                red = parseCurve(map["red"], "curves.red"),
                green = parseCurve(map["green"], "curves.green"),
                blue = parseCurve(map["blue"], "curves.blue")
            )
        }

        private fun parseCurve(value: Any?, path: String): Curve {
            if (value == null) return Curve.IDENTITY
            val items = value.asArray(path)
            if (items.size < 2) throw RecipeJsonException("$path 至少需要 2 个控制点")
            if (items.size > 64) throw RecipeJsonException("$path 控制点不能超过 64 个")
            val points = ArrayList<CurvePoint>(items.size)
            for (i in items.indices) {
                val pair = items[i].asArray("$path[$i]")
                if (pair.size != 2) throw RecipeJsonException("$path[$i] 必须是 [x, y] 两个数值")
                val x = pair[0].asFloat("$path[$i][0]")
                val y = pair[1].asFloat("$path[$i][1]")
                points.add(CurvePoint(x, y))
            }
            return try {
                Curve.of(points)
            } catch (e: IllegalArgumentException) {
                throw RecipeJsonException("$path 非法：${e.message}")
            }
        }

        private fun parseLogProfile(value: Any?): LogProfile {
            if (value == null) return LogProfile.NONE
            if (value !is String) throw RecipeJsonException("logProfile 必须是字符串")
            val raw = value.trim()
            return LogProfile.values().firstOrNull { it.name.equals(raw, ignoreCase = true) }
                ?: LogProfile.values().firstOrNull { it.displayName.equals(raw, ignoreCase = true) }
                ?: throw RecipeJsonException("未知的 logProfile：$raw")
        }

        private fun optionalString(map: Map<String, Any?>, key: String, path: String): String? {
            val value = map[key] ?: return null
            if (value !is String) throw RecipeJsonException("$path 必须是字符串或 null")
            return value
        }

        private fun optionalFloat(
            map: Map<String, Any?>,
            key: String,
            default: Float,
            path: String
        ): Float {
            val value = map[key] ?: return default
            if (value !is Double) throw RecipeJsonException("$path 必须是数值")
            if (!value.isFinite()) throw RecipeJsonException("$path 必须是有限数值")
            return value.toFloat()
        }

        private fun optionalInt(
            map: Map<String, Any?>,
            key: String,
            default: Int,
            path: String
        ): Int {
            val value = map[key] ?: return default
            if (value !is Double || !value.isFinite()) throw RecipeJsonException("$path 必须是整数")
            if (value != Math.floor(value)) throw RecipeJsonException("$path 必须是整数")
            return value.toInt()
        }

        private fun appendCurve(sb: StringBuilder, name: String, curve: Curve) {
            sb.append('"').append(name).append("\":[")
            val points = curve.controlPoints
            for (i in points.indices) {
                if (i > 0) sb.append(',')
                sb.append('[').append(number(points[i].x)).append(',').append(number(points[i].y)).append(']')
            }
            sb.append(']')
        }

        private fun number(value: Float): String = if (value.isFinite()) value.toString() else "0.0"

        private fun quote(value: String): String {
            val sb = StringBuilder(value.length + 2)
            sb.append('"')
            for (c in value) {
                when (c) {
                    '"' -> sb.append("\\\"")
                    '\\' -> sb.append("\\\\")
                    '\n' -> sb.append("\\n")
                    '\r' -> sb.append("\\r")
                    '\t' -> sb.append("\\t")
                    '\b' -> sb.append("\\b")
                    '\u000C' -> sb.append("\\f")
                    else -> if (c < ' ') {
                        sb.append("\\u").append(String.format("%04x", c.code))
                    } else {
                        sb.append(c)
                    }
                }
            }
            sb.append('"')
            return sb.toString()
        }

        private fun clamp01(value: Float): Float = when {
            value.isNaN() -> 0f
            value < 0f -> 0f
            value > 1f -> 1f
            else -> value
        }
    }
}

/** 配方解析结果。失败携带可直接展示给用户的中文原因。 */
sealed class RecipeParseResult {
    data class Success(val recipe: Recipe) : RecipeParseResult()
    data class Failure(val message: String) : RecipeParseResult()
}

private class RecipeJsonException(message: String) : Exception(message)

// ----------------------------------------------------------------------
// 极简 JSON 解析器：只依赖 Kotlin 标准库，避免单测依赖 android.jar 中的 org.json。
// 支持对象/数组/字符串/数值/布尔/null；拒绝注释、尾逗号、NaN 与超深嵌套。
// ----------------------------------------------------------------------

private class MiniJsonParser(private val text: String) {

    private var position = 0

    fun parse(): Any? {
        skipWhitespace()
        if (position >= text.length) throw RecipeJsonException("内容为空")
        val value = parseValue(0)
        skipWhitespace()
        if (position != text.length) throw RecipeJsonException("末尾存在多余内容（位置 $position）")
        return value
    }

    private fun parseValue(depth: Int): Any? {
        if (depth > MAX_DEPTH) throw RecipeJsonException("JSON 嵌套过深")
        skipWhitespace()
        if (position >= text.length) throw RecipeJsonException("JSON 意外结束")
        return when (val c = text[position]) {
            '{' -> parseObject(depth)
            '[' -> parseArray(depth)
            '"' -> parseString()
            't' -> parseLiteral("true", true)
            'f' -> parseLiteral("false", false)
            'n' -> parseLiteral("null", null)
            else -> if (c == '-' || c in '0'..'9') parseNumber() else {
                throw RecipeJsonException("非法字符 '$c'（位置 $position）")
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
            if (!peek('"')) throw RecipeJsonException("对象键必须是字符串（位置 $position）")
            val key = parseString()
            skipWhitespace()
            expect(':')
            val value = parseValue(depth + 1)
            map[key] = value
            if (map.size > MAX_OBJECT_KEYS) throw RecipeJsonException("对象字段过多")
            skipWhitespace()
            when {
                peek(',') -> position++
                peek('}') -> {
                    position++
                    return map
                }
                else -> throw RecipeJsonException("对象缺少 ',' 或 '}'（位置 $position）")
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
            val value = parseValue(depth + 1)
            list.add(value)
            if (list.size > MAX_ARRAY_ITEMS) throw RecipeJsonException("数组元素过多")
            skipWhitespace()
            when {
                peek(',') -> position++
                peek(']') -> {
                    position++
                    return list
                }
                else -> throw RecipeJsonException("数组缺少 ',' 或 ']'（位置 $position）")
            }
        }
    }

    private fun parseString(): String {
        expect('"')
        val sb = StringBuilder()
        while (true) {
            if (position >= text.length) throw RecipeJsonException("字符串未闭合")
            val c = text[position++]
            when (c) {
                '"' -> return sb.toString()
                '\\' -> {
                    if (position >= text.length) throw RecipeJsonException("转义字符不完整")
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
                            if (position + 4 > text.length) throw RecipeJsonException("\\u 转义不完整")
                            val hex = text.substring(position, position + 4)
                            val code = hex.toIntOrNull(16)
                                ?: throw RecipeJsonException("非法 \\u 转义：$hex")
                            position += 4
                            sb.append(code.toChar())
                        }
                        else -> throw RecipeJsonException("不支持的转义 '\\$escaped'")
                    }
                }
                else -> {
                    if (c < ' ') throw RecipeJsonException("字符串包含控制字符")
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
            throw RecipeJsonException("非法数值 '$token'（位置 $start）")
        }
        return token.toDoubleOrNull()?.takeIf { it.isFinite() }
            ?: throw RecipeJsonException("数值溢出 '$token'（位置 $start）")
    }

    private fun parseLiteral(literal: String, value: Any?): Any? {
        if (!text.startsWith(literal, position)) {
            throw RecipeJsonException("非法字面量（位置 $position）")
        }
        position += literal.length
        return value
    }

    private fun expect(c: Char) {
        if (position >= text.length || text[position] != c) {
            throw RecipeJsonException("期望 '$c'（位置 $position）")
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
        const val MAX_DEPTH = 64
        const val MAX_OBJECT_KEYS = 2048
        const val MAX_ARRAY_ITEMS = 65536
        val NUMBER_PATTERN = Regex("-?(0|[1-9][0-9]*)(\\.[0-9]+)?([eE][+-]?[0-9]+)?")
    }
}

// ----------------------------------------------------------------------
// 解析辅助：把 Any? 安全转换为对象/数组/浮点，失败时给出字段路径。
// ----------------------------------------------------------------------

@Suppress("UNCHECKED_CAST")
private fun Any?.asObject(path: String): Map<String, Any?> {
    if (this !is Map<*, *>) throw RecipeJsonException("$path 必须是 JSON 对象")
    return this as Map<String, Any?>
}

private fun Any?.asArray(path: String): List<Any?> {
    if (this !is List<*>) throw RecipeJsonException("$path 必须是 JSON 数组")
    return this
}

private fun Any?.asFloat(path: String): Float {
    if (this !is Double) throw RecipeJsonException("$path 必须是数值")
    if (!isFinite()) throw RecipeJsonException("$path 必须是有限数值")
    return toFloat()
}
