package com.lumacraft.gallery.sync

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * 同步协议纯逻辑单测：发现包、JSON 响应、文件名清洗与 percent-encode、基础校验。
 * 不依赖 Android 环境。
 */
class SyncProtocolTest {

    private val token64 = "a1".repeat(32)

    // ---------------------------------------------------------------------
    // 发现
    // ---------------------------------------------------------------------

    @Test
    fun discoveryPacket_usesProtocolLiteralAndPorts() {
        assertEquals("LUMACRAFT_DISCOVER_V1", SyncProtocol.DISCOVERY_REQUEST)
        assertEquals(47822, SyncProtocol.DISCOVERY_PORT)
        assertEquals(47821, SyncProtocol.HTTP_PORT)
        assertEquals(1_500L, SyncProtocol.DISCOVERY_WINDOW_MS)
        val payload = SyncProtocol.DISCOVERY_REQUEST.toByteArray(Charsets.UTF_8)
        assertEquals(21, payload.size)
        assertEquals("LUMACRAFT_DISCOVER_V1", String(payload, Charsets.UTF_8))
    }

    @Test
    fun parseDiscoveryReply_acceptsValidAnnouncement() {
        val endpoint = SyncProtocol.parseDiscoveryReply(
            """{"service":"lumacraft-sync","version":1,"name":"DESKTOP-XXX","ip":"192.168.1.10","port":47821}"""
        )
        assertNotNull(endpoint)
        assertEquals("DESKTOP-XXX", endpoint!!.name)
        assertEquals("192.168.1.10", endpoint.ip)
        assertEquals(47821, endpoint.port)
        assertEquals("192.168.1.10:47821", endpoint.address)
    }

    @Test
    fun parseDiscoveryReply_usesSenderIpWhenJsonOmitsIt() {
        val endpoint = SyncProtocol.parseDiscoveryReply(
            """{"service":"lumacraft-sync","version":1,"name":"PC-HOME","port":47821}""",
            senderIp = "10.0.0.7"
        )
        assertNotNull(endpoint)
        assertEquals("10.0.0.7", endpoint!!.ip)
    }

    @Test
    fun parseDiscoveryReply_rejectsWrongServiceVersionOrInvalidFields() {
        assertNull(
            SyncProtocol.parseDiscoveryReply(
                """{"service":"other-service","version":1,"name":"PC","ip":"10.0.0.2"}"""
            )
        )
        assertNull(
            SyncProtocol.parseDiscoveryReply(
                """{"service":"lumacraft-sync","version":0,"name":"PC","ip":"10.0.0.2"}"""
            )
        )
        assertNull(
            SyncProtocol.parseDiscoveryReply(
                """{"service":"lumacraft-sync","version":1,"name":"","ip":"10.0.0.2"}"""
            )
        )
        assertNull(
            SyncProtocol.parseDiscoveryReply(
                """{"service":"lumacraft-sync","version":1,"name":"PC","ip":"999.1.1.1"}"""
            )
        )
        assertNull(
            SyncProtocol.parseDiscoveryReply(
                """{"service":"lumacraft-sync","version":1,"name":"PC","ip":"10.0.0.2","port":70000}"""
            )
        )
        assertNull(SyncProtocol.parseDiscoveryReply("not json"))
        assertNull(SyncProtocol.parseDiscoveryReply(""))
    }

    @Test
    fun dedupeByIp_keepsFirstReplyPerComputer() {
        val first = SyncEndpoint("DESKTOP-A", "192.168.1.10", 47821)
        val duplicate = SyncEndpoint("DESKTOP-A-other-name", "192.168.1.10", 47821)
        val second = SyncEndpoint("DESKTOP-B", "192.168.1.11", 47821)
        val deduped = SyncProtocol.dedupeByIp(listOf(first, duplicate, second))
        assertEquals(2, deduped.size)
        assertEquals("DESKTOP-A", deduped[0].name)
        assertEquals("DESKTOP-B", deduped[1].name)
    }

    // ---------------------------------------------------------------------
    // HTTP JSON
    // ---------------------------------------------------------------------

    @Test
    fun pingResponse_parsesAndValidatesService() {
        val ping = SyncProtocol.parsePingResponse(
            """{"service":"lumacraft-sync","version":1,"name":"DESKTOP-XXX"}"""
        )
        assertEquals("lumacraft-sync", ping.service)
        assertEquals(1, ping.version)
        assertEquals("DESKTOP-XXX", ping.name)

        assertThrows(SyncProtocolException::class.java) {
            SyncProtocol.parsePingResponse(
                """{"service":"evil","version":1,"name":"PC"}"""
            )
        }
        assertThrows(SyncProtocolException::class.java) {
            SyncProtocol.parsePingResponse("""{"service":"lumacraft-sync"}""")
        }
    }

    @Test
    fun pairRequest_containsCodeAndDevice() {
        val raw = SyncProtocol.encodePairRequest("123456", "Xiaomi 24069RA21C")
        val json = JSONObject(raw)
        assertEquals("123456", json.getString("code"))
        assertEquals("Xiaomi 24069RA21C", json.getString("device"))
    }

    @Test
    fun pairRequest_v2AddsClientKeyAndBleTicket() {
        val clientKey = "ab".repeat(32)
        val ticket = "0123456789abcdef"
        val raw = SyncProtocol.encodePairRequest(
            code = "",
            device = "Pixel 9",
            clientKey = clientKey,
            bleTicket = ticket
        )
        val json = JSONObject(raw)
        assertFalse(json.has("code"))
        assertEquals(clientKey, json.getString("clientKey"))
        assertEquals(ticket, json.getString("bleTicket"))

        val codeOnly = JSONObject(
            SyncProtocol.encodePairRequest("123456", "Pixel 9", clientKey)
        )
        assertTrue(codeOnly.has("code"))
        assertFalse(codeOnly.has("bleTicket"))
        assertThrows(SyncProtocolException::class.java) {
            SyncProtocol.encodePairRequest("", "Pixel 9")
        }
        assertThrows(SyncProtocolException::class.java) {
            SyncProtocol.encodePairRequest("", "Pixel 9", bleTicket = "abc")
        }
    }

    @Test
    fun pairRequest_includesInstallDeviceIdForPerDeviceIsolation() {
        val deviceId = "0123456789abcdef0123456789abcdef"
        val json = JSONObject(
            SyncProtocol.encodePairRequest(
                "123456", "Pixel 9", deviceId = deviceId
            )
        )
        assertEquals(deviceId, json.getString("deviceId"))

        assertThrows(SyncProtocolException::class.java) {
            SyncProtocol.encodePairRequest("123456", "Pixel 9", deviceId = "abc")
        }
    }

    @Test
    fun pairResponse_parsesDirectHostCandidatesAndRejectsInvalid() {
        val credentials = SyncProtocol.parsePairResponse(
            """{"token":"$token64","serverName":"PC","p2pPort":47823,
               "p2pHosts":["192.168.1.9","2408:8207:1234:5678:abcd:ef01:2345:6789","not-an-ip","fe80::1%wlan0"]}"""
        )
        assertEquals(listOf("192.168.1.9", "2408:8207:1234:5678:abcd:ef01:2345:6789"), credentials.p2pHosts)
        assertTrue(SyncProtocol.isValidIpv6("2408:8207::1"))
        assertTrue(SyncProtocol.isValidIpv6("[2408:8207::1]"))
        assertFalse(SyncProtocol.isValidIpv6("192.168.1.9"))
        assertFalse(SyncProtocol.isValidIpv6("::::"))
        assertTrue(SyncProtocol.isValidIpHost("192.168.1.9"))
    }

    @Test
    fun pairResponse_parsesTokenAndServerName() {
        val credentials = SyncProtocol.parsePairResponse(
            """{"token":"$token64","serverName":"DESKTOP-XXX"}"""
        )
        assertEquals(token64, credentials.token)
        assertEquals("DESKTOP-XXX", credentials.serverName)

        val fallback = SyncProtocol.parsePairResponse("""{"token":"$token64"}""")
        assertEquals("LumaCraft PC", fallback.serverName)
    }

    @Test
    fun pairResponse_v2ParsesP2pKeyPortAndRelay() {
        val p2pKey = "cd".repeat(32)
        val credentials = SyncProtocol.parsePairResponse(
            """{"token":"$token64","serverName":"DESKTOP","p2pKey":"$p2pKey","p2pPort":47823,
               "relay":{"host":"relay.example.com","port":47824,"room":"a1b2c3d4"}}"""
        )
        assertEquals(p2pKey, credentials.p2pKey)
        assertEquals(47823, credentials.p2pPort)
        assertNotNull(credentials.relay)
        assertEquals("relay.example.com", credentials.relay!!.host)
        assertEquals(47824, credentials.relay!!.port)
        assertEquals("a1b2c3d4", credentials.relay!!.room)
        assertTrue(credentials.relay!!.isValid)

        // 旧电脑无 p2pKey/relay：保持 v1 兼容默认值。
        val legacy = SyncProtocol.parsePairResponse("""{"token":"$token64"}""")
        assertNull(legacy.p2pKey)
        assertEquals(SyncProtocol.P2P_PORT, legacy.p2pPort)
        assertNull(legacy.relay)

        // 非法 relay 直接忽略，不影响配对。
        val badRelay = SyncProtocol.parsePairResponse(
            """{"token":"$token64","relay":{"host":"","port":0,"room":"xyz"}}"""
        )
        assertNull(badRelay.relay)

        assertThrows(SyncProtocolException::class.java) {
            SyncProtocol.parsePairResponse("""{"token":"$token64","p2pKey":"abc"}""")
        }
    }

    @Test
    fun pairResponse_rejectsMissingOrMalformedToken() {
        assertThrows(SyncProtocolException::class.java) {
            SyncProtocol.parsePairResponse("""{"serverName":"PC"}""")
        }
        assertThrows(SyncProtocolException::class.java) {
            SyncProtocol.parsePairResponse("""{"token":"abc"}""")
        }
        assertThrows(SyncProtocolException::class.java) {
            SyncProtocol.parsePairResponse("not json")
        }
    }

    @Test
    fun uploadResponse_parsesSavedNameAndBytes() {
        val receipt = SyncProtocol.parseUploadResponse(
            """{"saved":"LumaCamera_20261201_221533_355.jpg","bytes":4523974}"""
        )
        assertEquals("LumaCamera_20261201_221533_355.jpg", receipt.saved)
        assertEquals(4523974L, receipt.bytes)

        assertThrows(SyncProtocolException::class.java) {
            SyncProtocol.parseUploadResponse("""{"bytes":123}""")
        }
        assertThrows(SyncProtocolException::class.java) {
            SyncProtocol.parseUploadResponse("""{"saved":"a.jpg"}""")
        }
    }

    @Test
    fun statusResponse_parsesFieldsAndDefaults() {
        val status = SyncProtocol.parseStatusResponse(
            """{"paired":true,"received":12,"folder":"C:\\Users\\me\\Pictures\\LumaCraft Sync"}"""
        )
        assertTrue(status.paired)
        assertEquals(12, status.received)
        assertEquals("C:\\Users\\me\\Pictures\\LumaCraft Sync", status.folder)

        val defaults = SyncProtocol.parseStatusResponse("{}")
        assertFalse(defaults.paired)
        assertEquals(0, defaults.received)
        assertEquals("", defaults.folder)
    }

    @Test
    fun parseErrorCode_extractsErrorAndIgnoresInvalidJson() {
        assertEquals("invalid_code", SyncProtocol.parseErrorCode("""{"error":"invalid_code"}"""))
        assertNull(SyncProtocol.parseErrorCode("""{"message":"nope"}"""))
        assertNull(SyncProtocol.parseErrorCode("bad json"))
        assertNull(SyncProtocol.parseErrorCode(null))
    }

    // ---------------------------------------------------------------------
    // 文件名 / 头部编码
    // ---------------------------------------------------------------------

    @Test
    fun percentEncode_encodesUtf8AndReservedChars() {
        assertEquals(
            "%E6%88%91%E7%9A%84%20%E7%85%A7%E7%89%87%20%281%29.jpg",
            SyncProtocol.percentEncode("我的 照片 (1).jpg")
        )
        assertEquals(
            "LumaCamera_20261201_221533_355.jpg",
            SyncProtocol.percentEncode("LumaCamera_20261201_221533_355.jpg")
        )
        assertEquals("a%2Bb%25c%2Fd", SyncProtocol.percentEncode("a+b%c/d"))
        assertEquals("-_.~", SyncProtocol.percentEncode("-_.~"))
        assertEquals("%E4%B8%AD", SyncProtocol.percentEncode("中"))
    }

    @Test
    fun sanitizeUploadFilename_stripsPathAndUnsafeCharacters() {
        assertEquals(
            "evil name.jpg",
            SyncProtocol.sanitizeUploadFilename("../../evil name.jpg", "image/jpeg")
        )
        assertEquals(
            "b_c_.jpg",
            SyncProtocol.sanitizeUploadFilename("a\\b:c?.jpg", "image/jpeg")
        )
        assertEquals(
            "我的 照片.PNG",
            SyncProtocol.sanitizeUploadFilename("我的 照片.PNG", "image/png")
        )
    }

    @Test
    fun sanitizeUploadFilename_appendsExtensionAndFallsBack() {
        assertEquals(
            "IMG_0001.png",
            SyncProtocol.sanitizeUploadFilename("IMG_0001", "image/png")
        )
        assertEquals(
            "clip.jpg",
            SyncProtocol.sanitizeUploadFilename("clip", null)
        )
        val fallback = SyncProtocol.sanitizeUploadFilename(null, "image/jpeg")
        assertTrue(fallback.startsWith("LumaCraft_"))
        assertTrue(fallback.endsWith(".jpg"))
        val blank = SyncProtocol.sanitizeUploadFilename("   ...   ", "image/webp")
        assertTrue(blank.startsWith("LumaCraft_"))
        assertTrue(blank.endsWith(".webp"))
    }

    @Test
    fun sanitizeUploadFilename_limitsLength() {
        val longName = "x".repeat(300) + ".jpg"
        val sanitized = SyncProtocol.sanitizeUploadFilename(longName, "image/jpeg")
        assertTrue(sanitized.length <= 129)
        assertTrue(sanitized.endsWith(".jpg"))
    }

    @Test
    fun extensionForMime_mapsCommonVisualTypes() {
        assertEquals("jpg", SyncProtocol.extensionForMime("image/jpeg"))
        assertEquals("jpg", SyncProtocol.extensionForMime("IMAGE/JPEG; charset=binary"))
        assertEquals("png", SyncProtocol.extensionForMime("image/png"))
        assertEquals("heic", SyncProtocol.extensionForMime("image/heic"))
        assertEquals("mp4", SyncProtocol.extensionForMime("video/mp4"))
        assertNull(SyncProtocol.extensionForMime("application/pdf"))
        assertNull(SyncProtocol.extensionForMime(null))
    }

    // ---------------------------------------------------------------------
    // 校验
    // ---------------------------------------------------------------------

    @Test
    fun pairingCodeValidation() {
        assertTrue(SyncProtocol.isValidPairingCode("012345"))
        assertFalse(SyncProtocol.isValidPairingCode("12345"))
        assertFalse(SyncProtocol.isValidPairingCode("1234567"))
        assertFalse(SyncProtocol.isValidPairingCode("12345a"))
        assertFalse(SyncProtocol.isValidPairingCode(""))
    }

    @Test
    fun ipv4Validation() {
        assertTrue(SyncProtocol.isValidIpv4("192.168.1.10"))
        assertTrue(SyncProtocol.isValidIpv4("0.0.0.0"))
        assertTrue(SyncProtocol.isValidIpv4("255.255.255.255"))
        assertFalse(SyncProtocol.isValidIpv4("256.1.1.1"))
        assertFalse(SyncProtocol.isValidIpv4("192.168.1"))
        assertFalse(SyncProtocol.isValidIpv4("192.168.1.a"))
        assertFalse(SyncProtocol.isValidIpv4(""))
        assertFalse(SyncProtocol.isValidIpv4("desktop.local"))
    }

    @Test
    fun tokenAndPortValidation() {
        assertTrue(SyncProtocol.isValidToken(token64))
        assertTrue(SyncProtocol.isValidToken("A1".repeat(32)))
        assertFalse(SyncProtocol.isValidToken("a".repeat(63)))
        assertFalse(SyncProtocol.isValidToken("g".repeat(64)))
        assertTrue(SyncProtocol.isValidPort(47821))
        assertTrue(SyncProtocol.isValidPort(1))
        assertTrue(SyncProtocol.isValidPort(65535))
        assertFalse(SyncProtocol.isValidPort(0))
        assertFalse(SyncProtocol.isValidPort(65536))
    }
}
