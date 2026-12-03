package com.lumacraft.camera.ai

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class AiCaptureAdvisorTest {

    @Test
    fun nightOrLowTechnicalPrefersDenoise() {
        val stats = SceneStats(
            meanLuma = 0.18f,
            meanSaturation = 0.20f,
            contrast = 0.12f,
            darkRatio = 0.62f
        )
        val advice = AiCaptureAdvisor.advise(
            SceneType.NIGHT,
            stats,
            ImageQualityScores(aesthetic = 5f, technical = 3.2f)
        )

        assertTrue(advice.preferDenoise)
        assertFalse(advice.preferSharpness)
    }

    @Test
    fun landscapeWithGoodQualityPrefersSharpness() {
        val stats = SceneStats(
            meanLuma = 0.50f,
            meanSaturation = 0.36f,
            contrast = 0.28f,
            greenRatio = 0.42f
        )
        val advice = AiCaptureAdvisor.advise(
            SceneType.LANDSCAPE,
            stats,
            ImageQualityScores(aesthetic = 7.8f, technical = 7.2f)
        )

        assertTrue(advice.preferSharpness)
        assertFalse(advice.preferDenoise)
    }

    @Test
    fun highIsoFromCameraResultPrefersDenoise() {
        val stats = SceneStats(
            meanLuma = 0.55f,
            meanSaturation = 0.30f,
            contrast = 0.22f
        )
        val advice = AiCaptureAdvisor.advise(
            SceneType.OTHER,
            stats,
            ImageQualityScores(aesthetic = 7f, technical = 6.5f),
            CameraRawState(iso = 1600, exposureNs = 33_000_000L)
        )

        assertTrue("高 ISO/慢快门应优先降噪", advice.preferDenoise)
        assertFalse(advice.preferSharpness)
    }

    @Test
    fun lowIsoFastShutterAllowsHighQualitySharpening() {
        val stats = SceneStats(
            meanLuma = 0.52f,
            meanSaturation = 0.28f,
            contrast = 0.18f
        )
        val advice = AiCaptureAdvisor.advise(
            SceneType.OTHER,
            stats,
            ImageQualityScores(aesthetic = 7.5f, technical = 7f),
            CameraRawState(iso = 100, exposureNs = 8_000_000L)
        )

        assertTrue(advice.preferSharpness)
    }

    @Test
    fun brightSceneDoesNotPushExposureFurtherUp() {
        val stats = SceneStats(
            meanLuma = 0.82f,
            meanSaturation = 0.20f,
            contrast = 0.15f,
            brightRatio = 0.35f
        )
        val advice = AiCaptureAdvisor.advise(SceneType.OTHER, stats, null)

        assertTrue("高亮画面不应继续加曝光", advice.evBiasSteps <= 0)
    }
}
