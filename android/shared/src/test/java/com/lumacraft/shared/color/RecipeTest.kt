package com.lumacraft.shared.color

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class RecipeTest {

    private fun parseSuccess(json: String?): Recipe {
        val result = Recipe.fromJson(json)
        assertTrue("期望解析成功，实际：$result", result is RecipeParseResult.Success)
        return (result as RecipeParseResult.Success).recipe
    }

    private fun parseFailure(json: String?): String {
        val result = Recipe.fromJson(json)
        assertTrue("期望解析失败，实际：$result", result is RecipeParseResult.Failure)
        return (result as RecipeParseResult.Failure).message
    }

    @Test
    fun `默认配方是恒等且可往返`() {
        val recipe = Recipe()
        assertTrue(recipe.isIdentity())
        val json = recipe.toJson()
        val parsed = parseSuccess(json)
        assertEquals(recipe, parsed)
        assertTrue(parsed.isIdentity())
    }

    @Test
    fun `完整配方 JSON 往返保持一致`() {
        val recipe = Recipe(
            name = "暖调胶片",
            lutId = "film",
            lutStrength = 0.8f,
            adjustments = ColorAdjustments(
                exposure = 0.3f,
                contrast = 0.1f,
                highlights = -0.2f,
                shadows = 0.15f,
                temperature = 0.1f,
                tint = -0.05f,
                saturation = 0.2f,
                vibrance = 0.1f,
                clarity = 0.25f,
                vignette = -0.3f,
                grain = 0.2f,
                pivot = 0.45f
            ),
            curves = CurveSet(
                luma = Curve.ofPairs(0f to 0f, 0.25f to 0.2f, 0.75f to 0.8f, 1f to 1f),
                red = Curve.ofPairs(0f to 0f, 0.5f to 0.55f, 1f to 1f)
            ),
            logProfile = LogProfile.S_LOG3,
            logStrength = 0.6f
        )
        val json = recipe.toJson()
        val parsed = parseSuccess(json)
        assertEquals(recipe, parsed)
        assertFalse(parsed.isIdentity())
        // 曲线控制点必须原样保留。
        assertEquals(4, parsed.curves.luma.controlPoints.size)
        assertEquals(0.75f, parsed.curves.luma.controlPoints[2].x, 0f)
        assertEquals(0.8f, parsed.curves.luma.controlPoints[2].y, 0f)
    }

    @Test
    fun `数值越界会被清洗`() {
        val json = """
            {
              "version": 1,
              "name": "  边缘配方  ",
              "lutId": "   ",
              "lutStrength": 5,
              "adjustments": {
                "exposure": 999,
                "contrast": -9,
                "saturation": 8,
                "grain": -1,
                "pivot": -5
              },
              "logStrength": -2
            }
        """.trimIndent()
        val recipe = parseSuccess(json)
        assertEquals("边缘配方", recipe.name)
        assertNull(recipe.lutId)
        assertEquals(1f, recipe.lutStrength, 0f)
        assertEquals(5f, recipe.adjustments.exposure, 0f)
        assertEquals(-1f, recipe.adjustments.contrast, 0f)
        assertEquals(1f, recipe.adjustments.saturation, 0f)
        assertEquals(0f, recipe.adjustments.grain, 0f)
        assertEquals(0.05f, recipe.adjustments.pivot, 0f)
        assertEquals(0f, recipe.logStrength, 0f)
    }

    @Test
    fun `缺少版本与未知字段被兼容`() {
        val recipe = parseSuccess(
            """{"name":"兼容","unknownField":{"a":1},"adjustments":{"exposure":0.1,"newSlider":3}}"""
        )
        assertEquals(Recipe.CURRENT_VERSION, recipe.version)
        assertEquals("兼容", recipe.name)
        assertEquals(0.1f, recipe.adjustments.exposure, 0f)
        // 未知字段被忽略而不是报错。
    }

    @Test
    fun `未知 logProfile 名称大小写不敏感`() {
        assertEquals(LogProfile.S_LOG3, parseSuccess("""{"version":1,"logProfile":"s_log3"}""").logProfile)
        assertEquals(LogProfile.HLG, parseSuccess("""{"version":1,"logProfile":"hlg"}""").logProfile)
    }

    @Test
    fun `非法 JSON 与非法字段返回失败`() {
        assertTrue(parseFailure(null).contains("为空"))
        assertTrue(parseFailure("   ").contains("为空"))
        assertTrue(parseFailure("{").contains("解析失败"))
        assertTrue(parseFailure("[1,2,3]").contains("根节点"))
        assertTrue(parseFailure("""{"version":99}""").contains("版本"))
        assertTrue(parseFailure("""{"version":1,"lutStrength":"高"}""").contains("lutStrength"))
        assertTrue(parseFailure("""{"version":1,"name":123}""").contains("name"))
        assertTrue(parseFailure("""{"version":1,"logProfile":"UNKNOWN"}""").contains("logProfile"))
        assertTrue(
            parseFailure(
                """{"version":1,"curves":{"red":[[0,0],[0.5,0.5],[0.5,0.6],[1,1]]}}"""
            ).contains("curves.red")
        )
        assertTrue(
            parseFailure("""{"version":1,"curves":{"luma":[[0,0]]}}""").contains("至少需要")
        )
    }

    @Test
    fun `过长名称与超大 JSON 被拒绝`() {
        val longName = "x".repeat(Recipe.MAX_NAME_LENGTH + 1)
        assertTrue(parseFailure("""{"version":1,"name":"$longName"}""").contains("name"))
        val huge = " ".repeat(Recipe.MAX_JSON_CHARS + 1)
        assertTrue(parseFailure(huge).contains("过大"))
    }

    @Test
    fun `fromJsonOrNull 在失败时返回 null`() {
        assertNull(Recipe.fromJsonOrNull("not-json"))
        assertNull(Recipe.fromJsonOrNull("{bad"))
        val recipe = Recipe(name = "ok", lutId = "bw")
        assertEquals(recipe.name, Recipe.fromJsonOrNull(recipe.toJson())?.name)
    }

    @Test
    fun `isIdentity 判断 LUT 与 Log 强度`() {
        assertTrue(Recipe(lutId = "film", lutStrength = 0f).isIdentity())
        assertFalse(Recipe(lutId = "film", lutStrength = 1f).isIdentity())
        assertTrue(Recipe(logProfile = LogProfile.V_LOG, logStrength = 0f).isIdentity())
        assertFalse(Recipe(logProfile = LogProfile.V_LOG, logStrength = 0.5f).isIdentity())
        assertFalse(Recipe(adjustments = ColorAdjustments(exposure = 0.1f)).isIdentity())
        assertFalse(
            Recipe(curves = CurveSet(blue = Curve.ofPairs(0f to 0f, 1f to 0.9f))).isIdentity()
        )
    }
}
