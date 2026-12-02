package com.lumacraft.camera.capture

import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.exp
import kotlin.math.log2
import kotlin.math.max
import kotlin.math.min
import kotlin.math.pow
import kotlin.math.sin
import kotlin.math.sqrt

/**
 * 本地自动优化（`_AUTO` 副本）的纯参数/曲线/几何计算。
 *
 * 该对象不依赖 Android，便于 JVM 单测覆盖 docs/photo-auto-optimize.md 第 3 节的数值约定：
 * - 噪声模型（3.2）：sigma = sqrt(max(0, a * ISO/100 * shutter/(1/60) + b))；
 * - 色调映射（3.3）：曝光补偿 + 高光压缩 + 软肩部，输出恒在 [0,1]；
 * - 白平衡（3.4）：灰世界增益 + 0.75–1.35 钳制 + 肤色向 1 收缩 50%；
 * - 锐化（3.5）：按光圈/ISO 计算强度并钳制；
 * - 畸变（3.1）：径向 + 切向映射，零系数时严格恒等；
 * - 陀螺仪横滚（3.6）：仅 ≤5° 时校正，按内接矩形裁剪。
 *
 * 说明：噪声模型是近似模型，不追求 DxO 级标定。`FULL_NOISE_SCALE = 32` 表示
 * “约 32 个 8-bit DN 的噪声视为满强度”，仅用于把物理噪声换算到 0..1 强度；
 * 该常量是工程取值，可在真机样张上继续标定。
 */
object AutoOptimizerProfile {

    const val DEFAULT_ISO = 100
    const val DEFAULT_SHUTTER_NS = 16_666_667L // 1/60 s
    const val DEFAULT_APERTURE = 1.8f

    const val FULL_NOISE_SCALE = 32f
    const val MAX_DENOISE_STRENGTH = 0.9f
    const val MAX_ROLL_DEGREES = 5f
    const val MAX_DISTORTION_SUM = 2f
    private const val MIN_DISTORTION_SUM = 1e-4f

    // ------------------------------------------------------------------
    // 3.2 噪声模型
    // ------------------------------------------------------------------

    data class NoiseEstimate(
        /** 估计的 8-bit 噪声标准差（DN）。 */
        val sigma8Bit: Float,
        /** 归一化到 0..1 的噪声水平。 */
        val normalizedSigma: Float,
        /** 未做低 ISO 长曝光衰减的强度。 */
        val rawStrength: Float,
        /** 最终降噪强度（含低 ISO 长曝光保护）。 */
        val strength: Float
    )

    /**
     * ISO/快门噪声近似。a/b 默认 1.2/0.8，可在真机标定后覆盖。
     *
     * 低 ISO（≤200）且快门慢于 1/30s 时乘 0.7：此时噪声本身不高，
     * 过度降噪会抹掉细节，与设计文档“保护细节”一致。
     */
    fun noiseEstimate(
        iso: Int,
        shutterNs: Long,
        a: Float = 1.2f,
        b: Float = 0.8f
    ): NoiseEstimate {
        val safeIso = iso.coerceIn(25, 1_000_000)
        val safeShutter = shutterNs.coerceIn(1L, 60_000_000_000L)
        val shutterRatio = safeShutter.toDouble() / DEFAULT_SHUTTER_NS.toDouble()
        val variance = a.coerceAtLeast(0f) * (safeIso / 100f) *
            shutterRatio.coerceAtLeast(0.0).toFloat() + b.coerceAtLeast(0f)
        val sigma = sqrt(variance.coerceAtLeast(0f))
        val normalized = (sigma / FULL_NOISE_SCALE).coerceIn(0f, 1f)
        val raw = (0.15f + 0.55f * normalized).coerceIn(0f, MAX_DENOISE_STRENGTH)
        val longExposureLowIso = safeIso <= 200 && safeShutter >= 33_333_333L
        val strength = (if (longExposureLowIso) raw * 0.7f else raw)
            .coerceIn(0f, MAX_DENOISE_STRENGTH)
        return NoiseEstimate(
            sigma8Bit = sigma,
            normalizedSigma = normalized,
            rawStrength = raw,
            strength = strength
        )
    }

    // ------------------------------------------------------------------
    // 3.3 色调映射
    // ------------------------------------------------------------------

    /** 曝光补偿 + 高 ISO 轻微提亮，整体限制 ±1 EV。 */
    fun toneExposureEv(exposureCompensationEv: Float, iso: Int): Float {
        val compensation = exposureCompensationEv.takeIf { it.isFinite() } ?: 0f
        val safeIso = iso.coerceIn(25, 1_000_000)
        val isoBoost = 0.15f * log2(max(1f, safeIso / 100f))
        return (compensation + isoBoost).coerceIn(-1f, 1f)
    }

    /**
     * 根据 98% 分位线性亮度估计高光压缩系数。
     * 亮度低于 0.85 时不做压缩；越接近/超过 1 压缩越强，上限 4。
     */
    fun highlightCompression(p98Linear: Float, target: Float = 0.92f): Float {
        if (!p98Linear.isFinite() || p98Linear <= 0.85f) return 0f
        val safeTarget = target.coerceIn(0.7f, 0.98f)
        val compression = (p98Linear / safeTarget - 1f) / p98Linear
        return compression.coerceIn(0f, 4f)
    }

    /**
     * 线性光空间色调曲线：曝光 → 高光压缩 → 软肩部（knee 以上渐近到 1）。
     * 输出始终在 [0,1]，中间调（<0.7）保持线性对比。
     */
    fun toneMapLinear(x: Float, ev: Float, highlightCompression: Float): Float {
        if (!x.isFinite() || x <= 0f) return 0f
        val safeEv = (ev.takeIf { it.isFinite() } ?: 0f).coerceIn(-1f, 1f)
        val evFactor = 2f.pow(safeEv)
        var value = x * evFactor
        val compression = (highlightCompression.takeIf { it.isFinite() } ?: 0f)
            .coerceIn(0f, 4f)
        if (compression > 0f) {
            value /= (1f + compression * value)
        }
        val knee = 0.7f
        if (value > knee) {
            val t = (value - knee) / (1f - knee)
            value = knee + (1f - knee) * (1f - exp(-t))
        }
        return value.coerceIn(0f, 1f)
    }

    // ------------------------------------------------------------------
    // 3.4 白平衡
    // ------------------------------------------------------------------

    data class WbGains(val r: Float, val g: Float, val b: Float)

    /**
     * 灰世界增益。返回“需要乘到图像上的增益”，因此画面偏蓝（avgB 高）时 b<1。
     * 增益限制 0.75–1.35，避免极端色偏过校正；闪光场景按设计降低暖色（R）增益 15%，
     * 抑制闪光造成的偏黄，同时仍由肤色约束防止过度变冷。
     */
    fun grayWorldGains(
        avgR: Float,
        avgG: Float,
        avgB: Float,
        flash: Boolean
    ): WbGains {
        val r = avgR.takeIf { it.isFinite() && it > 1e-4f } ?: 1f
        val g = avgG.takeIf { it.isFinite() && it > 1e-4f } ?: 1f
        val b = avgB.takeIf { it.isFinite() && it > 1e-4f } ?: 1f
        var gainR = g / r
        val gainB = g / b
        if (flash) {
            gainR *= 0.85f
        }
        return WbGains(
            r = gainR.coerceIn(0.75f, 1.35f),
            g = 1f,
            b = gainB.coerceIn(0.75f, 1.35f)
        )
    }

    /** 肤色掩膜内把增益向 1 收缩 50%，防止“橙脸/灰脸”。 */
    fun skinAdjust(gains: WbGains): WbGains = WbGains(
        r = 1f + (gains.r - 1f) * 0.5f,
        g = 1f,
        b = 1f + (gains.b - 1f) * 0.5f
    )

    /**
     * 简化 YCbCr 肤色检测（输入 0..1）。阈值覆盖常见肤色范围，
     * 仅用于把白平衡增益向 1 收缩，不用于人脸识别/人物归类。
     */
    fun isSkinYCbCr(r: Float, g: Float, b: Float): Boolean {
        val rr = r.coerceIn(0f, 1f) * 255f
        val gg = g.coerceIn(0f, 1f) * 255f
        val bb = b.coerceIn(0f, 1f) * 255f
        val y = 0.299f * rr + 0.587f * gg + 0.114f * bb
        val cb = 128f - 0.168736f * rr - 0.331264f * gg + 0.5f * bb
        val cr = 128f + 0.5f * rr - 0.418688f * gg - 0.081312f * bb
        return y >= 40f && cb in 77f..127f && cr in 133f..173f
    }

    // ------------------------------------------------------------------
    // 3.5 锐化
    // ------------------------------------------------------------------

    /** 强度：小光圈略增、高 ISO 降低，限制 0.1–0.9。 */
    fun sharpeningAmount(aperture: Float, iso: Int): Float {
        val f = aperture.takeIf { it.isFinite() && it > 0f }
            ?.coerceIn(0.7f, 32f) ?: DEFAULT_APERTURE
        val safeIso = iso.coerceIn(25, 1_000_000)
        val amount = 0.35f + 0.25f * (f / 1.8f - 1f) -
            0.15f * log2(safeIso / 100f)
        return amount.coerceIn(0.1f, 0.9f)
    }

    /** 反锐化半径（px）。当前 CPU 实现使用 3×3 高斯核，半径用于记录/限幅。 */
    fun sharpeningRadius(aperture: Float): Float {
        val f = aperture.takeIf { it.isFinite() && it > 0f }
            ?.coerceIn(0.7f, 32f) ?: DEFAULT_APERTURE
        return (0.8f + 0.2f * max(0f, f / 2.8f - 1f)).coerceIn(0.8f, 2f)
    }

    // ------------------------------------------------------------------
    // 3.1 镜头畸变
    // ------------------------------------------------------------------

    data class FloatPoint(val x: Float, val y: Float)

    /** 系数可信：至少 5 项、有限、非零且总量不过大（过大时映射会自交）。 */
    fun distortionCoefficientsCredible(distortion: List<Float>?): Boolean {
        if (distortion == null || distortion.size < 5) return false
        val values = distortion.subList(0, 5)
        if (values.any { !it.isFinite() }) return false
        val sum = abs(values[0]) + abs(values[1]) + abs(values[3]) + abs(values[4])
        return sum in MIN_DISTORTION_SUM..MAX_DISTORTION_SUM
    }

    /**
     * 归一化坐标畸变映射（docs/photo-auto-optimize.md 3.1 的公式）：
     * x' = x*radial + 2 p1 x y + p2 (r² + 2x²)；
     * y' = y*radial + p1 (r² + 2y²) + 2 p2 x y。
     *
     * 该方向用于“输出像素 → 源像素”的反向采样，零系数时严格恒等。
     * `skew` 仅记录在元数据中：设计公式未使用它，且绝大多数机型为 0。
     */
    fun distortNormalized(
        x: Float,
        y: Float,
        k1: Float,
        k2: Float,
        k3: Float,
        p1: Float,
        p2: Float
    ): FloatPoint {
        val r2 = x * x + y * y
        val radial = 1f + k1 * r2 + k2 * r2 * r2 + k3 * r2 * r2 * r2
        val xd = x * radial + 2f * p1 * x * y + p2 * (r2 + 2f * x * x)
        val yd = y * radial + p1 * (r2 + 2f * y * y) + 2f * p2 * x * y
        return FloatPoint(xd, yd)
    }

    /**
     * 已按输出图像尺寸缩放的畸变模型。
     * 使用 `focalLengthPx`/`principalPoint` 与参考像素阵列尺寸的比例缩放；
     * 长宽缩放比不一致（裁剪比例/分辨率与内参参考不一致）时不构造模型，避免错位校正。
     */
    data class DistortionModel(
        val width: Int,
        val height: Int,
        val fx: Float,
        val fy: Float,
        val cx: Float,
        val cy: Float,
        val k1: Float,
        val k2: Float,
        val k3: Float,
        val p1: Float,
        val p2: Float
    ) {
        val hasDistortion: Boolean
            get() = abs(k1) + abs(k2) + abs(p1) + abs(p2) > MIN_DISTORTION_SUM

        /** 输出像素 → 源像素。 */
        fun map(u: Float, v: Float): FloatPoint {
            val x = (u - cx) / fx
            val y = (v - cy) / fy
            val distorted = distortNormalized(x, y, k1, k2, k3, p1, p2)
            return FloatPoint(distorted.x * fx + cx, distorted.y * fy + cy)
        }
    }

    fun buildDistortionModel(
        imageWidth: Int,
        imageHeight: Int,
        referenceWidth: Int?,
        referenceHeight: Int?,
        focalLengthPxX: Float?,
        focalLengthPxY: Float?,
        principalPointX: Float?,
        principalPointY: Float?,
        distortion: List<Float>?
    ): DistortionModel? {
        if (imageWidth <= 0 || imageHeight <= 0) return null
        if (referenceWidth == null || referenceHeight == null ||
            referenceWidth <= 0 || referenceHeight <= 0
        ) {
            return null
        }
        if (!distortionCoefficientsCredible(distortion)) return null
        val fxRaw = focalLengthPxX?.takeIf { it.isFinite() && it > 1f } ?: return null
        val fyRaw = focalLengthPxY?.takeIf { it.isFinite() && it > 1f } ?: return null
        val cxRaw = principalPointX?.takeIf { it.isFinite() } ?: return null
        val cyRaw = principalPointY?.takeIf { it.isFinite() } ?: return null

        val scaleX = imageWidth.toFloat() / referenceWidth
        val scaleY = imageHeight.toFloat() / referenceHeight
        if (scaleX <= 0f || scaleY <= 0f) return null
        val scaleMismatch = abs(scaleX - scaleY) / max(scaleX, scaleY)
        // 输出被裁成与内参参考不同的长宽比时，主点/焦距不能直接按比例缩放。
        if (scaleMismatch > 0.03f) return null

        val fx = fxRaw * scaleX
        val fy = fyRaw * scaleY
        val cx = cxRaw * scaleX
        val cy = cyRaw * scaleY
        if (fx <= 1f || fy <= 1f) return null
        if (cx !in -0.05f * imageWidth..1.05f * imageWidth) return null
        if (cy !in -0.05f * imageHeight..1.05f * imageHeight) return null

        val values = distortion?.subList(0, 5) ?: return null
        return DistortionModel(
            width = imageWidth,
            height = imageHeight,
            fx = fx,
            fy = fy,
            cx = cx,
            cy = cy,
            k1 = values[0],
            k2 = values[1],
            k3 = values[2],
            p1 = values[3],
            p2 = values[4]
        )
    }

    /**
     * 畸变校正后为避免黑边所需的居中裁剪比例（0.5..1）。
     * 对边界采样做二分搜索：找到最大的 f，使裁剪矩形边界映射回源图内部。
     */
    fun undistortCropFactor(model: DistortionModel, minFactor: Float = 0.5f): Float {
        var low = minFactor.coerceIn(0.2f, 1f)
        var high = 1f
        if (boundaryInside(model, high)) return high
        repeat(14) {
            val mid = (low + high) * 0.5f
            if (boundaryInside(model, mid)) {
                low = mid
            } else {
                high = mid
            }
        }
        return low.coerceIn(minFactor.coerceIn(0.2f, 1f), 1f)
    }

    private fun boundaryInside(model: DistortionModel, factor: Float): Boolean {
        val halfW = model.width * 0.5f
        val halfH = model.height * 0.5f
        val left = halfW - halfW * factor
        val right = halfW + halfW * factor
        val top = halfH - halfH * factor
        val bottom = halfH + halfH * factor
        val margin = 0.5f
        val maxX = model.width - 1f - margin
        val maxY = model.height - 1f - margin
        val steps = 24
        for (i in 0..steps) {
            val t = i.toFloat() / steps
            val xs = left + (right - left) * t
            val ys = top + (bottom - top) * t
            val points = arrayOf(
                model.map(xs, top),
                model.map(xs, bottom),
                model.map(left, ys),
                model.map(right, ys)
            )
            for (point in points) {
                if (!point.x.isFinite() || !point.y.isFinite()) return false
                if (point.x < margin || point.x > maxX) return false
                if (point.y < margin || point.y > maxY) return false
            }
        }
        return true
    }

    // ------------------------------------------------------------------
    // 3.6 横滚校正
    // ------------------------------------------------------------------

    /**
     * 返回“图像需要旋转的角度”。输入 roll 为画面中地平线的倾斜角（顺时针为正），
     * 因此校正方向取反。|roll| > 5° 返回 null（按设计建议重拍，不强行拉直）。
     */
    fun rotationCorrection(rollDegrees: Float?): Float? {
        val roll = rollDegrees?.takeIf { it.isFinite() } ?: return null
        if (abs(roll) > MAX_ROLL_DEGREES) return null
        return -roll
    }

    /**
     * 旋转后取最大内接同比例矩形（近似）：
     * 居中裁剪矩形 fW×fH 旋转后的包围盒必须仍落在 W×H 内，
     * 因此 f ≤ min(W/(W cos+H sin), H/(W sin+H cos))。
     */
    fun rotationCropFactor(width: Int, height: Int, rotationDegrees: Float): Float {
        if (width <= 0 || height <= 0) return 1f
        if (!rotationDegrees.isFinite() || abs(rotationDegrees) < 1e-4f) return 1f
        val radians = Math.toRadians(abs(rotationDegrees).toDouble().coerceAtMost(45.0))
        val cosA = cos(radians).toFloat()
        val sinA = sin(radians).toFloat()
        val byWidth = width / (width * cosA + height * sinA)
        val byHeight = height / (width * sinA + height * cosA)
        return min(byWidth, byHeight).coerceIn(0.5f, 1f)
    }

    // ------------------------------------------------------------------
    // sRGB 传递函数
    // ------------------------------------------------------------------

    fun srgbToLinear(value: Float): Float {
        val c = value.coerceIn(0f, 1f)
        return if (c <= 0.04045f) c / 12.92f else ((c + 0.055f) / 1.055f).pow(2.4f)
    }

    fun linearToSrgb(value: Float): Float {
        val c = value.coerceIn(0f, 1f)
        return if (c <= 0.0031308f) c * 12.92f else 1.055f * c.pow(1f / 2.4f) - 0.055f
    }
}
