package com.lumacraft.shared.grading

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.CancellationException

class ColorWheelsTest {

    @Test
    fun `全零色轮是恒等且不修改像素`() {
        val wheels = ColorWheels()
        assertTrue(wheels.isIdentity())
        val pixels = intArrayOf(
            0xFF000000.toInt(),
            0xFFFFFFFF.toInt(),
            0xFF336699.toInt(),
            0x8012ABCD.toInt()
        )
        val original = pixels.copyOf()
        ColorWheels.applyToPixels(pixels, wheels)
        assertArrayEquals(original, pixels)
    }

    @Test
    fun `强度为 0 时完全不变`() {
        val pixels = intArrayOf(0xFF336699.toInt())
        val original = pixels.copyOf()
        val wheels = ColorWheels(lift = ColorWheelValue(red = 1f, master = 1f))
        ColorWheels.applyToPixels(pixels, wheels, strength = 0f)
        assertArrayEquals(original, pixels)
    }

    @Test
    fun `Lift 抬起纯黑`() {
        val pixel = intArrayOf(0xFF000000.toInt())
        val wheels = ColorWheels(lift = ColorWheelValue(master = 1f))
        ColorWheels.applyToPixels(pixel, wheels)
        val value = pixel[0] and 0xFF
        assertTrue("Lift 应抬起纯黑，实际 $value", value > 0)
        assertEquals(0xFF, (pixel[0] ushr 24) and 0xFF)
    }

    @Test
    fun `Gain 提亮中灰`() {
        val pixel = intArrayOf(0xFF808080.toInt())
        val wheels = ColorWheels(gain = ColorWheelValue(red = 1f, green = 1f, blue = 1f))
        ColorWheels.applyToPixels(pixel, wheels)
        assertTrue((pixel[0] and 0xFF) > 0x80)
    }

    @Test
    fun `Gamma 正向提亮中间调且负向压暗`() {
        val bright = intArrayOf(0xFF808080.toInt())
        ColorWheels.applyToPixels(
            bright,
            ColorWheels(gamma = ColorWheelValue(red = 1f, green = 1f, blue = 1f))
        )
        assertTrue((bright[0] and 0xFF) > 0x80)

        val dark = intArrayOf(0xFF808080.toInt())
        ColorWheels.applyToPixels(
            dark,
            ColorWheels(gamma = ColorWheelValue(red = -1f, green = -1f, blue = -1f))
        )
        assertTrue((dark[0] and 0xFF) < 0x80)
    }

    @Test
    fun `边界值不产生非法像素`() {
        val wheels = ColorWheels(
            lift = ColorWheelValue(1f, -1f, 1f, 1f),
            gamma = ColorWheelValue(-1f, 1f, -1f, 1f),
            gain = ColorWheelValue(1f, 1f, -1f, -1f),
            offset = ColorWheelValue(-1f, 1f, 1f, -1f)
        )
        val pixels = IntArray(256) { index ->
            val v = (index * 7) and 0xFF
            (0xFF shl 24) or (v shl 16) or (((v * 3) and 0xFF) shl 8) or ((v * 5) and 0xFF)
        }
        ColorWheels.applyToPixels(pixels, wheels)
        for (pixel in pixels) {
            assertEquals(0xFF, (pixel ushr 24) and 0xFF)
            assertTrue((pixel ushr 16) and 0xFF in 0..255)
        }
        assertFalse(pixels.all { it == pixels[0] })
    }

    @Test
    fun `重置与复制语义`() {
        val wheels = ColorWheels(
            lift = ColorWheelValue(0.5f, 0f, 0f, 0.2f),
            gain = ColorWheelValue(0f, -0.3f, 0f, 0f)
        )
        assertFalse(wheels.isIdentity())
        assertTrue(wheels.reset().isIdentity())
        val copied = wheels.copy(gamma = ColorWheelValue(master = 1f))
        assertEquals(wheels.lift, copied.lift)
        assertEquals(1f, copied.gamma.master, 0f)
    }

    @Test
    fun `非法参数被清洗`() {
        val dirty = ColorWheelValue(
            red = Float.NaN,
            green = 5f,
            blue = -5f,
            master = Float.POSITIVE_INFINITY
        ).sanitized()
        assertEquals(0f, dirty.red, 0f)
        assertEquals(1f, dirty.green, 0f)
        assertEquals(-1f, dirty.blue, 0f)
        assertEquals(0f, dirty.master, 0f)
    }

    @Test
    fun `取消回调中断处理`() {
        val pixels = IntArray(16) { 0xFF808080.toInt() }
        assertThrows(CancellationException::class.java) {
            ColorWheels.applyToPixels(
                pixels,
                ColorWheels(gain = ColorWheelValue(master = 1f))
            ) { true }
        }
    }
}
