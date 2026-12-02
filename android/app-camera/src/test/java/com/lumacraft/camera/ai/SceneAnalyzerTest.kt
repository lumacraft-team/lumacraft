package com.lumacraft.camera.ai

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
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
        assertNull(SceneLutMapper.choiceFor(result))
    }

    @Test
    fun `非法输入返回其他且不崩溃`() {
        val empty = SceneAnalyzer.analyze(IntArray(4), 0, 10)
        assertEquals(SceneType.OTHER, empty.scene)
        assertEquals(0f, empty.stats.meanLuma, 0f)
    }

    @Test
    fun `场景映射到已有 LUT 且强度在合理范围`() {
        val portrait = sceneOf(image { x, y ->
            if (x in 8..39 && y in 6..44) argb(224, 172, 140) else argb(60, 60, 60)
        })
        val portraitChoice = SceneLutMapper.choiceFor(portrait)
        assertNotNull(portraitChoice)
        assertEquals("clear", portraitChoice!!.presetId)

        val foodChoice = SceneLutMapper.choiceFor(
            sceneOf(image { _, _ -> argb(220, 90, 30) })
        )
        assertEquals("warm-food", foodChoice!!.presetId)

        val greenChoice = SceneLutMapper.choiceFor(
            sceneOf(image { _, _ -> argb(40, 140, 60) })
        )
        assertEquals("forest", greenChoice!!.presetId)

        val skyChoice = SceneLutMapper.choiceFor(
            sceneOf(image { _, _ -> argb(100, 160, 230) })
        )
        assertEquals("coast", skyChoice!!.presetId)

        val sunsetChoice = SceneLutMapper.choiceFor(
            sceneOf(image { _, y ->
                if (y < 24) argb(255, 140, 50) else argb(70, 20, 40)
            })
        )
        assertEquals("sunset", sunsetChoice!!.presetId)

        val nightChoice = SceneLutMapper.choiceFor(
            sceneOf(image { _, _ -> argb(10, 12, 30) })
        )
        assertEquals("nightfall", nightChoice!!.presetId)

        val documentChoice = SceneLutMapper.choiceFor(
            sceneOf(image { _, y ->
                if (y % 4 == 0) argb(20, 20, 20) else argb(245, 245, 240)
            })
        )
        assertEquals("clear", documentChoice!!.presetId)
        assertTrue(documentChoice.strength < portraitChoice.strength)
    }

    @Test
    fun `夜景霓虹映射与白名单校验`() {
        val neonStats = SceneStats(
            meanLuma = 0.18f,
            meanSaturation = 0.42f,
            contrast = 0.20f,
            warmRatio = 0.2f,
            brightRatio = 0.08f,
            darkRatio = 0.55f
        )
        val neon = SceneLutMapper.choiceFor(
            SceneResult(SceneType.NIGHT, neonStats, 0.8f)
        )
        assertEquals("neon", neon!!.presetId)

        for (scene in SceneType.entries) {
            val result = SceneResult(scene, neonStats, 0.8f)
            val choice = SceneLutMapper.choiceFor(result)
            if (choice != null) {
                assertTrue(choice.presetId in SceneLutMapper.PRESET_IDS)
                assertTrue(choice.strength in SceneLutMapper.MIN_STRENGTH..SceneLutMapper.MAX_STRENGTH)
            }
        }
        val other = SceneLutMapper.choiceFor(
            SceneResult(SceneType.OTHER, neonStats, 0.3f)
        )
        assertNull(other)
        assertFalse(SceneLutMapper.PRESET_IDS.isEmpty())
    }
}
