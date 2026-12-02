package com.lumacraft.camera.capture

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.math.abs

/**
 * 本地自动优化参数链的纯 JVM 单测（不依赖 Android）。
 * 覆盖 docs/photo-auto-optimize.md 第 6 节要求：噪声模型、色调曲线、WB 增益、
 * 锐化强度与畸变映射的方向/恒等性。
 */
class AutoOptimizerProfileTest {

    @Test
    fun noiseModelIncreasesWithIsoAndShutterAndStaysBounded() {
        val iso100 = AutoOptimizerProfile.noiseEstimate(100, 16_666_667L)
        val iso800 = AutoOptimizerProfile.noiseEstimate(800, 16_666_667L)
        val iso3200 = AutoOptimizerProfile.noiseEstimate(3200, 16_666_667L)
        assertTrue(iso800.rawStrength > iso100.rawStrength)
        assertTrue(iso3200.rawStrength > iso800.rawStrength)

        val shortExposure = AutoOptimizerProfile.noiseEstimate(800, 4_000_000L)
        val longExposure = AutoOptimizerProfile.noiseEstimate(800, 33_333_333L)
        assertTrue(longExposure.rawStrength > shortExposure.rawStrength)

        for (iso in intArrayOf(50, 100, 200, 800, 3200, 12800, 102_400)) {
            for (shutter in longArrayOf(
                1_000_000L, 16_666_667L, 33_333_333L, 500_000_000L, 10_000_000_000L
            )) {
                val estimate = AutoOptimizerProfile.noiseEstimate(iso, shutter)
                assertTrue(estimate.sigma8Bit.isFinite() && estimate.sigma8Bit >= 0f)
                assertTrue(estimate.normalizedSigma in 0f..1f)
                assertTrue(estimate.rawStrength in 0f..AutoOptimizerProfile.MAX_DENOISE_STRENGTH)
                assertTrue(estimate.strength in 0f..AutoOptimizerProfile.MAX_DENOISE_STRENGTH)
            }
        }

        // 低 ISO + 慢门：按设计降低降噪强度以保护细节。
        val lowIsoLong = AutoOptimizerProfile.noiseEstimate(100, 66_666_667L)
        val lowIsoNormal = AutoOptimizerProfile.noiseEstimate(100, 16_666_667L)
        assertTrue(lowIsoLong.strength < lowIsoNormal.strength)
    }

    @Test
    fun toneCurveKeepsHighlightsInRangeAndPreservesMidtones() {
        val inputs = floatArrayOf(
            0f, 0.001f, 0.01f, 0.05f, 0.18f, 0.3f, 0.5f, 0.7f, 0.9f, 1f, 2f, 10f
        )
        for (ev in floatArrayOf(-1f, 0f, 1f)) {
            for (highlightCompression in floatArrayOf(0f, 0.5f, 2f, 4f)) {
                var previous = -1f
                for (x in inputs) {
                    val y = AutoOptimizerProfile.toneMapLinear(x, ev, highlightCompression)
                    assertTrue("输出必须归一化：x=$x ev=$ev", y in 0f..1f)
                    assertTrue(
                        "曲线必须单调：x=$x ev=$ev hc=$highlightCompression",
                        y >= previous - 1e-4f
                    )
                    previous = y
                }
            }
        }
        // 中间调（knee 以下）保持线性对比。
        assertEquals(0.18f, AutoOptimizerProfile.toneMapLinear(0.18f, 0f, 0f), 1e-4f)
        assertEquals(0.5f, AutoOptimizerProfile.toneMapLinear(0.5f, 0f, 0f), 1e-4f)
        // 高光越接近 1，压缩系数越大；普通亮度不压缩。
        assertTrue(AutoOptimizerProfile.highlightCompression(1f) > 0f)
        assertEquals(0f, AutoOptimizerProfile.highlightCompression(0.5f), 1e-6f)
    }

    @Test
    fun whiteBalanceGainsCorrectColorCastClampAndProtectSkin() {
        // 偏蓝画面：降低蓝增益、提高红增益。
        val blueCast = AutoOptimizerProfile.grayWorldGains(0.4f, 0.5f, 0.7f, flash = false)
        assertTrue(blueCast.b < 1f)
        assertTrue(blueCast.r > 1f)
        assertEquals(1f, blueCast.g, 0f)

        // 偏暖画面：降低红增益、提高蓝增益。
        val warmCast = AutoOptimizerProfile.grayWorldGains(0.7f, 0.5f, 0.4f, flash = false)
        assertTrue(warmCast.r < 1f)
        assertTrue(warmCast.b > 1f)

        // 极端输入必须钳制在 0.75..1.35。
        val extreme = AutoOptimizerProfile.grayWorldGains(0.001f, 0.5f, 10f, flash = false)
        assertTrue(extreme.r in 0.75f..1.35f)
        assertTrue(extreme.b in 0.75f..1.35f)

        // 闪光场景进一步降低暖色（R）增益，抑制偏黄。
        val moderateWarm = AutoOptimizerProfile.grayWorldGains(0.55f, 0.5f, 0.4f, flash = false)
        val flashWarm = AutoOptimizerProfile.grayWorldGains(0.55f, 0.5f, 0.4f, flash = true)
        assertTrue(flashWarm.r < moderateWarm.r)
        assertTrue(flashWarm.r in 0.75f..1.35f)

        // 肤色保护：增益向 1 收缩 50%。
        val skinAdjusted = AutoOptimizerProfile.skinAdjust(warmCast)
        assertTrue(abs(skinAdjusted.r - 1f) < abs(warmCast.r - 1f))
        assertTrue(abs(skinAdjusted.b - 1f) < abs(warmCast.b - 1f))
        assertTrue(AutoOptimizerProfile.isSkinYCbCr(0.85f, 0.65f, 0.5f))
    }

    @Test
    fun sharpeningStrengthFollowsApertureAndIsoWithinBounds() {
        val base = AutoOptimizerProfile.sharpeningAmount(1.8f, 100)
        val smallAperture = AutoOptimizerProfile.sharpeningAmount(4f, 100)
        val highIso = AutoOptimizerProfile.sharpeningAmount(1.8f, 3200)
        assertTrue(base in 0.1f..0.9f)
        assertTrue(smallAperture > base)
        assertTrue(highIso < base)

        for (aperture in floatArrayOf(0.7f, 1.8f, 2.8f, 4f, 8f, 16f)) {
            for (iso in intArrayOf(50, 100, 800, 12_800)) {
                val amount = AutoOptimizerProfile.sharpeningAmount(aperture, iso)
                assertTrue(amount in 0.1f..0.9f)
            }
        }
        assertTrue(
            AutoOptimizerProfile.sharpeningRadius(4f) >
                AutoOptimizerProfile.sharpeningRadius(1.8f)
        )
    }

    @Test
    fun distortionMappingIsIdentityAtZeroAndMovesEdgesWithK1() {
        val identity = AutoOptimizerProfile.distortNormalized(
            0.5f, -0.25f, 0f, 0f, 0f, 0f, 0f
        )
        assertEquals(0.5f, identity.x, 1e-6f)
        assertEquals(-0.25f, identity.y, 1e-6f)

        // k1 > 0：半径向外扩张；k1 < 0：向内收缩。
        val outward = AutoOptimizerProfile.distortNormalized(
            0.5f, 0f, 0.1f, 0f, 0f, 0f, 0f
        )
        assertTrue(outward.x > 0.5f)
        val inward = AutoOptimizerProfile.distortNormalized(
            0.5f, 0f, -0.1f, 0f, 0f, 0f, 0f
        )
        assertTrue(inward.x < 0.5f)

        // 切向 p1 在 (0.5, 0.5) 处抬高 y。
        val tangential = AutoOptimizerProfile.distortNormalized(
            0.5f, 0.5f, 0f, 0f, 0f, 0.01f, 0f
        )
        assertTrue(tangential.y > 0.5f)

        assertFalse(AutoOptimizerProfile.distortionCoefficientsCredible(null))
        assertFalse(
            AutoOptimizerProfile.distortionCoefficientsCredible(listOf(0f, 0f, 0f, 0f, 0f))
        )
        assertTrue(
            AutoOptimizerProfile.distortionCoefficientsCredible(listOf(0.1f, 0f, 0f, 0f, 0f))
        )
    }

    @Test
    fun distortionModelScalesIntrinsicsAndRejectsAspectMismatch() {
        val coefficients = listOf(0.1f, 0f, 0f, 0f, 0f)
        val model = AutoOptimizerProfile.buildDistortionModel(
            imageWidth = 4000,
            imageHeight = 3000,
            referenceWidth = 4000,
            referenceHeight = 3000,
            focalLengthPxX = 3000f,
            focalLengthPxY = 3000f,
            principalPointX = 2000f,
            principalPointY = 1500f,
            distortion = coefficients
        )
        assertNotNull(model)
        assertTrue(model!!.hasDistortion)

        // 主点不移动；边缘在 k1>0 时向外移动。
        val center = model.map(2000f, 1500f)
        assertEquals(2000f, center.x, 1e-2f)
        assertEquals(1500f, center.y, 1e-2f)
        assertTrue(model.map(3500f, 1500f).x > 3500f)

        // 输出尺寸是内参参考的一半时，fx/cx 按比例缩放。
        val scaled = AutoOptimizerProfile.buildDistortionModel(
            imageWidth = 2000,
            imageHeight = 1500,
            referenceWidth = 4000,
            referenceHeight = 3000,
            focalLengthPxX = 3000f,
            focalLengthPxY = 3000f,
            principalPointX = 2000f,
            principalPointY = 1500f,
            distortion = coefficients
        )
        assertNotNull(scaled)
        assertEquals(1500f, scaled!!.fx, 0.5f)
        assertEquals(1000f, scaled.cx, 0.5f)

        // 长宽比不一致（例如 16:9 裁剪）时不能直接缩放内参 → 跳过校正。
        val mismatch = AutoOptimizerProfile.buildDistortionModel(
            imageWidth = 4000,
            imageHeight = 2250,
            referenceWidth = 4000,
            referenceHeight = 3000,
            focalLengthPxX = 3000f,
            focalLengthPxY = 3000f,
            principalPointX = 2000f,
            principalPointY = 1500f,
            distortion = coefficients
        )
        assertNull(mismatch)

        // 校正后裁剪比例必须落在安全范围。
        val crop = AutoOptimizerProfile.undistortCropFactor(model)
        assertTrue(crop in 0.5f..1f)
    }

    @Test
    fun rollCorrectionOnlyAppliesWithinFiveDegrees() {
        assertEquals(-3f, AutoOptimizerProfile.rotationCorrection(3f)!!, 1e-6f)
        assertEquals(2.5f, AutoOptimizerProfile.rotationCorrection(-2.5f)!!, 1e-6f)
        assertNull(AutoOptimizerProfile.rotationCorrection(5.1f))
        assertNull(AutoOptimizerProfile.rotationCorrection(-6f))
        assertNull(AutoOptimizerProfile.rotationCorrection(null))

        assertEquals(1f, AutoOptimizerProfile.rotationCropFactor(4000, 3000, 0f), 1e-6f)
        val crop = AutoOptimizerProfile.rotationCropFactor(4000, 3000, 3f)
        assertTrue(crop in 0.8f..0.999f)
    }
}
