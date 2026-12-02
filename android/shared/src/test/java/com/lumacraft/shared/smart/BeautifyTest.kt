package com.lumacraft.shared.smart

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertSame
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.CancellationException

class BeautifyTest {

    private fun argb(r: Int, g: Int, b: Int, a: Int = 0xFF): Int =
        (a shl 24) or (r shl 16) or (g shl 8) or b

    private fun skinImage(width: Int, height: Int): IntArray =
        IntArray(width * height) { argb(205, 155, 125) }

    private fun channel(color: Int, shift: Int): Int = (color ushr shift) and 0xFF

    @Test
    fun `总强度为 0 时原样返回且不修改像素`() {
        val source = IntArray(4 * 4) { index ->
            if (index % 2 == 0) argb(205, 155, 125) else argb(90, 90, 90)
        }
        val original = source.copyOf()
        val result = Beautify.applyToPixels(
            source, 4, 4,
            BeautifyOptions(strength = 0f)
        )
        assertSame("强度 0 应直接返回同一数组", source, result)
        assertArrayEquals(original, source)
    }

    @Test
    fun `关闭开关与非法 NaN 参数均不修改像素`() {
        val source = skinImage(8, 8)
        val original = source.copyOf()
        val disabled = Beautify.applyToPixels(
            source, 8, 8,
            BeautifyOptions(enabled = false)
        )
        assertSame(source, disabled)
        assertArrayEquals(original, source)

        val nan = Beautify.applyToPixels(
            source, 8, 8,
            BeautifyOptions(strength = Float.NaN, smoothing = Float.NaN)
        )
        assertSame(source, nan)
        assertArrayEquals(original, source)
    }

    @Test
    fun `提亮与暖肤只作用于肤色像素`() {
        val width = 4
        val height = 4
        val source = IntArray(width * height)
        for (y in 0 until height) {
            for (x in 0 until width) {
                source[y * width + x] = if (x < 2) {
                    argb(205, 155, 125)
                } else {
                    argb(90, 90, 90)
                }
            }
        }
        val originalGray = source[2]
        Beautify.applyToPixels(
            source, width, height,
            BeautifyOptions(
                strength = 1f,
                smoothing = 0f,
                brighten = 0.6f,
                warm = 0.6f
            )
        )
        // 肤色像素应被提亮/加暖。
        val skin = source[0]
        assertTrue("肤色应提亮", channel(skin, 8) > 155)
        assertTrue("肤色应加暖（R 提升）", channel(skin, 16) >= 205)
        // 灰色背景不是肤色，必须逐字节不变。
        assertEquals(originalGray, source[2])
        assertEquals(originalGray, source[3])
    }

    @Test
    fun `柔肤平滑降低肤色区域噪声`() {
        val width = 32
        val height = 32
        val source = IntArray(width * height) { index ->
            val x = index % width
            val y = index / width
            if ((x + y) % 2 == 0) argb(200, 150, 120) else argb(160, 120, 95)
        }
        val before = variance(source, width * height)
        Beautify.applyToPixels(
            source, width, height,
            BeautifyOptions(
                strength = 1f,
                smoothing = 1f,
                brighten = 0f,
                warm = 0f,
                blurRadius = 3
            )
        )
        val after = variance(source, width * height)
        assertTrue("平滑后方差应明显下降：before=$before after=$after", after < before * 0.2)
    }

    @Test
    fun `恒定肤色图像经平滑后保持原色`() {
        val width = 17
        val height = 11
        val source = IntArray(width * height) { argb(200, 150, 120) }
        val original = source.copyOf()
        Beautify.applyToPixels(
            source, width, height,
            BeautifyOptions(
                strength = 1f,
                smoothing = 1f,
                brighten = 0f,
                warm = 0f,
                blurRadius = 4
            )
        )
        // 均匀区域盒式模糊等于原值，用于验证滑动窗口在四条边界的求和正确。
        assertArrayEquals(original, source)
    }

    @Test
    fun `非肤色画面在强平滑下保持原样`() {
        val width = 15
        val height = 9
        val source = IntArray(width * height) { argb(90, 90, 90) }
        val original = source.copyOf()
        Beautify.applyToPixels(
            source, width, height,
            BeautifyOptions(
                strength = 1f,
                smoothing = 1f,
                brighten = 0.8f,
                warm = 0.8f,
                blurRadius = 3
            )
        )
        assertArrayEquals(original, source)
    }

    @Test
    fun `输出保留原 alpha`() {
        val source = intArrayOf(argb(200, 150, 120, a = 0x80))
        Beautify.applyToPixels(
            source, 1, 1,
            BeautifyOptions(strength = 1f, smoothing = 0.5f, brighten = 0.5f, warm = 0.5f)
        )
        assertEquals(0x80, channel(source[0], 24))
    }

    @Test
    fun `美化可取消`() {
        val source = skinImage(64, 64)
        assertThrows(CancellationException::class.java) {
            Beautify.applyToPixels(
                source, 64, 64,
                BeautifyOptions(strength = 1f, smoothing = 1f),
                isCancelled = { true }
            )
        }
    }

    @Test
    fun `非法尺寸与像素数量不匹配时拒绝处理`() {
        assertThrows(IllegalArgumentException::class.java) {
            Beautify.applyToPixels(IntArray(3), 2, 2)
        }
        assertThrows(IllegalArgumentException::class.java) {
            Beautify.applyToPixels(IntArray(0), 0, 0)
        }
    }

    @Test
    fun `美化结果通道合法且重复调用可复现`() {
        val width = 21
        val height = 13
        val first = IntArray(width * height) { index ->
            val x = index % width
            val y = index / width
            argb(
                (140 + x * 3 + y).coerceAtMost(255),
                (100 + x * 2 + y * 2).coerceAtMost(255),
                (80 + x + y * 3).coerceAtMost(255)
            )
        }
        val second = first.copyOf()
        val options = BeautifyOptions(
            strength = 0.8f,
            smoothing = 0.7f,
            brighten = 0.3f,
            warm = 0.3f,
            blurRadius = 2
        )
        Beautify.applyToPixels(first, width, height, options)
        Beautify.applyToPixels(second, width, height, options)
        assertArrayEquals(first, second)
        for (pixel in first) {
            assertTrue(channel(pixel, 24) in 0..255)
            assertTrue(channel(pixel, 16) in 0..255)
            assertTrue(channel(pixel, 8) in 0..255)
            assertTrue(channel(pixel, 0) in 0..255)
        }
    }

    /** 按绿色通道计算方差，足以衡量肤色平滑程度。 */
    private fun variance(pixels: IntArray, count: Int): Double {
        var sum = 0.0
        var sumSquares = 0.0
        for (pixel in pixels) {
            val value = channel(pixel, 8).toDouble()
            sum += value
            sumSquares += value * value
        }
        val mean = sum / count
        return (sumSquares / count - mean * mean).coerceAtLeast(0.0)
    }
}
