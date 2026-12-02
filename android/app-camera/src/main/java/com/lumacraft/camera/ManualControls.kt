package com.lumacraft.camera

import android.content.Context
import android.graphics.ImageFormat
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CameraMetadata
import android.util.Log
import com.lumacraft.shared.camera.DeviceCapabilities
import com.lumacraft.shared.camera.PreviewSize
import java.util.Locale
import kotlin.math.ln
import kotlin.math.pow
import kotlin.math.roundToInt
import kotlin.math.roundToLong

/**
 * 相机模块额外能力：DeviceCapabilities 未覆盖、但对专业面板必需的 CameraCharacteristics 字段。
 * 所有读取均容错，缺失时返回空/默认值，绝不因个别 OEM 缺字段导致启动失败。
 */
data class CameraExtras(
    val exposureCompensationRange: IntRange? = null,
    val exposureCompensationStep: Float = 0f,
    val antiBandingModes: List<Int> = emptyList(),
    val videoStabilizationModes: List<Int> = emptyList(),
    val apertures: List<Float> = emptyList(),
    val focalLengthsMm: List<Float> = emptyList(),
    val photoSizes: List<PreviewSize> = emptyList()
) {
    val hasAntiBandingChoice: Boolean get() = antiBandingModes.size > 1
    val supportsVideoStabilization: Boolean
        get() = videoStabilizationModes.contains(
            CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_ON
        )
}

/** 读取 [CameraExtras]；只做能力探测，不打开相机。 */
object CameraExtrasSource {

    private const val TAG = "CameraExtrasSource"

    fun read(context: Context, cameraId: String?): CameraExtras {
        return try {
            val manager = context.getSystemService(Context.CAMERA_SERVICE) as? CameraManager
                ?: return CameraExtras()
            val id = cameraId?.takeIf { it.isNotBlank() }
                ?: manager.cameraIdList.firstOrNull()
                ?: return CameraExtras()
            val characteristics = manager.getCameraCharacteristics(id)

            val evRange = characteristics.get(CameraCharacteristics.CONTROL_AE_COMPENSATION_RANGE)
                ?.let { IntRange(it.lower, it.upper) }
                ?.takeIf { it.first <= it.last }
            val evStep = characteristics.get(CameraCharacteristics.CONTROL_AE_COMPENSATION_STEP)
                ?.let { runCatching { it.toFloat() }.getOrNull() }
                ?.takeIf { it.isFinite() && it > 0f } ?: 0f

            val antiBanding = characteristics
                .get(CameraCharacteristics.CONTROL_AE_AVAILABLE_ANTIBANDING_MODES)
                ?.toList() ?: emptyList()
            val stabilization = characteristics
                .get(CameraCharacteristics.CONTROL_AVAILABLE_VIDEO_STABILIZATION_MODES)
                ?.toList() ?: emptyList()

            val apertures = characteristics.get(CameraCharacteristics.LENS_INFO_AVAILABLE_APERTURES)
                ?.asSequence()?.filter { it.isFinite() && it > 0f }?.toList() ?: emptyList()
            val focalLengths = characteristics
                .get(CameraCharacteristics.LENS_INFO_AVAILABLE_FOCAL_LENGTHS)
                ?.asSequence()?.filter { it.isFinite() && it > 0f }?.toList() ?: emptyList()

            CameraExtras(
                exposureCompensationRange = evRange,
                exposureCompensationStep = evStep,
                antiBandingModes = antiBanding,
                videoStabilizationModes = stabilization,
                apertures = apertures,
                focalLengthsMm = focalLengths,
                photoSizes = readPhotoSizes(characteristics)
            )
        } catch (e: Exception) {
            Log.w(TAG, "读取扩展相机能力失败", e)
            CameraExtras()
        }
    }

    private fun readPhotoSizes(characteristics: CameraCharacteristics): List<PreviewSize> {
        return try {
            val map = characteristics.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP)
                ?: return emptyList()
            val sizes = map.getOutputSizes(ImageFormat.JPEG) ?: return emptyList()
            sizes.asSequence()
                .filter { it.width in 1..8192 && it.height in 1..8192 }
                .map { PreviewSize(it.width, it.height) }
                .distinct()
                .sortedByDescending { it.pixelCount }
                .take(12)
                .toList()
        } catch (e: Exception) {
            emptyList()
        }
    }
}

/**
 * 专业参数的用户意图。数值均保存“真实值”，由 [clampTo] 按当前相机能力钳制；
 * 手动曝光是 ISO + 快门的整体开关：Camera2 只有在 AE 关闭时才会同时接受这两个键。
 */
data class ManualSettings(
    val exposureManual: Boolean = false,
    val iso: Int = 100,
    val shutterNs: Long = 16_666_667L,
    val wbManual: Boolean = false,
    val wbKelvin: Int = 5200,
    val focusManual: Boolean = false,
    /** 0 = 无穷远，1 = 最近对焦距离。 */
    val focusPosition: Float = 0f,
    val evIndex: Int = 0,
    val antiBandingMode: Int? = null,
    val videoStabilizationMode: Int? = null
)

/** 钳制原因：用于 UI 提示“该设备不支持/已自动钳制”。 */
enum class ManualLimitation {
    EXPOSURE_UNSUPPORTED,
    WB_UNSUPPORTED,
    FOCUS_UNSUPPORTED,
    MANUAL_BLOCKED,
    ISO_CLAMPED,
    SHUTTER_CLAMPED,
    WB_CLAMPED,
    EV_CLAMPED,
    FOCUS_CLAMPED
}

data class ManualClampResult(
    val settings: ManualSettings,
    val limitations: List<ManualLimitation>
)

/**
 * 手动参数钳制。纯 Kotlin 逻辑，便于单测与复用；不触碰 Camera2 会话。
 */
fun ManualSettings.clampTo(
    caps: DeviceCapabilities,
    extras: CameraExtras,
    manualBlocked: Boolean = false
): ManualClampResult {
    val limitations = ArrayList<ManualLimitation>(4)
    val isoRange = caps.isoRange
    val shutterRange = caps.exposureTimeRangeNs
    val exposureSupported = caps.isManualIsoSupported && caps.isManualShutterSupported

    var exposure = exposureManual
    if (exposure && !exposureSupported) {
        exposure = false
        limitations.add(ManualLimitation.EXPOSURE_UNSUPPORTED)
    }
    if (manualBlocked && (exposure || wbManual || focusManual)) {
        exposure = false
        limitations.add(ManualLimitation.MANUAL_BLOCKED)
    }

    val defaultIso = isoRange?.let { it.first.coerceAtLeast(1) } ?: 100
    val safeIso = if (isoRange != null) {
        iso.coerceIn(isoRange.first, isoRange.last)
    } else {
        defaultIso
    }
    if (exposure && safeIso != iso) limitations.add(ManualLimitation.ISO_CLAMPED)

    val defaultShutter = shutterRange?.let {
        (1_000_000_000L / 60L).coerceIn(it.first.coerceAtLeast(1L), it.last)
    } ?: 16_666_667L
    val safeShutter = if (shutterRange != null) {
        shutterNs.coerceIn(shutterRange.first.coerceAtLeast(1L), shutterRange.last)
    } else {
        defaultShutter
    }
    if (exposure && safeShutter != shutterNs) limitations.add(ManualLimitation.SHUTTER_CLAMPED)

    var wb = wbManual
    if (wb && !caps.isManualWhiteBalanceSupported) {
        wb = false
        limitations.add(ManualLimitation.WB_UNSUPPORTED)
    }
    if (manualBlocked) wb = false
    val safeKelvin = wbKelvin.coerceIn(2000, 10000)
    if (wb && safeKelvin != wbKelvin) limitations.add(ManualLimitation.WB_CLAMPED)

    val maxFocusDiopters = caps.minimumFocusDistanceDiopters?.takeIf { it.isFinite() && it > 0f } ?: 0f
    val focusSupported = caps.isManualFocusSupported && maxFocusDiopters > 0f
    var focus = focusManual
    if (focus && !focusSupported) {
        focus = false
        limitations.add(ManualLimitation.FOCUS_UNSUPPORTED)
    }
    if (manualBlocked) focus = false
    val safeFocusPosition = focusPosition.coerceIn(0f, 1f)
    if (focus && safeFocusPosition != focusPosition) limitations.add(ManualLimitation.FOCUS_CLAMPED)

    val evRange = extras.exposureCompensationRange
    val safeEv = evRange?.let { evIndex.coerceIn(it.first, it.last) } ?: 0
    if (evRange != null && safeEv != evIndex) limitations.add(ManualLimitation.EV_CLAMPED)

    val safeAntiBanding = antiBandingMode?.takeIf { extras.antiBandingModes.contains(it) }
    val safeStabilization = videoStabilizationMode?.takeIf {
        extras.videoStabilizationModes.contains(it)
    }

    return ManualClampResult(
        settings = copy(
            exposureManual = exposure,
            iso = safeIso,
            shutterNs = safeShutter,
            wbManual = wb,
            wbKelvin = safeKelvin,
            focusManual = focus,
            focusPosition = safeFocusPosition,
            evIndex = safeEv,
            antiBandingMode = safeAntiBanding,
            videoStabilizationMode = safeStabilization
        ),
        limitations = limitations
    )
}

/**
 * 一次相机能力就绪后交给 UI 的完整报告。
 * 所有滑杆范围都从这里取，避免 UI 直接读 CameraCharacteristics。
 */
data class ManualCapabilityReport(
    val settings: ManualSettings,
    val caps: DeviceCapabilities,
    val extras: CameraExtras,
    val exposureSupported: Boolean,
    val wbSupported: Boolean,
    val focusSupported: Boolean,
    val isoRange: IntRange?,
    val shutterRangeNs: LongRange?,
    val evIndexRange: IntRange?,
    val evStep: Float,
    val maxFocusDiopters: Float,
    val antiBandingModes: List<Int>,
    val stabilizationModes: List<Int>,
    val limitations: List<ManualLimitation>
) {
    val stabilizationSupported: Boolean
        get() = stabilizationModes.contains(CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_ON)
}

fun buildManualReport(
    caps: DeviceCapabilities,
    extras: CameraExtras,
    settings: ManualSettings,
    manualBlocked: Boolean
): ManualCapabilityReport {
    val clamp = settings.clampTo(caps, extras, manualBlocked)
    return ManualCapabilityReport(
        settings = clamp.settings,
        caps = caps,
        extras = extras,
        exposureSupported = caps.isManualIsoSupported && caps.isManualShutterSupported,
        wbSupported = caps.isManualWhiteBalanceSupported,
        focusSupported = caps.isManualFocusSupported &&
            (caps.minimumFocusDistanceDiopters ?: 0f) > 0f,
        isoRange = caps.isoRange,
        shutterRangeNs = caps.exposureTimeRangeNs,
        evIndexRange = extras.exposureCompensationRange,
        evStep = extras.exposureCompensationStep,
        maxFocusDiopters = caps.minimumFocusDistanceDiopters ?: 0f,
        antiBandingModes = extras.antiBandingModes,
        stabilizationModes = extras.videoStabilizationModes,
        limitations = clamp.limitations
    )
}

/**
 * 近似 Kelvin → RGGB 增益换算（绿通道归一化为 1）。
 *
 * 注意：这是基于色温黑体轨迹的数学近似，未按具体传感器/镜头标定，真机偏色属已知限制；
 * 仅用于 CONTROL_AWB_MODE_OFF 时的近似手动白平衡，不能宣称达到厂商白平衡精度。
 */
data class WhiteBalanceGains(val red: Float, val blue: Float)

object WhiteBalanceApproximation {

    fun gainsForKelvin(kelvin: Int): WhiteBalanceGains {
        val temp = kelvin.coerceIn(2000, 10000) / 100.0
        val red = if (temp <= 66.0) {
            255.0
        } else {
            329.698727446 * (temp - 60.0).pow(-0.1332047592)
        }
        val green = if (temp <= 66.0) {
            99.4708025861 * ln(temp) - 161.1195681661
        } else {
            288.1221695283 * (temp - 60.0).pow(-0.0755148492)
        }
        val blue = when {
            temp >= 66.0 -> 255.0
            temp <= 19.0 -> 0.0
            else -> 138.5177312231 * ln(temp - 10.0) - 305.0447927307
        }
        val safeGreen = green.coerceIn(1.0, 255.0)
        val r = (red.coerceIn(0.0, 255.0) / safeGreen).toFloat().coerceIn(0.2f, 5f)
        val b = (blue.coerceIn(0.0, 255.0) / safeGreen).toFloat().coerceIn(0.2f, 5f)
        return WhiteBalanceGains(red = r, blue = b)
    }
}

// ---------------------------------------------------------------------------
// 滑杆映射：ISO/快门跨数量级，使用对数映射；其余线性。
// ---------------------------------------------------------------------------

fun normalizedToInt(value: Float, min: Int, max: Int): Int {
    if (max <= min) return min
    val v = value.coerceIn(0f, 1f)
    if (min > 0) {
        val result = (min.toDouble() * (max.toDouble() / min.toDouble()).pow(v.toDouble()))
        return result.roundToInt().coerceIn(min, max)
    }
    return (min + (max - min) * v).roundToInt().coerceIn(min, max)
}

fun intToNormalized(value: Int, min: Int, max: Int): Float {
    if (max <= min) return 0f
    if (min > 0) {
        val ratio = (value.coerceIn(min, max).toDouble() / min.toDouble())
        return (ln(ratio) / ln(max.toDouble() / min.toDouble())).toFloat().coerceIn(0f, 1f)
    }
    return ((value - min).toFloat() / (max - min)).coerceIn(0f, 1f)
}

fun normalizedToLong(value: Float, min: Long, max: Long): Long {
    if (max <= min) return min
    val v = value.coerceIn(0f, 1f)
    if (min > 0L) {
        val result = (min.toDouble() * (max.toDouble() / min.toDouble()).pow(v.toDouble()))
        return result.roundToLong().coerceIn(min, max)
    }
    return (min + ((max - min).toDouble() * v).roundToLong()).coerceIn(min, max)
}

fun longToNormalized(value: Long, min: Long, max: Long): Float {
    if (max <= min) return 0f
    if (min > 0L) {
        val ratio = (value.coerceIn(min, max).toDouble() / min.toDouble())
        return (ln(ratio) / ln(max.toDouble() / min.toDouble())).toFloat().coerceIn(0f, 1f)
    }
    return ((value - min).toFloat() / (max - min)).coerceIn(0f, 1f)
}

/** 快门显示：>=1 秒用 1.2s，低于 1 秒用 1/125 s。 */
fun formatShutterNs(ns: Long): String {
    if (ns <= 0L) return "—"
    if (ns >= 1_000_000_000L) {
        return String.format(Locale.US, "%.1fs", ns / 1_000_000_000.0)
    }
    val denominator = (1_000_000_000.0 / ns.toDouble()).roundToInt().coerceAtLeast(1)
    return "1/$denominator s"
}

/**
 * 判断 JPEG 尺寸是否匹配目标拍摄比例。
 *
 * 设备上报的 4:3/16:9 尺寸并不总是精确比值（例如 4032×3024），
 * 因此使用 3.5% 相对容差；容差过大会把 3:2 与 16:9 混在一起，故不放大。
 */
fun matchesPhotoAspect(width: Int, height: Int, ratio: Float): Boolean {
    if (width <= 0 || height <= 0 || !ratio.isFinite() || ratio <= 0f) return false
    val actual = width.toFloat() / height
    return kotlin.math.abs(actual - ratio) <= ratio * 0.035f
}
