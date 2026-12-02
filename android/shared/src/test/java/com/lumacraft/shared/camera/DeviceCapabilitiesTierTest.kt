package com.lumacraft.shared.camera

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

class DeviceCapabilitiesTierTest {

    @Test
    fun `FULL 加 GLES3 加大内存为 A 档`() {
        val caps = caps(CameraHardwareLevel.FULL, gles = 3, memoryMb = 512)
        assertEquals(HardwareTier.A, caps.tier)
    }

    @Test
    fun `LEVEL_3 加 GLES3 加大内存为 A 档`() {
        val caps = caps(CameraHardwareLevel.LEVEL_3, gles = 3, memoryMb = 384)
        assertEquals(HardwareTier.A, caps.tier)
    }

    @Test
    fun `LIMITED 加 GLES3 为 B 档`() {
        val caps = caps(CameraHardwareLevel.LIMITED, gles = 3, memoryMb = 256)
        assertEquals(HardwareTier.B, caps.tier)
    }

    @Test
    fun `FULL 但内存不足为 B 档`() {
        val caps = caps(CameraHardwareLevel.FULL, gles = 3, memoryMb = 383)
        assertEquals(HardwareTier.B, caps.tier)
    }

    @Test
    fun `LEGACY 为 C 档`() {
        val caps = caps(CameraHardwareLevel.LEGACY, gles = 3, memoryMb = 512)
        assertEquals(HardwareTier.C, caps.tier)
    }

    @Test
    fun `无 GLES3 为 C 档`() {
        val caps = caps(CameraHardwareLevel.FULL, gles = 2, memoryMb = 512)
        assertEquals(HardwareTier.C, caps.tier)
    }

    @Test
    fun `未知硬件级别为 C 档`() {
        val caps = caps(CameraHardwareLevel.UNKNOWN, gles = 3, memoryMb = 512)
        assertEquals(HardwareTier.C, caps.tier)
    }

    @Test
    fun `copy 修改能力后档位重新计算`() {
        val original = caps(CameraHardwareLevel.FULL, gles = 3, memoryMb = 512)
        assertEquals(HardwareTier.A, original.tier)
        assertEquals(HardwareTier.B, original.copy(memoryClassMb = 256).tier)
        assertEquals(HardwareTier.C, original.copy(glesMajorVersion = 2).tier)
    }

    @Test
    fun `完整能力时手动参数标志为真`() {
        val caps = caps(
            level = CameraHardwareLevel.FULL,
            gles = 3,
            memoryMb = 512,
            isoRange = 50..3200,
            exposureRange = 1_000L..1_000_000_000L,
            afModes = setOf(AfMode.OFF, AfMode.AUTO, AfMode.CONTINUOUS_PICTURE),
            awbModes = setOf(AwbMode.OFF, AwbMode.AUTO),
            minimumFocus = 10f
        )
        assertTrue(caps.isManualIsoSupported)
        assertTrue(caps.isManualShutterSupported)
        assertTrue(caps.isManualFocusSupported)
        assertTrue(caps.isManualWhiteBalanceSupported)
        assertTrue(caps.isRealtimeLutSupported)
    }

    @Test
    fun `缺失 ISO 范围时不支持手动 ISO`() {
        val caps = caps(CameraHardwareLevel.FULL, isoRange = null)
        assertFalse(caps.isManualIsoSupported)
        assertTrue(caps.isManualShutterSupported)
    }

    @Test
    fun `LEGACY 档位不支持任何手动参数`() {
        val caps = caps(
            level = CameraHardwareLevel.LEGACY,
            gles = 3,
            memoryMb = 512,
            isoRange = 50..3200,
            exposureRange = 1_000L..1_000_000_000L,
            afModes = setOf(AfMode.OFF),
            awbModes = setOf(AwbMode.OFF),
            minimumFocus = 10f
        )
        assertFalse(caps.isManualIsoSupported)
        assertFalse(caps.isManualShutterSupported)
        assertFalse(caps.isManualFocusSupported)
        assertFalse(caps.isManualWhiteBalanceSupported)
    }

    @Test
    fun `缺少 AF_MODE_OFF 时不支持手动对焦`() {
        val caps = caps(
            level = CameraHardwareLevel.FULL,
            afModes = setOf(AfMode.AUTO, AfMode.CONTINUOUS_PICTURE),
            minimumFocus = 10f
        )
        assertFalse(caps.isManualFocusSupported)
    }

    @Test
    fun `档位决定实时 LUT 尺寸与预览建议`() {
        val a = caps(CameraHardwareLevel.FULL, gles = 3, memoryMb = 512)
        assertEquals(64, a.maxRealtimeLutSize)
        assertEquals(1920, a.recommendedPreviewLongSide)

        val b = caps(CameraHardwareLevel.LIMITED, gles = 3, memoryMb = 256)
        assertEquals(33, b.maxRealtimeLutSize)
        assertEquals(1920, b.recommendedPreviewLongSide)

        val c = caps(CameraHardwareLevel.LEGACY, gles = 3, memoryMb = 512)
        assertEquals(0, c.maxRealtimeLutSize)
        assertEquals(1280, c.recommendedPreviewLongSide)
        assertFalse(c.isRealtimeLutSupported)
    }

    @Test
    fun `selectPreviewSize 优先 16比9 且在建议长边内`() {
        val sizes = listOf(
            PreviewSize(1920, 1080),
            PreviewSize(1280, 720),
            PreviewSize(3840, 2160),
            PreviewSize(640, 480)
        )
        val b = caps(CameraHardwareLevel.LIMITED, gles = 3, previewSizes = sizes)
        assertEquals(PreviewSize(1920, 1080), b.selectPreviewSize())

        val c = caps(CameraHardwareLevel.LEGACY, gles = 3, previewSizes = sizes)
        assertEquals(PreviewSize(1280, 720), c.selectPreviewSize())
    }

    @Test
    fun `没有符合长边限制的尺寸时退化为最小尺寸`() {
        val caps = caps(
            CameraHardwareLevel.LEGACY,
            gles = 2,
            previewSizes = listOf(PreviewSize(3840, 2160), PreviewSize(2560, 1440))
        )
        assertEquals(2560, caps.selectPreviewSize()?.width)
    }

    @Test
    fun `视频与 RAW 标志来自能力集合`() {
        val caps = caps(
            CameraHardwareLevel.FULL,
            videoQualities = setOf(VideoQuality.FHD_1080P, VideoQuality.UHD_4K),
            raw = true
        )
        assertTrue(caps.is4kVideoSupported)
        assertTrue(caps.is1080pVideoSupported)
        assertTrue(caps.isRawSupported)

        val noVideo = caps(CameraHardwareLevel.FULL, videoQualities = emptySet(), raw = false)
        assertFalse(noVideo.is4kVideoSupported)
        assertFalse(noVideo.isRawSupported)
    }

    @Test
    fun `非法预览尺寸在构造时被拒绝`() {
        assertThrows(IllegalArgumentException::class.java) { PreviewSize(0, 1080) }
        assertThrows(IllegalArgumentException::class.java) { PreviewSize(1920, -1) }
    }

    private fun caps(
        level: CameraHardwareLevel,
        gles: Int = 3,
        memoryMb: Int = 512,
        isoRange: IntRange? = 50..3200,
        exposureRange: LongRange? = 1_000L..1_000_000_000L,
        afModes: Set<AfMode> = setOf(AfMode.OFF, AfMode.AUTO),
        awbModes: Set<AwbMode> = setOf(AwbMode.OFF, AwbMode.AUTO),
        minimumFocus: Float? = 10f,
        previewSizes: List<PreviewSize> = emptyList(),
        videoQualities: Set<VideoQuality> = setOf(VideoQuality.FHD_1080P),
        raw: Boolean = false
    ): DeviceCapabilities = DeviceCapabilities(
        cameraId = "0",
        hardwareLevel = level,
        isoRange = isoRange,
        exposureTimeRangeNs = exposureRange,
        afModes = afModes,
        awbModes = awbModes,
        minimumFocusDistanceDiopters = minimumFocus,
        previewSizes = previewSizes,
        videoQualities = videoQualities,
        supportsRawCapture = raw,
        glesMajorVersion = gles,
        memoryClassMb = memoryMb,
        cameraCount = 2
    )
}
