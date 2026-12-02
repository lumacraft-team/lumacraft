package com.lumacraft.camera.capture

import com.lumacraft.camera.ai.SceneType
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * AI 增强纯 JVM 单测：场景调参边界、输出曲线单调/恒等、自然饱和度保护。
 */
class AiEnhanceProfileTest {

    @Test
    fun everySceneTuningStaysInSafeBounds() {
        for (scene in SceneType.values()) {
            val tuning = AiEnhanceProfile.tuningFor(scene)
            assertTrue("$scene denoiseScale", tuning.denoiseScale in 0.5f..1.5f)
            assertTrue("$scene toneEvBias", tuning.toneEvBias in -0.3f..0.3f)
            assertTrue("$scene highlightScale", tuning.highlightScale in 0.5f..1.5f)
            assertTrue("$scene whiteBalanceBlend", tuning.whiteBalanceBlend in 0f..1.5f)
            assertTrue("$scene sharpenScale", tuning.sharpenScale in 0.5f..1.5f)
            assertTrue("$scene vibrance", tuning.vibrance in 0f..0.5f)
            assertTrue("$scene clarity", tuning.clarity in 0f..0.5f)
            assertTrue("$scene contrast", tuning.contrast in -0.25f..0.35f)
            assertTrue("$scene shadowLift", tuning.shadowLift in 0f..0.3f)
            assertTrue("$scene skinProtection", tuning.skinProtection in 0f..1f)
        }
    }

    @Test
    fun outputCurveIsIdentityWithoutAdjustments() {
        val curve = AiEnhanceProfile.buildOutputCurve(
            blackPoint = 0f,
            whitePoint = 1f,
            contrast = 0f,
            shadowLift = 0f,
            highlightRolloff = 0f
        )
        assertEquals(AiEnhanceProfile.CURVE_SIZE, curve.size)
        for (index in curve.indices) {
            assertEquals("index=$index", index, curve[index])
        }
    }

    @Test
    fun outputCurveIsMonotonicAndBoundedForAllScenes() {
        for (scene in SceneType.values()) {
            val tuning = AiEnhanceProfile.tuningFor(scene)
            for (p01 in floatArrayOf(0f, 0.03f, 0.08f)) {
                for (p99 in floatArrayOf(0.85f, 0.93f, 1f)) {
                    val contrast = AiEnhanceProfile.adaptiveContrast(tuning.contrast, p01, p99)
                    val curve = AiEnhanceProfile.buildOutputCurve(
                        blackPoint = p01,
                        whitePoint = p99,
                        contrast = contrast,
                        shadowLift = tuning.shadowLift
                    )
                    var previous = -1
                    for (value in curve) {
                        assertTrue("$scene curve value $value", value in 0..255)
                        assertTrue("$scene curve not monotonic", value >= previous)
                        previous = value
                    }
                    assertEquals("$scene black point", 0, curve[0])
                    assertTrue("$scene white point", curve[255] >= 245)
                }
            }
        }
    }

    @Test
    fun contrastBoostsShadowsDownAndHighlightsUp() {
        val curve = AiEnhanceProfile.buildOutputCurve(
            blackPoint = 0f,
            whitePoint = 1f,
            contrast = 0.2f,
            shadowLift = 0f,
            highlightRolloff = 0f
        )
        assertTrue("shadow quarter should darken", curve[64] < 64)
        assertTrue("highlight quarter should brighten", curve[192] > 192)
    }

    @Test
    fun shadowLiftRaisesLowEnd() {
        val lifted = AiEnhanceProfile.buildOutputCurve(
            blackPoint = 0f,
            whitePoint = 1f,
            contrast = 0f,
            shadowLift = 0.12f,
            highlightRolloff = 0f
        )
        assertTrue(lifted[32] > 32)
        assertTrue(lifted[128] >= 128)
    }

    @Test
    fun adaptiveContrastAddsForFlatAndReducesForHarshLight() {
        val flat = AiEnhanceProfile.adaptiveContrast(0.1f, 0.2f, 0.55f)
        val harsh = AiEnhanceProfile.adaptiveContrast(0.1f, 0.0f, 0.95f)
        assertTrue(flat > 0.1f)
        assertTrue(harsh < 0.1f)
        assertTrue(AiEnhanceProfile.adaptiveContrast(0.1f, 0f, 1f) in -0.25f..0.35f)
    }

    @Test
    fun vibranceProtectsSkinAndHighSaturation() {
        val lowSat = AiEnhanceProfile.vibranceBoost(0.2f, 0.1f, false, 0.5f)
        val highSat = AiEnhanceProfile.vibranceBoost(0.2f, 0.9f, false, 0.5f)
        val skin = AiEnhanceProfile.vibranceBoost(0.2f, 0.1f, true, 0.4f)
        assertTrue(lowSat > highSat)
        assertTrue(skin < lowSat)
        assertEquals(0f, AiEnhanceProfile.vibranceBoost(0f, 0.1f, false, 0.5f), 0f)
    }
}
