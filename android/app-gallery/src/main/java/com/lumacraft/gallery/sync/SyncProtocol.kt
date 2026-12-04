package com.lumacraft.gallery.sync

import org.json.JSONObject
import java.net.Inet6Address
import java.net.InetAddress
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/**
 * 同步协议的纯逻辑层：发现包、配对/上传/状态 JSON、文件名规范化与 percent-encode。
 *
 * 这里不依赖 Android API（只依赖 org.json 与 JDK），可在 JVM 单元测试中直接验证。
 * 所有解析方法对损坏/恶意输入都做防御：发现包解析失败返回 null，业务响应解析失败抛
 * [SyncProtocolException]（由 [SyncClient] 包装成明确的异常类型）。
 */
object SyncProtocol {

    const val DISCOVERY_PORT = 47822
    const val HTTP_PORT = 47821
    const val DISCOVERY_REQUEST = "LUMACRAFT_DISCOVER_V1"
    const val SERVICE_NAME = "lumacraft-sync"
    const val VERSION = 1

    // ---------------------------------------------------------------------
    // P2P v2（docs/p2p-v2.md）
    // ---------------------------------------------------------------------

    /** 局域网直连 LCP2 端口。 */
    const val P2P_PORT = 47823

    /** 远程中继端口。 */
    const val RELAY_PORT = 47824

    const val P2P_MAGIC = "LCF2"
    const val P2P_FRAME_HEADER_BYTES = 12

    /** 单帧 payload 上限：1 MiB + 64。 */
    const val P2P_MAX_FRAME_PAYLOAD = 1 * 1024 * 1024 + 64

    /** 上传/结果分片明文大小。 */
    const val P2P_CHUNK_SIZE = 64 * 1024

    const val P2P_FLAG_ENCRYPTED = 1
    const val P2P_NONCE_BYTES = 12
    const val P2P_TAG_BYTES = 16
    const val P2P_NONCE_PREFIX_BYTES = 4

    const val P2P_CONNECT_TIMEOUT_MS = 15_000
    const val P2P_HANDSHAKE_TIMEOUT_MS = 15_000
    const val P2P_IDLE_TIMEOUT_MS = 5 * 60_000L

    /** 中继房间等待第二方上限（协议要求 60 秒，留 5 秒余量）。 */
    const val P2P_RELAY_WAIT_TIMEOUT_MS = 65_000

    /** 电脑端结果文件上限 4 GB（视频），客户端提前拒绝。 */
    const val P2P_MAX_RESULT_BYTES = 4L * 1024L * 1024L * 1024L

    /** 一次批量处理最多 50 张。 */
    const val P2P_MAX_BATCH_PHOTOS = 50

    /** 客户端 BLE 票据固定 8 字节 / 16 位十六进制。 */
    const val BLE_TICKET_HEX_LENGTH = 16
    const val BLE_MANUFACTURER_ID = 0xFFFF
    const val BLE_SERVICE_PREFIX = "L2B1"
    const val BLE_SCAN_WINDOW_MS = 5_000L

    /** p2pKey 前 8 位十六进制，只用于日志/界面，绝不打印完整密钥。 */
    fun p2pKeyId(p2pKeyHex: String?): String =
        p2pKeyHex.orEmpty().trim().take(8).lowercase(Locale.US)

    /** 生成 32 字节随机会话材料（clientKey / nonce 等），小写十六进制。 */
    fun randomHex(byteCount: Int = 32): String {
        val bytes = ByteArray(byteCount)
        java.security.SecureRandom().nextBytes(bytes)
        return bytesToHex(bytes)
    }

    /** 新客户端配对时生成的 clientKey（32 字节随机数）。 */
    fun newClientKey(): String = randomHex(32)

    // LCP2 消息类型。
    object P2pType {
        const val HELLO = 1
        const val CHALLENGE = 2
        const val AUTH = 3
        const val AUTH_OK = 4
        const val ERROR = 5

        const val LIST_WORKFLOWS = 10
        const val WORKFLOWS = 11
        const val LIST_RESULTS = 12
        const val PC_RESULTS = 13
        const val GET_RESULT = 14
        const val LIST_ALBUM = 15
        const val ALBUM_FILES = 16
        const val GET_ALBUM_FILE = 17
        const val GET_THUMB = 18

        const val PUT_BEGIN = 20
        const val PUT_CHUNK = 21
        const val PUT_END = 22
        const val ACK = 23

        const val JOB_ACCEPTED = 30
        const val JOB_PROGRESS = 31
        const val RESULT_BEGIN = 32
        const val RESULT_CHUNK = 33
        const val RESULT_END = 34
        const val JOB_ERROR = 35

        const val CANCEL = 40
    }

    /** 协议要求等待 1.5 秒收集广播回复。 */
    const val DISCOVERY_WINDOW_MS = 1_500L

    /** HTTP 连接/读取超时。 */
    const val HTTP_TIMEOUT_MS = 10_000

    /** 电脑端拒绝超过 4 GB 的文件，客户端提前拦截。 */
    const val MAX_UPLOAD_BYTES = 4L * 1024L * 1024L * 1024L

    const val PAIR_CODE_LENGTH = 6

    private const val MAX_FILENAME_LENGTH = 120
    private const val MAX_EXTENSION_LENGTH = 8

    private val TOKEN_PATTERN = Regex("^[0-9a-fA-F]{64}$")
    private val INVALID_FILENAME_CHARS = Regex("[\\\\/:*?\"<>|]")
    private val HEX = "0123456789ABCDEF".toCharArray()

    // ---------------------------------------------------------------------
    // 发现
    // ---------------------------------------------------------------------

    /**
     * 解析电脑对 "LUMACRAFT_DISCOVER_V1" 的回复。
     *
     * @param senderIp UDP 数据包来源地址；部分实现可能不在 JSON 中回填 ip 字段。
     * @return 合法回复返回端点，任何不合法内容返回 null（发现阶段不抛异常）。
     */
    fun parseDiscoveryReply(raw: String, senderIp: String? = null): SyncEndpoint? {
        if (raw.isBlank()) return null
        return try {
            val json = JSONObject(raw)
            if (json.optString("service") != SERVICE_NAME) return null
            if (json.optInt("version", 0) < VERSION) return null
            val name = json.optString("name").trim()
            val ip = json.optString("ip").trim().ifBlank { senderIp?.trim().orEmpty() }
            val port = json.optInt("port", HTTP_PORT)
            if (name.isEmpty() || !isValidIpv4(ip) || !isValidPort(port)) {
                null
            } else {
                SyncEndpoint(name = name, ip = ip, port = port)
            }
        } catch (e: Exception) {
            null
        }
    }

    /** 按 IP 去重，保留第一次出现的电脑（扫描期间同一台电脑可能回复多次）。 */
    fun dedupeByIp(endpoints: Iterable<SyncEndpoint>): List<SyncEndpoint> {
        val result = LinkedHashMap<String, SyncEndpoint>()
        for (endpoint in endpoints) {
            if (endpoint.ip.isBlank()) continue
            if (!result.containsKey(endpoint.ip)) {
                result[endpoint.ip] = endpoint
            }
        }
        return result.values.toList()
    }

    // ---------------------------------------------------------------------
    // HTTP 响应
    // ---------------------------------------------------------------------

    fun parsePingResponse(raw: String): PingInfo {
        val json = parseObject(raw, "ping")
        val service = json.optString("service").trim()
        if (service != SERVICE_NAME) {
            throw SyncProtocolException("ping 响应 service 不匹配：$service")
        }
        val version = json.optInt("version", 0)
        if (version < VERSION) {
            throw SyncProtocolException("电脑端协议版本过低：$version")
        }
        val name = json.optString("name").trim()
        if (name.isEmpty()) throw SyncProtocolException("ping 响应缺少电脑名")
        return PingInfo(service = service, version = version, name = name)
    }

    /**
     * 构造 POST /api/pair 的 JSON 请求体（P2P v2）。
     *
     * `code` 与 `bleTicket` 至少提供一个；[clientKey] 为 32 字节随机会话材料
     * 的小写十六进制，电脑据此与 serverKey 派生 p2pKey。
     */
    fun encodePairRequest(
        code: String,
        device: String,
        clientKey: String? = null,
        bleTicket: String? = null,
        deviceId: String? = null
    ): String {
        val ticket = bleTicket?.trim()?.ifBlank { null }
        if (code.isBlank() && ticket == null) {
            throw SyncProtocolException("配对码与蓝牙票据至少提供一个")
        }
        val json = JSONObject().put("device", device)
        // 安装级设备 ID 只用于电脑区分同名设备；非密钥，不显示、不写日志。
        if (!deviceId.isNullOrBlank()) {
            val id = deviceId.trim().lowercase(Locale.US)
            if (id.length != 32 || id.any { it !in '0'..'9' && it !in 'a'..'f' }) {
                throw SyncProtocolException("deviceId 必须是 32 位十六进制")
            }
            json.put("deviceId", id)
        }
        if (code.isNotBlank()) json.put("code", code)
        if (!clientKey.isNullOrBlank()) {
            if (!isValidHex64(clientKey)) {
                throw SyncProtocolException("clientKey 必须是 64 位十六进制")
            }
            json.put("clientKey", clientKey.lowercase(Locale.US))
        }
        if (ticket != null) {
            if (!isValidBleTicket(ticket)) {
                throw SyncProtocolException("bleTicket 必须是 16 位十六进制")
            }
            json.put("bleTicket", ticket.lowercase(Locale.US))
        }
        return json.toString()
    }

    fun parsePairResponse(raw: String): PairCredentials {
        val json = parseObject(raw, "pair")
        val token = json.optString("token").trim()
        if (!isValidToken(token)) {
            throw SyncProtocolException("配对响应缺少有效的 64 位十六进制 token")
        }
        val serverName = json.optString("serverName").trim().ifBlank { "LumaCraft PC" }
        val p2pKey = json.optString("p2pKey").trim().ifBlank { null }
        if (p2pKey != null && !isValidHex64(p2pKey)) {
            throw SyncProtocolException("配对响应 p2pKey 不是 64 位十六进制")
        }
        val rawPort = json.optInt("p2pPort", 0)
        val p2pPort = if (isValidPort(rawPort)) rawPort else P2P_PORT
        val relay = parseRelayInfo(json.optJSONObject("relay"))
        val hosts = ArrayList<String>(4)
        val hostArray = json.optJSONArray("p2pHosts")
        if (hostArray != null) {
            for (index in 0 until hostArray.length()) {
                val host = hostArray.optString(index).trim()
                if (host.isNotEmpty() && isValidIpHost(host) &&
                    !host.lowercase(Locale.US).startsWith("fe80:") &&
                    hosts.none { it.equals(host, ignoreCase = true) }
                ) {
                    hosts.add(host)
                }
            }
        }
        return PairCredentials(
            token = token,
            serverName = serverName,
            p2pKey = p2pKey?.lowercase(Locale.US),
            p2pPort = p2pPort,
            p2pHosts = hosts,
            relay = relay
        )
    }

    /** 解析配对响应里的 relay 对象；缺失或字段无效时返回 null。 */
    fun parseRelayInfo(json: JSONObject?): RelayInfo? {
        if (json == null) return null
        val host = json.optString("host").trim()
        val room = json.optString("room").trim()
        val port = json.optInt("port", 0)
        if (host.isEmpty() || !isValidRelayHost(host)) return null
        if (!isValidPort(port)) return null
        if (!isValidRelayRoom(room)) return null
        return RelayInfo(host = host, port = port, room = room.lowercase(Locale.US))
    }

    // ---------------------------------------------------------------------
    // P2P 帧 / 分片 / 密钥
    // ---------------------------------------------------------------------

    data class P2pFrameHeader(
        val type: Int,
        val flags: Int,
        val payloadLength: Int
    ) {
        val encrypted: Boolean get() = flags and P2P_FLAG_ENCRYPTED != 0
    }

    /** 构造 12 字节明文帧头。 */
    fun encodeFrameHeader(type: Int, flags: Int, payloadLength: Int): ByteArray {
        require(type in 0..255) { "帧类型越界：$type" }
        require(flags in 0..255) { "flags 越界：$flags" }
        require(payloadLength in 0..P2P_MAX_FRAME_PAYLOAD) { "payload 超过上限" }
        val header = ByteArray(P2P_FRAME_HEADER_BYTES)
        header[0] = 'L'.code.toByte()
        header[1] = 'C'.code.toByte()
        header[2] = 'F'.code.toByte()
        header[3] = '2'.code.toByte()
        header[4] = type.toByte()
        header[5] = flags.toByte()
        // 6..7 保留必须为 0。
        header[8] = (payloadLength ushr 24).toByte()
        header[9] = (payloadLength ushr 16).toByte()
        header[10] = (payloadLength ushr 8).toByte()
        header[11] = payloadLength.toByte()
        return header
    }

    /** 解析并校验 12 字节帧头；魔数/保留位/长度不合法返回 null。 */
    fun parseFrameHeader(header: ByteArray, offset: Int = 0): P2pFrameHeader? {
        if (header.size - offset < P2P_FRAME_HEADER_BYTES) return null
        if (header[offset] != 'L'.code.toByte() ||
            header[offset + 1] != 'C'.code.toByte() ||
            header[offset + 2] != 'F'.code.toByte() ||
            header[offset + 3] != '2'.code.toByte()
        ) {
            return null
        }
        if (header[offset + 6].toInt() != 0 || header[offset + 7].toInt() != 0) return null
        val type = header[offset + 4].toInt() and 0xFF
        val flags = header[offset + 5].toInt() and 0xFF
        val length = ((header[offset + 8].toInt() and 0xFF) shl 24) or
            ((header[offset + 9].toInt() and 0xFF) shl 16) or
            ((header[offset + 10].toInt() and 0xFF) shl 8) or
            (header[offset + 11].toInt() and 0xFF)
        if (length < 0 || length > P2P_MAX_FRAME_PAYLOAD) return null
        return P2pFrameHeader(type = type, flags = flags, payloadLength = length)
    }

    /** AES-GCM nonce = 4 字节发送方前缀 || 8 字节计数器 BE。 */
    fun buildNonce(prefix: ByteArray, counter: Long): ByteArray {
        require(prefix.size == P2P_NONCE_PREFIX_BYTES) { "nonce 前缀必须 4 字节" }
        require(counter > 0L) { "帧计数器从 1 开始" }
        val nonce = ByteArray(P2P_NONCE_BYTES)
        System.arraycopy(prefix, 0, nonce, 0, P2P_NONCE_PREFIX_BYTES)
        for (i in 0 until 8) {
            nonce[4 + i] = (counter ushr ((7 - i) * 8)).toByte()
        }
        return nonce
    }

    fun nonceCounter(nonce: ByteArray): Long {
        require(nonce.size == P2P_NONCE_BYTES) { "nonce 必须 12 字节" }
        var value = 0L
        for (i in 4 until 12) {
            value = (value shl 8) or (nonce[i].toLong() and 0xFF)
        }
        return value
    }

    /** 上传/结果分片二进制明文：index u32 BE + dataLen u32 BE + crc32 u32 BE + data。 */
    fun encodeChunk(index: Int, data: ByteArray, length: Int = data.size): ByteArray {
        require(index >= 0) { "分片下标必须非负" }
        require(length in 0..data.size) { "分片长度非法" }
        val out = ByteArray(12 + length)
        out[0] = (index ushr 24).toByte()
        out[1] = (index ushr 16).toByte()
        out[2] = (index ushr 8).toByte()
        out[3] = index.toByte()
        out[4] = (length ushr 24).toByte()
        out[5] = (length ushr 16).toByte()
        out[6] = (length ushr 8).toByte()
        out[7] = length.toByte()
        val crc = crc32(data, 0, length)
        out[8] = (crc ushr 24).toByte()
        out[9] = (crc ushr 16).toByte()
        out[10] = (crc ushr 8).toByte()
        out[11] = crc.toByte()
        System.arraycopy(data, 0, out, 12, length)
        return out
    }

    data class ChunkInfo(
        val index: Int,
        val dataLength: Int,
        val crc32: Long,
        val dataOffset: Int = 12
    )

    /** 解析分片头；长度越界或 CRC 不符返回 null（调用方按 bad_frame 处理）。 */
    fun parseChunk(payload: ByteArray): ChunkInfo? {
        if (payload.size < 12) return null
        val index = readU32(payload, 0)
        val dataLength = readU32(payload, 4)
        val expectedCrc = readU32(payload, 8).toLong() and 0xFFFFFFFFL
        if (index < 0 || dataLength < 0) return null
        if (dataLength > payload.size - 12) return null
        if (payload.size - 12 != dataLength) return null
        val actualCrc = crc32(payload, 12, dataLength)
        if (actualCrc != expectedCrc) return null
        return ChunkInfo(index = index, dataLength = dataLength, crc32 = actualCrc)
    }

    /** CRC32（IEEE）；返回无符号 32 位值。 */
    fun crc32(data: ByteArray, offset: Int = 0, length: Int = data.size - offset): Long {
        require(offset >= 0 && length >= 0 && offset + length <= data.size) {
            "CRC32 范围非法"
        }
        val crc = java.util.zip.CRC32()
        crc.update(data, offset, length)
        return crc.value and 0xFFFFFFFFL
    }

    /** transferId = SHA256(fileName|size|lastModifiedMs) 前 32 位十六进制。 */
    fun transferId(fileName: String, size: Long, lastModifiedMs: Long): String {
        val material = "$fileName|$size|$lastModifiedMs".toByteArray(Charsets.UTF_8)
        return sha256Hex(material).take(32)
    }

    /** 完整文件 SHA-256（小写十六进制）。 */
    fun sha256Hex(vararg parts: ByteArray): String = bytesToHex(sha256(*parts))

    fun sha256(vararg parts: ByteArray): ByteArray {
        val digest = java.security.MessageDigest.getInstance("SHA-256")
        for (part in parts) digest.update(part)
        return digest.digest()
    }

    fun hmacSha256(key: ByteArray, data: ByteArray): ByteArray {
        val mac = javax.crypto.Mac.getInstance("HmacSHA256")
        mac.init(javax.crypto.spec.SecretKeySpec(key, "HmacSHA256"))
        return mac.doFinal(data)
    }

    /**
     * 电脑端 v2 配对派生公式：
     * `SHA256(tokenBytes || clientKeyBytes || serverKeyBytes || "LumaCraft-P2P-Key-v2")`。
     * 三个输入均为十六进制字符串，按字节解码后参与哈希。
     */
    fun deriveP2pKey(tokenHex: String, clientKeyHex: String, serverKeyHex: String): String {
        return sha256Hex(
            hexToBytesStrict(tokenHex),
            hexToBytesStrict(clientKeyHex),
            hexToBytesStrict(serverKeyHex),
            KEY_LABEL_V2.toByteArray(Charsets.UTF_8)
        )
    }

    /**
     * 老电脑/老配对缺少 p2pKey 时的兼容派生：
     * `SHA256(tokenBytes || "LumaCraft-P2P-Key-v1")`。
     * 与电脑端对旧客户端补算 clientKey 的公式一致。
     */
    fun deriveLegacyP2pKey(tokenHex: String): String {
        return sha256Hex(
            hexToBytesStrict(tokenHex),
            KEY_LABEL_V1.toByteArray(Charsets.UTF_8)
        )
    }

    /** LCP2 会话密钥与双向证明。 */
    data class P2pSessionKeys(
        val sessionKeyHex: String,
        val transferKeyHex: String,
        val clientProofHex: String,
        val serverProofHex: String
    )

    fun deriveSessionKeys(
        p2pKeyHex: String,
        clientNonceHex: String,
        serverNonceHex: String
    ): P2pSessionKeys {
        val p2pKey = hexToBytesStrict(p2pKeyHex)
        val clientNonce = hexToBytesStrict(clientNonceHex)
        val serverNonce = hexToBytesStrict(serverNonceHex)
        val sessionKey = sha256(
            p2pKey,
            clientNonce,
            serverNonce,
            SESSION_LABEL_V2.toByteArray(Charsets.UTF_8)
        )
        val transferKey = sha256(
            p2pKey,
            clientNonce,
            serverNonce,
            TRANSFER_LABEL_V2.toByteArray(Charsets.UTF_8)
        )
        val clientProof = hmacSha256(
            sessionKey,
            "LCP2-CLIENT|$clientNonceHex|$serverNonceHex".toByteArray(Charsets.UTF_8)
        )
        val serverProof = hmacSha256(
            sessionKey,
            "LCP2-SERVER|$clientNonceHex|$serverNonceHex".toByteArray(Charsets.UTF_8)
        )
        return P2pSessionKeys(
            sessionKeyHex = bytesToHex(sessionKey),
            transferKeyHex = bytesToHex(transferKey),
            clientProofHex = bytesToHex(clientProof),
            serverProofHex = bytesToHex(serverProof)
        )
    }

    /** 定长比较，避免时序侧信道。 */
    fun constantTimeEquals(a: String, b: String): Boolean {
        if (a.length != b.length) return false
        var diff = 0
        for (i in a.indices) {
            diff = diff or (a[i].lowercaseChar().code xor b[i].lowercaseChar().code)
        }
        return diff == 0
    }

    // ---------------------------------------------------------------------
    // 十六进制 / BLE / 结果文件
    // ---------------------------------------------------------------------

    fun bytesToHex(bytes: ByteArray): String {
        val hex = CharArray(bytes.size * 2)
        for (i in bytes.indices) {
            val value = bytes[i].toInt() and 0xFF
            hex[i * 2] = HEX_LOWER[value ushr 4]
            hex[i * 2 + 1] = HEX_LOWER[value and 0x0F]
        }
        return String(hex)
    }

    fun hexToBytes(hex: String): ByteArray? {
        val value = hex.trim()
        if (value.length % 2 != 0) return null
        val out = ByteArray(value.length / 2)
        for (i in out.indices) {
            val high = Character.digit(value[i * 2], 16)
            val low = Character.digit(value[i * 2 + 1], 16)
            if (high < 0 || low < 0) return null
            out[i] = ((high shl 4) or low).toByte()
        }
        return out
    }

    fun hexToBytesStrict(hex: String): ByteArray =
        hexToBytes(hex) ?: throw SyncProtocolException("无效的十六进制字符串")

    fun isValidHex64(value: String): Boolean =
        value.length == 64 && value.all { Character.digit(it, 16) >= 0 }

    fun isValidBleTicket(ticket: String?): Boolean =
        ticket != null && ticket.length == BLE_TICKET_HEX_LENGTH &&
            ticket.all { Character.digit(it, 16) >= 0 }

    fun isValidRelayRoom(room: String): Boolean =
        room.length == 8 && room.all { Character.digit(it, 16) >= 0 }

    /** 中继地址允许 IPv4 或普通主机名（不含空白/斜杠）。 */
    fun isValidRelayHost(host: String): Boolean {
        if (host.isBlank() || host.length > 253) return false
        if (host.any { it.isWhitespace() || it == '/' || it == '\\' }) return false
        return host.all { it.isLetterOrDigit() || it == '.' || it == '-' || it == '_' }
    }

    /** 中继首行：`LCP2-RELAY <room> <role>\n`。 */
    fun encodeRelayHello(room: String, role: String): String {
        require(isValidRelayRoom(room)) { "中继房间号必须是 8 位十六进制" }
        require(role == "pc" || role == "phone") { "中继角色只能是 pc/phone" }
        return "LCP2-RELAY ${room.lowercase(Locale.US)} $role\n"
    }

    /** 结果文件只接受 PNG/JPEG/WebP 扩展名，其他按 jpg 兜底。 */
    fun resultMimeType(fileName: String): String {
        return when (fileName.substringAfterLast('.', "").lowercase(Locale.US)) {
            "png" -> "image/png"
            "webp" -> "image/webp"
            else -> "image/jpeg"
        }
    }

    /** 结果文件名清洗：去掉路径/控制字符，强制 png/jpg/webp 扩展名。 */
    fun sanitizeResultFilename(raw: String?): String {
        val cleaned = sanitizeUploadFilename(raw, "image/jpeg")
        val extension = cleaned.substringAfterLast('.', "").lowercase(Locale.US)
        return if (extension in setOf("png", "jpg", "jpeg", "webp")) {
            cleaned
        } else {
            "$cleaned.jpg"
        }
    }

    private fun readU32(bytes: ByteArray, offset: Int): Int {
        return ((bytes[offset].toInt() and 0xFF) shl 24) or
            ((bytes[offset + 1].toInt() and 0xFF) shl 16) or
            ((bytes[offset + 2].toInt() and 0xFF) shl 8) or
            (bytes[offset + 3].toInt() and 0xFF)
    }

    private const val KEY_LABEL_V1 = "LumaCraft-P2P-Key-v1"
    private const val KEY_LABEL_V2 = "LumaCraft-P2P-Key-v2"
    private const val SESSION_LABEL_V2 = "LumaCraft-P2P-Session-v2"
    private const val TRANSFER_LABEL_V2 = "LumaCraft-P2P-Transfer-v2"
    private val HEX_LOWER = "0123456789abcdef".toCharArray()

    fun parseUploadResponse(raw: String): UploadReceipt {
        val json = parseObject(raw, "upload")
        val saved = json.optString("saved").trim()
        if (saved.isEmpty()) throw SyncProtocolException("上传响应缺少文件名")
        val bytes = json.optLong("bytes", -1L)
        if (bytes < 0L) throw SyncProtocolException("上传响应缺少字节数")
        return UploadReceipt(saved = saved, bytes = bytes)
    }

    fun parseStatusResponse(raw: String): RemoteStatus {
        val json = parseObject(raw, "status")
        return RemoteStatus(
            paired = json.optBoolean("paired", false),
            received = json.optInt("received", 0).coerceAtLeast(0),
            folder = json.optString("folder").trim()
        )
    }

    /** 从错误响应中提取 {"error":"..."}，没有则返回 null。 */
    fun parseErrorCode(raw: String?): String? {
        if (raw.isNullOrBlank()) return null
        return try {
            JSONObject(raw).optString("error").trim().ifBlank { null }
        } catch (e: Exception) {
            null
        }
    }

    // ---------------------------------------------------------------------
    // 文件名
    // ---------------------------------------------------------------------

    /**
     * RFC 3986 percent-encode（UTF-8）。只保留 unreserved 字符，空格编码为 %20，
     * 不使用 URLEncoder 的 "+"（不同电脑端实现可能把 + 原样保留）。
     */
    fun percentEncode(value: String): String {
        val bytes = value.toByteArray(Charsets.UTF_8)
        val builder = StringBuilder(bytes.size * 3)
        for (byte in bytes) {
            val code = byte.toInt() and 0xFF
            val ch = code.toChar()
            if (isUnreserved(code)) {
                builder.append(ch)
            } else {
                builder.append('%')
                    .append(HEX[code ushr 4])
                    .append(HEX[code and 0x0F])
            }
        }
        return builder.toString()
    }

    /**
     * 生成可安全写入电脑文件系统的文件名。
     *
     * - 去掉客户端路径（只保留最后一段，防止 ../ 穿越）；
     * - 去掉控制字符，把 Windows 非法字符替换为下划线；
     * - 保留中文/空格（随后由 [percentEncode] 放进头部）；
     * - 空名或缺失扩展名时用 LumaCraft_时间戳 + MIME 推断的扩展名兜底。
     */
    fun sanitizeUploadFilename(raw: String?, mimeType: String? = null): String {
        val fallbackExtension = extensionForMime(mimeType) ?: "jpg"
        val leaf = raw.orEmpty().replace('\\', '/').substringAfterLast('/')
        var cleaned = buildString(leaf.length) {
            for (ch in leaf) {
                append(if (Character.isISOControl(ch)) '_' else ch)
            }
        }
            .replace(INVALID_FILENAME_CHARS, "_")
            .trim(' ', '.', '_')
        if (cleaned.length > MAX_FILENAME_LENGTH) {
            cleaned = cleaned.take(MAX_FILENAME_LENGTH).trimEnd(' ', '.', '_')
        }
        if (cleaned.isEmpty()) {
            return "LumaCraft_${timestampSuffix()}.$fallbackExtension"
        }
        return if (hasUsableExtension(cleaned)) {
            cleaned
        } else {
            "$cleaned.$fallbackExtension"
        }
    }

    /** MIME → 文件扩展名；未知类型返回 null（调用方用 jpg 兜底）。 */
    fun extensionForMime(mimeType: String?): String? {
        val normalized = mimeType
            ?.substringBefore(';')
            ?.trim()
            ?.lowercase(Locale.US)
            ?: return null
        return when (normalized) {
            "image/jpeg", "image/jpg" -> "jpg"
            "image/png" -> "png"
            "image/webp" -> "webp"
            "image/gif" -> "gif"
            "image/heic" -> "heic"
            "image/heif" -> "heif"
            "image/avif" -> "avif"
            "video/mp4" -> "mp4"
            "video/quicktime" -> "mov"
            "video/webm" -> "webm"
            else -> null
        }
    }

    // ---------------------------------------------------------------------
    // 校验
    // ---------------------------------------------------------------------

    /** 配对码固定 6 位数字。 */
    fun isValidPairingCode(code: String): Boolean =
        code.length == PAIR_CODE_LENGTH && code.all { it in '0'..'9' }

    /** 配对后电脑返回 64 位十六进制 token。 */
    fun isValidToken(token: String): Boolean = TOKEN_PATTERN.matches(token)

    fun isValidIpv4(value: String): Boolean {
        val parts = value.split('.')
        if (parts.size != 4) return false
        return parts.all { part ->
            part.isNotEmpty() &&
                part.length <= 3 &&
                part.all { it in '0'..'9' } &&
                part.toIntOrNull()?.let { it in 0..255 } == true
        }
    }

    /** IPv6 字面量（不做 DNS 解析）；去掉可能的方括号与 zone id 后校验。 */
    fun isValidIpv6(value: String): Boolean {
        var host = value.trim()
        if (host.startsWith("[") && host.endsWith("]")) {
            host = host.substring(1, host.length - 1)
        }
        val zone = host.indexOf('%')
        if (zone >= 0) host = host.substring(0, zone)
        if (host.isEmpty() || host.indexOf(':') < 0) return false
        return try {
            InetAddress.getByName(host) is Inet6Address
        } catch (e: Exception) {
            false
        }
    }

    fun isValidIpHost(value: String): Boolean =
        isValidIpv4(value) || isValidIpv6(value)

    fun isValidPort(port: Int): Boolean = port in 1..65535

    // ---------------------------------------------------------------------
    // 内部实现
    // ---------------------------------------------------------------------

    private fun parseObject(raw: String, api: String): JSONObject {
        if (raw.isBlank()) throw SyncProtocolException("$api 响应为空")
        return try {
            JSONObject(raw)
        } catch (e: Exception) {
            throw SyncProtocolException("$api 响应不是有效 JSON", e)
        }
    }

    private fun isUnreserved(code: Int): Boolean {
        return (code >= 'A'.code && code <= 'Z'.code) ||
            (code >= 'a'.code && code <= 'z'.code) ||
            (code >= '0'.code && code <= '9'.code) ||
            code == '-'.code ||
            code == '_'.code ||
            code == '.'.code ||
            code == '~'.code
    }

    private fun hasUsableExtension(name: String): Boolean {
        val dot = name.lastIndexOf('.')
        if (dot <= 0 || dot >= name.length - 1) return false
        val extension = name.substring(dot + 1)
        return extension.length in 1..MAX_EXTENSION_LENGTH && extension.all { it.isLetterOrDigit() }
    }

    /** 兜底文件名使用本机时间；格式与相机命名风格一致。 */
    private fun timestampSuffix(): String {
        return try {
            SimpleDateFormat("yyyyMMdd_HHmmss_SSS", Locale.US).format(Date())
        } catch (e: Exception) {
            System.currentTimeMillis().toString()
        }
    }
}

/**
 * LCP2 认证加密纯 JVM 实现（AES-256-GCM）。
 *
 * payload 布局：`nonce(12) || ciphertext || tag(16)`，AAD 为完整 12 字节帧头。
 * 不依赖 Android，可直接用于 JVM 单测验证往返与篡改检测。
 */
object P2pCrypto {

    /**
     * 加密一帧。
     *
     * @param transferKey 32 字节传输密钥（deriveSessionKeys().transferKeyHex 解码）。
     * @param noncePrefix 发送方 nonce 前缀（4 字节）。
     * @param counter 从 1 递增的帧计数器。
     * @param plaintext 明文（JSON 或分片）。
     * @param aad 12 字节帧头（长度必须已经是密文长度）。
     */
    fun encrypt(
        transferKey: ByteArray,
        noncePrefix: ByteArray,
        counter: Long,
        plaintext: ByteArray,
        aad: ByteArray
    ): ByteArray {
        require(transferKey.size == 32) { "transferKey 必须 32 字节" }
        require(noncePrefix.size == SyncProtocol.P2P_NONCE_PREFIX_BYTES) {
            "nonce 前缀必须 4 字节"
        }
        require(aad.size == SyncProtocol.P2P_FRAME_HEADER_BYTES) { "AAD 必须是 12 字节帧头" }
        require(counter > 0L) { "帧计数器从 1 开始" }
        val nonce = SyncProtocol.buildNonce(noncePrefix, counter)
        val cipher = javax.crypto.Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(
            javax.crypto.Cipher.ENCRYPT_MODE,
            javax.crypto.spec.SecretKeySpec(transferKey, "AES"),
            javax.crypto.spec.GCMParameterSpec(128, nonce)
        )
        cipher.updateAAD(aad)
        val ciphertext = cipher.doFinal(plaintext)
        val payload = ByteArray(nonce.size + ciphertext.size)
        System.arraycopy(nonce, 0, payload, 0, nonce.size)
        System.arraycopy(ciphertext, 0, payload, nonce.size, ciphertext.size)
        return payload
    }

    /**
     * 解密一帧；GCM tag 校验失败抛 [javax.crypto.AEADBadTagException]。
     * 调用方需先校验 nonce 前缀与计数器递增。
     */
    fun decrypt(
        transferKey: ByteArray,
        payload: ByteArray,
        aad: ByteArray
    ): ByteArray {
        require(transferKey.size == 32) { "transferKey 必须 32 字节" }
        require(aad.size == SyncProtocol.P2P_FRAME_HEADER_BYTES) { "AAD 必须是 12 字节帧头" }
        if (payload.size < SyncProtocol.P2P_NONCE_BYTES + SyncProtocol.P2P_TAG_BYTES) {
            throw javax.crypto.AEADBadTagException("加密帧过短")
        }
        val nonce = payload.copyOfRange(0, SyncProtocol.P2P_NONCE_BYTES)
        val cipher = javax.crypto.Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(
            javax.crypto.Cipher.DECRYPT_MODE,
            javax.crypto.spec.SecretKeySpec(transferKey, "AES"),
            javax.crypto.spec.GCMParameterSpec(128, nonce)
        )
        cipher.updateAAD(aad)
        return cipher.doFinal(
            payload,
            SyncProtocol.P2P_NONCE_BYTES,
            payload.size - SyncProtocol.P2P_NONCE_BYTES
        )
    }

    /** 加密帧允许的 payload 上限（含 nonce/tag）。 */
    fun maxEncryptedPayload(plaintextLength: Int): Int =
        SyncProtocol.P2P_NONCE_BYTES + plaintextLength + SyncProtocol.P2P_TAG_BYTES
}
