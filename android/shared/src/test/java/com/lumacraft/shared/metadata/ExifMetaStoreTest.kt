package com.lumacraft.shared.metadata

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ExifMetaStoreTest {

    private fun metadata(): CaptureMetadata = CaptureMetadata(
        capturedAt = 1764547200000L,
        device = "LumaCamera 测试机",
        iso = 800,
        shutterNs = 16_666_666L,
        aperture = 2.2f,
        width = 4000,
        height = 3000,
        orientation = 270,
        gps = GpsLocation(22.5431, 114.0579),
        app = "LumaCamera 1.0"
    )

    @Test
    fun `UserComment 带固定前缀且可完整解码`() {
        val source = metadata()
        val comment = ExifMetaStore.buildUserComment(source)
        assertTrue("必须带 LC_META 前缀", comment.startsWith(ExifMetaStore.PREFIX))
        assertTrue("写入内容必须是可打印 ASCII", comment.all { it.code in 0x20..0x7E })

        val decoded = ExifMetaStore.decodeUserComment(comment)
        assertNotNull(decoded)
        assertEquals(source.sanitized(), decoded)
    }

    @Test
    fun `兼容 EXIF 字符集前缀与 NUL 填充`() {
        val source = metadata()
        val payload = source.toAsciiJsonString()
        // 模拟 EXIF 规范常见写法："ASCII\0\0\0" + 内容 + NUL 填充。
        val raw = "ASCII\u0000\u0000\u0000${ExifMetaStore.PREFIX}$payload\u0000\u0000"
        val decoded = ExifMetaStore.decodeUserComment(raw)
        assertNotNull(decoded)
        assertEquals(source.sanitized(), decoded)

        // 前缀前存在其他普通文本同样应能定位。
        val prefixed = "some camera comment ${ExifMetaStore.buildUserComment(source)}"
        assertEquals(source.sanitized(), ExifMetaStore.decodeUserComment(prefixed))
    }

    @Test
    fun `无前缀或空内容返回 null`() {
        assertNull(ExifMetaStore.decodeUserComment(null))
        assertNull(ExifMetaStore.decodeUserComment(""))
        assertNull(ExifMetaStore.decodeUserComment("   "))
        assertNull(ExifMetaStore.decodeUserComment("just a comment"))
        assertNull(ExifMetaStore.decodeUserComment("LC_META:"))
        assertNull(ExifMetaStore.decodeUserComment("LC_META:   \u0000"))
        assertNull(ExifMetaStore.extractPayload("nothing here"))
    }

    @Test
    fun `损坏与截断的 JSON 返回 null`() {
        val corrupted = listOf(
            "LC_META:{",
            "LC_META:{\"version\":1,",
            "LC_META:not-json",
            "LC_META:{\"version\":1}{\"extra\":1}",
            "LC_META:[1,2,3]",
            "LC_META:{}"
        )
        for (raw in corrupted) {
            assertNull("损坏内容必须被容错：$raw", ExifMetaStore.decodeUserComment(raw))
        }
    }

    @Test
    fun `未知版本与超长 UserComment 返回 null`() {
        val future = """{"version":2,"device":"future"}"""
        assertNull(ExifMetaStore.decodeUserComment(ExifMetaStore.PREFIX + future))
        assertNull(
            ExifMetaStore.decodeUserComment(
                ExifMetaStore.PREFIX + "a".repeat(70 * 1024)
            )
        )
    }

    @Test
    fun `extractPayload 返回前缀后的原始载荷`() {
        val source = metadata()
        val payload = source.toAsciiJsonString()
        assertEquals(payload, ExifMetaStore.extractPayload(ExifMetaStore.PREFIX + payload))
        assertEquals(
            payload.trim(),
            ExifMetaStore.extractPayload("\u0000ASCII\u0000${ExifMetaStore.PREFIX}$payload\u0000")
        )
    }
}
