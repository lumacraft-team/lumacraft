package com.lumacraft.shared.lut

import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.math.abs

/**
 * Lut3D 解析与插值的纯 JVM 测试：不触发任何 android.graphics 实现。
 */
class Lut3DTest {

    // ------------------------------------------------------------------
    // 解析
    // ------------------------------------------------------------------

    @Test
    fun `解析 17x17x17 identity cube`() {
        val lut = Lut3D.parseCube(buildCube(17) { r, g, b -> Triple(r, g, b) })
        assertEquals(17, lut.size)
        assertEquals(17 * 17 * 17 * 3, lut.copyData().size)
    }

    @Test
    fun `解析 33x33x33 identity cube`() {
        val lut = Lut3D.parseCube(buildCube(33) { r, g, b -> Triple(r, g, b) })
        assertEquals(33, lut.size)
        assertEquals(33 * 33 * 33 * 3, lut.copyData().size)
    }

    @Test
    fun `支持 64 尺寸常量`() {
        assertTrue(Lut3D.isSupportedSize(64))
        assertTrue(Lut3D.isSupportedSize(17))
        assertTrue(Lut3D.isSupportedSize(32))
        assertTrue(Lut3D.isSupportedSize(33))
    }

    @Test
    fun `identity LUT 不改变像素（容差 1）`() {
        val lut = Lut3D.parseCube(buildCube(17) { r, g, b -> Triple(r, g, b) })
        val pixels = intArrayOf(
            0xFF336699.toInt(),
            0xFF000000.toInt(),
            0xFFFFFFFF.toInt(),
            0x80FF8000.toInt(),
            0xFF12ABCD.toInt()
        )
        val originals = pixels.copyOf()
        lut.applyToPixels(pixels, 1f)
        for (i in originals.indices) {
            assertPixelNear(originals[i], pixels[i], tolerance = 1)
        }
    }

    @Test
    fun `strength 0 完全保持像素不变`() {
        val lut = Lut3D.parseCube(buildCube(17) { r, g, b -> Triple(1.0 - r, 1.0 - g, 1.0 - b) })
        val pixels = intArrayOf(0xFF4080C0.toInt(), 0xFF010203.toInt())
        val originals = pixels.copyOf()
        lut.applyToPixels(pixels, 0f)
        for (i in originals.indices) {
            assertEquals(originals[i], pixels[i])
        }
    }

    @Test
    fun `strength 1 完全应用反转 LUT`() {
        val lut = Lut3D.parseCube(buildCube(17) { r, g, b -> Triple(1.0 - r, 1.0 - g, 1.0 - b) })
        val pixels = intArrayOf(0xFF4080C0.toInt()) // 64,128,192
        lut.applyToPixels(pixels, 1f)
        val result = pixels[0]
        assertEquals(255, (result ushr 24) and 0xFF)
        assertChannelNear(191, red(result), 1)
        assertChannelNear(127, green(result), 1)
        assertChannelNear(63, blue(result), 1)
    }

    @Test
    fun `strength 0_5 按线性混合`() {
        val lut = Lut3D.parseCube(buildCube(17) { r, g, b -> Triple(1.0 - r, 1.0 - g, 1.0 - b) })
        val pixels = intArrayOf(0xFF4080C0.toInt())
        lut.applyToPixels(pixels, 0.5f)
        val result = pixels[0]
        // 每个通道与自身反转值求平均：0.5 * 255 → 128。
        assertChannelNear(128, red(result), 1)
        assertChannelNear(128, green(result), 1)
        assertChannelNear(128, blue(result), 1)
        assertEquals(255, (result ushr 24) and 0xFF)
    }

    @Test
    fun `DOMAIN_MIN_MAX 正确映射输入范围`() {
        val lut = Lut3D.parseCube(
            buildCube(
                size = 17,
                domainMin = 0.2,
                domainMax = 0.8
            ) { r, g, b -> Triple(r, g, b) }
        )
        // 0.2（51）映射到网格 0，0.8（204）映射到网格 1，0.5（128）接近中点。
        val pixels = intArrayOf(
            argb(51, 51, 51),
            argb(204, 204, 204),
            argb(128, 128, 128)
        )
        lut.applyToPixels(pixels, 1f)
        assertChannelNear(0, red(pixels[0]), 2)
        assertChannelNear(255, red(pixels[1]), 2)
        assertChannelNear(128, red(pixels[2]), 2)
    }

    @Test
    fun `支持注释 TITLE 空行与 CRLF`() {
        val cube = buildString {
            append("# 注释行\r\n")
            append("\r\n")
            append("TITLE \"my film\"\r\n")
            append("LUT_3D_SIZE 17\r\n")
            for (b in 0 until 17) {
                for (g in 0 until 17) {
                    for (r in 0 until 17) {
                        append(r / 16.0).append(' ')
                        append(g / 16.0).append(' ')
                        append(b / 16.0).append("\r\n")
                    }
                }
            }
        }
        val lut = Lut3D.parseCube(cube)
        assertEquals(17, lut.size)
    }

    @Test
    fun `支持 UTF-8 BOM 与行内注释`() {
        val cube = "﻿" + buildCube(17) { r, g, b -> Triple(r, g, b) }
            .replace("LUT_3D_SIZE 17\n", "LUT_3D_SIZE 17 # generated\n")
            .replace("DOMAIN_MIN 0.0 0.0 0.0", "DOMAIN_MIN 0.0 0.0 0.0 # min")
        val lut = Lut3D.parseCube(cube)
        assertEquals(17, lut.size)
    }

    // ------------------------------------------------------------------
    // 非法输入
    // ------------------------------------------------------------------

    @Test
    fun `空文本被拒绝`() {
        assertThrows(IllegalArgumentException::class.java) { Lut3D.parseCube("   \n  ") }
    }

    @Test
    fun `不支持的尺寸被拒绝`() {
        assertThrows(IllegalArgumentException::class.java) {
            Lut3D.parseCube("LUT_3D_SIZE 8\n")
        }
    }

    @Test
    fun `数据不完整被拒绝`() {
        assertThrows(IllegalArgumentException::class.java) {
            Lut3D.parseCube("LUT_3D_SIZE 17\n0.1 0.2 0.3\n")
        }
    }

    @Test
    fun `在 LUT_3D_SIZE 之前出现数据被拒绝`() {
        assertThrows(IllegalArgumentException::class.java) {
            Lut3D.parseCube("0.1 0.2 0.3\n")
        }
    }

    @Test
    fun `非法数值被拒绝`() {
        assertThrows(IllegalArgumentException::class.java) {
            Lut3D.parseCube("LUT_3D_SIZE 17\n0.1 0.2 abc\n")
        }
    }

    @Test
    fun `NaN 数值被拒绝`() {
        assertThrows(IllegalArgumentException::class.java) {
            Lut3D.parseCube("LUT_3D_SIZE 17\n0.1 NaN 0.3\n")
        }
    }

    @Test
    fun `1D LUT 被拒绝`() {
        assertThrows(IllegalArgumentException::class.java) {
            Lut3D.parseCube("LUT_1D_SIZE 32\n")
        }
    }

    @Test
    fun `非法 DOMAIN 被拒绝`() {
        assertThrows(IllegalArgumentException::class.java) {
            Lut3D.parseCube(
                buildCube(17, domainMin = 0.8, domainMax = 0.2) { r, g, b -> Triple(r, g, b) }
            )
        }
    }

    @Test
    fun `重复声明尺寸被拒绝`() {
        assertThrows(IllegalArgumentException::class.java) {
            Lut3D.parseCube("LUT_3D_SIZE 17\nLUT_3D_SIZE 17\n")
        }
    }

    @Test
    fun `多余数据行被拒绝`() {
        val cube = buildCube(17) { r, g, b -> Triple(r, g, b) } + "0.1 0.2 0.3\n"
        assertThrows(IllegalArgumentException::class.java) { Lut3D.parseCube(cube) }
    }

    // ------------------------------------------------------------------
    // 工具
    // ------------------------------------------------------------------

    private fun buildCube(
        size: Int,
        domainMin: Double = 0.0,
        domainMax: Double = 1.0,
        transform: (Double, Double, Double) -> Triple<Double, Double, Double>
    ): String {
        val builder = StringBuilder(128 + size * size * size * 20)
        builder.append("# 测试用 LUT\n")
        builder.append("LUT_3D_SIZE ").append(size).append('\n')
        builder.append("DOMAIN_MIN ").append(domainMin).append(' ')
            .append(domainMin).append(' ').append(domainMin).append('\n')
        builder.append("DOMAIN_MAX ").append(domainMax).append(' ')
            .append(domainMax).append(' ').append(domainMax).append('\n')
        val denominator = (size - 1).toDouble()
        for (b in 0 until size) {
            for (g in 0 until size) {
                for (r in 0 until size) {
                    val out = transform(r / denominator, g / denominator, b / denominator)
                    builder.append(out.first).append(' ')
                        .append(out.second).append(' ')
                        .append(out.third).append('\n')
                }
            }
        }
        return builder.toString()
    }

    private fun argb(r: Int, g: Int, b: Int): Int =
        0xFF000000.toInt() or (r shl 16) or (g shl 8) or b

    private fun red(color: Int): Int = (color ushr 16) and 0xFF

    private fun green(color: Int): Int = (color ushr 8) and 0xFF

    private fun blue(color: Int): Int = color and 0xFF

    private fun alpha(color: Int): Int = (color ushr 24) and 0xFF

    private fun assertChannelNear(expected: Int, actual: Int, tolerance: Int) {
        assertTrue(
            "期望 $expected，实际 $actual，容差 $tolerance",
            abs(expected - actual) <= tolerance
        )
    }

    private fun assertPixelNear(expected: Int, actual: Int, tolerance: Int) {
        assertEquals(alpha(expected), alpha(actual))
        assertChannelNear(red(expected), red(actual), tolerance)
        assertChannelNear(green(expected), green(actual), tolerance)
        assertChannelNear(blue(expected), blue(actual), tolerance)
    }
}
