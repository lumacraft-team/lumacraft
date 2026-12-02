package com.lumacraft.shared.organize

import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class PerceptualHashTest {

    private val width = 32
    private val height = 32

    @Test
    fun `相同图像的 hamming 距离为 0`() {
        val pixels = verticalGradient(width, height)
        val hash = PerceptualHash.fromArgb(pixels, width, height)
        assertEquals(0, PerceptualHash.hammingDistance(hash, hash))
    }

    @Test
    fun `轻微亮度变化距离仍很小`() {
        val original = verticalGradient(width, height)
        val brighter = IntArray(original.size) { index ->
            val color = original[index]
            val r = ((color ushr 16) and 0xFF).coerceAtMost(245) + 10
            val g = ((color ushr 8) and 0xFF).coerceAtMost(245) + 10
            val b = (color and 0xFF).coerceAtMost(245) + 10
            (0xFF shl 24) or (r shl 16) or (g shl 8) or b
        }
        val distance = PerceptualHash.hammingDistance(
            PerceptualHash.fromArgb(original, width, height),
            PerceptualHash.fromArgb(brighter, width, height)
        )
        // 亮度整体平移不改变相邻比较结果，允许极少量边界位翻转。
        assertTrue("亮度变化后距离应很小，实际 $distance", distance <= 2)
    }

    @Test
    fun `不同图像的 hamming 距离很大`() {
        val increasing = PerceptualHash.fromArgb(verticalGradient(width, height), width, height)
        val decreasing = PerceptualHash.fromArgb(reversedGradient(width, height), width, height)
        val distance = PerceptualHash.hammingDistance(increasing, decreasing)
        assertTrue("明暗方向相反的图像距离应很大，实际 $distance", distance >= 32)
    }

    @Test
    fun `灰度数组与 ARGB 数组结果一致`() {
        val pixels = verticalGradient(width, height)
        val gray = PerceptualHash.toGray(pixels, width, height)
        assertEquals(
            PerceptualHash.fromGray(gray, width, height),
            PerceptualHash.fromArgb(pixels, width, height)
        )
    }

    @Test
    fun `toGray 使用 Rec601 整数权重`() {
        val pixels = intArrayOf(
            0xFFFF0000.toInt(), // 纯红
            0xFF00FF00.toInt(), // 纯绿
            0xFF0000FF.toInt()  // 纯蓝
        )
        val gray = PerceptualHash.toGray(pixels, 3, 1)
        assertEquals(76, gray[0])  // 255*77/256
        assertEquals(149, gray[1]) // 255*150/256
        assertEquals(28, gray[2])  // 255*29/256
    }

    @Test
    fun `hamming 距离计算正确`() {
        assertEquals(0, PerceptualHash.hammingDistance(0L, 0L))
        assertEquals(64, PerceptualHash.hammingDistance(0L, -1L))
        assertEquals(1, PerceptualHash.hammingDistance(0L, 1L))
    }

    @Test
    fun `toHex 恒为 16 位`() {
        assertEquals("ffffffffffffffff", PerceptualHash.toHex(-1L))
        assertEquals("0000000000000001", PerceptualHash.toHex(1L))
        assertEquals(16, PerceptualHash.toHex(0L).length)
    }

    @Test
    fun `isSimilar 阈值生效`() {
        val a = 0L
        val b = 0b11111L // 距离 5
        assertTrue(PerceptualHash.isSimilar(a, b, 5))
        assertTrue(!PerceptualHash.isSimilar(a, b, 4))
    }

    @Test
    fun `尺寸非法时抛出异常`() {
        assertThrows(IllegalArgumentException::class.java) {
            PerceptualHash.fromGray(IntArray(100), 0, 10)
        }
        assertThrows(IllegalArgumentException::class.java) {
            PerceptualHash.fromGray(IntArray(8 * 8), 8, 8)
        }
        assertThrows(IllegalArgumentException::class.java) {
            PerceptualHash.fromGray(IntArray(10), 32, 32)
        }
    }

    private fun verticalGradient(w: Int, h: Int): IntArray {
        val pixels = IntArray(w * h)
        for (y in 0 until h) {
            for (x in 0 until w) {
                val value = 10 + x * 200 / (w - 1)
                pixels[y * w + x] = argb(value, value, value)
            }
        }
        return pixels
    }

    private fun reversedGradient(w: Int, h: Int): IntArray {
        val pixels = IntArray(w * h)
        for (y in 0 until h) {
            for (x in 0 until w) {
                val value = 210 - x * 200 / (w - 1)
                pixels[y * w + x] = argb(value, value, value)
            }
        }
        return pixels
    }

    private fun argb(r: Int, g: Int, b: Int): Int =
        (0xFF shl 24) or (r shl 16) or (g shl 8) or b
}
