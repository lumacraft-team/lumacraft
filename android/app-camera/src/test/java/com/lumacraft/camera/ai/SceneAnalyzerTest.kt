package com.lumacraft.camera.ai

import com.lumacraft.shared.lut.Lut3D
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class SceneAnalyzerTest {

    private fun argb(r: Int, g: Int, b: Int): Int =
        (0xFF shl 24) or (r shl 16) or (g shl 8) or b

    private fun image(
        width: Int = 48,
        height: Int = 48,
        pixel: (x: Int, y: Int) -> Int
    ): IntArray = IntArray(width * height) { index ->
        pixel(index % width, index / width)
    }

    private fun sceneOf(pixels: IntArray, width: Int = 48, height: Int = 48): SceneResult =
        SceneAnalyzer.analyze(pixels, width, height)

    @Test
    fun `肤色占据主要画面时识别为人像`() {
        val skin = argb(224, 172, 140)
        val background = argb(60, 60, 60)
        val pixels = image { x, y ->
            if (x in 8..39 && y in 6..44) skin else background
        }
        val result = sceneOf(pixels)
        assertEquals(SceneType.PORTRAIT, result.scene)
        assertTrue(result.stats.skinRatio >= 0.10f)
        assertTrue(result.confidence in 0.5f..1f)
    }

    @Test
    fun `暖色高饱和画面识别为美食`() {
        val result = sceneOf(image { _, _ -> argb(220, 90, 30) })
        assertEquals(SceneType.FOOD, result.scene)
        assertTrue(result.stats.warmRatio >= 0.30f)
        assertTrue(result.stats.meanSaturation >= 0.24f)
    }

    @Test
    fun `大片绿色识别为风光`() {
        val result = sceneOf(image { _, _ -> argb(40, 140, 60) })
        assertEquals(SceneType.LANDSCAPE, result.scene)
        assertTrue(result.stats.greenRatio >= 0.25f)
    }

    @Test
    fun `明亮天空蓝识别为风光`() {
        val result = sceneOf(image { _, _ -> argb(100, 160, 230) })
        assertEquals(SceneType.LANDSCAPE, result.scene)
        assertTrue(result.stats.skyRatio >= 0.28f)
    }

    @Test
    fun `暖色高亮画面识别为日落`() {
        val pixels = image { _, y ->
            if (y < 24) argb(255, 140, 50) else argb(70, 20, 40)
        }
        val result = sceneOf(pixels)
        assertEquals(SceneType.SUNSET, result.scene)
        assertTrue(result.stats.warmRatio >= 0.30f)
        assertTrue(result.stats.highLumaRatio >= 0.10f)
        assertTrue(result.stats.contrast >= 0.10f)
    }

    @Test
    fun `整体昏暗画面识别为夜景`() {
        val result = sceneOf(image { _, _ -> argb(10, 12, 30) })
        assertEquals(SceneType.NIGHT, result.scene)
        assertTrue(result.stats.meanLuma <= 0.22f)
        assertTrue(result.stats.darkRatio >= 0.45f)
    }

    @Test
    fun `白底黑字画面识别为文档`() {
        val pixels = image { _, y ->
            if (y % 4 == 0) argb(20, 20, 20) else argb(245, 245, 240)
        }
        val result = sceneOf(pixels)
        assertEquals(SceneType.DOCUMENT, result.scene)
        assertTrue(result.stats.meanSaturation <= 0.16f)
        assertTrue(result.stats.brightRatio >= 0.35f)
    }

    @Test
    fun `普通中性画面归类为其他`() {
        val result = sceneOf(image { _, _ -> argb(128, 128, 128) })
        assertEquals(SceneType.OTHER, result.scene)
    }

    @Test
    fun `非法输入返回其他且不崩溃`() {
        val empty = SceneAnalyzer.analyze(IntArray(4), 0, 10)
        assertEquals(SceneType.OTHER, empty.scene)
        assertEquals(0f, empty.stats.meanLuma, 0f)
    }

    /** 用 1×1 像素实际应用 LUT，返回输出 RGB。 */
    private fun applyLut(lut: Lut3D, r: Int, g: Int, b: Int): IntArray {
        val pixels = intArrayOf(argb(r, g, b))
        lut.applyToPixels(pixels, 1f)
        return intArrayOf(
            (pixels[0] ushr 16) and 0xFF,
            (pixels[0] ushr 8) and 0xFF,
            pixels[0] and 0xFF
        )
    }

    private fun stats(
        meanLuma: Float = 0.5f,
        meanSaturation: Float = 0.25f,
        contrast: Float = 0.18f,
        warmRatio: Float = 0.2f,
        greenRatio: Float = 0.15f,
        skyRatio: Float = 0.12f,
        skinRatio: Float = 0f,
        brightRatio: Float = 0.08f,
        darkRatio: Float = 0.12f
    ) = SceneStats(
        meanLuma = meanLuma,
        meanSaturation = meanSaturation,
        contrast = contrast,
        warmRatio = warmRatio,
        greenRatio = greenRatio,
        skyRatio = skyRatio,
        skinRatio = skinRatio,
        brightRatio = brightRatio,
        darkRatio = darkRatio,
        highLumaRatio = 0.45f
    )

    @Test
    fun `动态 LUT 会随画面亮度自动调整曝光`() {
        val dark = AiAdaptiveLut.build(AiLook.NATURAL, stats(meanLuma = 0.15f, darkRatio = 0.7f))
        val bright = AiAdaptiveLut.build(AiLook.NATURAL, stats(meanLuma = 0.85f, brightRatio = 0.4f))
        val darkOut = applyLut(dark, 128, 128, 128)
        val brightOut = applyLut(bright, 128, 128, 128)
        // 暗画面应被提亮，过亮画面应被压暗；这是“动态”而非固定参数的核心验证。
        assertTrue(darkOut[0] > 128)
        assertTrue(brightOut[0] < 128)
        assertTrue(darkOut[0] > brightOut[0])
    }

    @Test
    fun `不同 AI 风格产生不同 LUT`() {
        val base = stats(meanLuma = 0.45f, meanSaturation = 0.3f)
        val natural = applyLut(AiAdaptiveLut.build(AiLook.NATURAL, base), 180, 120, 80)
        val cinematic = applyLut(AiAdaptiveLut.build(AiLook.CINEMATIC, base), 180, 120, 80)
        val vivid = applyLut(AiAdaptiveLut.build(AiLook.VIVID, base), 180, 120, 80)
        assertNotEquals(natural.toList(), cinematic.toList())
        assertNotEquals(natural.toList(), vivid.toList())
        // 鲜艳风格的通道差异（饱和度）应不小于自然风格。
        val naturalSpread = natural.max() - natural.min()
        val vividSpread = vivid.max() - vivid.min()
        assertTrue(vividSpread >= naturalSpread)
    }

    @Test
    fun `高对比画面自动收敛对比度`() {
        val flat = AiAdaptiveLut.tune(
            AiLook.NATURAL, stats(contrast = 0.08f), SceneType.OTHER
        )
        val harsh = AiAdaptiveLut.tune(
            AiLook.NATURAL, stats(contrast = 0.36f), SceneType.OTHER
        )
        assertTrue(flat.contrast > harsh.contrast)
    }

    @Test
    fun `肤色面积大时自动提高肤色保护`() {
        val tuning = AiAdaptiveLut.tune(
            AiLook.NATURAL, stats(skinRatio = 0.30f), SceneType.PORTRAIT
        )
        assertTrue(tuning.skinProtection >= 0.5f)
    }

    @Test
    fun `动态 LUT 尺寸与数值合法且强度为零时保持原样`() {
        for (look in AiLook.entries) {
            val lut = AiAdaptiveLut.build(look, stats(), SceneType.OTHER)
            assertEquals(33, lut.size)
            val output = applyLut(lut, 120, 90, 60)
            output.forEach { assertTrue(it in 0..255) }
        }
        val lut = AiAdaptiveLut.build(AiLook.VIVID)
        val pixels = intArrayOf(argb(120, 90, 60))
        lut.applyToPixels(pixels, 0f)
        assertEquals(argb(120, 90, 60), pixels[0])
    }
}
