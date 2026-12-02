package com.lumacraft.shared.lut

import android.graphics.Bitmap
import java.util.Locale
import kotlin.math.floor

/**
 * 3D LUT 数据与 CPU 应用实现。
 *
 * 设计约束：
 * - 数据布局为 RGB 交错、**红通道变化最快**（即 index = ((b*size + g)*size + r) * 3），
 *   与 .cube 文件的行顺序一致，也与 GPU 端上传 3D 纹理时的索引约定一致；
 * - 采样只使用纯 FloatArray/IntArray，不依赖 android.graphics，便于在 JVM 单测中验证；
 * - 输入值先按 DOMAIN_MIN/MAX 归一化到 [0,1]，再映射到 LUT 网格，网格外做钳制。
 *
 * 线程安全：对象构造后不可变，可被多个线程并发读取；[applyToPixels] 只修改调用方传入的数组，
 * 不修改自身状态。
 */
class Lut3D(
    val size: Int,
    data: FloatArray,
    domainMin: FloatArray = floatArrayOf(0f, 0f, 0f),
    domainMax: FloatArray = floatArrayOf(1f, 1f, 1f)
) {

    private val lutData: FloatArray = data.copyOf()
    private val domainMinValues: FloatArray = domainMin.copyOf()
    private val domainMaxValues: FloatArray = domainMax.copyOf()

    init {
        require(size in SUPPORTED_SIZES) {
            "不支持的 LUT 尺寸 $size，仅支持 ${SUPPORTED_SIZES.joinToString("/")}"
        }
        val expected = expectedValueCount(size)
        require(lutData.size == expected) {
            "LUT 数据长度错误：尺寸 $size 需要 $expected 个浮点数，实际 ${lutData.size}"
        }
        require(domainMinValues.size == 3 && domainMaxValues.size == 3) {
            "DOMAIN_MIN/DOMAIN_MAX 必须各包含 3 个分量"
        }
        for (i in 0 until 3) {
            val min = domainMinValues[i]
            val max = domainMaxValues[i]
            require(min.isFinite() && max.isFinite()) { "DOMAIN 分量必须是有限数值" }
            require(max > min) { "DOMAIN_MAX 必须大于 DOMAIN_MIN（分量 $i）" }
        }
        for (i in lutData.indices) {
            require(lutData[i].isFinite()) { "LUT 数据第 ${i / 3} 个三元组包含非有限数值" }
        }
    }

    /** 返回数据副本，避免外部修改破坏 LUT 的不可变性。 */
    fun copyData(): FloatArray = lutData.copyOf()

    /** 返回 DOMAIN_MIN 副本。 */
    fun copyDomainMin(): FloatArray = domainMinValues.copyOf()

    /** 返回 DOMAIN_MAX 副本。 */
    fun copyDomainMax(): FloatArray = domainMaxValues.copyOf()

    /**
     * 对 ARGB_8888 像素数组原地应用 LUT，并返回同一个数组。
     *
     * @param pixels 非空的 ARGB 像素（Android `Color` 格式）。容量可能很大，原地修改避免再分配一份
     *   同等大小的数组；调用方若需要保留原图，请先自行复制。
     * @param strength 0..1 的混合强度；0 表示完全不处理，1 表示完全使用 LUT 输出。
     *   非有限值按 0 处理（宁可不变色，也不产生随机脏像素）。
     */
    fun applyToPixels(pixels: IntArray, strength: Float = 1f): IntArray {
        if (pixels.isEmpty()) return pixels
        val s = sanitizeStrength(strength)
        if (s == 0f) return pixels

        val n = size
        val last = (n - 1).toFloat()
        val invRangeR = 1f / (domainMaxValues[0] - domainMinValues[0])
        val invRangeG = 1f / (domainMaxValues[1] - domainMinValues[1])
        val invRangeB = 1f / (domainMaxValues[2] - domainMinValues[2])
        val strideY = n * 3
        val strideZ = n * n * 3
        val scratch = FloatArray(3)

        for (i in pixels.indices) {
            val color = pixels[i]
            val alpha = (color ushr 24) and 0xFF
            val r = ((color ushr 16) and 0xFF) * (1f / 255f)
            val g = ((color ushr 8) and 0xFF) * (1f / 255f)
            val b = (color and 0xFF) * (1f / 255f)

            // 输入归一化：把 DOMAIN 范围映射到网格的 [0, last]。
            val pr = ((r - domainMinValues[0]) * invRangeR).coerceIn(0f, 1f) * last
            val pg = ((g - domainMinValues[1]) * invRangeG).coerceIn(0f, 1f) * last
            val pb = ((b - domainMinValues[2]) * invRangeB).coerceIn(0f, 1f) * last

            val r0 = floor(pr).toInt().coerceIn(0, n - 2)
            val g0 = floor(pg).toInt().coerceIn(0, n - 2)
            val b0 = floor(pb).toInt().coerceIn(0, n - 2)
            val fr = pr - r0
            val fg = pg - g0
            val fb = pb - b0

            // 八个顶点索引；红通道步长 3，绿通道步长 strideY，蓝通道步长 strideZ。
            val i000 = ((b0 * n + g0) * n + r0) * 3
            val i100 = i000 + 3
            val i010 = i000 + strideY
            val i110 = i010 + 3
            val i001 = i000 + strideZ
            val i101 = i001 + 3
            val i011 = i001 + strideY
            val i111 = i011 + 3

            val w000 = (1f - fr) * (1f - fg) * (1f - fb)
            val w100 = fr * (1f - fg) * (1f - fb)
            val w010 = (1f - fr) * fg * (1f - fb)
            val w110 = fr * fg * (1f - fb)
            val w001 = (1f - fr) * (1f - fg) * fb
            val w101 = fr * (1f - fg) * fb
            val w011 = (1f - fr) * fg * fb
            val w111 = fr * fg * fb

            for (c in 0 until 3) {
                scratch[c] = lutData[i000 + c] * w000 +
                    lutData[i100 + c] * w100 +
                    lutData[i010 + c] * w010 +
                    lutData[i110 + c] * w110 +
                    lutData[i001 + c] * w001 +
                    lutData[i101 + c] * w101 +
                    lutData[i011 + c] * w011 +
                    lutData[i111 + c] * w111
            }

            // 与原像素按强度混合，并钳制到 0..255，避免 HDR LUT 造成溢出。
            val outR = (r + (scratch[0] - r) * s).coerceIn(0f, 1f)
            val outG = (g + (scratch[1] - g) * s).coerceIn(0f, 1f)
            val outB = (b + (scratch[2] - b) * s).coerceIn(0f, 1f)
            val nr = (outR * 255f + 0.5f).toInt().coerceIn(0, 255)
            val ng = (outG * 255f + 0.5f).toInt().coerceIn(0, 255)
            val nb = (outB * 255f + 0.5f).toInt().coerceIn(0, 255)
            pixels[i] = (alpha shl 24) or (nr shl 16) or (ng shl 8) or nb
        }
        return pixels
    }

    /**
     * 对 Bitmap 应用 LUT，返回新的 ARGB_8888 Bitmap；入参 Bitmap 不被修改、不被回收。
     *
     * 统一输出 ARGB_8888 是为了避免低配置设备上的 RGB_565 造成的色带；若内存不足会抛出
     * [IllegalStateException]（附带中文说明），调用方应捕获并提示用户降低分辨率。
     */
    fun applyToBitmap(source: Bitmap, strength: Float = 1f): Bitmap {
        require(!source.isRecycled) { "Bitmap 已回收，无法应用 LUT" }
        val width = source.width
        val height = source.height
        require(width > 0 && height > 0) { "Bitmap 尺寸非法：${width}x$height" }

        val target: Bitmap = try {
            Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
        } catch (oom: OutOfMemoryError) {
            throw IllegalStateException("内存不足，无法创建 ${width}x$height 的 LUT 输出位图", oom)
        }

        try {
            // 12MP 的 IntArray 约 48MB；这里只保留一份，处理完立即写回目标位图后释放。
            val pixels = IntArray(width * height)
            source.getPixels(pixels, 0, width, 0, 0, width, height)
            applyToPixels(pixels, strength)
            target.setPixels(pixels, 0, width, 0, 0, width, height)
            return target
        } catch (t: Throwable) {
            target.recycle()
            throw t
        }
    }

    private fun sanitizeStrength(strength: Float): Float = when {
        strength.isNaN() -> 0f
        strength <= 0f -> 0f
        strength >= 1f -> 1f
        else -> strength
    }

    companion object {
        /**
         * 允许的 LUT 尺寸。17/32/33/64 覆盖常见 .cube 资源；
         * 非标准尺寸直接拒绝，避免上传到 GPU 后纹理尺寸对不上。
         */
        val SUPPORTED_SIZES = intArrayOf(17, 32, 33, 64)

        /** 单文件最大字符数，防止读取到异常超大文件把内存打爆。64³ 约 7MB 文本。 */
        const val MAX_CUBE_CHARS = 48 * 1024 * 1024

        /** 单文件最大行数（64³ + 头部），防御畸形文件。 */
        const val MAX_CUBE_LINES = 400_000

        private val WHITESPACE = Regex("\\s+")

        fun isSupportedSize(size: Int): Boolean = SUPPORTED_SIZES.contains(size)

        fun expectedValueCount(size: Int): Int {
            require(isSupportedSize(size)) { "不支持的 LUT 尺寸 $size" }
            return size * size * size * 3
        }

        /**
         * 解析标准 .cube 文本。支持：
         * - `LUT_3D_SIZE 17/32/33/64`
         * - `DOMAIN_MIN` / `DOMAIN_MAX`（3 个分量，或 1 个分量广播到 RGB）
         * - `TITLE`、整行 `#` 注释、空行、CRLF
         *
         * 不支持 1D LUT。任何格式错误都抛出带行号的 [IllegalArgumentException]，
         * 不做"尽量解析"——脏数据会直接导致预览偏色，宁可明确失败。
         */
        fun parseCube(text: String): Lut3D {
            require(text.isNotBlank()) { ".cube 内容为空" }
            require(text.length <= MAX_CUBE_CHARS) {
                ".cube 文本过大：${text.length} 字符，上限 $MAX_CUBE_CHARS"
            }

            var size = -1
            var data: FloatArray? = null
            var dataIndex = 0
            var dataStarted = false
            val domainMin = floatArrayOf(0f, 0f, 0f)
            val domainMax = floatArrayOf(1f, 1f, 1f)
            var lineNumber = 0

            for (rawLine in text.lineSequence()) {
                lineNumber++
                require(lineNumber <= MAX_CUBE_LINES) {
                    ".cube 行数超过上限 $MAX_CUBE_LINES，可能不是合法的 LUT 文件"
                }
                // 去掉 Windows 编辑器可能写入的 UTF-8 BOM，并支持行尾 # 注释。
                var line = rawLine.trim()
                if (lineNumber == 1) line = line.removePrefix("﻿")
                if (line.isEmpty() || line.startsWith("#")) continue

                val content = line.substringBefore('#').trim()
                if (content.isEmpty()) continue
                val tokens = content.split(WHITESPACE)
                // 首 token 能解析为浮点数即视为数据行；否则按关键字处理。
                if (tokens[0].toFloatOrNull() == null) {
                    require(!dataStarted) {
                        "第 $lineNumber 行：数据行开始后不允许再出现指令 '${tokens[0]}'"
                    }
                    when (tokens[0].uppercase(Locale.US)) {
                        "TITLE" -> Unit // 标题仅作说明，忽略。
                        "LUT_3D_SIZE" -> {
                            require(size < 0) { "第 $lineNumber 行：重复声明 LUT_3D_SIZE" }
                            require(tokens.size == 2) {
                                "第 $lineNumber 行：LUT_3D_SIZE 需要且只需要 1 个参数"
                            }
                            val parsed = tokens[1].toIntOrNull()
                                ?: throw IllegalArgumentException("第 $lineNumber 行：LUT_3D_SIZE 不是整数")
                            require(isSupportedSize(parsed)) {
                                "第 $lineNumber 行：不支持的 LUT 尺寸 $parsed，仅支持 " +
                                    SUPPORTED_SIZES.joinToString("/")
                            }
                            size = parsed
                            data = FloatArray(expectedValueCount(parsed))
                        }
                        "LUT_1D_SIZE" -> throw IllegalArgumentException(
                            "第 $lineNumber 行：不支持 1D LUT，仅支持 LUT_3D_SIZE"
                        )
                        "DOMAIN_MIN", "DOMAIN_MAX" -> {
                            val values = parseDomain(tokens, lineNumber)
                            val target = if (tokens[0].uppercase(Locale.US) == "DOMAIN_MIN") domainMin else domainMax
                            for (i in 0 until 3) target[i] = values[i]
                        }
                        else -> throw IllegalArgumentException(
                            "第 $lineNumber 行：不支持或拼写错误的指令 '${tokens[0]}'"
                        )
                    }
                    continue
                }

                dataStarted = true
                val buffer = data
                    ?: throw IllegalArgumentException("第 $lineNumber 行：在 LUT_3D_SIZE 之前出现 LUT 数据")
                require(dataIndex < buffer.size) {
                    "第 $lineNumber 行：数据行数超过 ${size}³，文件可能损坏"
                }
                require(tokens.size == 3) {
                    "第 $lineNumber 行：LUT 数据行需要 3 个数值，实际 ${tokens.size} 个"
                }
                for (c in 0 until 3) {
                    val value = tokens[c].toFloatOrNull()
                        ?: throw IllegalArgumentException("第 $lineNumber 行：'${tokens[c]}' 不是有效数值")
                    require(value.isFinite()) { "第 $lineNumber 行：数值必须是有限数" }
                    buffer[dataIndex++] = value
                }
            }

            require(size > 0 && data != null) { ".cube 缺少 LUT_3D_SIZE" }
            val parsedData: FloatArray = data
            require(dataIndex == parsedData.size) {
                "LUT 数据不完整：期望 ${parsedData.size / 3} 行，实际 ${dataIndex / 3} 行"
            }
            return Lut3D(size, parsedData, domainMin, domainMax)
        }

        private fun parseDomain(tokens: List<String>, lineNumber: Int): FloatArray {
            val values = when (tokens.size) {
                2 -> {
                    // 兼容只写一个分量的生成器：广播到 RGB。
                    val v = tokens[1].toFloatOrNull()
                        ?: throw IllegalArgumentException("第 $lineNumber 行：DOMAIN 参数不是有效数值")
                    floatArrayOf(v, v, v)
                }
                4 -> {
                    FloatArray(3) { index ->
                        tokens[index + 1].toFloatOrNull()
                            ?: throw IllegalArgumentException(
                                "第 $lineNumber 行：DOMAIN 参数 '${tokens[index + 1]}' 不是有效数值"
                            )
                    }
                }
                else -> throw IllegalArgumentException(
                    "第 $lineNumber 行：DOMAIN 需要 1 个或 3 个参数，实际 ${tokens.size - 1} 个"
                )
            }
            for (v in values) {
                require(v.isFinite()) { "第 $lineNumber 行：DOMAIN 参数必须是有限数" }
            }
            return values
        }

        /** 生成尺寸为 [size] 的恒等 LUT（可选尺寸 17/32/33/64）。 */
        fun identity(size: Int = 33): Lut3D {
            require(isSupportedSize(size)) { "不支持的 LUT 尺寸 $size" }
            val data = FloatArray(expectedValueCount(size))
            val denominator = (size - 1).toFloat()
            var index = 0
            for (b in 0 until size) {
                for (g in 0 until size) {
                    for (r in 0 until size) {
                        data[index++] = r / denominator
                        data[index++] = g / denominator
                        data[index++] = b / denominator
                    }
                }
            }
            return Lut3D(size, data)
        }
    }
}
