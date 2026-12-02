package com.lumacraft.shared.camera

import android.app.ActivityManager
import android.content.Context
import android.graphics.ImageFormat
import android.graphics.SurfaceTexture
import android.hardware.camera2.CameraAccessException
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraManager
import android.hardware.camera2.params.StreamConfigurationMap
import android.media.MediaRecorder
import android.util.Log

/**
 * 从 CameraCharacteristics / ActivityManager 读取硬件能力，任何字段缺失都返回默认值/空集合，
 * 不假设所有设备都实现了完整的 Camera2 能力集。
 *
 * 只做能力探测，不打开相机；调用方应在后台线程执行（CameraManager 调用可能耗时）。
 */
object CameraCapabilitySource {

    private const val TAG = "CameraCapabilitySource"
    private const val MAX_PREVIEW_SIZES = 64

    /**
     * 读取主相机（优先后摄）的能力。无相机、权限被拒或厂商实现异常时返回 null。
     *
     * @param preferredCameraId 指定 cameraId（例如多摄切换），不存在时回退后摄/首个相机。
     */
    fun read(context: Context, preferredCameraId: String? = null): DeviceCapabilities? {
        return try {
            val manager = context.getSystemService(Context.CAMERA_SERVICE) as? CameraManager
                ?: return null
            val cameraIds = manager.cameraIdList
            if (cameraIds.isEmpty()) return null
            val cameraId = selectCameraId(manager, cameraIds, preferredCameraId)
                ?: return null
            val characteristics = manager.getCameraCharacteristics(cameraId)
            buildCapabilities(context, cameraId, cameraIds.size, characteristics)
        } catch (e: CameraAccessException) {
            Log.w(TAG, "读取相机能力失败（CameraAccessException）", e)
            null
        } catch (e: SecurityException) {
            Log.w(TAG, "读取相机能力失败（无权限）", e)
            null
        } catch (e: Exception) {
            Log.w(TAG, "读取相机能力失败", e)
            null
        }
    }

    /** 列出所有 cameraId，用于多摄切换；异常时返回空列表。 */
    fun availableCameraIds(context: Context): List<String> {
        return try {
            val manager = context.getSystemService(Context.CAMERA_SERVICE) as? CameraManager
                ?: return emptyList()
            manager.cameraIdList.toList()
        } catch (e: Exception) {
            Log.w(TAG, "枚举相机失败", e)
            emptyList()
        }
    }

    private fun buildCapabilities(
        context: Context,
        cameraId: String,
        cameraCount: Int,
        characteristics: CameraCharacteristics
    ): DeviceCapabilities {
        val hardwareLevel = mapHardwareLevel(
            characteristics.get(CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL)
        )

        val isoRange = try {
            characteristics.get(CameraCharacteristics.SENSOR_INFO_SENSITIVITY_RANGE)?.let { range ->
                val lower = range.lower
                val upper = range.upper
                if (lower >= 0 && upper > lower) IntRange(lower, upper) else null
            }
        } catch (e: Exception) {
            null
        }

        val exposureRange = try {
            characteristics.get(CameraCharacteristics.SENSOR_INFO_EXPOSURE_TIME_RANGE)?.let { range ->
                val lower = range.lower
                val upper = range.upper
                if (lower >= 0L && upper > lower && upper > 0L) {
                    LongRange(lower, upper)
                } else {
                    null
                }
            }
        } catch (e: Exception) {
            null
        }

        val afModes = readAfModes(characteristics)
        val awbModes = readAwbModes(characteristics)

        val minimumFocusDistance = try {
            characteristics.get(CameraCharacteristics.LENS_INFO_MINIMUM_FOCUS_DISTANCE)
                ?.takeIf { it.isFinite() && it > 0f }
        } catch (e: Exception) {
            null
        }

        val streamMap = try {
            characteristics.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP)
        } catch (e: Exception) {
            null
        }

        return DeviceCapabilities(
            cameraId = cameraId,
            hardwareLevel = hardwareLevel,
            isoRange = isoRange,
            exposureTimeRangeNs = exposureRange,
            afModes = afModes,
            awbModes = awbModes,
            minimumFocusDistanceDiopters = minimumFocusDistance,
            previewSizes = readPreviewSizes(streamMap),
            videoQualities = readVideoQualities(streamMap),
            supportsRawCapture = readRawSupport(characteristics),
            glesMajorVersion = readGlesMajorVersion(context),
            memoryClassMb = readMemoryClassMb(context),
            cameraCount = cameraCount,
            // TODO：HDR/夜景需要 CameraX ExtensionManager（在 app-camera 中探测），此处保持未知。
            supportsHdrExtension = false
        )
    }

    private fun selectCameraId(
        manager: CameraManager,
        cameraIds: Array<String>,
        preferredCameraId: String?
    ): String? {
        if (preferredCameraId != null && cameraIds.contains(preferredCameraId)) {
            return preferredCameraId
        }
        for (cameraId in cameraIds) {
            try {
                val facing = manager.getCameraCharacteristics(cameraId)
                    .get(CameraCharacteristics.LENS_FACING)
                if (facing == CameraCharacteristics.LENS_FACING_BACK) return cameraId
            } catch (e: Exception) {
                // 单个相机读取失败不影响继续尝试其他 id。
            }
        }
        return cameraIds.firstOrNull()
    }

    private fun mapHardwareLevel(raw: Int?): CameraHardwareLevel = when (raw) {
        CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL_LEGACY -> CameraHardwareLevel.LEGACY
        CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL_LIMITED -> CameraHardwareLevel.LIMITED
        CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL_FULL -> CameraHardwareLevel.FULL
        CameraCharacteristics.INFO_SUPPORTED_HARDWARE_LEVEL_3 -> CameraHardwareLevel.LEVEL_3
        else -> CameraHardwareLevel.UNKNOWN
    }

    private fun readAfModes(characteristics: CameraCharacteristics): Set<AfMode> {
        val modes = try {
            characteristics.get(CameraCharacteristics.CONTROL_AF_AVAILABLE_MODES)
        } catch (e: Exception) {
            null
        } ?: return emptySet()
        val result = HashSet<AfMode>(modes.size)
        for (mode in modes) {
            when (mode) {
                CameraCharacteristics.CONTROL_AF_MODE_OFF -> result.add(AfMode.OFF)
                CameraCharacteristics.CONTROL_AF_MODE_AUTO -> result.add(AfMode.AUTO)
                CameraCharacteristics.CONTROL_AF_MODE_MACRO -> result.add(AfMode.MACRO)
                CameraCharacteristics.CONTROL_AF_MODE_CONTINUOUS_VIDEO -> result.add(AfMode.CONTINUOUS_VIDEO)
                CameraCharacteristics.CONTROL_AF_MODE_CONTINUOUS_PICTURE ->
                    result.add(AfMode.CONTINUOUS_PICTURE)
                CameraCharacteristics.CONTROL_AF_MODE_EDOF -> result.add(AfMode.EDOF)
            }
        }
        return result
    }

    private fun readAwbModes(characteristics: CameraCharacteristics): Set<AwbMode> {
        val modes = try {
            characteristics.get(CameraCharacteristics.CONTROL_AWB_AVAILABLE_MODES)
        } catch (e: Exception) {
            null
        } ?: return emptySet()
        val result = HashSet<AwbMode>(modes.size)
        for (mode in modes) {
            when (mode) {
                CameraCharacteristics.CONTROL_AWB_MODE_OFF -> result.add(AwbMode.OFF)
                CameraCharacteristics.CONTROL_AWB_MODE_AUTO -> result.add(AwbMode.AUTO)
                CameraCharacteristics.CONTROL_AWB_MODE_INCANDESCENT -> result.add(AwbMode.INCANDESCENT)
                CameraCharacteristics.CONTROL_AWB_MODE_FLUORESCENT -> result.add(AwbMode.FLUORESCENT)
                CameraCharacteristics.CONTROL_AWB_MODE_WARM_FLUORESCENT ->
                    result.add(AwbMode.WARM_FLUORESCENT)
                CameraCharacteristics.CONTROL_AWB_MODE_DAYLIGHT -> result.add(AwbMode.DAYLIGHT)
                CameraCharacteristics.CONTROL_AWB_MODE_CLOUDY_DAYLIGHT -> result.add(AwbMode.CLOUDY)
                CameraCharacteristics.CONTROL_AWB_MODE_TWILIGHT -> result.add(AwbMode.TWILIGHT)
                CameraCharacteristics.CONTROL_AWB_MODE_SHADE -> result.add(AwbMode.SHADE)
            }
        }
        return result
    }

    private fun readPreviewSizes(map: StreamConfigurationMap?): List<PreviewSize> {
        if (map == null) return emptyList()
        val rawSizes = try {
            map.getOutputSizes(SurfaceTexture::class.java)
        } catch (e: Exception) {
            null
        } ?: try {
            // 极少数设备不给 SurfaceTexture 尺寸，退而用 JPEG 尺寸表，保证相机仍有可用预览。
            map.getOutputSizes(ImageFormat.JPEG)
        } catch (e: Exception) {
            null
        } ?: return emptyList()

        return rawSizes.asSequence()
            .filter { it.width in 1..8192 && it.height in 1..8192 }
            .map { PreviewSize(it.width, it.height) }
            .distinct()
            .sortedByDescending { it.pixelCount }
            .take(MAX_PREVIEW_SIZES)
            .toList()
    }

    private fun readVideoQualities(map: StreamConfigurationMap?): Set<VideoQuality> {
        if (map == null) return emptySet()
        val sizes = try {
            map.getOutputSizes(MediaRecorder::class.java)
        } catch (e: Exception) {
            null
        } ?: return emptySet()

        val result = HashSet<VideoQuality>(2)
        for (size in sizes) {
            val longSide = maxOf(size.width, size.height)
            val shortSide = minOf(size.width, size.height)
            if (longSide >= 1920 && shortSide >= 1080) result.add(VideoQuality.FHD_1080P)
            if (longSide >= 3840 && shortSide >= 2160) result.add(VideoQuality.UHD_4K)
        }
        return result
    }

    private fun readRawSupport(characteristics: CameraCharacteristics): Boolean {
        return try {
            val capabilities = characteristics.get(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES)
            capabilities?.contains(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES_RAW) == true
        } catch (e: Exception) {
            false
        }
    }

    private fun readGlesMajorVersion(context: Context): Int {
        return try {
            val activityManager = context.getSystemService(Context.ACTIVITY_SERVICE) as? ActivityManager
            val version = activityManager?.deviceConfigurationInfo?.glEsVersion
            version?.substringBefore('.')?.toIntOrNull()?.coerceIn(0, 5) ?: 0
        } catch (e: Exception) {
            0
        }
    }

    private fun readMemoryClassMb(context: Context): Int {
        return try {
            val activityManager = context.getSystemService(Context.ACTIVITY_SERVICE) as? ActivityManager
            activityManager?.memoryClass?.coerceAtLeast(0) ?: 0
        } catch (e: Exception) {
            0
        }
    }
}
