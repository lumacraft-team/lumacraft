package com.lumacraft.shared.organize

import kotlin.math.max

/**
 * 基于 Laplacian 方差的模糊检测。
 *
 * 原理：清晰图像的边缘使二阶响应分散、方差大；模糊图像边缘被抹平，方差小。
 * 为了让阈值在不同分辨率下尽量稳定，先按长边降采样到 [maxDimension] 再计算。
 *
 * 这是启发式评分，不同摄像头/场景的绝对分值差异较大；[DEFAULT_BLUR_THRESHOLD]
 * 只作为相册"疑似废片"的初筛，UI 应允许用户调整或忽略。
 */
object BlurDetector {

    /** 经验阈值：低于该值视为疑似模糊。 */
    const val DEFAULT_BLUR_THRESHOLD = 80f

    /** 计算前的最长边；256~512 足以区分清晰与明显模糊，同时控制耗时。 */
    const val DEFAULT_MAX_DIMENSION = 512

    /**
     * 计算灰度图的清晰度分数（Laplacian 方差），越大越清晰。
     * 图像小于 3×3 无法计算卷积，返回 0（按模糊处理）。
     */
    fun scoreGray(
        gray: IntArray,
        width: Int,
        height: Int,
        maxDimension: Int = DEFAULT_MAX_DIMENSION
    ): Float {
        require(width > 0 && height > 0) { "图像尺寸非法：${width}x$height" }
        require(gray.size >= width * height) {
            "灰度数组长度不足：需要 ${width * height}，实际 ${gray.size}"
        }
        require(maxDimension > 0) { "maxDimension 必须大于 0" }
        if (width < 3 || height < 3) return 0f

        val sampled = if (max(width, height) > maxDimension) {
            downsampleBox(gray, width, height, maxDimension)
        } else {
            SampledImage(width, height, gray)
        }

        val w = sampled.width
        val h = sampled.height
        val data = sampled.gray
        var count = 0
        var sum = 0.0
        var sumSquares = 0.0
        for (y in 1 until h - 1) {
            val row = y * w
            val prevRow = row - w
            val nextRow = row + w
            for (x in 1 until w - 1) {
                // 四邻域 Laplacian：上 + 下 + 左 + 右 - 4*中心
                val laplacian = (
                    data[prevRow + x] +
                        data[nextRow + x] +
                        data[row + x - 1] +
                        data[row + x + 1] -
                        4 * data[row + x]
                    ).toDouble()
                sum += laplacian
                sumSquares += laplacian * laplacian
                count++
            }
        }
        if (count == 0) return 0f
        val mean = sum / count
        val variance = sumSquares / count - mean * mean
        return if (variance.isFinite() && variance > 0.0) variance.toFloat() else 0f
    }

    /** 从 ARGB 像素计算清晰度分数。 */
    fun scoreArgb(
        pixels: IntArray,
        width: Int,
        height: Int,
        maxDimension: Int = DEFAULT_MAX_DIMENSION
    ): Float = scoreGray(PerceptualHash.toGray(pixels, width, height), width, height, maxDimension)

    /**
     * 是否疑似模糊。分数非法（NaN/负值）时按模糊处理，宁可多提示也不漏掉废片；
     * UI 侧应允许用户忽略建议。
     */
    fun isBlurry(score: Float, threshold: Float = DEFAULT_BLUR_THRESHOLD): Boolean =
        !score.isFinite() || score < threshold

    private data class SampledImage(val width: Int, val height: Int, val gray: IntArray)

    /** 面积平均降采样：每个目标像素覆盖源图的一块区域，避免最近邻采样引入高频噪声。 */
    private fun downsampleBox(
        gray: IntArray,
        width: Int,
        height: Int,
        maxDimension: Int
    ): SampledImage {
        val scale = maxDimension.toFloat() / max(width, height)
        val targetWidth = max(3, (width * scale).toInt())
        val targetHeight = max(3, (height * scale).toInt())
        val output = IntArray(targetWidth * targetHeight)

        for (y in 0 until targetHeight) {
            val sourceY0 = y * height / targetHeight
            val sourceY1 = ((y + 1) * height / targetHeight).coerceAtLeast(sourceY0 + 1)
            for (x in 0 until targetWidth) {
                val sourceX0 = x * width / targetWidth
                val sourceX1 = ((x + 1) * width / targetWidth).coerceAtLeast(sourceX0 + 1)
                var sum = 0L
                var count = 0
                for (sourceY in sourceY0 until sourceY1) {
                    val row = sourceY * width
                    for (sourceX in sourceX0 until sourceX1) {
                        sum += gray[row + sourceX]
                        count++
                    }
                }
                output[y * targetWidth + x] = (sum / count).toInt()
            }
        }
        return SampledImage(targetWidth, targetHeight, output)
    }
}
