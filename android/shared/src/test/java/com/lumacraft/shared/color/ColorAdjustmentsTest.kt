package com.lumacraft.shared.color

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.CancellationException

class ColorAdjustmentsTest {

    private fun pixels(vararg values: Int): IntArray = values.copyOf()

    @Test
    fun `默认参数是恒等且不修改像素`() {
        val adjustments = ColorAdjustments()
        assertTrue(adjustments.isIdentity())
        val source = intArrayOf(
            0xFF000000.toInt(),
            0xFFFFFFFF.toInt(),
            0xFF336699.toInt(),
            0x8012ABCD.toInt()
        )
        val original = source.copyOf()
        val result = ColorAdjustments.applyToPixels(source, 4, 1, adjustments)
        assertArrayEquals(original, result)
        // 恒等曲线也不应触发像素修改。
        val withCurves = original.copyOf()
        ColorAdjustments.applyToPixels(withCurves, 4, 1, adjustments, CurveSet())
        assertArrayEquals(original, withCurves)
    }

    @Test
    fun `无效参数被清洗为中性值`() {
        val dirty = ColorAdjustments(
            exposure = Float.NaN,
            contrast = Float.POSITIVE_INFINITY,
            highlights = Float.NaN,
            shadows = -10f,
            temperature = Float.NaN,
            tint = 10f,
            saturation = -100f,
            vibrance = Float.NEGATIVE_INFINITY,
            clarity = Float.NaN,
            vignette = 100f,
            grain = -3f,
            pivot = Float.NaN
        )
        val clean = dirty.sanitized()
        assertEquals(0f, clean.exposure, 0f)
        assertEquals(0f, clean.contrast, 0f)
        assertEquals(-1f, clean.shadows, 0f)
        assertEquals(1f, clean.tint, 0f)
        assertEquals(-1f, clean.saturation, 0f)
        assertEquals(1f, clean.vignette, 0f)
        assertEquals(0f, clean.grain, 0f)
        assertEquals(0.5f, clean.pivot, 0f)
        val source = intArrayOf(0xFF808080.toInt())
        val before = source.copyOf()
        ColorAdjustments.applyToPixels(source, 1, 1, dirty)
        // shadows=-1 会压暗中灰，但不应产生 NaN/崩溃；至少 alpha 保留、结果合法。
        assertEquals(0xFF, (source[0] ushr 24) and 0xFF)
        assertTrue(source[0] != 0)
        assertNotEquals(0, before.size)
    }

    @Test
    fun `曝光和对比度在边界值下保持合法像素`() {
        val samples = intArrayOf(
            0xFF000000.toInt(),
            0xFF404040.toInt(),
            0xFF808080.toInt(),
            0xFFC0C0C0.toInt(),
            0xFFFFFFFF.toInt()
        )
        val extremes = listOf(
            ColorAdjustments(exposure = 5f),
            ColorAdjustments(exposure = -5f),
            ColorAdjustments(contrast = 1f),
            ColorAdjustments(contrast = -1f),
            ColorAdjustments(saturation = 1f),
            ColorAdjustments(saturation = -1f),
            ColorAdjustments(vibrance = 1f),
            ColorAdjustments(clarity = 1f),
            ColorAdjustments(vignette = -1f),
            ColorAdjustments(grain = 1f)
        )
        for (adjustment in extremes) {
            val result = samples.copyOf()
            ColorAdjustments.applyToPixels(result, samples.size, 1, adjustment)
            for (pixel in result) {
                assertEquals(0xFF, (pixel ushr 24) and 0xFF)
                val r = (pixel ushr 16) and 0xFF
                val g = (pixel ushr 8) and 0xFF
                val b = pixel and 0xFF
                assertTrue(r in 0..255 && g in 0..255 && b in 0..255)
            }
        }
    }

    @Test
    fun `对比度围绕轴心调整`() {
        val dark = intArrayOf(0xFF404040.toInt())
        val bright = intArrayOf(0xFFC0C0C0.toInt())
        ColorAdjustments.applyToPixels(dark, 1, 1, ColorAdjustments(contrast = 1f))
        ColorAdjustments.applyToPixels(bright, 1, 1, ColorAdjustments(contrast = 1f))
        val darkValue = dark[0] and 0xFF
        val brightValue = bright[0] and 0xFF
        assertTrue("对比度提高后暗部应更暗", darkValue < 0x40)
        assertTrue("对比度提高后亮部应更亮", brightValue > 0xC0)
    }

    @Test
    fun `阴影提亮与高光压低`() {
        val black = intArrayOf(0xFF000000.toInt())
        ColorAdjustments.applyToPixels(black, 1, 1, ColorAdjustments(shadows = 1f))
        assertTrue("阴影 +1 应抬起纯黑", (black[0] and 0xFF) > 0)

        val white = intArrayOf(0xFFFFFFFF.toInt())
        ColorAdjustments.applyToPixels(white, 1, 1, ColorAdjustments(highlights = -1f))
        assertTrue("高光 -1 应压低纯白", (white[0] and 0xFF) < 255)
    }

    @Test
    fun `饱和度 -1 输出灰度`() {
        val pixel = intArrayOf(0xFF3366CC.toInt())
        ColorAdjustments.applyToPixels(pixel, 1, 1, ColorAdjustments(saturation = -1f))
        val r = (pixel[0] ushr 16) and 0xFF
        val g = (pixel[0] ushr 8) and 0xFF
        val b = pixel[0] and 0xFF
        assertTrue(kotlin.math.abs(r - g) <= 1)
        assertTrue(kotlin.math.abs(g - b) <= 1)
    }

    @Test
    fun `暗角压暗四角但保留中心`() {
        val width = 64
        val height = 64
        val source = IntArray(width * height) { 0xFF808080.toInt() }
        ColorAdjustments.applyToPixels(source, width, height, ColorAdjustments(vignette = -1f))
        val center = source[(height / 2) * width + width / 2] and 0xFF
        val corner = source[0] and 0xFF
        assertTrue("四角应暗于中心", corner < center)
        assertEquals(0x80, center)
    }

    @Test
    fun `颗粒确定性且不越界`() {
        val first = intArrayOf(0xFF808080.toInt(), 0xFF808080.toInt())
        val second = first.copyOf()
        val adjustment = ColorAdjustments(grain = 0.8f)
        ColorAdjustments.applyToPixels(first, 2, 1, adjustment)
        ColorAdjustments.applyToPixels(second, 2, 1, adjustment)
        assertArrayEquals(first, second)
        assertTrue(first[0] != first[1])
    }

    @Test
    fun `曲线可与调色组合`() {
        val pixels = intArrayOf(0xFF808080.toInt())
        val curve = CurveSet(luma = Curve.ofPairs(0f to 0f, 0.5f to 0.7f, 1f to 1f))
        ColorAdjustments.applyToPixels(pixels, 1, 1, ColorAdjustments(), curve)
        assertTrue("亮度曲线应提亮中灰", (pixels[0] and 0xFF) > 0x80)
    }

    @Test
    fun `取消回调会中断处理`() {
        val pixels = IntArray(100) { 0xFF808080.toInt() }
        assertThrows(CancellationException::class.java) {
            ColorAdjustments.applyToPixels(
                pixels, 10, 10, ColorAdjustments(exposure = 1f)
            ) { true }
        }
    }

    @Test
    fun `尺寸与像素数量不匹配时拒绝处理`() {
        assertThrows(IllegalArgumentException::class.java) {
            ColorAdjustments.applyToPixels(IntArray(3), 2, 2, ColorAdjustments(exposure = 1f))
        }
        assertThrows(IllegalArgumentException::class.java) {
            ColorAdjustments.applyToPixels(IntArray(0), 0, 0, ColorAdjustments(exposure = 1f))
        }
    }

    @Test
    fun `clarity 在平坦区域保持像素不变`() {
        val pixels = IntArray(9) { 0xFF808080.toInt() }
        val result = pixels.copyOf()
        ColorAdjustments.applyToPixels(result, 3, 3, ColorAdjustments(clarity = 1f))
        // 平坦区域邻域均值与当前亮度一致，清晰度不应产生变化。
        assertArrayEquals(pixels, result)
    }
}
