package com.lumacraft.shared.metadata

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class CaptureMetadataTest {

    private fun fullMetadata(): CaptureMetadata = CaptureMetadata(
        capturedAt = 1764547200000L,
        device = "HUAWEI Mate 80 Pro",
        lens = "wide",
        iso = 320,
        shutterNs = 8_333_333L,
        aperture = 1.8f,
        focalLengthMm = 5.4f,
        zoomRatio = 1f,
        whiteBalanceKelvin = 5200,
        exposureCompensation = -0.3f,
        flash = true,
        focusDistance = 2.3f,
        width = 4080,
        height = 3060,
        orientation = 90,
        gps = GpsLocation(30.2741, 120.1551),
        lut = "film-kodak-gold",
        flatProfile = true,
        gyroCsv = "IMG_20261201_183000.gyro.csv",
        app = "LumaCamera 1.0"
    )

    @Test
    fun `完整字段 JSON 往返一致`() {
        val metadata = fullMetadata()
        val parsed = CaptureMetadata.parse(metadata.toJsonString())
        assertTrue("解析应成功：$parsed", parsed is CaptureMetadataParseResult.Success)
        val success = parsed as CaptureMetadataParseResult.Success
        assertEquals(metadata.sanitized(), success.metadata)
        assertEquals("wide", success.metadata.lens)
        assertEquals(30.2741, success.metadata.gps?.latitude ?: 0.0, 1e-9)
        assertTrue(success.metadata.flatProfile)
        assertTrue(success.metadata.flash)
    }

    @Test
    fun `缺失可选字段使用默认值`() {
        val parsed = CaptureMetadata.parse("""{"version":1,"device":"X"}""")
        assertTrue(parsed is CaptureMetadataParseResult.Success)
        val metadata = (parsed as CaptureMetadataParseResult.Success).metadata
        assertEquals("X", metadata.device)
        assertEquals("", metadata.lens)
        assertNull(metadata.iso)
        assertNull(metadata.shutterNs)
        assertNull(metadata.gps)
        assertNull(metadata.lut)
        assertFalse(metadata.flash)
        assertFalse(metadata.flatProfile)
        assertEquals(0, metadata.width)
        assertEquals(0, metadata.orientation)
        assertEquals(CaptureMetadata.DEFAULT_APP, metadata.app)
    }

    @Test
    fun `version 缺失时按当前版本兼容读取`() {
        val parsed = CaptureMetadata.parse("""{"device":"NoVersion"}""")
        assertTrue(parsed is CaptureMetadataParseResult.Success)
        assertEquals(
            CaptureMetadata.VERSION,
            (parsed as CaptureMetadataParseResult.Success).metadata.version
        )
    }

    @Test
    fun `未知版本明确失败`() {
        val parsed = CaptureMetadata.parse("""{"version":2,"device":"future"}""")
        assertTrue(parsed is CaptureMetadataParseResult.Failure)
        assertTrue((parsed as CaptureMetadataParseResult.Failure).message.contains("版本"))
    }

    @Test
    fun `损坏 JSON 与空内容返回失败而不抛异常`() {
        val broken = listOf(
            "",
            "   ",
            null,
            "{",
            "{\"version\":1,",
            "LC_META:{}",
            "{} garbage",
            "[1,2,3]"
        )
        for (text in broken) {
            val parsed = CaptureMetadata.parse(text)
            assertTrue("应解析失败：$text", parsed is CaptureMetadataParseResult.Failure)
            assertNull(CaptureMetadata.fromJsonStringOrNull(text))
        }
    }

    @Test
    fun `非法字段被清洗而不是导致解析失败`() {
        val json = """
            {
              "version": 1,
              "iso": -5,
              "shutterNs": 0,
              "aperture": 0,
              "focalLengthMm": 1e9,
              "whiteBalanceKelvin": 99999,
              "exposureCompensation": 100,
              "orientation": 45,
              "width": -10,
              "height": 200001,
              "gps": {"lat": 200, "lon": 120},
              "lut": "   ",
              "device": "  Device  ",
              "unknownField": {"nested": [1, 2, 3]}
            }
        """.trimIndent()
        val parsed = CaptureMetadata.parse(json)
        assertTrue(parsed is CaptureMetadataParseResult.Success)
        val metadata = (parsed as CaptureMetadataParseResult.Success).metadata
        assertNull(metadata.iso)
        assertNull(metadata.shutterNs)
        assertNull(metadata.aperture)
        assertNull(metadata.focalLengthMm)
        assertNull(metadata.whiteBalanceKelvin)
        assertNull(metadata.exposureCompensation)
        assertEquals(0, metadata.orientation)
        assertEquals(0, metadata.width)
        assertEquals(0, metadata.height)
        assertNull(metadata.gps)
        assertNull(metadata.lut)
        assertEquals("Device", metadata.device)
    }

    @Test
    fun `GPS 边界与零值占位处理`() {
        val zero = CaptureMetadata.parse(
            """{"version":1,"gps":{"lat":0,"lon":0}}"""
        ) as CaptureMetadataParseResult.Success
        assertNull(zero.metadata.gps)

        val valid = CaptureMetadata.parse(
            """{"version":1,"gps":{"lat":-33.8688,"lon":151.2093}}"""
        ) as CaptureMetadataParseResult.Success
        assertNotNull(valid.metadata.gps)
        assertEquals(-33.8688, valid.metadata.gps!!.latitude, 1e-9)
    }

    @Test
    fun `ASCII 转义保留中文并满足 EXIF 字节安全`() {
        val metadata = fullMetadata().copy(device = "华为 Mate 80 Pro", app = "LumaCamera 中文版")
        val ascii = metadata.toAsciiJsonString()
        assertTrue("所有字符必须为可打印 ASCII", ascii.all { it.code in 0x20..0x7E })
        val parsed = CaptureMetadata.parse(ascii)
        assertTrue(parsed is CaptureMetadataParseResult.Success)
        val restored = (parsed as CaptureMetadataParseResult.Success).metadata
        assertEquals("华为 Mate 80 Pro", restored.device)
        assertEquals("LumaCamera 中文版", restored.app)
    }

    @Test
    fun `引号反斜杠与控制字符可安全往返`() {
        val metadata = CaptureMetadata(
            device = "A\"B\\C\nD\tE",
            app = "LumaCraft"
        )
        val restored = CaptureMetadata.fromJsonStringOrNull(metadata.toJsonString())
        assertNotNull(restored)
        assertEquals("A\"B\\C\nD\tE", restored!!.device)
    }

    @Test
    fun `超大 JSON 被拒绝`() {
        val big = StringBuilder("{\"version\":1,\"device\":\"")
        repeat(CaptureMetadata.MAX_JSON_CHARS + 10) { big.append('a') }
        big.append("\"}")
        val parsed = CaptureMetadata.parse(big.toString())
        assertTrue(parsed is CaptureMetadataParseResult.Failure)
        assertTrue((parsed as CaptureMetadataParseResult.Failure).message.contains("过大"))
    }
}
