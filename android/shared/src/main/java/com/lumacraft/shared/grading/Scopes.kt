package com.lumacraft.shared.grading

import com.lumacraft.shared.color.ColorMath
import kotlin.math.ceil

/**
 * 直方图数据：亮度与 RGB 各 [SIZE] 个桶。计数总和等于采样像素数。
 */
data class HistogramData(
    val luma: IntArray,
    val red: IntArray,
    val green: IntArray,
    val blue: IntArray,
    val sampleCount: Int
) {
    init {
        require(luma.size == SIZE && red.size == SIZE && green.size == SIZE && blue.size == SIZE) {
            "直方图桶数必须为 $SIZE"
        }
        require(sampleCount >= 0) { "采样数不能为负" }
    }

    companion object {
        const val SIZE = 256
    }
}

/** 亮度波形：横向 [width] 列、纵向 [height] 个亮度桶。 */
data class WaveformData(
    val width: Int,
    val height: Int,
    val bins: IntArray,
    val maxCount: Int
) {
    init {
        require(width > 0 && height > 0) { "波形尺寸必须大于 0" }
        require(bins.size == width * height) { "波形数据长度与尺寸不匹配" }
    }

    fun countAt(x: Int, y: Int): Int =
        if (x in 0 until width && y in 0 until height) bins[y * width + x] else 0
}

/** RGB Parade：三个通道各自一份波形数据，便于 UI 并排绘制。 */
data class RgbParadeData(
    val width: Int,
    val height: Int,
    val red: IntArray,
    val green: IntArray,
    val blue: IntArray,
    val maxCount: Int
) {
    init {
        require(width > 0 && height > 0) { "RGB Parade 尺寸必须大于 0" }
        require(red.size == width * height && green.size == width * height && blue.size == width * height) {
            "RGB Parade 数据长度与尺寸不匹配"
        }
    }
}

/** 矢量示波器：二维 U/V 平面计数。 */
data class VectorscopeData(
    val width: Int,
    val height: Int,
    val bins: IntArray,
    val maxCount: Int
) {
    init {
        require(width > 0 && height > 0) { "矢量示波器尺寸必须大于 0" }
        require(bins.size == width * height) { "矢量示波器数据长度与尺寸不匹配" }
    }
}

/**
 * 示波器数据计算：直方图、亮度波形、RGB Parade、矢量示波器。
 *
 * 设计目标：移动端可在后台线程低频计算，只输出整数计数供自定义 View 绘制。
 * - 所有函数按 [sampleStep] 降采样，默认自动把长边限制到 256/512，避免 12MP 全量统计；
 * - 输出尺寸有上限（列/桶 ≤ 1024），防止 UI 误传超大值导致内存分配过大；
 * - 不依赖 android.graphics，单测可直接验证数据范围与计数守恒。
 */
object Scopes {

    const val MAX_BINS = 1024
    const val MAX_COLUMNS = 1024

    /** 自动采样步长：长边不超过 [maxDimension] 时返回 1。 */
    fun downsampleStep(width: Int, height: Int, maxDimension: Int = 512): Int {
        require(width > 0 && height > 0) { "宽高必须大于 0" }
        require(maxDimension > 0) { "maxDimension 必须大于 0" }
        val longest = maxOf(width, height)
        return ceil(longest.toDouble() / maxDimension).toInt().coerceAtLeast(1)
    }

    /**
     * 直方图统计。
     * @param sampleStep 采样步长（≥1）；默认 1。大图建议传入 [downsampleStep]。
     */
    fun histogram(pixels: IntArray, sampleStep: Int = 1): HistogramData {
        val step = sampleStep.coerceAtLeast(1)
        val luma = IntArray(HistogramData.SIZE)
        val red = IntArray(HistogramData.SIZE)
        val green = IntArray(HistogramData.SIZE)
        val blue = IntArray(HistogramData.SIZE)
        var count = 0
        var i = 0
        while (i < pixels.size) {
            val color = pixels[i]
            val r = (color ushr 16) and 0xFF
            val g = (color ushr 8) and 0xFF
            val b = color and 0xFF
            val lumaValue = ColorMath.luma(r / 255f, g / 255f, b / 255f)
            val lumaBin = (lumaValue * (HistogramData.SIZE - 1) + 0.5f).toInt()
                .coerceIn(0, HistogramData.SIZE - 1)
            luma[lumaBin]++
            red[r]++
            green[g]++
            blue[b]++
            count++
            i += step
        }
        return HistogramData(luma, red, green, blue, count)
    }

    /** 带尺寸信息的直方图重载：自动按 [maxDimension] 降采样。 */
    fun histogram(
        pixels: IntArray,
        width: Int,
        height: Int,
        maxDimension: Int = 512
    ): HistogramData {
        requireSize(pixels, width, height)
        return histogram(pixels, downsampleStep(width, height, maxDimension))
    }

    /**
     * 亮度波形。每个采样像素按 x 映射到列、亮度映射到桶。
     * @param sampleStep <=0 时按长边 256 自动降采样。
     */
    fun waveform(
        pixels: IntArray,
        width: Int,
        height: Int,
        columns: Int = 256,
        bins: Int = 128,
        sampleStep: Int = 0
    ): WaveformData {
        requireSize(pixels, width, height)
        val cols = columns.coerceIn(8, MAX_COLUMNS)
        val rows = bins.coerceIn(8, MAX_BINS)
        val step = if (sampleStep > 0) sampleStep else downsampleStep(width, height, 256)
        val data = IntArray(cols * rows)
        var maxCount = 0
        var y = 0
        while (y < height) {
            val rowStart = y * width
            var x = 0
            while (x < width) {
                val color = pixels[rowStart + x]
                val luma = ColorMath.luma(
                    ((color ushr 16) and 0xFF) / 255f,
                    ((color ushr 8) and 0xFF) / 255f,
                    (color and 0xFF) / 255f
                )
                val column = (x.toLong() * cols / width).toInt().coerceIn(0, cols - 1)
                val bucket = (luma * (rows - 1) + 0.5f).toInt().coerceIn(0, rows - 1)
                val index = bucket * cols + column
                val value = ++data[index]
                if (value > maxCount) maxCount = value
                x += step
            }
            y += step
        }
        return WaveformData(cols, rows, data, maxCount)
    }

    /** RGB Parade：每通道一份波形，共享采样坐标。 */
    fun rgbParade(
        pixels: IntArray,
        width: Int,
        height: Int,
        columns: Int = 256,
        bins: Int = 128,
        sampleStep: Int = 0
    ): RgbParadeData {
        requireSize(pixels, width, height)
        val cols = columns.coerceIn(8, MAX_COLUMNS)
        val rows = bins.coerceIn(8, MAX_BINS)
        val step = if (sampleStep > 0) sampleStep else downsampleStep(width, height, 256)
        val red = IntArray(cols * rows)
        val green = IntArray(cols * rows)
        val blue = IntArray(cols * rows)
        var maxCount = 0
        var y = 0
        while (y < height) {
            val rowStart = y * width
            var x = 0
            while (x < width) {
                val color = pixels[rowStart + x]
                val column = (x.toLong() * cols / width).toInt().coerceIn(0, cols - 1)
                val r = (color ushr 16) and 0xFF
                val g = (color ushr 8) and 0xFF
                val b = color and 0xFF
                val rIndex = ((r.toLong() * (rows - 1) / 255).toInt()).coerceIn(0, rows - 1) * cols + column
                val gIndex = ((g.toLong() * (rows - 1) / 255).toInt()).coerceIn(0, rows - 1) * cols + column
                val bIndex = ((b.toLong() * (rows - 1) / 255).toInt()).coerceIn(0, rows - 1) * cols + column
                val rv = ++red[rIndex]
                val gv = ++green[gIndex]
                val bv = ++blue[bIndex]
                if (rv > maxCount) maxCount = rv
                if (gv > maxCount) maxCount = gv
                if (bv > maxCount) maxCount = bv
                x += step
            }
            y += step
        }
        return RgbParadeData(cols, rows, red, green, blue, maxCount)
    }

    /**
     * 矢量示波器（U/V 平面）。
     *
     * U = -0.169R -0.331G +0.5B +0.5
     * V = 0.5R -0.419G -0.081B +0.5
     * 中性灰落在中心 (0.5, 0.5)。
     */
    fun vectorscope(
        pixels: IntArray,
        width: Int,
        height: Int,
        outputWidth: Int = 256,
        outputHeight: Int = 256,
        sampleStep: Int = 0
    ): VectorscopeData {
        requireSize(pixels, width, height)
        val outW = outputWidth.coerceIn(16, MAX_COLUMNS)
        val outH = outputHeight.coerceIn(16, MAX_BINS)
        val step = if (sampleStep > 0) sampleStep else downsampleStep(width, height, 256)
        val data = IntArray(outW * outH)
        var maxCount = 0
        var y = 0
        while (y < height) {
            val rowStart = y * width
            var x = 0
            while (x < width) {
                val color = pixels[rowStart + x]
                val r = ((color ushr 16) and 0xFF) / 255f
                val g = ((color ushr 8) and 0xFF) / 255f
                val b = (color and 0xFF) / 255f
                val u = (-0.169f * r - 0.331f * g + 0.5f * b + 0.5f).coerceIn(0f, 1f)
                val v = (0.5f * r - 0.419f * g - 0.081f * b + 0.5f).coerceIn(0f, 1f)
                val px = (u * (outW - 1) + 0.5f).toInt().coerceIn(0, outW - 1)
                val py = (v * (outH - 1) + 0.5f).toInt().coerceIn(0, outH - 1)
                val index = py * outW + px
                val value = ++data[index]
                if (value > maxCount) maxCount = value
                x += step
            }
            y += step
        }
        return VectorscopeData(outW, outH, data, maxCount)
    }

    private fun requireSize(pixels: IntArray, width: Int, height: Int) {
        require(width > 0 && height > 0) { "宽高必须大于 0：${width}x$height" }
        require(pixels.size == width * height) {
            "像素数量 ${pixels.size} 与尺寸 ${width}x$height 不匹配"
        }
    }
}
