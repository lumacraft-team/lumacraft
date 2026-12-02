package com.lumacraft.shared.color

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.math.abs

class CurvesTest {

    @Test
    fun `恒等曲线采样与查找表保持线性`() {
        val curve = Curve.IDENTITY
        assertTrue(curve.isIdentity())
        for (i in 0..100) {
            val x = i / 100f
            assertEquals(x, curve.sample(x), 1e-5f)
        }
        val lut = curve.buildLut(256)
        assertEquals(256, lut.size)
        for (i in lut.indices) {
            assertEquals(i / 255f, lut[i], 1e-5f)
        }
    }

    @Test
    fun `控制点端点与插值结果正确`() {
        val curve = Curve.ofPairs(
            0f to 0f,
            0.5f to 0.6f,
            1f to 1f
        )
        assertEquals(0f, curve.sample(0f), 1e-5f)
        assertEquals(0.6f, curve.sample(0.5f), 1e-4f)
        assertEquals(1f, curve.sample(1f), 1e-5f)
        // 范围外按端点钳制。
        assertEquals(0f, curve.sample(-1f), 0f)
        assertEquals(1f, curve.sample(2f), 0f)
        assertFalse(curve.isIdentity())
    }

    @Test
    fun `单调曲线不出现亮度回勾`() {
        val curve = Curve.ofPairs(
            0f to 0f,
            0.25f to 0.15f,
            0.75f to 0.85f,
            1f to 1f
        )
        var previous = curve.sample(0f)
        for (i in 1..200) {
            val current = curve.sample(i / 200f)
            assertTrue("曲线在 $i/200 处下降：$previous -> $current", current >= previous - 1e-5f)
            previous = current
        }
    }

    @Test
    fun `非法控制点被拒绝`() {
        assertThrows(IllegalArgumentException::class.java) { Curve.of(emptyList()) }
        assertThrows(IllegalArgumentException::class.java) {
            Curve.ofPairs(0f to 0f)
        }
        // x 非递增。
        assertThrows(IllegalArgumentException::class.java) {
            Curve.ofPairs(0f to 0f, 0.5f to 0.5f, 0.5f to 0.7f, 1f to 1f)
        }
        // x 越界。
        assertThrows(IllegalArgumentException::class.java) {
            Curve.ofPairs(0f to 0f, 1.2f to 1f)
        }
        // y 越界。
        assertThrows(IllegalArgumentException::class.java) {
            Curve.ofPairs(0f to 0f, 1f to 1.2f)
        }
        // NaN。
        assertThrows(IllegalArgumentException::class.java) {
            Curve.ofPairs(0f to 0f, 0.5f to Float.NaN, 1f to 1f)
        }
        assertThrows(IllegalArgumentException::class.java) { Curve.IDENTITY.buildLut(1) }
    }

    @Test
    fun `控制点相等时曲线可往返比较`() {
        val first = Curve.ofPairs(0f to 0f, 0.4f to 0.3f, 1f to 1f)
        val second = Curve.ofPairs(0f to 0f, 0.4f to 0.3f, 1f to 1f)
        assertEquals(first, second)
        assertEquals(first.hashCode(), second.hashCode())
        assertEquals(3, first.controlPoints.size)
    }

    @Test
    fun `CurveSet 恒等判断与亮度曲线组合`() {
        assertTrue(CurveSet().isIdentity())

        val liftMid = Curve.ofPairs(0f to 0f, 0.5f to 0.7f, 1f to 1f)
        val set = CurveSet(luma = liftMid)
        assertFalse(set.isIdentity())

        val luts = set.buildLuts(256)
        // 中灰经过亮度曲线后应变亮。
        val gray = luts.applyToRgb(0.5f, 0.5f, 0.5f)
        assertTrue(gray[0] > 0.6f)
        assertEquals(gray[0], gray[1], 1e-5f)
        assertEquals(gray[0], gray[2], 1e-5f)

        // 幂等性：恒等曲线不改变通道。
        val identityLuts = CurveSet().buildLuts(256)
        val unchanged = identityLuts.applyToRgb(0.2f, 0.5f, 0.8f)
        assertEquals(0.2f, unchanged[0], 1e-4f)
        assertEquals(0.5f, unchanged[1], 1e-4f)
        assertEquals(0.8f, unchanged[2], 1e-4f)
    }

    @Test
    fun `RGB 曲线逐通道生效且亮度曲线保持色相`() {
        val redBoost = Curve.ofPairs(0f to 0f, 0.5f to 0.6f, 1f to 1f)
        val luts = CurveSet(red = redBoost).buildLuts(256)
        val mapped = luts.applyToRgb(0.5f, 0.5f, 0.5f)
        assertTrue(mapped[0] > mapped[1])
        assertEquals(mapped[1], mapped[2], 1e-5f)
        // 亮度曲线不应改变各通道的相对比例。
        val neutral = CurveSet(luma = Curve.ofPairs(0f to 0f, 0.5f to 0.6f, 1f to 1f)).buildLuts()
        val result = neutral.applyToRgb(0.4f, 0.2f, 0.1f)
        assertTrue(result[0] > 0.4f)
        assertTrue(abs((result[0] / result[1]) - 2f) < 0.05f)
    }
}
