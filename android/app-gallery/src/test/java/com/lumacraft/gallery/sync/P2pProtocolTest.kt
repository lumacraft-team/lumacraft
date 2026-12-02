package com.lumacraft.gallery.sync

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.security.MessageDigest
import javax.crypto.AEADBadTagException
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/**
 * P2P v2 纯 JVM 协议单测：SHA-256/HMAC 派生、AES-256-GCM 往返与篡改、
 * 帧头长度上限、nonce 计数器、transferId、CRC32 与分片编解码。
 */
class P2pProtocolTest {

    // ---------------------------------------------------------------------
    // 哈希 / 密钥
    // ---------------------------------------------------------------------

    @Test
    fun sha256_matchesKnownVector() {
        assertEquals(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            SyncProtocol.sha256Hex("abc".toByteArray(Charsets.UTF_8))
        )
    }

    @Test
    fun deriveP2pKey_matchesDocumentedFormula() {
        val token = "11".repeat(32)
        val clientKey = "22".repeat(32)
        val serverKey = "33".repeat(32)
        val expected = hex(
            sha(
                SyncProtocol.hexToBytesStrict(token),
                SyncProtocol.hexToBytesStrict(clientKey),
                SyncProtocol.hexToBytesStrict(serverKey),
                "LumaCraft-P2P-Key-v2".toByteArray(Charsets.UTF_8)
            )
        )
        assertEquals(expected, SyncProtocol.deriveP2pKey(token, clientKey, serverKey))
        assertEquals(expected, SyncProtocol.deriveP2pKey(token, clientKey, serverKey))
        assertNotEquals(
            expected,
            SyncProtocol.deriveP2pKey(token, "44".repeat(32), serverKey)
        )
    }

    @Test
    fun deriveLegacyP2pKey_matchesV1CompatibilityFormula() {
        val token = "ab".repeat(32)
        val expected = hex(
            sha(
                SyncProtocol.hexToBytesStrict(token),
                "LumaCraft-P2P-Key-v1".toByteArray(Charsets.UTF_8)
            )
        )
        assertEquals(expected, SyncProtocol.deriveLegacyP2pKey(token))
        assertEquals(64, SyncProtocol.deriveLegacyP2pKey(token).length)
    }

    @Test
    fun hmacSha256_matchesRfc4231Vector() {
        // RFC 4231 Test Case 1.
        val key = ByteArray(20) { 0x0b }
        val data = "Hi There".toByteArray(Charsets.UTF_8)
        assertEquals(
            "b0344c61d8db38535ca8afceaf0bf12b881dc200c9833da726e9376c2e32cff7",
            hex(SyncProtocol.hmacSha256(key, data))
        )
    }

    @Test
    fun deriveSessionKeys_producesSessionTransferAndBothProofs() {
        val p2pKey = "aa".repeat(32)
        val clientNonce = "01".repeat(16)
        val serverNonce = "02".repeat(16)
        val keys = SyncProtocol.deriveSessionKeys(p2pKey, clientNonce, serverNonce)

        val expectedSession = sha(
            SyncProtocol.hexToBytesStrict(p2pKey),
            SyncProtocol.hexToBytesStrict(clientNonce),
            SyncProtocol.hexToBytesStrict(serverNonce),
            "LumaCraft-P2P-Session-v2".toByteArray(Charsets.UTF_8)
        )
        val expectedTransfer = sha(
            SyncProtocol.hexToBytesStrict(p2pKey),
            SyncProtocol.hexToBytesStrict(clientNonce),
            SyncProtocol.hexToBytesStrict(serverNonce),
            "LumaCraft-P2P-Transfer-v2".toByteArray(Charsets.UTF_8)
        )
        assertEquals(hex(expectedSession), keys.sessionKeyHex)
        assertEquals(hex(expectedTransfer), keys.transferKeyHex)
        assertEquals(
            hex(hmac(expectedSession, "LCP2-CLIENT|$clientNonce|$serverNonce")),
            keys.clientProofHex
        )
        assertEquals(
            hex(hmac(expectedSession, "LCP2-SERVER|$clientNonce|$serverNonce")),
            keys.serverProofHex
        )
        assertNotEquals(keys.clientProofHex, keys.serverProofHex)
        // 32 字节密钥 / 32 字节 proof 的十六进制长度。
        assertEquals(64, keys.transferKeyHex.length)
        assertEquals(64, keys.clientProofHex.length)
    }

    @Test
    fun constantTimeEquals_isCaseInsensitiveAndLengthSafe() {
        assertTrue(SyncProtocol.constantTimeEquals("ABCDEF", "abcdef"))
        assertFalse(SyncProtocol.constantTimeEquals("abcdef", "abcdeg"))
        assertFalse(SyncProtocol.constantTimeEquals("abc", "abcd"))
    }

    // ---------------------------------------------------------------------
    // AES-256-GCM
    // ---------------------------------------------------------------------

    @Test
    fun aesGcm_roundtripWithHeaderAsAad() {
        val transferKey = ByteArray(32) { (it + 1).toByte() }
        val prefix = byteArrayOf(1, 2, 3, 4)
        val plaintext = "{\"hello\":\"世界\"}".toByteArray(Charsets.UTF_8)
        val header = SyncProtocol.encodeFrameHeader(
            SyncProtocol.P2pType.LIST_WORKFLOWS,
            SyncProtocol.P2P_FLAG_ENCRYPTED,
            P2pCrypto.maxEncryptedPayload(plaintext.size)
        )
        val payload = P2pCrypto.encrypt(transferKey, prefix, 1L, plaintext, header)
        assertEquals(
            SyncProtocol.P2P_NONCE_BYTES + plaintext.size + SyncProtocol.P2P_TAG_BYTES,
            payload.size
        )
        assertTrue(payload.copyOfRange(0, 4).contentEquals(prefix))
        assertEquals(1L, SyncProtocol.nonceCounter(payload.copyOfRange(0, 12)))
        assertEquals(
            String(plaintext, Charsets.UTF_8),
            String(P2pCrypto.decrypt(transferKey, payload, header), Charsets.UTF_8)
        )
    }

    @Test
    fun aesGcm_rejectsTamperingAndWrongAad() {
        val key = ByteArray(32) { 7 }
        val prefix = byteArrayOf(9, 8, 7, 6)
        val plaintext = "LumaCraft".toByteArray(Charsets.UTF_8)
        val header = SyncProtocol.encodeFrameHeader(
            SyncProtocol.P2pType.ACK,
            SyncProtocol.P2P_FLAG_ENCRYPTED,
            P2pCrypto.maxEncryptedPayload(plaintext.size)
        )
        val payload = P2pCrypto.encrypt(key, prefix, 1L, plaintext, header)
        val tampered = payload.copyOf()
        tampered[tampered.size - 1] = (tampered[tampered.size - 1].toInt() xor 0x01).toByte()
        assertThrows(AEADBadTagException::class.java) {
            P2pCrypto.decrypt(key, tampered, header)
        }
        val otherHeader = SyncProtocol.encodeFrameHeader(
            SyncProtocol.P2pType.ACK,
            SyncProtocol.P2P_FLAG_ENCRYPTED,
            P2pCrypto.maxEncryptedPayload(plaintext.size + 1)
        )
        assertThrows(AEADBadTagException::class.java) {
            P2pCrypto.decrypt(key, payload, otherHeader)
        }
        assertThrows(AEADBadTagException::class.java) {
            P2pCrypto.decrypt(key, payload.copyOf(20), header)
        }
    }

    @Test
    fun nonce_encodesPrefixAndBigEndianCounter() {
        val prefix = byteArrayOf(0xDE.toByte(), 0xAD.toByte(), 0xBE.toByte(), 0xEF.toByte())
        val nonce = SyncProtocol.buildNonce(prefix, 0x0102030405060708L)
        assertEquals(12, nonce.size)
        assertTrue(nonce.copyOfRange(0, 4).contentEquals(prefix))
        assertEquals(0x01, nonce[4].toInt())
        assertEquals(0x08, nonce[11].toInt())
        assertEquals(0x0102030405060708L, SyncProtocol.nonceCounter(nonce))
        assertThrows(IllegalArgumentException::class.java) {
            SyncProtocol.buildNonce(prefix, 0L)
        }
    }

    // ---------------------------------------------------------------------
    // 帧头 / 分片 / 校验
    // ---------------------------------------------------------------------

    @Test
    fun frameHeader_roundtripAndLimits() {
        val header = SyncProtocol.encodeFrameHeader(
            SyncProtocol.P2pType.PUT_CHUNK,
            SyncProtocol.P2P_FLAG_ENCRYPTED,
            SyncProtocol.P2P_MAX_FRAME_PAYLOAD
        )
        assertEquals(12, header.size)
        val parsed = SyncProtocol.parseFrameHeader(header)
        assertEquals(SyncProtocol.P2pType.PUT_CHUNK, parsed!!.type)
        assertTrue(parsed.encrypted)
        assertEquals(SyncProtocol.P2P_MAX_FRAME_PAYLOAD, parsed.payloadLength)

        assertThrows(IllegalArgumentException::class.java) {
            SyncProtocol.encodeFrameHeader(
                SyncProtocol.P2pType.PUT_CHUNK,
                0,
                SyncProtocol.P2P_MAX_FRAME_PAYLOAD + 1
            )
        }

        val badMagic = header.copyOf()
        badMagic[0] = 'X'.code.toByte()
        assertNull(SyncProtocol.parseFrameHeader(badMagic))

        val badReserved = header.copyOf()
        badReserved[6] = 1
        assertNull(SyncProtocol.parseFrameHeader(badReserved))

        val tooLong = header.copyOf()
        tooLong[8] = 0xFF.toByte()
        tooLong[9] = 0xFF.toByte()
        tooLong[10] = 0xFF.toByte()
        tooLong[11] = 0xFF.toByte()
        assertNull(SyncProtocol.parseFrameHeader(tooLong))

        assertNull(SyncProtocol.parseFrameHeader(ByteArray(8)))
    }

    @Test
    fun crc32_matchesKnownVector() {
        val value = SyncProtocol.crc32("123456789".toByteArray(Charsets.US_ASCII))
        assertEquals(0xCBF43926L, value)
        assertEquals(0L, SyncProtocol.crc32(ByteArray(0)))
    }

    @Test
    fun transferId_isDeterministicAndSizedForResumeKey() {
        val name = "IMG_0001.jpg"
        val size = 1_234_567L
        val modified = 1_730_000_000_000L
        val expected = hex(
            sha("$name|$size|$modified".toByteArray(Charsets.UTF_8))
        ).take(32)
        val actual = SyncProtocol.transferId(name, size, modified)
        assertEquals(expected, actual)
        assertEquals(32, actual.length)
        assertEquals(actual, SyncProtocol.transferId(name, size, modified))
        assertNotEquals(actual, SyncProtocol.transferId(name, size, modified + 1))
        assertNotEquals(actual, SyncProtocol.transferId(name, size + 1, modified))
        assertTrue(actual.all { Character.digit(it, 16) >= 0 })
    }

    @Test
    fun chunk_roundtripSupportsResumeFromAnyIndex() {
        val data = ByteArray(1000) { (it % 251).toByte() }
        val chunk = SyncProtocol.encodeChunk(7, data)
        val parsed = SyncProtocol.parseChunk(chunk)
        assertEquals(7, parsed!!.index)
        assertEquals(1000, parsed.dataLength)
        assertEquals(SyncProtocol.crc32(data), parsed.crc32)
        assertTrue(chunk.copyOfRange(12, chunk.size).contentEquals(data))

        // 最后一片可以是短分片。
        val tail = SyncProtocol.encodeChunk(8, data, 123)
        assertEquals(123, SyncProtocol.parseChunk(tail)!!.dataLength)

        // CRC/长度被篡改必须拒绝。
        val tampered = chunk.copyOf()
        tampered[12] = (tampered[12].toInt() xor 0xFF).toByte()
        assertNull(SyncProtocol.parseChunk(tampered))
        assertNull(SyncProtocol.parseChunk(chunk.copyOf(chunk.size - 1)))
        assertNull(SyncProtocol.parseChunk(ByteArray(11)))
    }

    @Test
    fun encryptedPayloadUpperBoundIncludedInFrameLimit() {
        assertEquals(
            SyncProtocol.P2P_NONCE_BYTES + 65536 + SyncProtocol.P2P_TAG_BYTES,
            P2pCrypto.maxEncryptedPayload(65536)
        )
        val header = SyncProtocol.encodeFrameHeader(
            SyncProtocol.P2pType.PUT_CHUNK,
            SyncProtocol.P2P_FLAG_ENCRYPTED,
            P2pCrypto.maxEncryptedPayload(SyncProtocol.P2P_CHUNK_SIZE)
        )
        assertEquals(
            P2pCrypto.maxEncryptedPayload(SyncProtocol.P2P_CHUNK_SIZE),
            SyncProtocol.parseFrameHeader(header)!!.payloadLength
        )
    }

    // ---------------------------------------------------------------------
    // 文件名 / BLE / 中继
    // ---------------------------------------------------------------------

    @Test
    fun resultFilenameSafety() {
        assertEquals("IMG_0001_pc.PNG", SyncProtocol.sanitizeResultFilename("IMG_0001_pc.PNG"))
        assertEquals(
            "evil_pc.png",
            SyncProtocol.sanitizeResultFilename("../../evil_pc.png")
        )
        assertEquals(
            "b_c_pc.png",
            SyncProtocol.sanitizeResultFilename("a\\b:c_pc.png")
        )
        assertEquals("noext.xyz.jpg", SyncProtocol.sanitizeResultFilename("noext.xyz"))
        assertTrue(SyncProtocol.sanitizeResultFilename(null).endsWith(".jpg"))
        assertEquals("image/png", SyncProtocol.resultMimeType("x.PNG"))
        assertEquals("image/webp", SyncProtocol.resultMimeType("x.webp"))
        assertEquals("image/jpeg", SyncProtocol.resultMimeType("x.heic"))
    }

    @Test
    fun bleTicketAndRelayValidation() {
        assertTrue(SyncProtocol.isValidBleTicket("0123456789abcdef"))
        assertFalse(SyncProtocol.isValidBleTicket("0123456789ABCDE"))
        assertFalse(SyncProtocol.isValidBleTicket("zzzzzzzzzzzzzzzz"))
        assertFalse(SyncProtocol.isValidBleTicket(null))

        assertTrue(SyncProtocol.isValidRelayRoom("a1b2c3d4"))
        assertFalse(SyncProtocol.isValidRelayRoom("a1b2c3d"))
        assertFalse(SyncProtocol.isValidRelayRoom("zzzzzzzz"))
        assertTrue(SyncProtocol.isValidRelayHost("relay.example.com"))
        assertTrue(SyncProtocol.isValidRelayHost("192.168.1.5"))
        assertFalse(SyncProtocol.isValidRelayHost("bad host"))
        assertFalse(SyncProtocol.isValidRelayHost(""))

        assertEquals(
            "LCP2-RELAY a1b2c3d4 phone\n",
            SyncProtocol.encodeRelayHello("A1B2C3D4", "phone")
        )
        assertThrows(IllegalArgumentException::class.java) {
            SyncProtocol.encodeRelayHello("xyz", "phone")
        }
        assertThrows(IllegalArgumentException::class.java) {
            SyncProtocol.encodeRelayHello("a1b2c3d4", "tablet")
        }
    }

    @Test
    fun p2pKeyIdNeverExposesFullKey() {
        val key = "0123456789abcdef" + "ff".repeat(24)
        assertEquals("01234567", SyncProtocol.p2pKeyId(key))
        assertEquals(8, SyncProtocol.p2pKeyId(key).length)
        assertEquals("", SyncProtocol.p2pKeyId(null))
    }

    @Test
    fun randomHex_hasRequestedLengthAndLowercaseHex() {
        val key = SyncProtocol.newClientKey()
        assertEquals(64, key.length)
        assertTrue(SyncProtocol.isValidHex64(key))
        assertTrue(key.all { it in '0'..'9' || it in 'a'..'f' })
        assertNotEquals(SyncProtocol.newClientKey(), SyncProtocol.newClientKey())
    }

    // ---------------------------------------------------------------------
    // 测试内部工具（独立实现，避免与被测代码共用实现）
    // ---------------------------------------------------------------------

    private fun sha(vararg parts: ByteArray): ByteArray {
        val digest = MessageDigest.getInstance("SHA-256")
        for (part in parts) digest.update(part)
        return digest.digest()
    }

    private fun hmac(key: ByteArray, data: String): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(key, "HmacSHA256"))
        return mac.doFinal(data.toByteArray(Charsets.UTF_8))
    }

    private fun hex(bytes: ByteArray): String = buildString(bytes.size * 2) {
        for (byte in bytes) {
            val value = byte.toInt() and 0xFF
            append("0123456789abcdef"[value ushr 4])
            append("0123456789abcdef"[value and 0x0F])
        }
    }
}
