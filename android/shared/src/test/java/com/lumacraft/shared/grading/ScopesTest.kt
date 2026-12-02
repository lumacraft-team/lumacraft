package com.lumacraft.shared.grading

import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class ScopesTest {

    @Test
    fun `直方图统计黑场与白场峰值`() {
        val black = IntArray(16) { 0xFF000000.toInt() }
        val blackHistogram = Scopes.histogram(black)
        assertEquals(16, blackHistogram.sampleCount)
        assertEquals(16, blackHistogram.luma[0])
        assertEquals(16, blackHistogram.red[0])
        assertEquals(16, blackHistogram.green[0])
        assertEquals(16, blackHistogram.blue[0])

        val white = IntArray(16) { 0xFFFFFFFF.toInt() }
        val whiteHistogram = Scopes.histogram(white)
        assertEquals(16, whiteHistogram.luma[255])
        assertEquals(16, whiteHistogram.red[255])
    }

    @Test
    fun `直方图降采样与尺寸重载`() {
        val pixels = IntArray(16) { 0xFF808080.toInt() }
        val sampled = Scopes.histogram(pixels, sampleStep = 2)
        assertEquals(8, sampled.sampleCount)
        assertEquals(8, sampled.luma.sum())

        val bySize = Scopes.histogram(pixels, 4, 4)
        assertEquals(16, bySize.sampleCount)

        assertThrows(IllegalArgumentException::class.java) {
            Scopes.histogram(pixels, 3, 3)
        }
    }

    @Test
    fun `亮度波形尺寸与计数守恒`() {
        val width = 4
        val height = 4
        val pixels = IntArray(width * height) { 0xFF000000.toInt() }
        val waveform = Scopes.waveform(pixels, width, height, columns = 8, bins = 16)
        assertEquals(8, waveform.width)
        assertEquals(16, waveform.height)
        assertEquals(8 * 16, waveform.bins.size)
        assertEquals(16, waveform.bins.sum())
        assertEquals(4, waveform.maxCount)
        assertTrue(waveform.bins.all { it >= 0 })
        assertEquals(4, waveform.countAt(0, 0))
        assertEquals(0, waveform.countAt(100, 100))
    }

    @Test
    fun `RGB Parade 每通道计数守恒`() {
        val width = 4
        val height = 4
        val pixels = IntArray(width * height) { index ->
            val v = if (index % 2 == 0) 0 else 255
            (0xFF shl 24) or (v shl 16) or ((255 - v) shl 8) or v
        }
        val parade = Scopes.rgbParade(pixels, width, height, columns = 8, bins = 32)
        assertEquals(8, parade.width)
        assertEquals(32, parade.height)
        assertEquals(16, parade.red.sum())
        assertEquals(16, parade.green.sum())
        assertEquals(16, parade.blue.sum())
        assertTrue(parade.maxCount > 0)
        assertTrue(parade.red.all { it >= 0 })
    }

    @Test
    fun `矢量示波器把中性灰放在中心`() {
        val width = 4
        val height = 4
        val pixels = IntArray(width * height) { 0xFF808080.toInt() }
        val vectorscope = Scopes.vectorscope(
            pixels, width, height,
            outputWidth = 32,
            outputHeight = 32,
            sampleStep = 1
        )
        assertEquals(32, vectorscope.width)
        assertEquals(32, vectorscope.height)
        assertEquals(32 * 32, vectorscope.bins.size)
        assertEquals(16, vectorscope.bins.sum())
        assertEquals(16, vectorscope.maxCount)
        val centerX = 16
        val centerY = 16
        assertEquals(16, vectorscope.bins[centerY * 32 + centerX])
    }

    @Test
    fun `采样步长计算`() {
        assertEquals(1, Scopes.downsampleStep(100, 100, 512))
        assertEquals(8, Scopes.downsampleStep(4000, 3000, 512))
        assertEquals(3, Scopes.downsampleStep(1025, 800, 512))
        assertThrows(IllegalArgumentException::class.java) {
            Scopes.downsampleStep(0, 100)
        }
        assertThrows(IllegalArgumentException::class.java) {
            Scopes.downsampleStep(100, 100, 0)
        }
    }

    @Test
    fun `超大列桶参数被钳制`() {
        val pixels = IntArray(4) { 0xFF808080.toInt() }
        val waveform = Scopes.waveform(pixels, 2, 2, columns = 100_000, bins = 100_000)
        assertEquals(Scopes.MAX_COLUMNS, waveform.width)
        assertEquals(Scopes.MAX_BINS, waveform.height)
        assertTrue(waveform.bins.size <= Scopes.MAX_COLUMNS * Scopes.MAX_BINS)

        val tiny = Scopes.waveform(pixels, 2, 2, columns = 0, bins = 0)
        assertEquals(8, tiny.width)
        assertEquals(8, tiny.height)
    }

    @Test
    fun `所有输出数据非负且采样数合理`() {
        val width = 8
        val height = 8
        val pixels = IntArray(width * height) { index ->
            val v = (index * 31) and 0xFF
            (0xFF shl 24) or (v shl 16) or (((v * 2) and 0xFF) shl 8) or ((v * 3) and 0xFF)
        }
        val histogram = Scopes.histogram(pixels, width, height)
        assertEquals(width * height, histogram.sampleCount)
        val waveform = Scopes.waveform(pixels, width, height, sampleStep = 2)
        val parade = Scopes.rgbParade(pixels, width, height, sampleStep = 2)
        val vectorscope = Scopes.vectorscope(pixels, width, height, sampleStep = 2)
        assertEquals(16, waveform.bins.sum())
        assertEquals(16, parade.red.sum())
        assertEquals(16, parade.green.sum())
        assertEquals(16, parade.blue.sum())
        assertEquals(16, vectorscope.bins.sum())
        assertTrue((waveform.bins + parade.red + parade.green + parade.blue + vectorscope.bins)
            .all { it >= 0 })
    }
}
