package com.lumacraft.camera.ai

/**
 * 相机最近一帧的原始拍摄参数（来自 Camera2 CaptureResult）。
 * 仅用于辅助判断噪声/锐化策略，不写回相机。
 */
data class CameraRawState(
    val iso: Int?,
    val exposureNs: Long?
)

/**
 * AI 相机原始管线建议：根据场景统计 + 端侧质量分，在拍摄前调整相机的
 * 曝光补偿、降噪与锐化策略，而不是只做事后 LUT。
 *
 * 说明：普通拍照模式下 ISO/快门仍由系统 AE 控制，避免固定参数导致过曝/糊片；
 * 这里调整的是 Camera2 的曝光补偿以及 NOISE_REDUCTION_MODE / EDGE_MODE，
 * 对原始帧的噪声与边缘处理产生影响。
 */
data class AiCaptureAdvice(
    /** 曝光补偿偏移（以设备的 EV 档位为单位，-2..+2）。 */
    val evBiasSteps: Int,
    /** 优先使用高质量降噪（夜景/暗部/技术分低）。 */
    val preferDenoise: Boolean,
    /** 优先使用高质量锐化（风光/高细节/技术分高）。 */
    val preferSharpness: Boolean
)

object AiCaptureAdvisor {

    fun advise(
        scene: SceneType,
        stats: SceneStats,
        quality: ImageQualityScores? = null,
        raw: CameraRawState? = null
    ): AiCaptureAdvice {
        val targetLuma = when (scene) {
            SceneType.PORTRAIT -> 0.50f
            SceneType.FOOD -> 0.52f
            SceneType.LANDSCAPE -> 0.48f
            SceneType.SUNSET -> 0.45f
            SceneType.NIGHT -> 0.42f
            SceneType.DOCUMENT -> 0.62f
            SceneType.OTHER -> 0.48f
        }

        // 只在系统 AE 基础上做小幅修正，避免与测光/人脸曝光打架。
        var ev = ((targetLuma - stats.meanLuma) * 6f).toInt().coerceIn(-2, 2)
        if (stats.brightRatio > 0.22f && ev > 0) {
            ev = 0
        }
        if (stats.darkRatio > 0.55f && ev < 0) {
            ev = 0
        }
        val technical = quality?.technical ?: 5f
        if (technical < 4.2f && stats.meanLuma < 0.42f) {
            // 暗部技术分偏低时略微加曝光，给降噪留出信噪比。
            ev = (ev + 1).coerceIn(-2, 2)
        }
        if (technical < 3.5f && stats.meanLuma > 0.75f) {
            // 过亮且细节差，优先保高光。
            ev = (ev - 1).coerceIn(-2, 2)
        }

        val iso = raw?.iso
        val exposureNs = raw?.exposureNs
        val highIso = iso != null && iso >= 800
        val slowShutter = exposureNs != null && exposureNs >= 33_000_000L
        val lowIsoFastShutter = iso != null && iso <= 200 &&
            (exposureNs == null || exposureNs <= 16_000_000L)

        val preferDenoise = highIso || slowShutter ||
            scene == SceneType.NIGHT ||
            stats.meanLuma < 0.32f ||
            stats.darkRatio > 0.42f ||
            technical < 4.5f
        val preferSharpness = !preferDenoise && (
            scene == SceneType.LANDSCAPE ||
                scene == SceneType.FOOD ||
                (lowIsoFastShutter && stats.meanLuma >= 0.35f) ||
                (scene == SceneType.OTHER && stats.contrast > 0.20f) ||
                (quality != null && quality.aesthetic >= 7f && technical >= 6f)
            )

        return AiCaptureAdvice(
            evBiasSteps = ev,
            preferDenoise = preferDenoise,
            preferSharpness = preferSharpness && !preferDenoise
        )
    }

    /** 建议是否发生变化，避免每帧重复下发 Camera2 请求。 */
    fun changed(previous: AiCaptureAdvice?, next: AiCaptureAdvice): Boolean {
        if (previous == null) return true
        return previous.evBiasSteps != next.evBiasSteps ||
            previous.preferDenoise != next.preferDenoise ||
            previous.preferSharpness != next.preferSharpness
    }

    /** 供日志/调试：把建议压成短字符串。 */
    fun describe(advice: AiCaptureAdvice): String {
        val ev = if (advice.evBiasSteps >= 0) "+${advice.evBiasSteps}" else advice.evBiasSteps.toString()
        return "EV$ev NR=${if (advice.preferDenoise) 1 else 0} EDGE=${if (advice.preferSharpness) 1 else 0}"
    }
}
