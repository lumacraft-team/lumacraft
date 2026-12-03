package com.lumacraft.camera.ai

import org.junit.Assert.assertTrue
import org.junit.Test

/** 端侧 NIMA 质量分对动态 LUT 参数的调制。 */
class AiAdaptiveLutTest {

    private val stats = AiAdaptiveLut.NEUTRAL_STATS

    @Test
    fun lowAestheticScoreRaisesContrastAndSaturation() {
        val base = AiAdaptiveLut.tune(AiLook.VIVID, stats, SceneType.OTHER)
        val low = AiAdaptiveLut.tune(
            AiLook.VIVID,
            stats,
            SceneType.OTHER,
            ImageQualityScores(aesthetic = 2.5f, technical = 8f)
        )

        assertTrue("审美分低应提高对比度", low.contrast > base.contrast)
        assertTrue("审美分低应提高饱和度", low.saturation > base.saturation)
    }

    @Test
    fun lowTechnicalScoreRaisesShadowLiftForNoiseHandling() {
        val base = AiAdaptiveLut.tune(AiLook.NATURAL, stats, SceneType.OTHER)
        val low = AiAdaptiveLut.tune(
            AiLook.NATURAL,
            stats,
            SceneType.OTHER,
            ImageQualityScores(aesthetic = 8f, technical = 2.5f)
        )

        assertTrue("技术分低应更积极提暗部", low.shadowLift > base.shadowLift)
    }

    @Test
    fun highAestheticScoreDoesNotOversaturate() {
        val low = AiAdaptiveLut.tune(
            AiLook.VIVID,
            stats,
            SceneType.OTHER,
            ImageQualityScores(aesthetic = 3f, technical = 8f)
        )
        val high = AiAdaptiveLut.tune(
            AiLook.VIVID,
            stats,
            SceneType.OTHER,
            ImageQualityScores(aesthetic = 9f, technical = 8f)
        )

        assertTrue("审美分高时应收敛，而不是继续加饱和", high.saturation < low.saturation)
    }
}
