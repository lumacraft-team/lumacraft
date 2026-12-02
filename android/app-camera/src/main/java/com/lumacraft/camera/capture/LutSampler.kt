package com.lumacraft.camera.capture

import com.lumacraft.shared.lut.Lut3D
import kotlin.math.floor

/**
 * 单像素三线性 LUT 采样器（CPU，无 Android 依赖）。
 *
 * 与 [PhotoPostProcessor] / GL 预览使用同一组 `.cube` 约定：
 * 三轴按 DOMAIN_MIN..DOMAIN_MAX 归一化后做三线性插值，输出 0..1。
 * 预取数据与域范围，避免逐像素读取 Kotlin 属性带来的开销；
 * 采样结果写入调用方提供的 3 元 FloatArray，避免每像素分配。
 */
class LutSampler(lut: Lut3D) {

    private val data: FloatArray = lut.copyData()
    private val domainMin: FloatArray = lut.copyDomainMin()
    private val domainMax: FloatArray = lut.copyDomainMax()
    private val size: Int = lut.size
    private val last: Float = (size - 1).toFloat()
    private val strideY: Int = size * 3
    private val strideZ: Int = size * size * 3
    private val invRangeR: Float = 1f / (domainMax[0] - domainMin[0])
    private val invRangeG: Float = 1f / (domainMax[1] - domainMin[1])
    private val invRangeB: Float = 1f / (domainMax[2] - domainMin[2])

    /**
     * 采样 8-bit sRGB 颜色。
     * @param out 长度至少 3，写入 0..1 的 R/G/B
     */
    fun sample(r8: Int, g8: Int, b8: Int, out: FloatArray) {
        val r = (r8.coerceIn(0, 255) / 255f)
        val g = (g8.coerceIn(0, 255) / 255f)
        val b = (b8.coerceIn(0, 255) / 255f)
        val pr = ((r - domainMin[0]) * invRangeR).coerceIn(0f, 1f) * last
        val pg = ((g - domainMin[1]) * invRangeG).coerceIn(0f, 1f) * last
        val pb = ((b - domainMin[2]) * invRangeB).coerceIn(0f, 1f) * last

        val r0 = floor(pr).toInt().coerceIn(0, size - 2)
        val g0 = floor(pg).toInt().coerceIn(0, size - 2)
        val b0 = floor(pb).toInt().coerceIn(0, size - 2)
        val fr = pr - r0
        val fg = pg - g0
        val fb = pb - b0

        val i000 = ((b0 * size + g0) * size + r0) * 3
        val i100 = i000 + 3
        val i010 = i000 + strideY
        val i110 = i010 + 3
        val i001 = i000 + strideZ
        val i101 = i001 + 3
        val i011 = i001 + strideY
        val i111 = i011 + 3

        val w000 = (1f - fr) * (1f - fg) * (1f - fb)
        val w100 = fr * (1f - fg) * (1f - fb)
        val w010 = (1f - fr) * fg * (1f - fb)
        val w110 = fr * fg * (1f - fb)
        val w001 = (1f - fr) * (1f - fg) * fb
        val w101 = fr * (1f - fg) * fb
        val w011 = (1f - fr) * fg * fb
        val w111 = fr * fg * fb

        for (channel in 0 until 3) {
            out[channel] = data[i000 + channel] * w000 +
                data[i100 + channel] * w100 +
                data[i010 + channel] * w010 +
                data[i110 + channel] * w110 +
                data[i001 + channel] * w001 +
                data[i101 + channel] * w101 +
                data[i011 + channel] * w011 +
                data[i111 + channel] * w111
        }
    }
}
