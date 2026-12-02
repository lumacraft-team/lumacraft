package com.lumacraft.camera

import android.hardware.camera2.CameraMetadata
import com.lumacraft.shared.camera.AfMode
import com.lumacraft.shared.camera.AwbMode
import com.lumacraft.shared.camera.CameraHardwareLevel
import com.lumacraft.shared.camera.DeviceCapabilities
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.math.abs

/**
 * 手动参数钳制与滑杆映射的纯 JVM 单元测试。
 * 不依赖相机硬件；DeviceCapabilities / CameraExtras 均为纯 Kotlin 数据。
 */
class ManualControlsTest {

    private fun fullCaps(): DeviceCapabilities = DeviceCapabilities(
        cameraId = "0",
        hardwareLevel = CameraHardwareLevel.FULL,
        isoRange = 100..3200,
        exposureTimeRangeNs = 100_000L..1_000_000_000L,
        afModes = setOf(AfMode.OFF, AfMode.AUTO, AfMode.CONTINUOUS_PICTURE),
        awbModes = setOf(AwbMode.OFF, AwbMode.AUTO),
        minimumFocusDistanceDiopters = 10f,
        glesMajorVersion = 3,
        memoryClassMb = 512
    )

    private fun extras(): CameraExtras = CameraExtras(
        exposureCompensationRange = -3..3,
        exposureCompensationStep = 0.5f,
        antiBandingModes = listOf(0, 1, 2),
        videoStabilizationModes = listOf(0, 1),
        photoSizes = emptyList()
    )

    @Test
    fun fullDeviceSupportsAllManualControlsAndClampsValues() {
        val input = ManualSettings(
            exposureManual = true,
            iso = 999_999,
            shutterNs = 1L,
            wbManual = true,
            wbKelvin = 12_000,
            focusManual = true,
            focusPosition = 2f,
            evIndex = 9,
            antiBandingMode = 1,
            videoStabilizationMode = 1
        )
        val result = input.clampTo(fullCaps(), extras())
        val s = result.settings
        assertTrue(s.exposureManual)
        assertEquals(3200, s.iso)
        assertEquals(100_000L, s.shutterNs)
        assertTrue(s.wbManual)
        assertEquals(10_000, s.wbKelvin)
        assertTrue(s.focusManual)
        assertEquals(1f, s.focusPosition, 0.0001f)
        assertEquals(3, s.evIndex)
        assertEquals(1, s.antiBandingMode)
        assertEquals(1, s.videoStabilizationMode)
        assertTrue(result.limitations.contains(ManualLimitation.ISO_CLAMPED))
        assertTrue(result.limitations.contains(ManualLimitation.SHUTTER_CLAMPED))
        assertTrue(result.limitations.contains(ManualLimitation.WB_CLAMPED))
        assertTrue(result.limitations.contains(ManualLimitation.EV_CLAMPED))
        assertTrue(result.limitations.contains(ManualLimitation.FOCUS_CLAMPED))
    }

    @Test
    fun legacyDeviceDisablesManualModesWithReasons() {
        val caps = DeviceCapabilities(
            cameraId = "0",
            hardwareLevel = CameraHardwareLevel.LEGACY,
            isoRange = 100..1600,
            exposureTimeRangeNs = 100_000L..500_000_000L,
            afModes = setOf(AfMode.AUTO),
            awbModes = setOf(AwbMode.AUTO),
            glesMajorVersion = 2
        )
        val result = ManualSettings(
            exposureManual = true,
            wbManual = true,
            focusManual = true
        ).clampTo(caps, CameraExtras())
        assertFalse(result.settings.exposureManual)
        assertFalse(result.settings.wbManual)
        assertFalse(result.settings.focusManual)
        assertTrue(result.limitations.contains(ManualLimitation.EXPOSURE_UNSUPPORTED))
        assertTrue(result.limitations.contains(ManualLimitation.WB_UNSUPPORTED))
        assertTrue(result.limitations.contains(ManualLimitation.FOCUS_UNSUPPORTED))
    }

    @Test
    fun manualBlockedFallsBackToAuto() {
        val result = ManualSettings(
            exposureManual = true,
            wbManual = true,
            focusManual = true,
            iso = 800,
            shutterNs = 16_666_667L,
            wbKelvin = 5200,
            focusPosition = 0.4f
        ).clampTo(fullCaps(), extras(), manualBlocked = true)
        assertFalse(result.settings.exposureManual)
        assertFalse(result.settings.wbManual)
        assertFalse(result.settings.focusManual)
        assertTrue(result.limitations.contains(ManualLimitation.MANUAL_BLOCKED))
    }

    @Test
    fun whiteBalanceGainsStayFiniteAndPositive() {
        for (kelvin in intArrayOf(2000, 3200, 5200, 6500, 9000, 10000)) {
            val gains = WhiteBalanceApproximation.gainsForKelvin(kelvin)
            assertTrue(gains.red.isFinite() && gains.red > 0f)
            assertTrue(gains.blue.isFinite() && gains.blue > 0f)
        }
        // 低色温应比高色温更偏红（近似换算的合理方向）。
        val warm = WhiteBalanceApproximation.gainsForKelvin(3000)
        val cold = WhiteBalanceApproximation.gainsForKelvin(9000)
        assertTrue(warm.red > cold.red)
        assertTrue(warm.blue < cold.blue)
    }

    @Test
    fun logarithmicSliderMappingRoundTripsWithinRange() {
        val minIso = 100
        val maxIso = 3200
        for (normalized in floatArrayOf(0f, 0.25f, 0.5f, 0.75f, 1f)) {
            val iso = normalizedToInt(normalized, minIso, maxIso)
            val back = intToNormalized(iso, minIso, maxIso)
            assertTrue(iso in minIso..maxIso)
            assertTrue(abs(back - normalized) <= 0.05f)
        }
        assertEquals(minIso, normalizedToInt(0f, minIso, maxIso))
        assertEquals(maxIso, normalizedToInt(1f, minIso, maxIso))
        assertEquals(0f, intToNormalized(minIso, minIso, maxIso), 0.0001f)
        assertEquals(1f, intToNormalized(maxIso, minIso, maxIso), 0.0001f)
    }

    @Test
    fun unsupportedAntiBandingAndStabilizationModesAreDropped() {
        val limitedExtras = CameraExtras(
            antiBandingModes = listOf(
                CameraMetadata.CONTROL_AE_ANTIBANDING_MODE_OFF,
                CameraMetadata.CONTROL_AE_ANTIBANDING_MODE_AUTO
            ),
            videoStabilizationModes = emptyList()
        )
        val result = ManualSettings(
            antiBandingMode = CameraMetadata.CONTROL_AE_ANTIBANDING_MODE_50HZ,
            videoStabilizationMode = CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_ON
        ).clampTo(fullCaps(), limitedExtras)
        // 能力列表不支持的模式必须丢弃，不能把无效键下发给 Camera2。
        assertNull(result.settings.antiBandingMode)
        assertNull(result.settings.videoStabilizationMode)
    }

    @Test
    fun shutterFormattingHandlesSlowAndFastSpeeds() {
        assertEquals("1/60 s", formatShutterNs(16_666_667L))
        assertEquals("1.0s", formatShutterNs(1_000_000_000L))
        assertEquals("—", formatShutterNs(0L))
    }

    @Test
    fun photoAspectMatchingAcceptsStandardRatiosAndRejectsOthers() {
        assertTrue(matchesPhotoAspect(4000, 3000, 4f / 3f))
        assertTrue(matchesPhotoAspect(4032, 3024, 4f / 3f))
        assertTrue(matchesPhotoAspect(4000, 2250, 16f / 9f))
        assertTrue(matchesPhotoAspect(3840, 2160, 16f / 9f))
        assertTrue(matchesPhotoAspect(3000, 3000, 1f))
        assertTrue(matchesPhotoAspect(3000, 2000, 3f / 2f))

        assertFalse(matchesPhotoAspect(4000, 3000, 16f / 9f))
        assertFalse(matchesPhotoAspect(3000, 2000, 16f / 9f))
        assertFalse(matchesPhotoAspect(3000, 3000, 4f / 3f))
        assertFalse(matchesPhotoAspect(0, 3000, 4f / 3f))
        assertFalse(matchesPhotoAspect(4000, 3000, 0f))
    }
}
