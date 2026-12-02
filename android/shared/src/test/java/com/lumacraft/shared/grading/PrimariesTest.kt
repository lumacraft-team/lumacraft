package com.lumacraft.shared.grading

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.CancellationException

class PrimariesTest {

    @Test
    fun `默认参数恒等且不修改像素`() {
        val primaries = Primaries()
        assertTrue(primaries.isIdentity())
        val pixels = intArrayOf(
            0xFF000000.toInt(),
            0xFFFFFFFF.toInt(),
            0xFF336699.toInt(),
            0x8012ABCD.toInt()
        )
        val original = pixels.copyOf()
        Primaries.applyToPixels(pixels, primaries)
        assertArrayEquals(original, pixels)
    }

    @Test
    fun `强度为 0 时不变`() {
        val pixels = intArrayOf(0xFF336699.toInt())
        val original = pixels.copyOf()
        Primaries.applyToPixels(pixels, Primaries(saturation = 1f, hueDegrees = 90f), strength = 0f)
        assertArrayEquals(original, pixels)
    }

    @Test
    fun `饱和度减 1 输出灰度`() {
        val pixel = intArrayOf(0xFF3366CC.toInt())
        Primaries.applyToPixels(pixel, Primaries(saturation = -1f))
        val r = (pixel[0] ushr 16) and 0xFF
        val g = (pixel[0] ushr 8) and 0xFF
        val b = pixel[0] and 0xFF
        assertTrue(kotlin.math.abs(r - g) <= 1)
        assertTrue(kotlin.math.abs(g - b) <= 1)
    }

    @Test
    fun `曝光正向提亮中灰`() {
        val pixel = intArrayOf(0xFF808080.toInt())
        Primaries.applyToPixels(pixel, Primaries(exposure = 1f))
        assertTrue((pixel[0] and 0xFF) > 0x80)
        val darker = intArrayOf(0xFF808080.toInt())
        Primaries.applyToPixels(darker, Primaries(exposure = -1f))
        assertTrue((darker[0] and 0xFF) < 0x80)
    }

    @Test
    fun `色相旋转 180 与 -180 等价`() {
        val first = intArrayOf(0xFFCC6633.toInt())
        val second = first.copyOf()
        Primaries.applyToPixels(first, Primaries(hueDegrees = 180f))
        Primaries.applyToPixels(second, Primaries(hueDegrees = -180f))
        // 浮点三角函数的正负零差异可能带来 1 个量化单位误差。
        for (i in 0 until 3) {
            val shift = (i + 1) * 8
            val a = (first[0] ushr shift) and 0xFF
            val b = (second[0] ushr shift) and 0xFF
            assertTrue("通道 $i 差异过大：$a vs $b", kotlin.math.abs(a - b) <= 1)
        }
    }

    @Test
    fun `边界值保持合法像素与 alpha`() {
        val primaries = Primaries(
            temperature = 1f,
            tint = -1f,
            exposure = 5f,
            contrast = 1f,
            pivot = 0.05f,
            saturation = 1f,
            hueDegrees = 180f
        )
        val pixels = intArrayOf(
            0xFF000000.toInt(),
            0xFF808080.toInt(),
            0xFFFFFFFF.toInt(),
            0x8012ABCD.toInt()
        )
        val original = pixels.copyOf()
        Primaries.applyToPixels(pixels, primaries)
        for (i in pixels.indices) {
            val pixel = pixels[i]
            assertEquals("alpha 必须保持", (original[i] ushr 24) and 0xFF, (pixel ushr 24) and 0xFF)
            assertTrue((pixel ushr 16) and 0xFF in 0..255)
            assertTrue((pixel ushr 8) and 0xFF in 0..255)
            assertTrue((pixel and 0xFF) in 0..255)
        }
    }

    @Test
    fun `参数清洗`() {
        val clean = Primaries(
            temperature = Float.NaN,
            tint = 10f,
            exposure = -100f,
            contrast = 3f,
            pivot = 2f,
            saturation = -9f,
            hueDegrees = 999f
        ).sanitized()
        assertEquals(0f, clean.temperature, 0f)
        assertEquals(1f, clean.tint, 0f)
        assertEquals(-5f, clean.exposure, 0f)
        assertEquals(1f, clean.contrast, 0f)
        assertEquals(0.95f, clean.pivot, 0f)
        assertEquals(-1f, clean.saturation, 0f)
        assertEquals(180f, clean.hueDegrees, 0f)
    }

    @Test
    fun `取消回调中断处理`() {
        val pixels = IntArray(8) { 0xFF808080.toInt() }
        assertThrows(CancellationException::class.java) {
            Primaries.applyToPixels(pixels, Primaries(exposure = 1f)) { true }
        }
    }
}
