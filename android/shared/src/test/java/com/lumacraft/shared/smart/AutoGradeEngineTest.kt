package com.lumacraft.shared.smart

import com.lumacraft.shared.metadata.CaptureMetadata
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.CancellationException

class AutoGradeEngineTest {

    private fun argb(r: Int, g: Int, b: Int, a: Int = 0xFF): Int =
        (a shl 24) or (r shl 16) or (g shl 8) or b

    private fun solid(width: Int, height: Int, r: Int, g: Int, b: Int): IntArray =
        IntArray(width * height) { argb(r, g, b) }

    /** 低照：接近死黑的蓝灰画面，中位亮度远低于低照阈值。 */
    private fun darkPixels(): IntArray = solid(64, 48, 16, 16, 20)

    /** 人像：灰背景 + 大面积肤色矩形（约占 56%）。 */
    private fun portraitPixels(): IntArray {
        val width = 80
        val height = 80
        val pixels = solid(width, height, 90, 90, 90)
        for (y in 12 until 72) {
            for (x in 20 until 60) {
                pixels[y * width + x] = argb(205, 155, 125)
            }
        }
        return pixels
    }

    /** 风光：上半天空蓝、下半植被绿。 */
    private fun landscapePixels(): IntArray {
        val width = 64
        val height = 48
        val pixels = IntArray(width * height)
        for (y in 0 until height) {
            for (x in 0 until width) {
                pixels[y * width + x] = if (y < height / 2) {
                    argb(90, 140, 205)
                } else {
                    argb(60, 140, 70)
                }
            }
        }
        return pixels
    }

    /** 文档：近白纸面 + 少量深色“文字”条。 */
    private fun documentPixels(): IntArray {
        val width = 80
        val height = 64
        val pixels = solid(width, height, 248, 248, 242)
        // 每 8 行画 2 行深灰文字，模拟白底黑字文档。
        for (y in 0 until height) {
            if (y % 8 < 2) {
                for (x in 8 until width - 8) {
                    pixels[y * width + x] = argb(60, 60, 60)
                }
            }
        }
        return pixels
    }

    private fun assertSortedAndBounded(result: AutoGradeResult) {
        assertEquals(
            "固定返回 3 条建议",
            AutoGradeEngine.SUGGESTION_COUNT,
            result.suggestions.size
        )
        var previous = 2f
        for (suggestion in result.suggestions) {
            assertTrue("分数必须在 0..1：${suggestion.score}", suggestion.score in 0f..1f)
            assertTrue("建议必须按分数降序", suggestion.score <= previous + 1e-6f)
            previous = suggestion.score
            assertTrue("理由不能为空", suggestion.reasons.isNotEmpty())
            assertTrue("理由不能为空白", suggestion.reasons.all { it.isNotBlank() })
            // 调色配方必须已清洗，可直接交给烘焙管线。
            assertEquals(suggestion.adjustments, suggestion.adjustments.sanitized())
        }
        val features = result.features
        assertTrue(features.p5 <= features.p50 + 1e-6f)
        assertTrue(features.p50 <= features.p95 + 1e-6f)
        assertTrue(features.skinRatio in 0f..1f)
        assertTrue(features.vegetationRatio in 0f..1f)
        assertTrue(features.skyWaterRatio in 0f..1f)
    }

    @Test
    fun `低照场景首选夜景增强`() {
        val pixels = darkPixels()
        val result = AutoGradeEngine.analyze(pixels, 64, 48)
        assertSortedAndBounded(result)
        assertEquals("night", result.best?.styleId)
        val night = result.suggestions.first { it.styleId == "night" }
        assertTrue("低照应提高曝光", night.adjustments.exposure > 0.1f)
        assertTrue("低照应提亮阴影", night.adjustments.shadows > 0f)
        assertTrue(result.features.isDark)
    }

    @Test
    fun `人像场景首选人像柔和`() {
        val width = 80
        val height = 80
        val result = AutoGradeEngine.analyze(portraitPixels(), width, height)
        assertSortedAndBounded(result)
        assertEquals("portrait", result.best?.styleId)
        assertTrue("肤色占比应被识别", result.features.skinRatio > 0.3f)
        val portrait = result.suggestions.first { it.styleId == "portrait" }
        assertTrue("人像应降低清晰度（柔肤）", portrait.adjustments.clarity < 0f)
        assertTrue("人像应降低对比", portrait.adjustments.contrast < 0f)
    }

    @Test
    fun `风光场景首选风光鲜艳`() {
        val width = 64
        val height = 48
        val result = AutoGradeEngine.analyze(landscapePixels(), width, height)
        assertSortedAndBounded(result)
        assertEquals("landscape", result.best?.styleId)
        assertTrue("绿蓝占比应较高", result.features.greenBlueRatio > 0.7f)
        val landscape = result.suggestions.first { it.styleId == "landscape" }
        assertTrue("风光应提升自然饱和度", landscape.adjustments.vibrance > 0f)
    }

    @Test
    fun `文档场景首选文档清晰`() {
        val width = 80
        val height = 64
        val result = AutoGradeEngine.analyze(documentPixels(), width, height)
        assertSortedAndBounded(result)
        assertEquals("document", result.best?.styleId)
        assertTrue("文档应高亮低饱和", result.features.meanLuma > 0.7f)
        assertTrue(result.features.meanSaturation < 0.15f)
        val document = result.suggestions.first { it.styleId == "document" }
        assertTrue("文档应提高清晰度", document.adjustments.clarity > 0f)
        assertTrue("文档应降低饱和度", document.adjustments.saturation < 0f)
    }

    @Test
    fun `EXIF 高 ISO 与慢快门作为先验参与建议`() {
        val dark = darkPixels()
        val plain = AutoGradeEngine.analyze(dark, 64, 48)
        val metadata = CaptureMetadata(
            iso = 6400,
            shutterNs = 33_333_333L,
            whiteBalanceKelvin = 3200,
            exposureCompensation = -1f,
            app = "LumaCamera 1.0"
        )
        val withMeta = AutoGradeEngine.analyze(dark, 64, 48, metadata = metadata)
        assertSortedAndBounded(withMeta)

        val plainNight = plain.suggestions.first { it.styleId == "night" }
        val metaNight = withMeta.suggestions.first { it.styleId == "night" }
        assertTrue("高 ISO 应提高夜景建议分数", metaNight.score >= plainNight.score)
        assertTrue(
            "理由应包含 EXIF 高 ISO 说明",
            metaNight.reasons.any { it.contains("ISO 6400") }
        )
        assertTrue(
            "高 ISO/慢快门应降低清晰度",
            metaNight.adjustments.clarity < plainNight.adjustments.clarity
        )
        // 白平衡与负曝光补偿也应参与配方：偏暖画面回正色温、负 EV 轻微提亮。
        assertTrue(metaNight.adjustments.temperature < plainNight.adjustments.temperature)
        assertTrue(metaNight.adjustments.exposure > plainNight.adjustments.exposure)
    }

    @Test
    fun `模型预测按置信度融合且异常自动回退`() {
        val pixels = landscapePixels()
        val baseline = AutoGradeEngine.analyze(pixels, 64, 48)
        assertEquals("landscape", baseline.best?.styleId)
        assertTrue(!baseline.usedModel)

        val biased = AutoGradeEngine.analyze(
            pixels,
            64,
            48,
            styleModel = FakeStyleModel(
                StyleModelPrediction(scores = mapOf("document" to 1f), confidence = 1f)
            )
        )
        assertTrue("应标记使用了模型", biased.usedModel)
        assertEquals("document", biased.best?.styleId)

        val throwing = AutoGradeEngine.analyze(
            pixels,
            64,
            48,
            styleModel = ThrowingStyleModel
        )
        assertTrue("模型异常不得影响启发式结果", !throwing.usedModel)
        assertEquals("landscape", throwing.best?.styleId)
        assertEquals(3, throwing.suggestions.size)
    }

    @Test
    fun `空模型与不可用模型完全回退启发式`() {
        val pixels = darkPixels()
        val withEmpty = AutoGradeEngine.analyze(pixels, 64, 48, styleModel = EmptyStyleModel)
        val unavailable = AutoGradeEngine.analyze(
            pixels,
            64,
            48,
            styleModel = FakeStyleModel(null, available = false)
        )
        assertEquals("night", withEmpty.best?.styleId)
        assertEquals(withEmpty.suggestions, unavailable.suggestions)
        assertTrue(!withEmpty.usedModel)
    }

    @Test
    fun `SafeStyleModel 自动过滤非法分数并计算置信度`() {
        val model = object : SafeStyleModel("test-model") {
            override fun infer(
                features: AutoGradeFeatures,
                metadata: CaptureMetadata?
            ): Map<String, Float> = mapOf(
                "night" to Float.NaN,
                "portrait" to 2f,
                "landscape" to 0.3f
            )
        }
        val features = AutoGradeEngine.computeFeatures(darkPixels(), 64, 48)
        val prediction = model.predict(features, null)
        assertNotNull(prediction)
        assertEquals(1f, prediction!!.scores["portrait"]!!, 0f)
        assertTrue("NaN 分数应被丢弃", "night" !in prediction.scores)
        assertEquals(1f, prediction.confidence, 0f)
    }

    @Test
    fun `取消回调会中断分析`() {
        assertThrows(CancellationException::class.java) {
            AutoGradeEngine.analyze(darkPixels(), 64, 48, isCancelled = { true })
        }
    }

    @Test
    fun `非法尺寸与像素数量不匹配时拒绝分析`() {
        assertThrows(IllegalArgumentException::class.java) {
            AutoGradeEngine.analyze(IntArray(3), 2, 2)
        }
        assertThrows(IllegalArgumentException::class.java) {
            AutoGradeEngine.analyze(IntArray(0), 0, 0)
        }
    }

    @Test
    fun `分析结果可复现且不依赖像素顺序之外的随机性`() {
        val width = 32
        val height = 24
        val pixels = IntArray(width * height) { index ->
            val x = index % width
            val y = index / width
            argb(
                (x * 7 + y * 3).coerceAtMost(255),
                (x * 5 + 40).coerceAtMost(255),
                (x * 2 + y * 6 + 80).coerceAtMost(255)
            )
        }
        val first = AutoGradeEngine.analyze(pixels, width, height)
        val second = AutoGradeEngine.analyze(pixels, width, height)
        assertEquals(first.features, second.features)
        assertEquals(first.suggestions, second.suggestions)
    }

    private class FakeStyleModel(
        private val prediction: StyleModelPrediction?,
        private val available: Boolean = true
    ) : StyleModel {
        override val id: String = "fake"
        override fun isAvailable(): Boolean = available
        override fun predict(
            features: AutoGradeFeatures,
            metadata: CaptureMetadata?
        ): StyleModelPrediction? = prediction
    }

    private object ThrowingStyleModel : StyleModel {
        override val id: String = "throwing"
        override fun isAvailable(): Boolean = true
        override fun predict(
            features: AutoGradeFeatures,
            metadata: CaptureMetadata?
        ): StyleModelPrediction? = throw IllegalStateException("模拟模型崩溃")
    }
}
