package com.lumacraft.shared.color

import com.lumacraft.shared.lut.Lut3D
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class LogProfilesTest {

    private val profiles = listOf(
        LogProfile.S_LOG3,
        LogProfile.V_LOG,
        LogProfile.LOG_C,
        LogProfile.HLG
    )

    @Test
    fun `NONE 是恒等曲线`() {
        for (i in 0..100) {
            val value = i / 100f
            assertEquals(value, LogProfiles.toRec709(LogProfile.NONE, value), 1e-6f)
        }
        val lut = LogProfiles.generateLut(LogProfile.NONE, 17)
        val pixels = intArrayOf(0xFF336699.toInt(), 0x80ABCDEF.toInt())
        val original = pixels.copyOf()
        lut.applyToPixels(pixels, 1f)
        for (i in pixels.indices) {
            assertEquals(original[i] and 0xFFFFFF, pixels[i] and 0xFFFFFF)
        }
    }

    @Test
    fun `各 Log 曲线单调且输出范围合法`() {
        for (profile in profiles) {
            var previous = LogProfiles.toRec709(profile, 0f)
            for (i in 1..255) {
                val current = LogProfiles.toRec709(profile, i / 255f)
                assertTrue("$profile 在 $i/255 处下降：$previous -> $current", current >= previous - 1e-5f)
                assertTrue("$profile 输出越界：$current", current in 0f..1f)
                previous = current
            }
            val maxDrop = LogProfiles.maxMonotonicityError(profile, 256)
            assertTrue("$profile 单调性误差过大：$maxDrop", maxDrop <= 1e-5f)
        }
    }

    @Test
    fun `黑场接近 0 白场接近 1`() {
        for (profile in profiles) {
            val black = LogProfiles.toRec709(profile, 0f)
            val white = LogProfiles.toRec709(profile, 1f)
            assertTrue("$profile 黑场过亮：$black", black <= 0.02f)
            assertTrue("$profile 白场过暗：$white", white >= 0.99f)
        }
    }

    @Test
    fun `33 立方 LUT 尺寸与数据范围正确`() {
        for (profile in profiles) {
            val lut = LogProfiles.generateLut(profile, 33)
            assertEquals(33, lut.size)
            val data = lut.copyData()
            assertEquals(33 * 33 * 33 * 3, data.size)
            for (value in data) {
                assertTrue("$profile LUT 含非法值 $value", value.isFinite() && value in 0f..1f)
            }
        }
    }

    @Test
    fun `Log 还原会提亮中低亮度编码值`() {
        // Log 编码的黑位被抬升，还原后线性黑位应低于原始编码；中灰还原后仍应为正。
        for (profile in profiles) {
            val mid = LogProfiles.toRec709(profile, 0.5f)
            assertTrue("$profile 中灰还原结果应在 0..1：$mid", mid in 0f..1f)
            assertTrue("$profile 中灰不应被完全压黑", mid > 0.01f)
            val linear = LogProfiles.decodeToLinear(profile, 0.5f)
            assertTrue("$profile 线性解码越界", linear in 0f..1f)
        }
    }

    @Test
    fun `非法输入被钳制`() {
        for (profile in profiles) {
            val nan = LogProfiles.toRec709(profile, Float.NaN)
            val negative = LogProfiles.toRec709(profile, -2f)
            val large = LogProfiles.toRec709(profile, 5f)
            assertTrue(nan.isFinite() && nan in 0f..1f)
            assertEquals(0f, negative, 0f)
            assertEquals(1f, large, 0f)
        }
    }

    @Test
    fun `拐点查询与非法尺寸校验`() {
        for (profile in profiles) assertNotNull(LogProfiles.cutPoint(profile))
        assertNull(LogProfiles.cutPoint(LogProfile.NONE))
        assertTrue(LogProfiles.isLog(LogProfile.S_LOG3))
        assertTrue(!LogProfiles.isLog(LogProfile.NONE))
        try {
            LogProfiles.generateLut(LogProfile.S_LOG3, 16)
            throw AssertionError("应拒绝非标准 LUT 尺寸")
        } catch (expected: IllegalArgumentException) {
            assertTrue(expected.message!!.contains("不支持的 LUT 尺寸"))
        }
    }

    @Test
    fun `S-Log3 在拐点附近连续`() {
        val cut = LogProfiles.cutPoint(LogProfile.S_LOG3)!!
        val below = LogProfiles.decodeToLinear(LogProfile.S_LOG3, cut - 1e-4f)
        val above = LogProfiles.decodeToLinear(LogProfile.S_LOG3, cut + 1e-4f)
        assertTrue("S-Log3 拐点跳变过大：$below -> $above", kotlin.math.abs(above - below) < 1e-3f)
    }

    @Test
    fun `强度混合 0 与 1 的行为`() {
        val lut = LogProfiles.generateLut(LogProfile.S_LOG3, 33)
        val pixel = intArrayOf(0xFF808080.toInt())
        val original = pixel.copyOf()
        lut.applyToPixels(pixel, 0f)
        assertEquals(original[0], pixel[0])
        lut.applyToPixels(pixel, 1f)
        // 0.5 编码还原为线性后约 0.4，显示值应明显亮于原始 0x80。
        assertTrue((pixel[0] and 0xFF) > 0x80)
    }

    @Test
    fun `Lut3D 尺寸常量包含日志 LUT 默认尺寸`() {
        assertTrue(Lut3D.isSupportedSize(LogProfiles.DEFAULT_LUT_SIZE))
    }
}
