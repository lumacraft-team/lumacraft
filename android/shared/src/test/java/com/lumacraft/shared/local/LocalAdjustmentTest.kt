package com.lumacraft.shared.local

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.CancellationException

class LocalAdjustmentTest {

    private fun uniform(width: Int, height: Int, argb: Int): IntArray =
        IntArray(width * height) { argb }

    @Test
    fun `径向掩膜中心为 1 角落为 0 且范围合法`() {
        val pixels = uniform(64, 64, 0xFF808080.toInt())
        val mask = LocalAdjustment.generateMask(pixels, 64, 64, LocalAdjustment())
        assertEquals(64 * 64, mask.size)
        assertEquals(1f, mask[(32 * 64) + 32], 1e-4f)
        assertEquals(0f, mask[0], 1e-4f)
        assertTrue(mask.all { it.isFinite() && it in 0f..1f })
    }

    @Test
    fun `线性掩膜从起点到终点渐变`() {
        val pixels = uniform(32, 100, 0xFF808080.toInt())
        val linear = LocalAdjustment(maskType = MaskType.LINEAR)
        val mask = LocalAdjustment.generateMask(pixels, 32, 100, linear)
        val top = mask[0]
        val bottom = mask[100 * 32 - 1]
        assertTrue("顶部应为 0，实际 $top", top <= 0.01f)
        assertTrue("底部应为 1，实际 $bottom", bottom >= 0.99f)
        // 中间过渡带应有中间值。
        val middle = mask[50 * 32]
        assertTrue(middle in 0.01f..0.99f)
        var previous = -1f
        for (y in 0 until 100) {
            val value = mask[y * 32]
            assertTrue("线性掩膜应沿 y 单调增加", value >= previous - 1e-5f)
            previous = value
        }
    }

    @Test
    fun `亮度范围掩膜只选中区间内亮度`() {
        val width = 3
        val pixels = intArrayOf(
            0xFF000000.toInt(), 0xFF808080.toInt(), 0xFFFFFFFF.toInt()
        )
        val mask = LocalAdjustment.generateMask(
            pixels, width, 1,
            LocalAdjustment(maskType = MaskType.LUMA_RANGE, feather = 0.2f)
        )
        assertTrue("纯黑不应被选中", mask[0] <= 0.01f)
        assertTrue("中灰应被选中", mask[1] >= 0.99f)
        assertTrue("纯白不应被选中", mask[2] <= 0.01f)
    }

    @Test
    fun `颜色范围天空绿植肤色各有区分`() {
        val sky = 0xFF4C8CE6.toInt()
        val green = 0xFF4C8C4C.toInt()
        val skin = 0xFFE6B399.toInt()
        val pixels = intArrayOf(sky, green, skin)

        val skyMask = LocalAdjustment.generateMask(
            pixels, 3, 1,
            LocalAdjustment(maskType = MaskType.COLOR_RANGE, colorTarget = ColorRangeTarget.SKY)
        )
        assertTrue("天空像素应被选中：${skyMask[0]}", skyMask[0] > 0.8f)
        assertTrue("绿植不应被天空掩膜选中：${skyMask[1]}", skyMask[1] < 0.1f)

        val greenMask = LocalAdjustment.generateMask(
            pixels, 3, 1,
            LocalAdjustment(maskType = MaskType.COLOR_RANGE, colorTarget = ColorRangeTarget.GREENS)
        )
        assertTrue("绿植像素应被选中：${greenMask[1]}", greenMask[1] > 0.8f)
        assertTrue("天空不应被绿植掩膜选中：${greenMask[0]}", greenMask[0] < 0.1f)

        val skinMask = LocalAdjustment.generateMask(
            pixels, 3, 1,
            LocalAdjustment(maskType = MaskType.COLOR_RANGE, colorTarget = ColorRangeTarget.SKIN)
        )
        assertTrue("肤色像素应被选中：${skinMask[2]}", skinMask[2] > 0.8f)
        assertTrue("绿植不应被肤色掩膜选中：${skinMask[1]}", skinMask[1] < 0.1f)
    }

    @Test
    fun `反转掩膜与羽化边界`() {
        val pixels = uniform(64, 64, 0xFF808080.toInt())
        val inverted = LocalAdjustment.generateMask(
            pixels, 64, 64,
            LocalAdjustment(invert = true)
        )
        assertEquals(0f, inverted[(32 * 64) + 32], 1e-4f)
        assertEquals(1f, inverted[0], 1e-4f)

        val hard = LocalAdjustment.generateMask(
            pixels, 64, 64,
            LocalAdjustment(feather = 0f)
        )
        assertTrue(hard.all { it == 0f || it == 1f })
    }

    @Test
    fun `强度为 0 时完全不变`() {
        val pixels = uniform(16, 16, 0xFF336699.toInt())
        val original = pixels.copyOf()
        val result = LocalAdjustment.applyToPixels(
            pixels, 16, 16,
            LocalAdjustment(strength = 0f, exposure = 2f, contrast = 1f)
        )
        assertArrayEquals(original, result)
    }

    @Test
    fun `局部曝光只影响掩膜内像素`() {
        val width = 64
        val height = 64
        val pixels = uniform(width, height, 0xFF808080.toInt())
        LocalAdjustment.applyToPixels(
            pixels, width, height,
            LocalAdjustment(exposure = 1f, strength = 1f, feather = 0.1f)
        )
        val center = pixels[(32 * width) + 32] and 0xFF
        val corner = pixels[0] and 0xFF
        assertTrue("中心应被提亮：$center", center > 0x80)
        assertEquals("角落应保持不变", 0x80, corner)
    }

    @Test
    fun `自定义掩膜覆盖可复用`() {
        val width = 8
        val height = 8
        val pixels = uniform(width, height, 0xFF808080.toInt())
        val mask = FloatArray(width * height) { 1f }
        LocalAdjustment.applyToPixels(
            pixels, width, height,
            LocalAdjustment(exposure = 1f),
            maskOverride = mask
        )
        assertTrue(pixels.all { (it and 0xFF) > 0x80 })
    }

    @Test
    fun `掩膜预览为不透明灰度`() {
        val pixels = uniform(32, 32, 0xFF808080.toInt())
        val preview = LocalAdjustment.generateMaskPreview(pixels, 32, 32, LocalAdjustment())
        assertEquals(32 * 32, preview.size)
        for (pixel in preview) {
            assertEquals(0xFF, (pixel ushr 24) and 0xFF)
            val r = (pixel ushr 16) and 0xFF
            val g = (pixel ushr 8) and 0xFF
            val b = pixel and 0xFF
            assertEquals(r, g)
            assertEquals(g, b)
        }
    }

    @Test
    fun `所有掩膜类型输出范围均为 0 到 1`() {
        val width = 10
        val height = 10
        val pixels = IntArray(width * height) { index ->
            val r = (index * 37) and 0xFF
            val g = (index * 91) and 0xFF
            val b = (index * 13) and 0xFF
            (0xFF shl 24) or (r shl 16) or (g shl 8) or b
        }
        for (type in MaskType.values()) {
            for (target in ColorRangeTarget.values()) {
                val adjustment = LocalAdjustment(
                    maskType = type,
                    colorTarget = target,
                    invert = (type.ordinal % 2 == 0),
                    feather = 0.35f
                )
                val mask = LocalAdjustment.generateMask(pixels, width, height, adjustment)
                for (value in mask) {
                    assertTrue("掩膜值越界：$value", value.isFinite() && value in 0f..1f)
                }
            }
        }
    }

    @Test
    fun `取消回调会中断掩膜生成`() {
        val pixels = uniform(32, 32, 0xFF808080.toInt())
        assertThrows(CancellationException::class.java) {
            LocalAdjustment.generateMask(pixels, 32, 32, LocalAdjustment()) { true }
        }
        assertThrows(CancellationException::class.java) {
            LocalAdjustment.applyToPixels(
                pixels, 32, 32,
                LocalAdjustment(exposure = 1f)
            ) { true }
        }
    }

    @Test
    fun `参数清洗与尺寸校验`() {
        val dirty = LocalAdjustment(
            centerX = Float.NaN,
            radiusX = -2f,
            radiusY = 99f,
            lumaMin = 0.9f,
            lumaMax = 0.1f,
            feather = 5f,
            strength = -3f,
            exposure = 100f
        )
        val clean = dirty.sanitized()
        assertEquals(0.5f, clean.centerX, 0f)
        assertEquals(0.01f, clean.radiusX, 0f)
        assertEquals(2f, clean.radiusY, 0f)
        assertEquals(0.1f, clean.lumaMin, 0f)
        assertEquals(0.9f, clean.lumaMax, 0f)
        assertEquals(1f, clean.feather, 0f)
        assertEquals(0f, clean.strength, 0f)
        assertEquals(5f, clean.exposure, 0f)
        assertTrue(clean.isIdentity())

        assertThrows(IllegalArgumentException::class.java) {
            LocalAdjustment.generateMask(IntArray(3), 2, 2, LocalAdjustment())
        }
        assertThrows(IllegalArgumentException::class.java) {
            LocalAdjustment.applyToPixels(IntArray(3), 2, 2, LocalAdjustment(exposure = 1f))
        }
    }

    @Test
    fun `bake 别名与 applyToPixels 行为一致`() {
        val first = uniform(8, 8, 0xFF808080.toInt())
        val second = first.copyOf()
        val adjustment = LocalAdjustment(exposure = 0.5f, feather = 0.2f)
        LocalAdjustment.applyToPixels(first, 8, 8, adjustment)
        LocalAdjustment.bake(second, 8, 8, adjustment)
        assertArrayEquals(first, second)
    }
}
