package com.lumacraft.gallery.editor

import android.graphics.Bitmap
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import kotlin.math.pow
import kotlin.math.sqrt

/**
 * CPU 调色实现（曝光/对比度/高光/阴影/白平衡/饱和度/自然饱和度/清晰度/暗角/颗粒）
 * 与曲线叠加。
 *
 * 性能与鲁棒性：
 * - 原地修改 IntArray，避免再复制一份大数组；
 * - 每 16384 像素检查协程取消，长图拖动滑杆时可立即停止；
 * - 所有输出钳制到 0..255，NaN/Inf 输入按原值处理，不产生随机脏像素。
 */
object ColorAdjustments {

    suspend fun apply(
        pixels: IntArray,
        width: Int,
        height: Int,
        settings: AdjustmentSettings,
        curveSet: CurveSet,
        grainSeed: Int = 17
    ) {
        if (width <= 0 || height <= 0 || pixels.size < width * height) return
        val safe = settings.sanitized()
        val hasCurves = !curveSet.isIdentity()
        if (safe.isIdentity() && !hasCurves) return

        val context = currentCoroutineContext()
        val exposureFactor = 2.0.pow(safe.exposure.toDouble()).toFloat()
        val contrastFactor = (1f + safe.contrast / 100f).coerceIn(0.05f, 3f)
        val highlightAmount = safe.highlights / 100f
        val shadowAmount = safe.shadows / 100f
        val temperature = safe.temperature / 100f
        val tint = safe.tint / 100f
        val saturationFactor = 1f + safe.saturation / 100f
        val vibranceAmount = safe.vibrance / 100f
        val clarity = safe.clarity / 100f
        val vignette = safe.vignette / 100f
        val grain = safe.grain / 100f

        val lumaCurve = if (hasCurves) {
            CurveInterpolator.buildLookup(curveSet.pointsFor(CurveChannel.LUMA))
        } else null
        val rgbCurve = if (hasCurves) {
            CurveInterpolator.buildLookup(curveSet.pointsFor(CurveChannel.RGB))
        } else null
        val redCurve = if (hasCurves) {
            CurveInterpolator.buildLookup(curveSet.pointsFor(CurveChannel.RED))
        } else null
        val greenCurve = if (hasCurves) {
            CurveInterpolator.buildLookup(curveSet.pointsFor(CurveChannel.GREEN))
        } else null
        val blueCurve = if (hasCurves) {
            CurveInterpolator.buildLookup(curveSet.pointsFor(CurveChannel.BLUE))
        } else null

        val centerX = (width - 1) / 2f
        val centerY = (height - 1) / 2f
        var grainState = grainSeed

        for (y in 0 until height) {
            val rowBase = y * width
            val dy = (y - centerY) / centerY.coerceAtLeast(1f)
            for (x in 0 until width) {
                val index = rowBase + x
                if ((index and 0x3FFF) == 0) context.ensureActive()

                val color = pixels[index]
                val alpha = (color ushr 24) and 0xFF
                var r = ((color ushr 16) and 0xFF) / 255f
                var g = ((color ushr 8) and 0xFF) / 255f
                var b = (color and 0xFF) / 255f

                // 1) 曝光
                r *= exposureFactor
                g *= exposureFactor
                b *= exposureFactor

                // 2) 对比度（围绕中灰）
                r = (r - 0.5f) * contrastFactor + 0.5f
                g = (g - 0.5f) * contrastFactor + 0.5f
                b = (b - 0.5f) * contrastFactor + 0.5f

                // 3) 高光/阴影：按亮度权重分别作用于亮部与暗部
                var luma = luminance(r, g, b)
                if (abs(highlightAmount) > 0.001f) {
                    val mask = smoothstep(((luma - 0.5f) * 2f).coerceIn(0f, 1f))
                    val delta = highlightAmount * 0.45f * mask
                    r += delta * (1f - r)
                    g += delta * (1f - g)
                    b += delta * (1f - b)
                }
                if (abs(shadowAmount) > 0.001f) {
                    val mask = smoothstep(((0.5f - luma) * 2f).coerceIn(0f, 1f))
                    val delta = shadowAmount * 0.45f * mask
                    r += delta * (1f - r)
                    g += delta * (1f - g)
                    b += delta * (1f - b)
                }

                // 4) 色温/色调（近似；不做色彩矩阵，避免过度失真）
                if (abs(temperature) > 0.001f) {
                    r += temperature * 0.10f
                    b -= temperature * 0.10f
                }
                if (abs(tint) > 0.001f) {
                    r += tint * 0.05f
                    g -= tint * 0.06f
                    b += tint * 0.05f
                }

                // 5) 饱和度 / 自然饱和度
                luma = luminance(r, g, b)
                if (abs(saturationFactor - 1f) > 0.001f) {
                    r = luma + (r - luma) * saturationFactor
                    g = luma + (g - luma) * saturationFactor
                    b = luma + (b - luma) * saturationFactor
                }
                if (abs(vibranceAmount) > 0.001f) {
                    val maxChannel = max(r, max(g, b))
                    val minChannel = min(r, min(g, b))
                    val currentSaturation = if (maxChannel <= 1e-5f) 0f else {
                        ((maxChannel - minChannel) / maxChannel).coerceIn(0f, 1f)
                    }
                    val amount = vibranceAmount * (1f - currentSaturation) * 0.9f
                    r = luma + (r - luma) * (1f + amount)
                    g = luma + (g - luma) * (1f + amount)
                    b = luma + (b - luma) * (1f + amount)
                }

                // 6) 清晰度：中灰区域附加对比（近似，非局部锐化）
                if (clarity > 0.001f) {
                    val midWeight = 1f - abs(2f * luminance(r, g, b) - 1f)
                    val factor = 1f + clarity * 0.30f * midWeight
                    r = (r - 0.5f) * factor + 0.5f
                    g = (g - 0.5f) * factor + 0.5f
                    b = (b - 0.5f) * factor + 0.5f
                }

                // 7) 曲线：先 RGB 主曲线，再亮度曲线保持色相，最后单通道曲线
                if (hasCurves) {
                    if (rgbCurve != null) {
                        r = sampleCurve(rgbCurve, r)
                        g = sampleCurve(rgbCurve, g)
                        b = sampleCurve(rgbCurve, b)
                    }
                    if (lumaCurve != null) {
                        val before = luminance(r, g, b)
                        if (before > 1e-5f) {
                            val after = sampleCurve(lumaCurve, before)
                            val ratio = (after / before).coerceIn(0f, 4f)
                            r *= ratio
                            g *= ratio
                            b *= ratio
                        }
                    }
                    if (redCurve != null) r = sampleCurve(redCurve, r)
                    if (greenCurve != null) g = sampleCurve(greenCurve, g)
                    if (blueCurve != null) b = sampleCurve(blueCurve, b)
                }

                // 8) 暗角
                if (vignette > 0.001f) {
                    val dx = (x - centerX) / centerX.coerceAtLeast(1f)
                    val distanceSquared = dx * dx + dy * dy
                    val falloff = (distanceSquared / 2f).coerceIn(0f, 1f)
                    val factor = 1f - vignette * 0.55f * falloff
                    r *= factor
                    g *= factor
                    b *= factor
                }

                // 9) 颗粒：确定性伪随机，滑杆移动时纹理不会闪烁
                if (grain > 0.001f) {
                    grainState = grainState * 1664525 + 1013904223
                    val noise = ((grainState ushr 8) and 0xFFFF) / 65535f - 0.5f
                    val amount = noise * grain * 0.14f
                    r += amount
                    g += amount
                    b += amount
                }

                val nr = clampChannel(r)
                val ng = clampChannel(g)
                val nb = clampChannel(b)
                pixels[index] = (alpha shl 24) or (nr shl 16) or (ng shl 8) or nb
            }
        }
    }

    /** 256 项查找表的线性采样。 */
    private fun sampleCurve(lut: IntArray, value: Float): Float {
        if (lut.isEmpty()) return value
        val position = value.coerceIn(0f, 1f) * (lut.size - 1)
        val low = position.toInt().coerceIn(0, lut.size - 1)
        val high = (low + 1).coerceAtMost(lut.size - 1)
        val fraction = position - low
        val lowValue = lut[low] / 255f
        val highValue = lut[high] / 255f
        return lowValue + (highValue - lowValue) * fraction
    }

    private fun clampChannel(value: Float): Int {
        if (value.isNaN()) return 0
        val scaled = value.coerceIn(0f, 1f) * 255f + 0.5f
        return scaled.toInt().coerceIn(0, 255)
    }

    private fun luminance(r: Float, g: Float, b: Float): Float =
        0.2126f * r + 0.7152f * g + 0.0722f * b

    private fun smoothstep(value: Float): Float {
        val x = value.coerceIn(0f, 1f)
        return x * x * (3f - 2f * x)
    }
}

/**
 * 人像美化：YCbCr 肤色掩膜 + 9 点盒式采样平滑 + 提亮/暖肤。
 *
 * 这是轻量启发式（不做人脸检测），亮肤色/暖色背景可能被误判；
 * UI 默认关闭，用户可调强度。内存零额外大数组：邻域直接在原图上采样。
 */
object Beautify {

    suspend fun apply(
        pixels: IntArray,
        width: Int,
        height: Int,
        settings: BeautifySettings
    ) {
        val safe = settings.sanitized()
        if (safe.isIdentity() || width <= 2 || height <= 2) return
        if (pixels.size < width * height) return

        val context = currentCoroutineContext()
        val smoothing = safe.smoothing / 100f
        val brighten = safe.brighten / 100f
        val warmth = safe.warmth / 100f
        val radius = (min(width, height) / 160).coerceIn(1, 6)
        // 在循环外复用偏移数组，避免每个像素分配三个小数组造成 GC 抖动。
        val offsets = intArrayOf(-radius, 0, radius)

        for (y in 0 until height) {
            context.ensureActive()
            val rowBase = y * width
            for (x in 0 until width) {
                val index = rowBase + x
                val color = pixels[index]
                val r = (color ushr 16) and 0xFF
                val g = (color ushr 8) and 0xFF
                val b = color and 0xFF
                if (!isSkin(r, g, b)) continue

                var outR = r.toFloat()
                var outG = g.toFloat()
                var outB = b.toFloat()

                if (smoothing > 0.001f) {
                    var sumR = r
                    var sumG = g
                    var sumB = b
                    var count = 1
                    // 8 个方向的邻域采样，边缘自动钳制到图像内。
                    for (oy in offsets) {
                        for (ox in offsets) {
                            if (ox == 0 && oy == 0) continue
                            val sx = (x + ox).coerceIn(0, width - 1)
                            val sy = (y + oy).coerceIn(0, height - 1)
                            val sample = pixels[sy * width + sx]
                            sumR += (sample ushr 16) and 0xFF
                            sumG += (sample ushr 8) and 0xFF
                            sumB += sample and 0xFF
                            count++
                        }
                    }
                    val blend = smoothing * 0.65f
                    outR = outR * (1f - blend) + (sumR.toFloat() / count) * blend
                    outG = outG * (1f - blend) + (sumG.toFloat() / count) * blend
                    outB = outB * (1f - blend) + (sumB.toFloat() / count) * blend
                }
                if (brighten > 0.001f) {
                    outR += brighten * 30f
                    outG += brighten * 28f
                    outB += brighten * 24f
                }
                if (warmth > 0.001f) {
                    outR += warmth * 18f
                    outG += warmth * 6f
                    outB -= warmth * 10f
                }
                val alpha = (color ushr 24) and 0xFF
                pixels[index] = (alpha shl 24) or
                    (outR.toInt().coerceIn(0, 255) shl 16) or
                    (outG.toInt().coerceIn(0, 255) shl 8) or
                    outB.toInt().coerceIn(0, 255)
            }
        }
    }

    /** 常用肤色阈值（Cb 77..127，Cr 133..173），亮度过低不处理以保护暗部。 */
    private fun isSkin(r: Int, g: Int, b: Int): Boolean {
        val luma = 0.299f * r + 0.587f * g + 0.114f * b
        if (luma < 45f) return false
        val cb = 128f - 0.168736f * r - 0.331264f * g + 0.5f * b
        val cr = 128f + 0.5f * r - 0.418688f * g - 0.081312f * b
        return cb in 77f..127f && cr in 133f..173f
    }
}
