package com.lumacraft.shared.organize

/**
 * dHash 感知哈希（64 bit）。
 *
 * 算法：图像缩放到 9×8 灰度网格，逐行比较相邻像素，左 > 右记 1。
 * 64 位足以区分绝大多数近重复，同时对亮度/压缩噪声不敏感。
 *
 * 输入是灰度数组或 ARGB 数组，均为纯 Kotlin 运算，可在 JVM 单测中直接验证。
 */
object PerceptualHash {

    const val HASH_WIDTH = 9
    const val HASH_HEIGHT = 8
    const val HASH_BITS = HASH_WIDTH * HASH_HEIGHT

    /** 近重复判定阈值：Hamming ≤ 5 视为相似（经验值，与架构文档一致）。 */
    const val DEFAULT_MAX_DISTANCE = 5

    /**
     * ARGB_8888 → 灰度（0..255）。使用 Rec.601 的整数近似（77/150/29 合计 256），
     * 比浮点运算快，且误差对哈希比较无影响。
     */
    fun toGray(pixels: IntArray, width: Int, height: Int): IntArray {
        require(width > 0 && height > 0) { "图像尺寸非法：${width}x$height" }
        require(pixels.size >= width * height) {
            "像素数组长度不足：需要 ${width * height}，实际 ${pixels.size}"
        }
        val gray = IntArray(width * height)
        val count = width * height
        for (i in 0 until count) {
            val color = pixels[i]
            val r = (color ushr 16) and 0xFF
            val g = (color ushr 8) and 0xFF
            val b = color and 0xFF
            gray[i] = (r * 77 + g * 150 + b * 29) shr 8
        }
        return gray
    }

    /**
     * 从灰度图计算 dHash。
     *
     * 要求宽 ≥ 9、高 ≥ 8，保证 9×8 网格的每个格子至少覆盖一个像素；
     * 每个格子取对应源区域的均值，避免直接采样导致的混叠。
     */
    fun fromGray(gray: IntArray, width: Int, height: Int): Long {
        require(width >= HASH_WIDTH && height >= HASH_HEIGHT) {
            "图像过小，无法计算 dHash：${width}x$height"
        }
        require(gray.size >= width * height) {
            "灰度数组长度不足：需要 ${width * height}，实际 ${gray.size}"
        }

        val cells = IntArray(HASH_BITS)
        for (cellY in 0 until HASH_HEIGHT) {
            val y0 = cellY * height / HASH_HEIGHT
            val y1 = ((cellY + 1) * height / HASH_HEIGHT).coerceAtLeast(y0 + 1)
            for (cellX in 0 until HASH_WIDTH) {
                val x0 = cellX * width / HASH_WIDTH
                val x1 = ((cellX + 1) * width / HASH_WIDTH).coerceAtLeast(x0 + 1)
                var sum = 0L
                var count = 0
                for (y in y0 until y1) {
                    val rowOffset = y * width
                    for (x in x0 until x1) {
                        sum += gray[rowOffset + x]
                        count++
                    }
                }
                cells[cellY * HASH_WIDTH + cellX] = (sum / count).toInt()
            }
        }

        // 位序：从左上开始的行优先序，保证同一实现跨版本稳定。
        var hash = 0L
        var bit = 0
        for (y in 0 until HASH_HEIGHT) {
            for (x in 0 until HASH_WIDTH - 1) {
                val left = cells[y * HASH_WIDTH + x]
                val right = cells[y * HASH_WIDTH + x + 1]
                if (left > right) hash = hash or (1L shl bit)
                bit++
            }
        }
        return hash
    }

    /** 从 ARGB 像素直接计算 dHash。 */
    fun fromArgb(pixels: IntArray, width: Int, height: Int): Long =
        fromGray(toGray(pixels, width, height), width, height)

    /** Hamming 距离（0..64）。 */
    fun hammingDistance(a: Long, b: Long): Int = java.lang.Long.bitCount(a xor b)

    fun isSimilar(a: Long, b: Long, maxDistance: Int = DEFAULT_MAX_DISTANCE): Boolean =
        hammingDistance(a, b) <= maxDistance

    /** 16 进制字符串便于日志与调试；按无符号 64 位输出，恒为 16 字符。 */
    fun toHex(hash: Long): String = java.lang.Long.toHexString(hash).padStart(16, '0')
}
