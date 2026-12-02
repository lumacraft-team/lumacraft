package com.lumacraft.gallery.sync

import org.json.JSONObject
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

    /** 协议要求等待 1.5 秒收集广播回复。 */
    const val DISCOVERY_WINDOW_MS = 1_500L

    /** HTTP 连接/读取超时。 */
    const val HTTP_TIMEOUT_MS = 10_000

    /** 电脑端拒绝超过 512 MB 的文件，客户端提前拦截。 */
    const val MAX_UPLOAD_BYTES = 512L * 1024L * 1024L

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

    /** 构造 POST /api/pair 的 JSON 请求体。 */
    fun encodePairRequest(code: String, device: String): String {
        return JSONObject()
            .put("code", code)
            .put("device", device)
            .toString()
    }

    fun parsePairResponse(raw: String): PairCredentials {
        val json = parseObject(raw, "pair")
        val token = json.optString("token").trim()
        if (!isValidToken(token)) {
            throw SyncProtocolException("配对响应缺少有效的 64 位十六进制 token")
        }
        val serverName = json.optString("serverName").trim().ifBlank { "LumaCraft PC" }
        return PairCredentials(token = token, serverName = serverName)
    }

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
