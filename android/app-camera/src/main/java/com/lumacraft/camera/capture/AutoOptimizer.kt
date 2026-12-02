package com.lumacraft.camera.capture

import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Matrix
import android.graphics.Paint
import android.net.Uri
import android.os.SystemClock
import com.lumacraft.shared.media.ExifMetadata
import com.lumacraft.shared.media.ExifUtils
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import org.json.JSONArray
import org.json.JSONObject
import kotlin.math.abs
import kotlin.math.floor
import kotlin.math.max
import kotlin.math.min
import kotlin.math.pow
import kotlin.math.roundToInt

/**
 * 本地自动优化：按 docs/photo-auto-optimize.md 第 3 节的处理链生成 `_AUTO` JPEG 副本。
 *
 * 固定顺序：镜头畸变校正 → ISO/快门噪声模型降噪 → 高光保护色调映射 → 白平衡（肤色约束）
 * → 光圈/ISO 自适应锐化 → 小角度横滚校正 + 内接裁剪。原图只读，输出另存。
 *
 * 实现取舍（不伪造成已实现的能力）：
 * - [ExifMetadata] / [CaptureMetadata] 缺失时使用安全默认值（ISO100、1/60s、f/1.8），
 *   并把回退原因写入 profile JSON；
 * - 畸变只在 LENS_INTRINSIC_CALIBRATION / LENS_DISTORTION 齐全、且输出尺寸与内参参考
 *   尺寸比例一致时执行，否则跳过并记录原因；
 * - 输出 JPEG 已经过相机 ISP 白平衡，Camera2 `COLOR_CORRECTION_GAINS` 不能再次乘到
 *   成片上（会二次偏色），因此这里只做受限的灰世界残差校正；原始增益仅记录；
 * - 横滚角来自 Accelerometer 水平仪快照（若可用），超过 ±5° 不强行拉直；
 * - CPU 处理按行流式进行，最长边由调用方限制在 [MAX_DIMENSION]；每行检查协程取消。
 */
object AutoOptimizer {

    /** 优化副本最长边，与 LUT 副本上限一致。 */
    const val MAX_DIMENSION = 4096

    /** 副本命名后缀；完整文件名为 `原名_AUTO.jpg`。 */
    const val OUTPUT_SUFFIX = "_AUTO"

    /** 输出 JPEG 质量（设计文档 3.7）。 */
    const val JPEG_QUALITY = 95

    /** 写入 EXIF 的 profile JSON 上限，避免 UserComment 过大。 */
    private const val MAX_PROFILE_CHARS = 4000

    /** 3×3 锐化允许的过冲：邻域 min/max 的 ±8%（0..255 → 20.4）。 */
    private const val OVERSHOOT = 0.08f * 255f

    /** 已很强的压缩边缘不再锐化，避免放大光晕/振铃。 */
    private const val EDGE_SKIP_RANGE = 0.6f * 255f

    private const val OPAQUE_BLACK = 0xFF000000.toInt()

    /** 线性光 → sRGB 的查表分辨率；避免逐像素 pow，4097 项插值误差远小于 1/255。 */
    private const val ENCODE_LUT_SIZE = 4096

    data class Result(
        val bitmap: Bitmap,
        /** 紧凑 JSON：使用的参数、执行的阶段、跳过原因、耗时。 */
        val profileJson: String
    )

    /**
     * 生成优化副本位图。调用方负责 recycle 返回的 bitmap；返回 null 表示源图解码失败。
     * 任何阶段异常都会抛给调用方（调用方保留原图并展示非阻塞失败信息）。
     */
    suspend fun optimize(
        context: Context,
        sourceUri: Uri,
        metadata: CaptureMetadata,
        exif: ExifMetadata?,
        rollDegrees: Float?,
        maxDimension: Int = MAX_DIMENSION,
        onProgress: (Float) -> Unit
    ): Result? {
        val startedAtMs = SystemClock.elapsedRealtime()
        onProgress(0f)
        var decodedHolder: Bitmap? = null
        val decoded = try {
            withContext(Dispatchers.IO) {
                PhotoPostProcessor.decodeSampled(context, sourceUri, maxDimension).also {
                    decodedHolder = it
                }
            }
        } catch (e: CancellationException) {
            // withContext 在取消时可能丢弃返回值；显式回收已解码的大位图。
            decodedHolder?.takeIf { !it.isRecycled }?.recycle()
            throw e
        } ?: return null

        var working: Bitmap = decoded
        var success = false
        try {
            val reasons = ArrayList<String>(12)
            if (exif == null) reasons.add("exif_unavailable")

            // 先按 EXIF 方向摆正，后续畸变/锐化/横滚都在“视觉正向”坐标系中处理。
            if (exif != null && exif.orientation != 0) {
                var orientedHolder: Bitmap? = null
                val oriented = try {
                    withContext(Dispatchers.Default) {
                        ExifUtils.applyOrientation(working, exif.orientation).also {
                            orientedHolder = it
                        }
                    }
                } catch (e: CancellationException) {
                    orientedHolder?.takeIf { it !== working && !it.isRecycled }?.recycle()
                    throw e
                }
                if (oriented == null) {
                    reasons.add("orientation_apply_failed")
                } else if (oriented !== working) {
                    working.recycle()
                    working = oriented
                    reasons.add("orientation_applied_${exif.orientation}")
                }
            }
            currentCoroutineContext().ensureActive()

            // ---- 参数回退：CaptureMetadata → EXIF → 安全默认值 ----------------
            val isoValue = metadata.iso ?: exif?.iso
            val safeIso = isoValue ?: AutoOptimizerProfile.DEFAULT_ISO.also {
                reasons.add("iso_default_100")
            }
            val shutterValue = metadata.shutterNs ?: exif?.exposureTimeSeconds
                ?.takeIf { it.isFinite() && it > 0.0 }
                ?.let { (it * 1_000_000_000.0).toLong().coerceIn(1L, 60_000_000_000L) }
            val safeShutterNs = shutterValue ?: AutoOptimizerProfile.DEFAULT_SHUTTER_NS.also {
                reasons.add("shutter_default_1_60")
            }
            val apertureValue = metadata.aperture
                ?: exif?.fNumber?.toFloat()
                ?: exif?.maxAperture?.takeIf { it.isFinite() && it > 0.0 }
                    ?.let { 2.0.pow(it / 2.0).toFloat() }
            val safeAperture = apertureValue
                ?.takeIf { it.isFinite() && it > 0f }
                ?: AutoOptimizerProfile.DEFAULT_APERTURE.also {
                    reasons.add("aperture_default_1_8")
                }
            val evValue = metadata.exposureCompensation ?: exif?.exposureBias?.toFloat()
            if (evValue == null) reasons.add("exposure_compensation_default_0")
            val toneEv = AutoOptimizerProfile.toneExposureEv(evValue ?: 0f, safeIso)
            val flash = metadata.flash || (((exif?.flash ?: 0) and 1) == 1)
            val manualWhiteBalance = metadata.whiteBalanceKelvin != null ||
                exif?.whiteBalance == 1
            val sceneMode = metadata.sceneMode ?: exif?.sceneCaptureType
            val focusDistanceMeters = metadata.focusDistanceMeters
                ?: metadata.focusDistance
                ?: exif?.subjectDistance?.toFloat()?.takeIf { it.isFinite() && it >= 0f }
            val focalLengthMm = metadata.focalLengthMm ?: exif?.focalLengthMm?.toFloat()
            val focalLength35mm = metadata.focalLength35mm
                ?: exif?.focalLength35mm?.toFloat()
            if (focusDistanceMeters == null) reasons.add("focus_distance_unavailable")
            if (sceneMode == null) reasons.add("scene_mode_unavailable")

            val noise = AutoOptimizerProfile.noiseEstimate(safeIso, safeShutterNs)
            val sharpenAmount = AutoOptimizerProfile.sharpeningAmount(safeAperture, safeIso)
            val sharpenRadius = AutoOptimizerProfile.sharpeningRadius(safeAperture)

            // 统计量只做一次降采样遍历：98% 分位高光 + 灰世界均值。
            val stats = withContext(Dispatchers.Default) { analyzeStats(working) }
            val highlightCompression = AutoOptimizerProfile.highlightCompression(stats.p98Linear)
            val wbGains = if (manualWhiteBalance) {
                reasons.add("wb_manual_skip")
                AutoOptimizerProfile.WbGains(1f, 1f, 1f)
            } else {
                AutoOptimizerProfile.grayWorldGains(
                    stats.avgR, stats.avgG, stats.avgB, flash
                )
            }
            if (metadata.wbGainR != null || metadata.wbGainB != null) {
                // JPEG 已由 ISP 应用过该增益；再次相乘会二次偏色，只记录用于诊断。
                reasons.add("camera_wb_gains_recorded_not_reapplied")
            }
            currentCoroutineContext().ensureActive()

            // ---- 3.1 镜头畸变校正 ------------------------------------------
            var distortionApplied = false
            var distortionCrop = 1f
            val distortion = metadata.distortion
            if (metadata.distortionAlreadyCorrected == true) {
                // HAL 已按 LENS_DISTORTION 做过几何校正，再套一次会二次畸变。
                reasons.add("distortion_already_corrected_by_hal")
            } else if (distortion == null) {
                reasons.add("distortion_coefficients_unavailable")
            } else if (!AutoOptimizerProfile.distortionCoefficientsCredible(distortion)) {
                reasons.add("distortion_coefficients_implausible_or_zero")
            } else {
                val model = AutoOptimizerProfile.buildDistortionModel(
                    imageWidth = working.width,
                    imageHeight = working.height,
                    // 内参定义在 PRE_CORRECTION_ACTIVE_ARRAY 坐标系。
                    referenceWidth = metadata.intrinsicReferenceWidth
                        ?: metadata.sensorPixelArrayWidth,
                    referenceHeight = metadata.intrinsicReferenceHeight
                        ?: metadata.sensorPixelArrayHeight,
                    focalLengthPxX = metadata.focalLengthPxX,
                    focalLengthPxY = metadata.focalLengthPxY,
                    principalPointX = metadata.principalPointX,
                    principalPointY = metadata.principalPointY,
                    distortion = distortion
                )
                if (model == null) {
                    reasons.add("distortion_intrinsics_missing_or_scale_mismatch")
                } else if (!model.hasDistortion) {
                    reasons.add("distortion_zero")
                } else {
                    val crop = AutoOptimizerProfile.undistortCropFactor(model)
                    if (crop < 0.6f) {
                        // 需要裁掉 40% 以上画面说明内参/系数不可信，宁可不校正。
                        reasons.add("distortion_skipped_extreme_crop")
                    } else {
                        var undistortedHolder: Bitmap? = null
                        val undistorted = try {
                            withContext(Dispatchers.Default) {
                                undistort(working, model, crop) { progress ->
                                    onProgress(0.02f + 0.30f * progress)
                                }.also { undistortedHolder = it }
                            }
                        } catch (e: CancellationException) {
                            undistortedHolder?.takeIf { !it.isRecycled }?.recycle()
                            throw e
                        }
                        if (undistorted == null) {
                            reasons.add("distortion_apply_failed")
                        } else {
                            working.recycle()
                            working = undistorted
                            distortionApplied = true
                            distortionCrop = crop
                            reasons.add("distortion_corrected")
                        }
                    }
                }
            }
            currentCoroutineContext().ensureActive()

            // ---- 3.2–3.5 降噪 / 色调映射 / 白平衡 / 锐化 -------------------
            var processedHolder: Bitmap? = null
            val processed = try {
                withContext(Dispatchers.Default) {
                    processPixels(
                        source = working,
                        noise = noise,
                        toneEv = toneEv,
                        highlightCompression = highlightCompression,
                        wb = wbGains,
                        aperture = safeAperture,
                        iso = safeIso
                    ) { progress ->
                        onProgress(0.32f + 0.58f * progress)
                    }.also { processedHolder = it }
                }
            } catch (e: CancellationException) {
                processedHolder?.takeIf { !it.isRecycled }?.recycle()
                throw e
            }
            if (working !== processed) working.recycle()
            working = processed
            currentCoroutineContext().ensureActive()

            // ---- 3.6 小角度横滚校正 ----------------------------------------
            var rotationApplied = false
            var rotationDegrees = 0f
            var rotationCrop = 1f
            val roll = rollDegrees?.takeIf { it.isFinite() }
            if (roll == null) {
                reasons.add("roll_unavailable")
            } else {
                val rotation = AutoOptimizerProfile.rotationCorrection(roll)
                when {
                    rotation == null -> reasons.add("roll_exceeds_5deg")
                    abs(rotation) < 0.1f -> reasons.add("roll_negligible")
                    else -> {
                        val crop = AutoOptimizerProfile.rotationCropFactor(
                            working.width, working.height, rotation
                        )
                        var rotatedHolder: Bitmap? = null
                        val rotated = try {
                            withContext(Dispatchers.Default) {
                                rotateAndCrop(working, rotation, crop).also {
                                    rotatedHolder = it
                                }
                            }
                        } catch (e: CancellationException) {
                            rotatedHolder?.takeIf { !it.isRecycled }?.recycle()
                            throw e
                        }
                        if (rotated == null) {
                            reasons.add("roll_correction_failed")
                        } else {
                            working.recycle()
                            working = rotated
                            rotationApplied = true
                            rotationDegrees = rotation
                            rotationCrop = crop
                            reasons.add("roll_corrected")
                        }
                    }
                }
            }
            currentCoroutineContext().ensureActive()
            onProgress(1f)

            val elapsedMs = SystemClock.elapsedRealtime() - startedAtMs
            val profileJson = buildProfileJson(
                reasons = reasons,
                iso = safeIso,
                shutterNs = safeShutterNs,
                aperture = safeAperture,
                focalLengthMm = focalLengthMm,
                focalLength35mm = focalLength35mm,
                sensorWidthMm = metadata.sensorWidthMm,
                sensorHeightMm = metadata.sensorHeightMm,
                sceneMode = sceneMode,
                flash = flash,
                manualWhiteBalance = manualWhiteBalance,
                noise = noise,
                toneEv = toneEv,
                highlightCompression = highlightCompression,
                wbGains = wbGains,
                sharpenAmount = sharpenAmount,
                sharpenRadius = sharpenRadius,
                distortionApplied = distortionApplied,
                distortionCrop = distortionCrop,
                rotationApplied = rotationApplied,
                rotationDegrees = rotationDegrees,
                rotationCrop = rotationCrop,
                rollDegrees = roll,
                outputWidth = working.width,
                outputHeight = working.height,
                elapsedMs = elapsedMs
            )
            success = true
            return Result(working, profileJson)
        } finally {
            if (!success && !working.isRecycled) working.recycle()
        }
    }

    // ------------------------------------------------------------------
    // 主处理链（流式逐行）
    // ------------------------------------------------------------------

    private suspend fun processPixels(
        source: Bitmap,
        noise: AutoOptimizerProfile.NoiseEstimate,
        toneEv: Float,
        highlightCompression: Float,
        wb: AutoOptimizerProfile.WbGains,
        aperture: Float,
        iso: Int,
        onProgress: (Float) -> Unit
    ): Bitmap {
        val width = source.width
        val height = source.height
        if (width <= 0 || height <= 0) throw IllegalStateException("图片尺寸非法")
        val target = try {
            Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
        } catch (oom: OutOfMemoryError) {
            throw IllegalStateException("内存不足，无法创建自动优化副本", oom)
        }
        val sharpenAmount = AutoOptimizerProfile.sharpeningAmount(aperture, iso)
        val sigma = noise.sigma8Bit.coerceIn(1.5f, 40f)
        val denoiseStrength = noise.strength
        // 8-bit 输入只有 256 种取值，可直接建精确 LUT；编码侧用高分辨率插值 LUT。
        val linearLut = FloatArray(256) { index ->
            AutoOptimizerProfile.srgbToLinear(index / 255f)
        }
        val encodeLut = FloatArray(ENCODE_LUT_SIZE + 1) { index ->
            AutoOptimizerProfile.linearToSrgb(index.toFloat() / ENCODE_LUT_SIZE)
        }

        try {
            var rawMinus1 = IntArray(width)
            var rawCurrent = IntArray(width)
            var rawPlus1 = IntArray(width)
            loadRow(source, rawMinus1, 0)
            loadRow(source, rawCurrent, 0)
            loadRow(source, rawPlus1, min(1, height - 1))

            var processedMinus2: IntArray? = null
            var processedMinus1: IntArray? = null
            var processedCurrent = IntArray(width)
            val output = IntArray(width)

            for (y in 0 until height) {
                currentCoroutineContext().ensureActive()
                for (x in 0 until width) {
                    val denoised = denoisePixel(
                        above = rawMinus1,
                        center = rawCurrent,
                        below = rawPlus1,
                        width = width,
                        height = height,
                        x = x,
                        y = y,
                        strength = denoiseStrength,
                        sigma = sigma
                    )
                    processedCurrent[x] = toneMapAndWhiteBalance(
                        denoised, toneEv, highlightCompression, wb, linearLut, encodeLut
                    )
                }
                if (y >= 1 && processedMinus1 != null) {
                    sharpenRow(
                        above = processedMinus2 ?: processedMinus1,
                        center = processedMinus1,
                        below = processedCurrent,
                        out = output,
                        width = width,
                        amount = sharpenAmount
                    )
                    target.setPixels(output, 0, width, 0, y - 1, width, 1)
                }

                // 滚动三行原始数据；复用最旧数组避免每行分配。
                val recycled = rawMinus1
                rawMinus1 = rawCurrent
                rawCurrent = rawPlus1
                rawPlus1 = recycled
                loadRow(source, rawPlus1, min(y + 2, height - 1))

                // 滚动已处理行：保留 y-2、y-1、y 三行供 3×3 锐化。
                if (processedMinus2 == null) {
                    processedMinus2 = processedMinus1
                    processedMinus1 = processedCurrent
                    processedCurrent = IntArray(width)
                } else {
                    val reused = processedMinus2
                    processedMinus2 = processedMinus1
                    processedMinus1 = processedCurrent
                    processedCurrent = reused
                }

                if (y % 32 == 0) onProgress(y.toFloat() / height)
            }

            // 最后一行尚未锐化（需要上一行 + 自身作为边界）。
            val lastCenter = processedMinus1
            if (lastCenter != null) {
                sharpenRow(
                    above = processedMinus2 ?: lastCenter,
                    center = lastCenter,
                    below = lastCenter,
                    out = output,
                    width = width,
                    amount = sharpenAmount
                )
                target.setPixels(output, 0, width, 0, height - 1, width, 1)
            }
            onProgress(1f)
            return target
        } catch (t: Throwable) {
            if (!target.isRecycled) target.recycle()
            throw t
        }
    }

    private fun loadRow(source: Bitmap, target: IntArray, y: Int) {
        val safeY = y.coerceIn(0, source.height - 1)
        source.getPixels(target, 0, source.width, 0, safeY, source.width, 1)
    }

    /**
     * 3×3 边缘感知（sigma-clipped）降噪：只对与中心亮度差在约 2σ 内的邻居加权平均，
     * 高梯度（文字/发丝/肤色边界）权重趋零。为了让整条链保持低内存，直接在 ARGB 行上处理。
     */
    private fun denoisePixel(
        above: IntArray,
        center: IntArray,
        below: IntArray,
        width: Int,
        height: Int,
        x: Int,
        y: Int,
        strength: Float,
        sigma: Float
    ): Int {
        if (strength <= 0.001f) return center[x]
        val c = center[x]
        val cr = (c ushr 16) and 0xFF
        val cg = (c ushr 8) and 0xFF
        val cb = c and 0xFF
        val centerLuma = (77 * cr + 150 * cg + 29 * cb) shr 8
        val invThreshold = 1f / (sigma * 2f)
        var sumR = 0f
        var sumG = 0f
        var sumB = 0f
        var sumW = 0f
        val xLeft = (x - 1).coerceAtLeast(0)
        val xRight = (x + 1).coerceAtMost(width - 1)
        for (dy in -1..1) {
            val row = when {
                dy < 0 -> if (y > 0) above else center
                dy > 0 -> if (y < height - 1) below else center
                else -> center
            }
            for (dx in -1..1) {
                if (dx == 0 && dy == 0) continue
                val xi = when {
                    dx < 0 -> xLeft
                    dx > 0 -> xRight
                    else -> x
                }
                val pixel = row[xi]
                val nr = (pixel ushr 16) and 0xFF
                val ng = (pixel ushr 8) and 0xFF
                val nb = pixel and 0xFF
                val neighborLuma = (77 * nr + 150 * ng + 29 * nb) shr 8
                val diff = abs(neighborLuma - centerLuma)
                val edgeWeight = 1f - diff * invThreshold
                if (edgeWeight <= 0f) continue
                val spatial = if (dx == 0 || dy == 0) 1f else 0.7f
                val weight = edgeWeight * spatial
                sumR += nr * weight
                sumG += ng * weight
                sumB += nb * weight
                sumW += weight
            }
        }
        if (sumW <= 0f) return c
        val fr = sumR / sumW
        val fg = sumG / sumW
        val fb = sumB / sumW
        val nr = (cr + (fr - cr) * strength).roundToInt().coerceIn(0, 255)
        val ng = (cg + (fg - cg) * strength).roundToInt().coerceIn(0, 255)
        val nb = (cb + (fb - cb) * strength).roundToInt().coerceIn(0, 255)
        return (0xFF shl 24) or (nr shl 16) or (ng shl 8) or nb
    }

    /**
     * 线性光空间色调映射 + 白平衡。色调映射作用在亮度上并保持色比，
     * 随后按 (可能因肤色收缩的) 增益校正 R/B，最后 sRGB 编码。
     */
    private fun toneMapAndWhiteBalance(
        pixel: Int,
        toneEv: Float,
        highlightCompression: Float,
        wb: AutoOptimizerProfile.WbGains,
        linearLut: FloatArray,
        encodeLut: FloatArray
    ): Int {
        val r8 = (pixel ushr 16) and 0xFF
        val g8 = (pixel ushr 8) and 0xFF
        val b8 = pixel and 0xFF
        val r = r8 / 255f
        val g = g8 / 255f
        val b = b8 / 255f
        val linearR = linearLut[r8]
        val linearG = linearLut[g8]
        val linearB = linearLut[b8]
        val luma = 0.2126f * linearR + 0.7152f * linearG + 0.0722f * linearB
        val toneLuma = AutoOptimizerProfile.toneMapLinear(luma, toneEv, highlightCompression)
        val scale = if (luma > 1e-5f) (toneLuma / luma).coerceIn(0f, 8f) else 0f
        var outR = linearR * scale
        val outG = linearG * scale
        var outB = linearB * scale

        val skin = AutoOptimizerProfile.isSkinYCbCr(r, g, b)
        val gainR = if (skin) 1f + (wb.r - 1f) * 0.5f else wb.r
        val gainB = if (skin) 1f + (wb.b - 1f) * 0.5f else wb.b
        outR *= gainR
        outB *= gainB

        val nr = encodeLinear(outR, encodeLut)
        val ng = encodeLinear(outG, encodeLut)
        val nb = encodeLinear(outB, encodeLut)
        return (0xFF shl 24) or (nr shl 16) or (ng shl 8) or nb
    }

    private fun encodeLinear(value: Float, encodeLut: FloatArray): Int {
        if (!value.isFinite() || value <= 0f) return 0
        if (value >= 1f) return 255
        val scaled = value * ENCODE_LUT_SIZE
        val index = scaled.toInt().coerceIn(0, ENCODE_LUT_SIZE - 1)
        val fraction = scaled - index
        val encoded = encodeLut[index] + (encodeLut[index + 1] - encodeLut[index]) * fraction
        return (encoded * 255f + 0.5f).toInt().coerceIn(0, 255)
    }

    /**
     * 3×3 高斯反锐化 + 过冲限幅。高对比（范围 > 60%）的已压缩边缘跳过锐化。
     * 半径由 [AutoOptimizerProfile.sharpeningRadius] 记录；受 3×3 核限制，实际支撑约 1px。
     */
    private fun sharpenRow(
        above: IntArray,
        center: IntArray,
        below: IntArray,
        out: IntArray,
        width: Int,
        amount: Float
    ) {
        if (amount <= 0.001f || width <= 0) {
            System.arraycopy(center, 0, out, 0, width)
            return
        }
        for (x in 0 until width) {
            val xl = (x - 1).coerceAtLeast(0)
            val xr = (x + 1).coerceAtMost(width - 1)
            val c = center[x]
            val ul = above[xl]
            val u = above[x]
            val ur = above[xr]
            val l = center[xl]
            val r = center[xr]
            val dl = below[xl]
            val d = below[x]
            val dr = below[xr]

            val cr = red(c)
            val cg = green(c)
            val cb = blue(c)
            // 3 参数 minOf/maxOf 重载不分配数组；避免每像素创建 vararg IntArray。
            val neighborMinR = minOf(
                minOf(cr, red(ul), red(u)),
                minOf(red(ur), red(l), red(r)),
                minOf(red(dl), red(d), red(dr))
            )
            val neighborMaxR = maxOf(
                maxOf(cr, red(ul), red(u)),
                maxOf(red(ur), red(l), red(r)),
                maxOf(red(dl), red(d), red(dr))
            )
            val neighborMinG = minOf(
                minOf(cg, green(ul), green(u)),
                minOf(green(ur), green(l), green(r)),
                minOf(green(dl), green(d), green(dr))
            )
            val neighborMaxG = maxOf(
                maxOf(cg, green(ul), green(u)),
                maxOf(green(ur), green(l), green(r)),
                maxOf(green(dl), green(d), green(dr))
            )
            val neighborMinB = minOf(
                minOf(cb, blue(ul), blue(u)),
                minOf(blue(ur), blue(l), blue(r)),
                minOf(blue(dl), blue(d), blue(dr))
            )
            val neighborMaxB = maxOf(
                maxOf(cb, blue(ul), blue(u)),
                maxOf(blue(ur), blue(l), blue(r)),
                maxOf(blue(dl), blue(d), blue(dr))
            )

            // 强边缘保护：避免对已压缩的高对比边界重复锐化。
            val strongEdge = (neighborMaxR - neighborMinR) > EDGE_SKIP_RANGE ||
                (neighborMaxG - neighborMinG) > EDGE_SKIP_RANGE ||
                (neighborMaxB - neighborMinB) > EDGE_SKIP_RANGE
            if (strongEdge) {
                out[x] = c
                continue
            }

            val blurR = (4f * cr + 2f * (red(l) + red(r) + red(u) + red(d)) +
                red(ul) + red(ur) + red(dl) + red(dr)) / 16f
            val blurG = (4f * cg + 2f * (green(l) + green(r) + green(u) + green(d)) +
                green(ul) + green(ur) + green(dl) + green(dr)) / 16f
            val blurB = (4f * cb + 2f * (blue(l) + blue(r) + blue(u) + blue(d)) +
                blue(ul) + blue(ur) + blue(dl) + blue(dr)) / 16f

            val sharpR = (cr + (cr - blurR) * amount)
                .coerceIn(neighborMinR - OVERSHOOT, neighborMaxR + OVERSHOOT)
                .roundToInt().coerceIn(0, 255)
            val sharpG = (cg + (cg - blurG) * amount)
                .coerceIn(neighborMinG - OVERSHOOT, neighborMaxG + OVERSHOOT)
                .roundToInt().coerceIn(0, 255)
            val sharpB = (cb + (cb - blurB) * amount)
                .coerceIn(neighborMinB - OVERSHOOT, neighborMaxB + OVERSHOOT)
                .roundToInt().coerceIn(0, 255)
            out[x] = (0xFF shl 24) or (sharpR shl 16) or (sharpG shl 8) or sharpB
        }
    }

    private fun red(pixel: Int): Int = (pixel ushr 16) and 0xFF
    private fun green(pixel: Int): Int = (pixel ushr 8) and 0xFF
    private fun blue(pixel: Int): Int = pixel and 0xFF

    // ------------------------------------------------------------------
    // 3.1 畸变校正（反向采样 + 居中裁剪）
    // ------------------------------------------------------------------

    private suspend fun undistort(
        source: Bitmap,
        model: AutoOptimizerProfile.DistortionModel,
        cropFactor: Float,
        onProgress: (Float) -> Unit
    ): Bitmap? {
        val width = source.width
        val height = source.height
        val target = try {
            Bitmap.createBitmap(width, height, Bitmap.Config.ARGB_8888)
        } catch (oom: OutOfMemoryError) {
            return null
        }
        try {
            val cache = SourceRowCache(source, maxRows = 6)
            val outRow = IntArray(width)
            val halfW = width * 0.5f
            val halfH = height * 0.5f
            for (y in 0 until height) {
                currentCoroutineContext().ensureActive()
                val v = halfH + (y - halfH) * cropFactor
                for (x in 0 until width) {
                    val u = halfW + (x - halfW) * cropFactor
                    val mapped = model.map(u, v)
                    outRow[x] = sampleBilinear(cache, mapped.x, mapped.y, width, height)
                }
                target.setPixels(outRow, 0, width, 0, y, width, 1)
                if (y % 16 == 0) onProgress(y.toFloat() / height)
            }
            onProgress(1f)
            return target
        } catch (t: Throwable) {
            if (!target.isRecycled) target.recycle()
            throw t
        }
    }

    /** 双线性采样；越界按设计文档默认填黑（不镜像，避免边缘拉丝）。 */
    private fun sampleBilinear(
        cache: SourceRowCache,
        u: Float,
        v: Float,
        width: Int,
        height: Int
    ): Int {
        if (!u.isFinite() || !v.isFinite()) return OPAQUE_BLACK
        if (u < 0f || v < 0f || u > width - 1f || v > height - 1f) return OPAQUE_BLACK
        val x0 = floor(u).toInt().coerceIn(0, width - 1)
        val y0 = floor(v).toInt().coerceIn(0, height - 1)
        val x1 = min(x0 + 1, width - 1)
        val y1 = min(y0 + 1, height - 1)
        val fx = u - x0
        val fy = v - y0
        val row0 = cache.row(y0)
        val row1 = cache.row(y1)
        val p00 = row0[x0]
        val p10 = row0[x1]
        val p01 = row1[x0]
        val p11 = row1[x1]
        val w00 = (1f - fx) * (1f - fy)
        val w10 = fx * (1f - fy)
        val w01 = (1f - fx) * fy
        val w11 = fx * fy
        val r = red(p00) * w00 + red(p10) * w10 + red(p01) * w01 + red(p11) * w11
        val g = green(p00) * w00 + green(p10) * w10 + green(p01) * w01 + green(p11) * w11
        val b = blue(p00) * w00 + blue(p10) * w10 + blue(p01) * w01 + blue(p11) * w11
        return (0xFF shl 24) or
            (r.roundToInt().coerceIn(0, 255) shl 16) or
            (g.roundToInt().coerceIn(0, 255) shl 8) or
            b.roundToInt().coerceIn(0, 255)
    }

    private class SourceRowCache(private val bitmap: Bitmap, private val maxRows: Int) {
        private val rows = object : LinkedHashMap<Int, IntArray>(maxRows + 1, 0.75f, true) {
            override fun removeEldestEntry(
                eldest: MutableMap.MutableEntry<Int, IntArray>?
            ): Boolean = size > maxRows
        }

        fun row(y: Int): IntArray {
            val safeY = y.coerceIn(0, bitmap.height - 1)
            rows[safeY]?.let { return it }
            val row = IntArray(bitmap.width)
            bitmap.getPixels(row, 0, bitmap.width, 0, safeY, bitmap.width, 1)
            rows[safeY] = row
            return row
        }
    }

    // ------------------------------------------------------------------
    // 3.6 横滚校正 + 内接矩形裁剪
    // ------------------------------------------------------------------

    private fun rotateAndCrop(
        source: Bitmap,
        rotationDegrees: Float,
        cropFactor: Float
    ): Bitmap? {
        return try {
            val cropWidth = (source.width * cropFactor).roundToInt()
                .coerceIn(1, source.width)
            val cropHeight = (source.height * cropFactor).roundToInt()
                .coerceIn(1, source.height)
            // 直接绘制到裁剪尺寸的目标位图：只需一块额外内存（旋转+裁剪一次完成），
            // 避免“旋转包围盒位图 + 裁剪位图”同时存在的峰值内存。
            val target = Bitmap.createBitmap(cropWidth, cropHeight, Bitmap.Config.ARGB_8888)
            try {
                val canvas = Canvas(target)
                canvas.drawColor(Color.BLACK)
                val matrix = Matrix()
                matrix.postTranslate(-source.width * 0.5f, -source.height * 0.5f)
                matrix.postRotate(rotationDegrees)
                matrix.postTranslate(cropWidth * 0.5f, cropHeight * 0.5f)
                canvas.drawBitmap(
                    source,
                    matrix,
                    Paint(Paint.FILTER_BITMAP_FLAG or Paint.DITHER_FLAG)
                )
                target
            } catch (t: Throwable) {
                if (!target.isRecycled) target.recycle()
                throw t
            }
        } catch (oom: OutOfMemoryError) {
            null
        } catch (e: Exception) {
            null
        }
    }

    // ------------------------------------------------------------------
    // 统计与 profile
    // ------------------------------------------------------------------

    private data class ImageStats(
        val avgR: Float,
        val avgG: Float,
        val avgB: Float,
        val p98Linear: Float
    )

    /** 降采样统计：灰世界均值（排除近黑/近白）与 98% 分位线性亮度。 */
    private fun analyzeStats(bitmap: Bitmap): ImageStats {
        val width = bitmap.width
        val height = bitmap.height
        if (width <= 0 || height <= 0) return ImageStats(1f, 1f, 1f, 1f)
        val step = max(1, min(width, height) / 192)
        val row = IntArray(width)
        val histogram = IntArray(256)
        var sampleCount = 0
        var colorCount = 0
        var sumR = 0.0
        var sumG = 0.0
        var sumB = 0.0
        var y = 0
        while (y < height) {
            bitmap.getPixels(row, 0, width, 0, y, width, 1)
            var x = 0
            while (x < width) {
                val pixel = row[x]
                val r = ((pixel ushr 16) and 0xFF) / 255f
                val g = ((pixel ushr 8) and 0xFF) / 255f
                val b = (pixel and 0xFF) / 255f
                val linear = 0.2126f * AutoOptimizerProfile.srgbToLinear(r) +
                    0.7152f * AutoOptimizerProfile.srgbToLinear(g) +
                    0.0722f * AutoOptimizerProfile.srgbToLinear(b)
                val bin = (linear.coerceIn(0f, 1f) * 255f).roundToInt().coerceIn(0, 255)
                histogram[bin]++
                sampleCount++
                val luma8 = 0.299f * r * 255f + 0.587f * g * 255f + 0.114f * b * 255f
                if (luma8 in 12f..245f) {
                    sumR += r
                    sumG += g
                    sumB += b
                    colorCount++
                }
                x += step
            }
            y += step
        }
        val avgR: Float
        val avgG: Float
        val avgB: Float
        if (colorCount > 0) {
            avgR = (sumR / colorCount).toFloat()
            avgG = (sumG / colorCount).toFloat()
            avgB = (sumB / colorCount).toFloat()
        } else {
            avgR = 1f
            avgG = 1f
            avgB = 1f
        }
        var p98Bin = 255
        if (sampleCount > 0) {
            val topThreshold = max(1, (sampleCount * 0.02f).roundToInt())
            var cumulative = 0
            for (bin in 255 downTo 0) {
                cumulative += histogram[bin]
                if (cumulative >= topThreshold) {
                    p98Bin = bin
                    break
                }
            }
        }
        return ImageStats(avgR, avgG, avgB, p98Bin / 255f)
    }

    private fun buildProfileJson(
        reasons: List<String>,
        iso: Int,
        shutterNs: Long,
        aperture: Float,
        focalLengthMm: Float?,
        focalLength35mm: Float?,
        sensorWidthMm: Float?,
        sensorHeightMm: Float?,
        sceneMode: Int?,
        flash: Boolean,
        manualWhiteBalance: Boolean,
        noise: AutoOptimizerProfile.NoiseEstimate,
        toneEv: Float,
        highlightCompression: Float,
        wbGains: AutoOptimizerProfile.WbGains,
        sharpenAmount: Float,
        sharpenRadius: Float,
        distortionApplied: Boolean,
        distortionCrop: Float,
        rotationApplied: Boolean,
        rotationDegrees: Float,
        rotationCrop: Float,
        rollDegrees: Float?,
        outputWidth: Int,
        outputHeight: Int,
        elapsedMs: Long
    ): String {
        val profile = JSONObject()
        profile.put("schema", 1)

        val applied = JSONArray()
        if (distortionApplied) applied.put("distortion")
        applied.put("denoise")
        applied.put("tone_map")
        if (!manualWhiteBalance) applied.put("white_balance")
        if (sharpenAmount > 0.001f) applied.put("sharpen")
        if (rotationApplied) applied.put("roll_crop")
        profile.put("applied", applied)

        val reasonJson = JSONArray()
        reasons.forEach { reasonJson.put(it) }
        profile.put("reasons", reasonJson)

        val params = JSONObject()
        params.put("iso", iso)
        params.put("shutterNs", shutterNs)
        params.put("aperture", aperture.toDouble())
        putFinite(params, "focalLengthMm", focalLengthMm)
        putFinite(params, "focalLength35mm", focalLength35mm)
        putFinite(params, "sensorWidthMm", sensorWidthMm)
        putFinite(params, "sensorHeightMm", sensorHeightMm)
        if (sceneMode != null) params.put("sceneMode", sceneMode)
        params.put("flash", flash)
        params.put("noiseSigma8Bit", noise.sigma8Bit.toDouble())
        params.put("denoiseStrength", noise.strength.toDouble())
        params.put("toneEv", toneEv.toDouble())
        params.put("highlightCompression", highlightCompression.toDouble())
        params.put("wbGainR", wbGains.r.toDouble())
        params.put("wbGainB", wbGains.b.toDouble())
        params.put("sharpenAmount", sharpenAmount.toDouble())
        params.put("sharpenRadius", sharpenRadius.toDouble())
        params.put("distortionApplied", distortionApplied)
        params.put("distortionCrop", distortionCrop.toDouble())
        params.put("rotationApplied", rotationApplied)
        if (rotationApplied) {
            params.put("rotationDegrees", rotationDegrees.toDouble())
            params.put("rotationCrop", rotationCrop.toDouble())
        }
        putFinite(params, "rollDegrees", rollDegrees)
        params.put("outputWidth", outputWidth)
        params.put("outputHeight", outputHeight)
        params.put("elapsedMs", elapsedMs)
        profile.put("params", params)

        val raw = profile.toString()
        if (raw.length <= MAX_PROFILE_CHARS) return raw
        return JSONObject()
            .put("schema", 1)
            .put("truncated", true)
            .put("reasons", reasonJson)
            .put("elapsedMs", elapsedMs)
            .toString()
            .take(MAX_PROFILE_CHARS)
    }

    private fun putFinite(target: JSONObject, key: String, value: Float?) {
        val v = value ?: return
        if (!v.isFinite()) return
        target.put(key, v.toDouble())
    }
}
