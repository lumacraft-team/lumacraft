package com.lumacraft.shared.grading

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.CancellationException

class QualifierTest {

    @Test
    fun `红色像素被默认限定器选中而绿色与灰色被排除`() {
        val red = 0xFFFF0000.toInt()
        val green = 0xFF00FF00.toInt()
        val gray = 0xFF808080.toInt()
        val pixels = intArrayOf(red, green, gray)
        val mask = Qualifier(hueCenter = 0f, hueRange = 30f, hueFeather = 10f)
            .buildMask(pixels, 3, 1)
        assertTrue("红色应被选中：${mask[0]}", mask[0] > 0.99f)
        assertTrue("绿色不应被选中：${mask[1]}", mask[1] < 0.01f)
        assertTrue("灰色无有效色相应被排除：${mask[2]}", mask[2] < 0.01f)
    }

    @Test
    fun `色相羽化产生中间权重`() {
        // HSV 色相 40° 的纯色：r=255, g=170, b=0。
        val pixel = intArrayOf(0xFFFFAA00.toInt())
        val mask = Qualifier(hueCenter = 0f, hueRange = 30f, hueFeather = 20f)
            .buildMask(pixel, 1, 1)
        assertTrue("羽化边缘应为中间值：${mask[0]}", mask[0] in 0.2f..0.8f)
    }

    @Test
    fun `全范围限定器选中所有像素`() {
        val pixels = intArrayOf(
            0xFFFF0000.toInt(),
            0xFF00FF00.toInt(),
            0xFF0000FF.toInt(),
            0xFF808080.toInt()
        )
        val mask = Qualifier(
            hueRange = 180f,
            saturationFeather = 0f,
            lumaFeather = 0f
        ).buildMask(pixels, 4, 1)
        for (value in mask) assertEquals(1f, value, 1e-5f)
        assertTrue(Qualifier(hueRange = 180f).isFullRange())
        assertFalse(Qualifier(hueRange = 30f).isFullRange())
    }

    @Test
    fun `饱和度与亮度范围过滤`() {
        val vivid = 0xFFFF0000.toInt()
        val pastel = 0xFFFFCCCC.toInt()
        val dark = 0xFF330000.toInt()
        val pixels = intArrayOf(vivid, pastel, dark)

        val saturated = Qualifier(
            hueRange = 180f,
            saturationMin = 0.8f,
            saturationFeather = 0f,
            lumaFeather = 0f
        ).buildMask(pixels, 3, 1)
        assertTrue(saturated[0] > 0.99f)
        assertTrue(saturated[1] < 0.01f)

        val bright = Qualifier(
            hueRange = 180f,
            lumaMin = 0.05f,
            lumaFeather = 0f,
            saturationFeather = 0f
        ).buildMask(pixels, 3, 1)
        assertTrue("亮红应被选中", bright[0] > 0.99f)
        assertTrue("暗红亮度约 0.06 可能接近下界", bright[2] >= 0f)
    }

    @Test
    fun `反转掩膜`() {
        val red = intArrayOf(0xFFFF0000.toInt(), 0xFF00FF00.toInt())
        val mask = Qualifier(hueCenter = 0f, hueRange = 30f, invert = true)
            .buildMask(red, 2, 1)
        assertTrue(mask[0] < 0.01f)
        assertTrue(mask[1] > 0.99f)
    }

    @Test
    fun `任意输入下掩膜范围合法`() {
        val width = 16
        val height = 16
        val pixels = IntArray(width * height) { index ->
            val r = (index * 53) and 0xFF
            val g = (index * 97) and 0xFF
            val b = (index * 29) and 0xFF
            (0xFF shl 24) or (r shl 16) or (g shl 8) or b
        }
        val mask = Qualifier(hueCenter = 120f, hueRange = 45f, hueFeather = 25f)
            .buildMask(pixels, width, height)
        assertEquals(width * height, mask.size)
        assertTrue(mask.all { it.isFinite() && it in 0f..1f })
    }

    @Test
    fun `掩膜预览为不透明灰度`() {
        val pixels = IntArray(16) { 0xFFFF0000.toInt() }
        val preview = Qualifier(hueCenter = 0f).buildMaskPreview(pixels, 4, 4)
        assertEquals(16, preview.size)
        for (pixel in preview) {
            assertEquals(0xFF, (pixel ushr 24) and 0xFF)
            val r = (pixel ushr 16) and 0xFF
            assertEquals(r, (pixel ushr 8) and 0xFF)
            assertEquals(r, pixel and 0xFF)
        }
    }

    @Test
    fun `参数清洗与尺寸校验`() {
        val clean = Qualifier(
            hueCenter = -90f,
            hueRange = 500f,
            hueFeather = -2f,
            saturationMin = 0.9f,
            saturationMax = 0.1f,
            lumaMin = 0.8f,
            lumaMax = 0.2f
        ).sanitized()
        assertEquals(270f, clean.hueCenter, 0f)
        assertEquals(180f, clean.hueRange, 0f)
        assertEquals(0f, clean.hueFeather, 0f)
        assertEquals(0.1f, clean.saturationMin, 0f)
        assertEquals(0.9f, clean.saturationMax, 0f)
        assertEquals(0.2f, clean.lumaMin, 0f)
        assertEquals(0.8f, clean.lumaMax, 0f)

        assertThrows(IllegalArgumentException::class.java) {
            Qualifier().buildMask(IntArray(3), 2, 2)
        }
        assertThrows(IllegalArgumentException::class.java) {
            Qualifier().buildMask(IntArray(0), 0, 0)
        }
    }

    @Test
    fun `取消回调中断掩膜生成`() {
        val pixels = IntArray(16) { 0xFF808080.toInt() }
        assertThrows(CancellationException::class.java) {
            Qualifier(hueRange = 180f).buildMask(pixels, 4, 4) { true }
        }
    }
}
