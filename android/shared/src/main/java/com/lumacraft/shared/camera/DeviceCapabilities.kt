package com.lumacraft.shared.camera

import kotlin.math.abs

/** 硬件档位：A 旗舰、B 主流、C 低端。 */
enum class HardwareTier { A, B, C }

/** Camera2 硬件支持级别。 */
enum class CameraHardwareLevel { LEGACY, LIMITED, FULL, LEVEL_3, UNKNOWN }

/** 相机自动对焦模式（仅保留产品需要的子集）。 */
enum class AfMode { OFF, AUTO, MACRO, CONTINUOUS_VIDEO, CONTINUOUS_PICTURE, EDOF }

/** 白平衡模式。 */
enum class AwbMode {
    OFF,
    AUTO,
    INCANDESCENT,
    FLUORESCENT,
    WARM_FLUORESCENT,
    DAYLIGHT,
    CLOUDY,
    TWILIGHT,
    SHADE
}

/** 视频能力。 */
enum class VideoQuality { FHD_1080P, UHD_4K }

/** 预览尺寸。构造时校验正数，避免把 CameraCharacteristics 的脏数据带进 UI。 */
data class PreviewSize(val width: Int, val height: Int) : Comparable<PreviewSize> {
    init {
        require(width > 0 && height > 0) { "预览尺寸非法：${width}x$height" }
    }

    val pixelCount: Long get() = width.toLong() * height.toLong()
    val longSide: Int get() = maxOf(width, height)
    val shortSide: Int get() = minOf(width, height)
    val aspectRatio: Double get() = longSide.toDouble() / shortSide.toDouble()

    override fun compareTo(other: PreviewSize): Int = pixelCount.compareTo(other.pixelCount)
}

/**
 * 设备相机能力快照 + A/B/C 档位判定。
 *
 * 纯 Kotlin 数据类，不引用 android.hardware.camera2，便于 JVM 单测覆盖档位策略。
 * 真正的 CameraCharacteristics 读取在 [CameraCapabilitySource]。
 *
 * 档位规则（与架构文档一致）：
 * - A：FULL/LEVEL_3 + GLES 3.x + 大内存（≥384MB heap class）；
 * - B：FULL/LIMITED/LEVEL_3 + GLES 3.x（内存不足也归 B）；
 * - C：LEGACY、未知级别或无 GLES 3。
 */
data class DeviceCapabilities(
    val cameraId: String = "",
    val hardwareLevel: CameraHardwareLevel = CameraHardwareLevel.UNKNOWN,
    val isoRange: IntRange? = null,
    val exposureTimeRangeNs: LongRange? = null,
    val afModes: Set<AfMode> = emptySet(),
    val awbModes: Set<AwbMode> = emptySet(),
    val minimumFocusDistanceDiopters: Float? = null,
    val previewSizes: List<PreviewSize> = emptyList(),
    val videoQualities: Set<VideoQuality> = emptySet(),
    val supportsRawCapture: Boolean = false,
    val glesMajorVersion: Int = 0,
    val memoryClassMb: Int = 0,
    val cameraCount: Int = 0,
    /**
     * HDR/夜景扩展能力由相机模块通过 CameraX ExtensionManager 探测后回填；
     * shared 不引入 CameraX，默认 false。
     * TODO：在 app-camera 中探测 ExtensionManager.isExtensionAvailable(HDR/NIGHT) 并覆盖此值。
     */
    val supportsHdrExtension: Boolean = false
) {

    /** 档位在构造时计算；copy() 修改能力字段后会重新计算。 */
    val tier: HardwareTier = computeTier(hardwareLevel, glesMajorVersion, memoryClassMb)

    private val isLimitedOrBetter: Boolean
        get() = hardwareLevel == CameraHardwareLevel.LIMITED ||
            hardwareLevel == CameraHardwareLevel.FULL ||
            hardwareLevel == CameraHardwareLevel.LEVEL_3

    private val hasUsableIsoRange: Boolean
        get() = isoRange?.let { it.first >= 0 && it.last > it.first } == true

    private val hasUsableExposureRange: Boolean
        get() = exposureTimeRangeNs?.let { it.first >= 0L && it.last > it.first && it.last > 0L } == true

    val isManualIsoSupported: Boolean get() = isLimitedOrBetter && hasUsableIsoRange

    val isManualShutterSupported: Boolean get() = isLimitedOrBetter && hasUsableExposureRange

    /** 手动对焦需要 AF_MODE_OFF 且镜头支持焦距设置（最小焦距 > 0）。 */
    val isManualFocusSupported: Boolean
        get() = isLimitedOrBetter &&
            (minimumFocusDistanceDiopters ?: 0f) > 0f &&
            afModes.contains(AfMode.OFF)

    val isManualWhiteBalanceSupported: Boolean
        get() = isLimitedOrBetter && awbModes.contains(AwbMode.OFF)

    val isRawSupported: Boolean get() = supportsRawCapture

    /**
     * 实时 LUT 是否可用。C 档按架构约定关闭实时 LUT（即使 GPU 支持 GLES 3），
     * 统一改为拍摄后 CPU 应用，避免低端机预览掉帧。
     */
    val isRealtimeLutSupported: Boolean
        get() = tier != HardwareTier.C && glesMajorVersion >= 3

    /** 实时 LUT 最大网格；0 表示不支持实时，仅拍摄后 CPU 应用。 */
    val maxRealtimeLutSize: Int
        get() = when (tier) {
            HardwareTier.A -> 64
            HardwareTier.B -> 33
            HardwareTier.C -> 0
        }

    /** 建议预览长边：A/B 1080p，C 720p；实际尺寸还需在设备支持列表中选择。 */
    val recommendedPreviewLongSide: Int
        get() = when (tier) {
            HardwareTier.A -> 1920
            HardwareTier.B -> 1920
            HardwareTier.C -> 1280
        }

    val is4kVideoSupported: Boolean get() = videoQualities.contains(VideoQuality.UHD_4K)

    val isHdrSupported: Boolean get() = supportsHdrExtension

    val is1080pVideoSupported: Boolean get() = videoQualities.contains(VideoQuality.FHD_1080P)

    /**
     * 在设备上报的预览尺寸中选择一个：优先 16:9，其次像素数最大；
     * 若没有不超过建议长边的尺寸，退而选择最小尺寸，保证低端设备也能出图。
     */
    fun selectPreviewSize(): PreviewSize? {
        if (previewSizes.isEmpty()) return null
        val capped = previewSizes.filter { it.longSide <= recommendedPreviewLongSide }
        val pool = if (capped.isNotEmpty()) {
            capped
        } else {
            listOfNotNull(previewSizes.minByOrNull { it.pixelCount })
        }
        if (pool.isEmpty()) return null
        return pool.sortedWith(
            compareBy<PreviewSize> { if (it.isSixteenByNine()) 0 else 1 }
                .thenByDescending { it.pixelCount }
        ).firstOrNull()
    }

    private fun PreviewSize.isSixteenByNine(): Boolean =
        abs(aspectRatio - 16.0 / 9.0) <= 0.08

    companion object {
        /** 大内存判定：memoryClass ≥ 384MB（典型旗舰为 512MB+）。 */
        const val LARGE_MEMORY_CLASS_MB = 384

        fun computeTier(
            hardwareLevel: CameraHardwareLevel,
            glesMajorVersion: Int,
            memoryClassMb: Int
        ): HardwareTier {
            val hasGles3 = glesMajorVersion >= 3
            val hasLargeMemory = memoryClassMb >= LARGE_MEMORY_CLASS_MB
            val isFullOrLevel3 = hardwareLevel == CameraHardwareLevel.FULL ||
                hardwareLevel == CameraHardwareLevel.LEVEL_3
            return when {
                isFullOrLevel3 && hasGles3 && hasLargeMemory -> HardwareTier.A
                (isFullOrLevel3 || hardwareLevel == CameraHardwareLevel.LIMITED) && hasGles3 ->
                    HardwareTier.B
                else -> HardwareTier.C
            }
        }
    }
}
