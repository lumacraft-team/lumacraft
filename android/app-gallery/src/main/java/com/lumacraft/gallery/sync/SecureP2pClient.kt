package com.lumacraft.gallery.sync

import android.content.ContentResolver
import android.content.ContentValues
import android.content.Context
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.provider.MediaStore
import android.provider.OpenableColumns
import android.util.Log
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.cancel
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.Closeable
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.IOException
import java.io.InputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.net.SocketTimeoutException
import java.security.MessageDigest
import java.util.Locale
import java.util.concurrent.atomic.AtomicBoolean

/**
 * LCP2 安全 P2P 客户端（docs/p2p-v2.md）。
 *
 * - 局域网直连电脑 `47823`，或经中继 `47824`（先发 `LCP2-RELAY <room> phone`）；
 * - HELLO / CHALLENGE / AUTH / AUTH_OK 握手，HMAC-SHA256 双向证明；
 * - 认证后全部帧 AES-256-GCM（nonce 前缀 + 递增计数器，拒绝重放）；
 * - 64 KiB 分片上传（支持服务端 ACK.nextChunk 断点续传）、SHA-256 整文件校验；
 * - LIST_WORKFLOWS、电脑处理任务与 RESULT_* 分片回传，SHA-256 校验后保存到
 *   `Pictures/LumaCraft`（API 29+ 使用 IS_PENDING）。
 *
 * 密钥只保存在内存中，日志从不输出 p2pKey / token / proof。
 */
class SecureP2pClient(
    context: Context,
    private val p2pKeyHex: String,
    private val deviceName: String,
    private val connectTimeoutMs: Int = SyncProtocol.P2P_CONNECT_TIMEOUT_MS,
    private val handshakeTimeoutMs: Int = SyncProtocol.P2P_HANDSHAKE_TIMEOUT_MS,
    private val idleTimeoutMs: Long = SyncProtocol.P2P_IDLE_TIMEOUT_MS
) : Closeable {

    private val appContext = context.applicationContext
    private val resolver = appContext.contentResolver
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val writeLock = Any()

    @Volatile
    private var socket: Socket? = null

    @Volatile
    private var udpStream: ReliableUdpStream? = null

    @Volatile
    private var mqttTunnel: MqttTunnelStream? = null

    private var input: DataInputStream? = null
    private var output: DataOutputStream? = null

    private var transferKey: ByteArray? = null
    private var sendPrefix: ByteArray = ByteArray(SyncProtocol.P2P_NONCE_PREFIX_BYTES)
    private var recvPrefix: ByteArray = ByteArray(SyncProtocol.P2P_NONCE_PREFIX_BYTES)
    private var sendCounter = 0L
    private var recvCounter = 0L

    @Volatile
    private var authenticated = false

    @Volatile
    private var serverDisplayName: String = ""

    @Volatile
    private var lastJobId: String? = null

    private var incoming: Channel<Frame>? = null
    private var readerJob: Job? = null

    init {
        if (!SyncProtocol.isValidHex64(p2pKeyHex)) {
            throw SyncProtocolException("P2P 密钥无效，请重新配对电脑")
        }
    }

    val connected: Boolean
        get() = authenticated &&
            (socket?.isClosed == false || udpStream?.isOpen() == true ||
                mqttTunnel?.isOpen == true)

    val peerName: String
        get() = serverDisplayName

    /** 当前是否走公共 MQTT 中继；该路径受 broker 限速，界面据此提示用户。 */
    val usesMqttTunnel: Boolean
        get() = mqttTunnel?.isOpen == true

    /** 最近一次任务的 jobId（只用于界面展示，不含敏感信息）。 */
    val lastJob: String?
        get() = lastJobId

    // ---------------------------------------------------------------------
    // 连接
    // ---------------------------------------------------------------------

    /** 局域网/公网直连电脑 P2P 端口（支持 IPv4 与 IPv6 字面量）。 */
    suspend fun connectDirect(host: String, port: Int) = withContext(Dispatchers.IO) {
        if (!SyncProtocol.isValidIpHost(host)) {
            throw SyncProtocolException("电脑 IP 无效：$host")
        }
        if (!SyncProtocol.isValidPort(port)) {
            throw SyncProtocolException("电脑端口无效：$port")
        }
        openConnection(InetSocketAddress(normalizeHost(host), port), relay = null)
    }

    /**
     * 按候选顺序尝试直连（局域网 IPv4 → 公网 IPv6）；每个候选使用独立超时，
     * 全部失败才抛最后一次异常，由调用方决定是否回退中继。
     */
    suspend fun connectDirectCandidates(hosts: List<String>, port: Int) = withContext(Dispatchers.IO) {
        val candidates = hosts.map { it.trim() }
            .filter { it.isNotEmpty() && SyncProtocol.isValidIpHost(it) }
            .distinctBy { it.lowercase() }
        if (candidates.isEmpty()) {
            throw SyncProtocolException("没有可用的电脑地址")
        }
        var last: Exception? = null
        for (host in candidates) {
            try {
                connectDirect(host, port)
                return@withContext
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (e: Exception) {
                last = e
            }
        }
        throw last ?: SyncProtocolException("无法连接电脑 P2P 服务")
    }

    private fun normalizeHost(host: String): String {
        val trimmed = host.trim()
        return if (trimmed.startsWith("[") && trimmed.endsWith("]")) {
            trimmed.substring(1, trimmed.length - 1)
        } else {
            trimmed
        }
    }

    /** 经中继连接同一房间的电脑（端到端仍是 LCP2 加密）。 */
    suspend fun connectRelay(relay: RelayInfo) = withContext(Dispatchers.IO) {
        if (!relay.isValid) {
            throw SyncProtocolException("中继地址、端口或房间号无效")
        }
        openConnection(InetSocketAddress(relay.host, relay.port), relay = relay)
    }

    /**
     * P2P v3：STUN + 公共 MQTT 信令 + UDP 打洞 + LCU2 可靠流，然后复用 LCP2 握手。
     * 失败抛 [P2pConnectionException]，由调用方回退 LAN TCP / 中继。
     */
    suspend fun connectUdp(
        deviceId: String,
        pcUdpPort: Int,
        pcLanHosts: List<String>
    ) = withContext(Dispatchers.IO) {
        resetConnection()
        val stream: ReliableUdpStream = try {
            withCloseOnCancellation {
                UdpP2pConnector(p2pKeyHex, deviceId).connect(pcUdpPort, pcLanHosts)
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: SyncException) {
            throw e
        } catch (e: Exception) {
            throw P2pConnectionException(
                "P2P 跨网络直连失败：${e.message ?: "网络错误"}",
                e
            )
        }

        udpStream = stream
        input = DataInputStream(stream.inputStream)
        output = DataOutputStream(stream.outputStream)
        setReadTimeout(handshakeTimeoutMs)
        try {
            performHandshake()
            startReader()
            setReadTimeout(idleTimeoutMs.coerceIn(1L, Int.MAX_VALUE.toLong()).toInt())
            Log.i(TAG, "P2P UDP 已连接：${serverDisplayName.ifBlank { "PC" }}")
        } catch (e: Exception) {
            closeSocketOnly()
            throw e
        }
    }

    /**
     * LCT1：公共 MQTT 小文件中继。真正适合“双方都是对称 NAT、又没有自建中继”的
     * 最后兜底；速度受公共 broker 限制，只用于小图。
     */
    suspend fun connectMqttTunnel(deviceId: String) = withContext(Dispatchers.IO) {
        resetConnection()
        val tunnel: MqttTunnelStream = try {
            MqttTunnelConnector.connect(deviceId, p2pKeyHex) { message ->
                Log.i(TAG, message)
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            throw P2pConnectionException(
                "MQTT 跨网络中继失败：${e.message ?: "网络错误"}",
                e
            )
        }

        mqttTunnel = tunnel
        input = DataInputStream(tunnel.inputStream())
        output = DataOutputStream(tunnel.outputStream())
        try {
            performHandshake()
            startReader()
            Log.i(TAG, "P2P MQTT 中继已连接：${serverDisplayName.ifBlank { "PC" }}")
        } catch (e: Exception) {
            closeSocketOnly()
            throw e
        }
    }

    private suspend fun openConnection(address: InetSocketAddress, relay: RelayInfo?) {
        resetConnection()
        try {
            withCloseOnCancellation {
                val newSocket = Socket()
                newSocket.tcpNoDelay = true
                // 先登记 socket：取消时 watcher 能关闭它，唤醒阻塞中的 connect/read。
                socket = newSocket
                try {
                    newSocket.connect(address, connectTimeoutMs)
                    newSocket.soTimeout = handshakeTimeoutMs
                    val bufferedIn = BufferedInputStream(newSocket.getInputStream())
                    val bufferedOut = BufferedOutputStream(newSocket.getOutputStream())
                    if (relay != null) {
                        relayHandshake(bufferedIn, bufferedOut, relay)
                    }
                    input = DataInputStream(bufferedIn)
                    output = DataOutputStream(bufferedOut)
                    performHandshake()
                    startReader()
                    Log.i(TAG, "P2P 已连接：${serverDisplayName.ifBlank { "PC" }}")
                } catch (e: Exception) {
                    closeSocketOnly()
                    throw e
                }
            }
        } catch (e: CancellationException) {
            throw e
        } catch (e: SyncException) {
            throw e
        } catch (e: Exception) {
            throw P2pConnectionException(
                if (relay != null) "无法连接中继：${e.message ?: "网络错误"}"
                else "无法连接电脑 P2P 服务：${e.message ?: "网络错误"}",
                e
            )
        }
    }

    /** 中继首行握手：先到回 WAIT，配对成功后回 OK。 */
    private fun relayHandshake(
        bufferedIn: InputStream,
        bufferedOut: BufferedOutputStream,
        relay: RelayInfo
    ) {
        val hello = SyncProtocol.encodeRelayHello(relay.room, "phone")
            .toByteArray(Charsets.US_ASCII)
        bufferedOut.write(hello)
        bufferedOut.flush()
        // 手机可能先到房间：最多等 65 秒让电脑加入（协议要求 60 秒）。
        setReadTimeout(SyncProtocol.P2P_RELAY_WAIT_TIMEOUT_MS)
        var ok = false
        try {
            while (!ok) {
                val line = readLineLimited(bufferedIn, MAX_RELAY_LINE)
                when (line) {
                    "LCP2-RELAY WAIT" -> Unit
                    "LCP2-RELAY OK" -> ok = true
                    else -> throw P2pConnectionException("中继响应异常：${line.take(40)}")
                }
            }
        } catch (e: SocketTimeoutException) {
            throw P2pConnectionException("中继等待配对超时，请确认电脑已连接同一房间", e)
        }
        // 恢复 LCP2 握手超时。
        setReadTimeout(handshakeTimeoutMs)
    }

    /** 逐字节读取一行，绝不越过 '\n' 预读 LCP2 帧。 */
    private fun readLineLimited(stream: InputStream, maxBytes: Int): String {
        val builder = StringBuilder()
        var count = 0
        while (true) {
            val value = stream.read()
            if (value < 0) throw P2pConnectionException("中继连接已断开")
            count++
            if (count > maxBytes) throw P2pConnectionException("中继响应过长")
            val ch = value.toChar()
            if (ch == '\n') break
            if (ch != '\r') builder.append(ch)
        }
        return builder.toString().trim()
    }

    private fun resetConnection() {
        authenticated = false
        readerJob?.cancel()
        readerJob = null
        incoming?.close()
        incoming = null
        transferKey = null
        closeSocketOnly()
    }

    private fun setReadTimeout(timeoutMs: Int) {
        val safe = timeoutMs.coerceAtLeast(0)
        try {
            socket?.soTimeout = safe
        } catch (e: Exception) {
            // socket 已关闭：由读取方处理。
        }
        udpStream?.readTimeoutMs = safe
    }

    private fun closeSocketOnly() {
        try {
            socket?.close()
        } catch (e: Exception) {
            Log.w(TAG, "关闭 P2P socket 失败", e)
        }
        socket = null
        try {
            udpStream?.close()
        } catch (e: Exception) {
            Log.w(TAG, "关闭 P2P UDP 流失败", e)
        }
        udpStream = null
        try {
            mqttTunnel?.close()
        } catch (e: Exception) {
            Log.w(TAG, "关闭 MQTT 中继流失败", e)
        }
        mqttTunnel = null
        input = null
        output = null
        authenticated = false
    }

    override fun close() {
        resetConnection()
        scope.cancel()
    }

    // ---------------------------------------------------------------------
    // 握手
    // ---------------------------------------------------------------------

    private fun performHandshake() {
        val clientNonceHex = SyncProtocol.randomHex(16)
        sendHandshakeJson(
            SyncProtocol.P2pType.HELLO,
            JSONObject()
                .put("v", 2)
                .put("clientNonce", clientNonceHex)
                .put("device", deviceName.take(80))
        )

        val challenge = expectHandshake(SyncProtocol.P2pType.CHALLENGE)
        val serverNonceHex = challenge.optString("serverNonce").trim()
            .lowercase(Locale.US)
        if (serverNonceHex.length != 32 ||
            SyncProtocol.hexToBytes(serverNonceHex)?.size != 16
        ) {
            throw P2pProtocolException("CHALLENGE serverNonce 无效")
        }
        val keyId = challenge.optString("p2pKeyId").trim().lowercase(Locale.US)
        if (keyId.isNotEmpty() &&
            !SyncProtocol.constantTimeEquals(keyId, SyncProtocol.p2pKeyId(p2pKeyHex))
        ) {
            throw P2pProtocolException("电脑 p2pKeyId 不匹配，请重新配对")
        }
        serverDisplayName = challenge.optString("serverName").trim()
            .ifBlank { "LumaCraft PC" }

        val keys = SyncProtocol.deriveSessionKeys(p2pKeyHex, clientNonceHex, serverNonceHex)
        val keyBytes = SyncProtocol.hexToBytesStrict(keys.transferKeyHex)
        val clientNonceBytes = SyncProtocol.hexToBytesStrict(clientNonceHex)
        val serverNonceBytes = SyncProtocol.hexToBytesStrict(serverNonceHex)
        transferKey = keyBytes
        sendPrefix = clientNonceBytes.copyOfRange(0, SyncProtocol.P2P_NONCE_PREFIX_BYTES)
        recvPrefix = serverNonceBytes.copyOfRange(0, SyncProtocol.P2P_NONCE_PREFIX_BYTES)
        sendCounter = 0L
        recvCounter = 0L

        sendHandshakeJson(
            SyncProtocol.P2pType.AUTH,
            JSONObject().put("proof", keys.clientProofHex)
        )
        val authOk = expectHandshake(SyncProtocol.P2pType.AUTH_OK)
        val serverProof = authOk.optString("proof").trim().lowercase(Locale.US)
        if (!SyncProtocol.constantTimeEquals(serverProof, keys.serverProofHex)) {
            throw P2pProtocolException("电脑身份校验失败")
        }
        val name = authOk.optString("serverName").trim()
        if (name.isNotEmpty()) serverDisplayName = name
        authenticated = true
        setReadTimeout(idleTimeoutMs.coerceIn(1L, Int.MAX_VALUE.toLong()).toInt())
        Log.i(TAG, "LCP2 握手完成：p2pKeyId=${SyncProtocol.p2pKeyId(p2pKeyHex)}")
    }

    private fun expectHandshake(expectedType: Int): JSONObject {
        val frame = try {
            readFrameSync()
        } catch (e: SyncException) {
            throw e
        } catch (e: Exception) {
            throw P2pConnectionException("握手读取失败：${e.message ?: "连接已断开"}", e)
        }
        if (frame.type == SyncProtocol.P2pType.ERROR) throw remoteError(frame)
        if (frame.type != expectedType) {
            throw P2pProtocolException("握手帧类型异常：${frame.type}")
        }
        return parseJson(frame.payload)
    }

    private fun sendHandshakeJson(type: Int, json: JSONObject) {
        val payload = json.toString().toByteArray(Charsets.UTF_8)
        if (payload.size > SyncProtocol.P2P_MAX_FRAME_PAYLOAD) {
            throw P2pProtocolException("握手消息过长")
        }
        sendFrame(type, payload, encrypted = false)
    }

    // ---------------------------------------------------------------------
    // 帧读写
    // ---------------------------------------------------------------------

    private data class Frame(val type: Int, val payload: ByteArray)

    private fun sendFrame(type: Int, plaintext: ByteArray, encrypted: Boolean) {
        synchronized(writeLock) {
            val out = output ?: throw P2pConnectionException("P2P 连接已关闭")
            try {
                if (encrypted) {
                    val key = transferKey ?: throw P2pConnectionException("会话密钥缺失")
                    if (sendCounter >= Long.MAX_VALUE) {
                        throw P2pProtocolException("帧计数器耗尽，需要重新握手")
                    }
                    sendCounter += 1L
                    val header = SyncProtocol.encodeFrameHeader(
                        type,
                        SyncProtocol.P2P_FLAG_ENCRYPTED,
                        P2pCrypto.maxEncryptedPayload(plaintext.size)
                    )
                    val payload = P2pCrypto.encrypt(
                        key,
                        sendPrefix,
                        sendCounter,
                        plaintext,
                        header
                    )
                    out.write(header)
                    out.write(payload)
                } else {
                    if (plaintext.size > SyncProtocol.P2P_MAX_FRAME_PAYLOAD) {
                        throw P2pProtocolException("明文帧超过上限")
                    }
                    val header = SyncProtocol.encodeFrameHeader(type, 0, plaintext.size)
                    out.write(header)
                    out.write(plaintext)
                }
                out.flush()
            } catch (e: SyncException) {
                throw e
            } catch (e: IOException) {
                closeSocketOnly()
                throw P2pConnectionException("发送数据失败：${e.message ?: "连接已断开"}", e)
            }
        }
    }

    /** 只允许握手阶段（明文）或 reader 线程（加密）调用。 */
    private fun readFrameSync(): Frame {
        val stream = input ?: throw P2pConnectionException("P2P 连接已关闭")
        val header = ByteArray(SyncProtocol.P2P_FRAME_HEADER_BYTES)
        stream.readFully(header)
        val parsed = SyncProtocol.parseFrameHeader(header)
            ?: throw P2pProtocolException("电脑返回非法帧头")
        if (parsed.payloadLength < 0) throw P2pProtocolException("帧长度非法")
        val raw = ByteArray(parsed.payloadLength)
        stream.readFully(raw)

        if (!parsed.encrypted) {
            if (authenticated) throw P2pProtocolException("认证后收到未加密帧")
            if (parsed.type == SyncProtocol.P2pType.ERROR) return Frame(parsed.type, raw)
            return Frame(parsed.type, raw)
        }
        if (!authenticated) throw P2pProtocolException("握手阶段收到加密帧")
        if (raw.size < SyncProtocol.P2P_NONCE_BYTES + SyncProtocol.P2P_TAG_BYTES) {
            throw P2pProtocolException("加密帧过短")
        }
        val prefix = raw.copyOfRange(0, SyncProtocol.P2P_NONCE_PREFIX_BYTES)
        if (!prefix.contentEquals(recvPrefix)) {
            throw P2pProtocolException("加密帧 nonce 前缀不匹配")
        }
        // nonceCounter 只接受 12 字节 nonce；raw 是完整 payload（nonce+cipher+tag）。
        val counter = SyncProtocol.nonceCounter(
            raw.copyOfRange(0, SyncProtocol.P2P_NONCE_BYTES)
        )
        if (counter <= recvCounter) {
            throw P2pProtocolException("检测到重放帧，连接已拒绝")
        }
        val key = transferKey ?: throw P2pConnectionException("会话密钥缺失")
        val plaintext = try {
            P2pCrypto.decrypt(key, raw, header)
        } catch (e: Exception) {
            throw P2pProtocolException("加密帧认证失败", e)
        }
        recvCounter = counter
        return Frame(parsed.type, plaintext)
    }

    private fun startReader() {
        val channel = Channel<Frame>(Channel.UNLIMITED)
        incoming = channel
        readerJob = scope.launch {
            try {
                while (isActive) {
                    val frame = try {
                        readFrameSync()
                    } catch (e: CancellationException) {
                        throw e
                    } catch (e: Exception) {
                        throw P2pConnectionException(
                            "P2P 读取失败：${e.message ?: "连接已断开"}",
                            e
                        )
                    }
                    channel.send(frame)
                }
            } catch (e: CancellationException) {
                channel.close(e)
                throw e
            } catch (e: Exception) {
                channel.close(e)
                // 读循环结束即会话不可再用：必须清掉 authenticated/socket，
                // 否则 UI 会继续复用“看起来还连着”的死连接，下一张照片才报读取失败。
                closeSocketOnly()
            }
        }
    }

    private suspend fun nextFrame(timeoutMs: Long = idleTimeoutMs): Frame {
        val channel = incoming ?: throw P2pConnectionException("P2P 未连接")
        val result = try {
            if (timeoutMs > 0L) {
                withTimeout(timeoutMs) { channel.receiveCatching() }
            } else {
                channel.receiveCatching()
            }
        } catch (e: TimeoutCancellationException) {
            throw P2pConnectionException("等待电脑响应超时，请检查网络或重新连接")
        }
        if (result.isClosed) {
            closeSocketOnly()
            val cause = result.exceptionOrNull()
            if (cause is SyncException) throw cause
            throw P2pConnectionException(cause?.message ?: "电脑已断开连接", cause)
        }
        return result.getOrThrow()
    }

    // ---------------------------------------------------------------------
    // 工作流
    // ---------------------------------------------------------------------

    suspend fun listWorkflows(): List<WorkflowInfo> = withContext(Dispatchers.IO) {
        withCloseOnCancellation<List<WorkflowInfo>> {
            ensureConnected()
            sendJson(SyncProtocol.P2pType.LIST_WORKFLOWS, JSONObject())
            while (true) {
                val frame = nextFrame()
                when (frame.type) {
                    SyncProtocol.P2pType.WORKFLOWS ->
                        return@withCloseOnCancellation parseWorkflows(parseJson(frame.payload))
                    SyncProtocol.P2pType.ERROR -> throw remoteError(frame)
                    else -> throw P2pProtocolException("等待工作流列表时收到帧类型 ${frame.type}")
                }
            }
            @Suppress("UNREACHABLE_CODE")
            throw P2pProtocolException("工作流列表读取意外结束")
        }
    }

    /** 电脑“处理结果”文件夹里可重新下载的项。 */
    suspend fun listPcResults(): List<PcResultInfo> = withContext(Dispatchers.IO) {
        withCloseOnCancellation<List<PcResultInfo>> {
            ensureConnected()
            sendJson(SyncProtocol.P2pType.LIST_RESULTS, JSONObject())
            while (true) {
                val frame = nextFrame()
                when (frame.type) {
                    SyncProtocol.P2pType.PC_RESULTS ->
                        return@withCloseOnCancellation parsePcResults(parseJson(frame.payload))
                    SyncProtocol.P2pType.ERROR -> throw remoteError(frame)
                    else -> throw P2pProtocolException("等待电脑结果列表时收到帧类型 ${frame.type}")
                }
            }
            @Suppress("UNREACHABLE_CODE")
            throw P2pProtocolException("电脑结果列表读取意外结束")
        }
    }

    /** 重新下载电脑上已保存的处理结果（上次回传失败时使用）。 */
    suspend fun downloadPcResult(id: String): ProcessedPhoto = withContext(Dispatchers.IO) {
        withCloseOnCancellation {
            ensureConnected()
            val safeId = id.trim().lowercase(Locale.US)
            if (safeId.length != 32 || !SyncProtocol.isValidHex64(safeId)) {
                throw SyncProtocolException("结果 id 无效")
            }
            sendJson(SyncProtocol.P2pType.GET_RESULT, JSONObject().put("id", safeId))
            receiveResult(safeId, ArrayDeque(), null)
        }
    }

    /** 列出电脑相册（Pictures 下的图片/视频，按时间倒序）。 */
    suspend fun listPcAlbum(): List<PcAlbumItem> = withContext(Dispatchers.IO) {
        withCloseOnCancellation<List<PcAlbumItem>> {
            ensureConnected()
            sendJson(SyncProtocol.P2pType.LIST_ALBUM, JSONObject())
            while (true) {
                val frame = nextFrame()
                when (frame.type) {
                    SyncProtocol.P2pType.ALBUM_FILES ->
                        return@withCloseOnCancellation parsePcAlbum(parseJson(frame.payload))
                    SyncProtocol.P2pType.ERROR -> throw remoteError(frame)
                    else -> throw P2pProtocolException("等待电脑相册列表时收到帧类型 ${frame.type}")
                }
            }
            @Suppress("UNREACHABLE_CODE")
            throw P2pProtocolException("电脑相册列表读取意外结束")
        }
    }

    /** 从电脑相册下载一张图片/视频。 */
    suspend fun downloadPcAlbum(id: String): ProcessedPhoto = withContext(Dispatchers.IO) {
        withCloseOnCancellation {
            ensureConnected()
            val safeId = id.trim()
            if (safeId.isEmpty() || safeId.length > 1024 || safeId.contains("..")) {
                throw SyncProtocolException("相册文件路径无效")
            }
            sendJson(SyncProtocol.P2pType.GET_ALBUM_FILE, JSONObject().put("id", safeId))
            receiveResult(safeId, ArrayDeque(), null)
        }
    }

    private fun parsePcAlbum(json: JSONObject): List<PcAlbumItem> {
        val array = json.optJSONArray("items") ?: return emptyList()
        val result = ArrayList<PcAlbumItem>()
        for (i in 0 until minOf(array.length(), 600)) {
            val item = array.optJSONObject(i) ?: continue
            val id = item.optString("id").trim()
            if (id.isEmpty() || id.length > 1024 || id.contains("..")) continue
            val size = item.optLong("size", 0L)
            if (size <= 0L || size > SyncProtocol.P2P_MAX_RESULT_BYTES) continue
            result.add(
                PcAlbumItem(
                    id = id,
                    name = item.optString("name").trim().take(180).ifBlank { id },
                    size = size,
                    modifiedMs = item.optLong("mtimeMs", 0L),
                    isVideo = item.optBoolean("isVideo", false)
                )
            )
        }
        return result
    }

    private fun parsePcResults(json: JSONObject): List<PcResultInfo> {
        val array = json.optJSONArray("items") ?: return emptyList()
        val result = ArrayList<PcResultInfo>()
        for (i in 0 until minOf(array.length(), 200)) {
            val item = array.optJSONObject(i) ?: continue
            val id = item.optString("id").trim().lowercase(Locale.US)
            if (id.length != 32 || !SyncProtocol.isValidHex64(id)) continue
            val size = item.optLong("size", 0L)
            if (size <= 0L || size > SyncProtocol.P2P_MAX_RESULT_BYTES) continue
            val fileName = item.optString("fileName").ifBlank { item.optString("name") }
                .trim().take(180).ifBlank { id }
            result.add(
                PcResultInfo(
                    id = id,
                    fileName = fileName,
                    size = size,
                    sha256 = item.optString("sha256").trim().lowercase(Locale.US),
                    workflowId = item.optString("workflowId").trim().take(128),
                    createdAtMs = item.optLong("createdAtMs", 0L)
                )
            )
        }
        return result
    }

    private fun parseWorkflows(json: JSONObject): List<WorkflowInfo> {
        val array = json.optJSONArray("workflows") ?: return emptyList()
        val result = ArrayList<WorkflowInfo>()
        for (i in 0 until array.length()) {
            if (result.size >= MAX_WORKFLOWS) break
            val item = array.optJSONObject(i) ?: continue
            val id = item.optString("id").trim()
            if (!isSafeWorkflowId(id)) continue
            val name = item.optString("name").trim().take(120)
            val description = item.optString("description").trim().take(500)
            result.add(
                WorkflowInfo(
                    id = id,
                    name = name.ifBlank { id },
                    description = description
                )
            )
        }
        return result
    }

    /** 工作流 id = 电脑端文件名；禁止路径分隔符、控制字符与 ".."。 */
    private fun isSafeWorkflowId(id: String): Boolean {
        if (id.isEmpty() || id.length > 128) return false
        if (id.contains("..")) return false
        if (id.contains('/') || id.contains('\\')) return false
        return id.none { Character.isISOControl(it) }
    }

    // ---------------------------------------------------------------------
    // 上传 + 电脑处理
    // ---------------------------------------------------------------------

    /**
     * 上传一张照片，指定电脑工作流，等待处理并把结果保存到 Pictures/LumaCraft。
     *
     * @param onProgress 在 IO 线程回调（stage + 单文件 0..1 进度）。
     * @return 已写入系统相册的结果。
     */
    suspend fun processPhoto(
        uri: Uri,
        fileName: String,
        workflowId: String,
        onProgress: ((P2pStage, Float) -> Unit)? = null
    ): ProcessedPhoto = withContext(Dispatchers.IO) {
        withCloseOnCancellation {
            ensureConnected()
            if (!isSafeWorkflowId(workflowId)) {
                throw SyncProtocolException("工作流 id 无效")
            }
            val safeName = SyncProtocol.sanitizeUploadFilename(fileName, resolver.getType(uri))
            val size = resolveSize(uri)
            if (size <= 0L || size > SyncProtocol.MAX_UPLOAD_BYTES) {
                throw SyncFileException("照片为空或超过 512 MB")
            }
            val lastModifiedMs = resolveLastModified(uri)
            val sha256 = hashFile(uri, size)
            val transferId = SyncProtocol.transferId(safeName, size, lastModifiedMs)

            safeProgress(onProgress, P2pStage.UPLOADING, 0f)
            sendJson(
                SyncProtocol.P2pType.PUT_BEGIN,
                JSONObject()
                    .put("transferId", transferId)
                    .put("fileName", safeName)
                    .put("size", size)
                    .put("sha256", sha256)
                    .put("chunkSize", SyncProtocol.P2P_CHUNK_SIZE)
                    .put("workflowId", workflowId)
                    .put("returnResult", true)
                    .put("lastModifiedMs", lastModifiedMs)
            )

            val totalChunks = ((size + SyncProtocol.P2P_CHUNK_SIZE - 1) /
                SyncProtocol.P2P_CHUNK_SIZE).toInt().coerceAtLeast(1)
            val initialAck = awaitInitialAck(transferId, size, totalChunks)
            uploadChunks(
                uri = uri,
                size = size,
                transferId = transferId,
                startChunk = initialAck.nextChunk,
                totalChunks = totalChunks,
                onProgress = onProgress
            )

            val prefetched = ArrayDeque<Frame>()
            awaitFinalAck(transferId, size, onProgress, prefetched)
            val accepted = awaitJobAccepted(prefetched, onProgress)
            val jobId = accepted.optString("jobId").trim()
            if (jobId.isEmpty()) throw P2pProtocolException("JOB_ACCEPTED 缺少 jobId")
            lastJobId = jobId

            val result = receiveResult(jobId, prefetched, onProgress)
            safeProgress(onProgress, P2pStage.DONE, 1f)
            result
        }
    }

    private suspend fun awaitInitialAck(
        transferId: String,
        size: Long,
        totalChunks: Int
    ): Ack {
        while (true) {
            val frame = nextFrame()
            when (frame.type) {
                SyncProtocol.P2pType.ACK -> {
                    val ack = parseAck(frame, transferId)
                    if (ack.nextChunk > totalChunks) {
                        throw P2pProtocolException("电脑返回的续传位置超出文件范围")
                    }
                    if (ack.receivedBytes > size) {
                        throw P2pProtocolException("电脑返回的已接收字节数异常")
                    }
                    return ack
                }
                SyncProtocol.P2pType.ERROR -> throw remoteError(frame)
                else -> throw P2pProtocolException("等待上传 ACK 时收到帧类型 ${frame.type}")
            }
        }
    }

    private suspend fun uploadChunks(
        uri: Uri,
        size: Long,
        transferId: String,
        startChunk: Int,
        totalChunks: Int,
        onProgress: ((P2pStage, Float) -> Unit)?
    ) {
        val stream = openInput(uri)
        stream.use { source ->
            skipFully(source, startChunk.toLong() * SyncProtocol.P2P_CHUNK_SIZE)
            val buffer = ByteArray(SyncProtocol.P2P_CHUNK_SIZE)
            for (index in startChunk until totalChunks) {
                val offset = index.toLong() * SyncProtocol.P2P_CHUNK_SIZE
                val expected = minOf(
                    SyncProtocol.P2P_CHUNK_SIZE.toLong(),
                    size - offset
                ).toInt()
                if (expected <= 0) break
                val read = readFully(source, buffer, expected)
                if (read != expected) {
                    throw SyncFileException("照片在传输过程中发生变化，请重试")
                }
                sendJsonBytes(
                    SyncProtocol.P2pType.PUT_CHUNK,
                    SyncProtocol.encodeChunk(index, buffer, read)
                )
                if (index % PROGRESS_CHUNK_INTERVAL == 0 || index == totalChunks - 1) {
                    safeProgress(
                        onProgress,
                        P2pStage.UPLOADING,
                        (index + 1).toFloat() / totalChunks
                    )
                }
            }
        }
        sendJson(
            SyncProtocol.P2pType.PUT_END,
            JSONObject().put("transferId", transferId)
        )
    }

    private suspend fun awaitFinalAck(
        transferId: String,
        size: Long,
        onProgress: ((P2pStage, Float) -> Unit)?,
        prefetched: ArrayDeque<Frame>
    ) {
        while (true) {
            val frame = nextFrame()
            when (frame.type) {
                SyncProtocol.P2pType.ACK -> {
                    val ack = parseAck(frame, transferId)
                    if (ack.complete) {
                        if (ack.receivedBytes > 0L && ack.receivedBytes != size) {
                            throw P2pProtocolException("电脑确认完成但字节数不一致")
                        }
                        return
                    }
                    if (ack.receivedBytes > 0L) {
                        safeProgress(
                            onProgress,
                            P2pStage.UPLOADING,
                            (ack.receivedBytes.toDouble() / size).toFloat()
                        )
                    }
                }
                SyncProtocol.P2pType.ERROR -> throw remoteError(frame)
                SyncProtocol.P2pType.JOB_ERROR -> throw remoteError(frame)
                else -> prefetched.addLast(frame)
            }
        }
    }

    private suspend fun awaitJobAccepted(
        prefetched: ArrayDeque<Frame>,
        onProgress: ((P2pStage, Float) -> Unit)?
    ): JSONObject {
        fun take(): Frame? = prefetched.removeFirstOrNull()
        while (true) {
            val frame = take() ?: nextFrame()
            when (frame.type) {
                SyncProtocol.P2pType.JOB_ACCEPTED -> return parseJson(frame.payload)
                SyncProtocol.P2pType.JOB_PROGRESS -> {
                    safeProgress(onProgress, P2pStage.PROCESSING, parsePercent(frame.payload))
                }
                SyncProtocol.P2pType.ERROR,
                SyncProtocol.P2pType.JOB_ERROR -> throw remoteError(frame)
                SyncProtocol.P2pType.ACK -> Unit
                else -> throw P2pProtocolException("等待任务接收时收到帧类型 ${frame.type}")
            }
        }
    }

    private data class ReceivedTransfer(val photo: ProcessedPhoto, val bytes: ByteArray?)

    private suspend fun receiveResult(
        jobId: String,
        prefetched: ArrayDeque<Frame>,
        onProgress: ((P2pStage, Float) -> Unit)?
    ): ProcessedPhoto = receiveTransfer(jobId, prefetched, onProgress, saveToGallery = true).photo

    /** 低清缩略图：不落相册，直接把字节交给网格预览。 */
    suspend fun loadPcThumb(kind: String, id: String): ByteArray = withContext(Dispatchers.IO) {
        withCloseOnCancellation {
            ensureConnected()
            val safeKind = kind.trim().lowercase(Locale.US)
            val safeId = id.trim()
            if (safeKind !in setOf("album", "result") || safeId.isEmpty() ||
                safeId.length > 1024 || safeId.contains("..")
            ) {
                throw SyncProtocolException("缩略图参数无效")
            }
            sendJson(
                SyncProtocol.P2pType.GET_THUMB,
                JSONObject()
                    .put("kind", safeKind)
                    .put("id", safeId)
                    .put("maxSize", 480)
            )
            val transfer = receiveTransfer(
                "thumb:$safeKind:$safeId",
                ArrayDeque(),
                null,
                saveToGallery = false
            )
            transfer.bytes ?: throw P2pProtocolException("缩略图为空")
        }
    }

    private suspend fun receiveTransfer(
        jobId: String,
        prefetched: ArrayDeque<Frame>,
        onProgress: ((P2pStage, Float) -> Unit)?,
        saveToGallery: Boolean
    ): ReceivedTransfer {
        var tempFile: File? = null
        var fileOut: BufferedOutputStream? = null
        var digest: MessageDigest? = null
        var declaredSize = -1L
        var declaredSha = ""
        var declaredName = ""
        var chunkSize = SyncProtocol.P2P_CHUNK_SIZE
        var expectedIndex = 0
        var received = 0L
        var lastProgressBytes = 0L
        var progressStep = 64 * 1024L
        var resultStarted = false

        fun take(): Frame? = prefetched.removeFirstOrNull()

        try {
            while (true) {
                val frame = take() ?: nextFrame()
                when (frame.type) {
                    SyncProtocol.P2pType.JOB_PROGRESS -> {
                        safeProgress(
                            onProgress,
                            P2pStage.PROCESSING,
                            parsePercent(frame.payload)
                        )
                    }
                    SyncProtocol.P2pType.RESULT_BEGIN -> {
                        if (resultStarted) throw P2pProtocolException("重复的 RESULT_BEGIN")
                        val json = parseJson(frame.payload)
                        val resultJobId = json.optString("jobId").trim()
                        if (resultJobId.isNotEmpty() && resultJobId != jobId) {
                            throw P2pProtocolException("结果 jobId 不匹配")
                        }
                        declaredSize = json.optLong("size", -1L)
                        if (declaredSize <= 0L ||
                            declaredSize > SyncProtocol.P2P_MAX_RESULT_BYTES
                        ) {
                            throw P2pProtocolException("结果大小无效")
                        }
                        declaredSha = json.optString("sha256").trim()
                            .lowercase(Locale.US)
                        if (!SyncProtocol.isValidHex64(declaredSha)) {
                            throw P2pProtocolException("结果缺少有效 SHA-256")
                        }
                        chunkSize = json.optInt("chunkSize", SyncProtocol.P2P_CHUNK_SIZE)
                        if (chunkSize !in 1..SyncProtocol.P2P_CHUNK_SIZE) {
                            throw P2pProtocolException("结果分片大小无效")
                        }
                        declaredName = SyncProtocol.sanitizeResultFilename(
                            json.optString("fileName")
                        )
                        tempFile = File.createTempFile("lumacraft_p2p_", ".part", appContext.cacheDir)
                        fileOut = BufferedOutputStream(FileOutputStream(tempFile!!))
                        digest = MessageDigest.getInstance("SHA-256")
                        resultStarted = true
                        expectedIndex = 0
                        received = 0L
                        lastProgressBytes = 0L
                        // 大文件按约 1% 或 64 KiB 节流，避免每个分片都往主线程投递 UI 更新。
                        progressStep = maxOf(64 * 1024L, declaredSize / 100L)
                        safeProgress(onProgress, P2pStage.DOWNLOADING, 0f)
                    }
                    SyncProtocol.P2pType.RESULT_CHUNK -> {
                        val out = fileOut
                        val hash = digest
                        if (!resultStarted || out == null || hash == null) {
                            throw P2pProtocolException("收到结果分片但未开始结果传输")
                        }
                        val chunk = SyncProtocol.parseChunk(frame.payload)
                            ?: throw P2pProtocolException("结果分片 CRC/长度校验失败")
                        if (chunk.index != expectedIndex) {
                            throw P2pProtocolException(
                                "结果分片顺序异常：期望 $expectedIndex，收到 ${chunk.index}"
                            )
                        }
                        if (chunk.dataLength <= 0 || chunk.dataLength > chunkSize) {
                            throw P2pProtocolException("结果分片长度无效")
                        }
                        if (received + chunk.dataLength > declaredSize) {
                            throw P2pProtocolException("结果数据超过声明大小")
                        }
                        out.write(frame.payload, chunk.dataOffset, chunk.dataLength)
                        hash.update(frame.payload, chunk.dataOffset, chunk.dataLength)
                        received += chunk.dataLength
                        expectedIndex++
                        if (received == declaredSize ||
                            received - lastProgressBytes >= progressStep
                        ) {
                            lastProgressBytes = received
                            safeProgress(
                                onProgress,
                                P2pStage.DOWNLOADING,
                                received.toFloat() / declaredSize.toFloat()
                            )
                        }
                    }
                    SyncProtocol.P2pType.RESULT_END -> {
                        if (!resultStarted) throw P2pProtocolException("未开始结果传输即结束")
                        val json = parseJson(frame.payload)
                        val resultJobId = json.optString("jobId").trim()
                        if (resultJobId.isNotEmpty() && resultJobId != jobId) {
                            throw P2pProtocolException("RESULT_END jobId 不匹配")
                        }
                        break
                    }
                    SyncProtocol.P2pType.ERROR,
                    SyncProtocol.P2pType.JOB_ERROR -> throw remoteError(frame)
                    SyncProtocol.P2pType.ACK,
                    SyncProtocol.P2pType.JOB_ACCEPTED -> Unit
                    else -> throw P2pProtocolException("接收结果时收到帧类型 ${frame.type}")
                }
            }

            fileOut?.flush()
            fileOut?.close()
            fileOut = null
            if (received != declaredSize) {
                throw P2pProtocolException("结果字节数不一致：$received/$declaredSize")
            }
            val actualSha = SyncProtocol.bytesToHex(digest!!.digest())
            if (!SyncProtocol.constantTimeEquals(actualSha, declaredSha)) {
                throw P2pProtocolException("结果 SHA-256 校验失败")
            }

            safeProgress(onProgress, P2pStage.SAVING, 1f)
            val photo = if (saveToGallery) {
                saveResultToGallery(tempFile!!, declaredName, declaredSize)
            } else {
                ProcessedPhoto("", declaredName, declaredSize)
            }
            val bytes = if (saveToGallery) null else tempFile!!.readBytes()
            lastJobId = jobId
            return ReceivedTransfer(photo, bytes)
        } catch (e: CancellationException) {
            withContext(NonCancellable) { sendCancelQuietly(jobId) }
            throw e
        } finally {
            try {
                fileOut?.close()
            } catch (e: Exception) {
                Log.w(TAG, "关闭结果临时文件失败", e)
            }
            tempFile?.delete()
        }
    }

    private fun sendCancelQuietly(jobId: String?) {
        if (!authenticated || jobId.isNullOrBlank()) return
        try {
            sendJson(
                SyncProtocol.P2pType.CANCEL,
                JSONObject().put("jobId", jobId)
            )
        } catch (e: Exception) {
            Log.i(TAG, "发送取消消息失败（连接可能已断开）")
        }
    }

    private fun parsePercent(payload: ByteArray): Float {
        val json = try {
            JSONObject(String(payload, Charsets.UTF_8))
        } catch (e: Exception) {
            return 0f
        }
        val percent = json.optDouble("percent", 0.0)
        return (percent / 100.0).toFloat().coerceIn(0f, 1f)
    }

    private data class Ack(
        val transferId: String,
        val receivedBytes: Long,
        val nextChunk: Int,
        val complete: Boolean,
        val saved: String?,
        val jobId: String?
    )

    private fun parseAck(frame: Frame, expectedTransferId: String): Ack {
        val json = parseJson(frame.payload)
        val transferId = json.optString("transferId").trim()
        if (transferId.isNotEmpty() && transferId != expectedTransferId) {
            throw P2pProtocolException("ACK transferId 不匹配")
        }
        val received = json.optLong("receivedBytes", -1L)
        val nextChunk = json.optInt("nextChunk", -1)
        if (received < 0L || nextChunk < 0) {
            throw P2pProtocolException("ACK 字段无效")
        }
        return Ack(
            transferId = expectedTransferId,
            receivedBytes = received,
            nextChunk = nextChunk,
            complete = json.optBoolean("complete", false),
            saved = json.optString("saved").trim().ifBlank { null },
            jobId = json.optString("jobId").trim().ifBlank { null }
        )
    }

    // ---------------------------------------------------------------------
    // 保存到系统相册
    // ---------------------------------------------------------------------

    private fun saveResultToGallery(source: File, rawName: String, byteCount: Long): ProcessedPhoto {
        val safeName = SyncProtocol.sanitizeResultFilename(rawName)
        val mime = SyncProtocol.resultMimeType(safeName)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            val values = ContentValues().apply {
                put(MediaStore.MediaColumns.DISPLAY_NAME, safeName)
                put(MediaStore.MediaColumns.MIME_TYPE, mime)
                put(MediaStore.MediaColumns.RELATIVE_PATH, RESULT_RELATIVE_PATH)
                put(MediaStore.MediaColumns.IS_PENDING, 1)
            }
            val uri = resolver.insert(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, values)
                ?: throw SyncFileException("无法写入系统相册（存储空间不足？）")
            try {
                writeStream(uri, source)
                val done = ContentValues().apply {
                    put(MediaStore.MediaColumns.IS_PENDING, 0)
                }
                resolver.update(uri, done, null, null)
                return ProcessedPhoto(uri.toString(), safeName, byteCount)
            } catch (e: Exception) {
                try {
                    resolver.delete(uri, null, null)
                } catch (ignored: Exception) {
                    // 清理占位行失败不覆盖原始错误。
                }
                throw if (e is SyncException) e else SyncFileException("保存处理结果失败：${e.message}", e)
            }
        }

        @Suppress("DEPRECATION")
        val pictures = Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_PICTURES)
        val directory = File(pictures, "LumaCraft")
        if (!directory.exists() && !directory.mkdirs()) {
            throw SyncFileException("无法创建 Pictures/LumaCraft 目录")
        }
        val target = uniqueLegacyFile(directory, safeName)
        val values = ContentValues().apply {
            put(MediaStore.MediaColumns.DISPLAY_NAME, target.name)
            put(MediaStore.MediaColumns.MIME_TYPE, mime)
            @Suppress("DEPRECATION")
            put(MediaStore.MediaColumns.DATA, target.absolutePath)
        }
        val uri = resolver.insert(MediaStore.Images.Media.EXTERNAL_CONTENT_URI, values)
            ?: throw SyncFileException("无法写入系统相册（请检查存储权限）")
        try {
            writeStream(uri, source)
            return ProcessedPhoto(uri.toString(), target.name, byteCount)
        } catch (e: Exception) {
            try {
                resolver.delete(uri, null, null)
            } catch (ignored: Exception) {
                // 同上。
            }
            throw if (e is SyncException) e else SyncFileException("保存处理结果失败：${e.message}", e)
        }
    }

    private fun writeStream(uri: Uri, source: File) {
        val out = resolver.openOutputStream(uri) ?: throw SyncFileException("无法打开相册写入流")
        out.use { target ->
            FileInputStream(source).use { input ->
                val buffer = ByteArray(COPY_BUFFER_SIZE)
                while (true) {
                    val read = input.read(buffer)
                    if (read < 0) break
                    target.write(buffer, 0, read)
                }
            }
        }
    }

    private fun uniqueLegacyFile(directory: File, name: String): File {
        var candidate = File(directory, name)
        if (!candidate.exists()) return candidate
        val dot = name.lastIndexOf('.')
        val base = if (dot > 0) name.substring(0, dot) else name
        val extension = if (dot > 0) name.substring(dot) else ""
        for (index in 1..9999) {
            candidate = File(directory, "${base}_$index$extension")
            if (!candidate.exists()) return candidate
        }
        throw SyncFileException("相册中同名文件过多，无法保存")
    }

    // ---------------------------------------------------------------------
    // 文件辅助
    // ---------------------------------------------------------------------

    private fun ensureConnected() {
        if (!connected) throw P2pConnectionException("P2P 尚未连接，请先连接电脑")
    }

    /** 认证后的所有消息都强制加密；连接关闭后直接失败，绝不降级为明文。 */
    private fun sendJson(type: Int, json: JSONObject) {
        val payload = json.toString().toByteArray(Charsets.UTF_8)
        if (payload.size > SyncProtocol.P2P_MAX_FRAME_PAYLOAD) {
            throw P2pProtocolException("消息超过单帧上限")
        }
        sendFrame(type, payload, encrypted = true)
    }

    private fun sendJsonBytes(type: Int, payload: ByteArray) {
        if (payload.size > SyncProtocol.P2P_MAX_FRAME_PAYLOAD) {
            throw P2pProtocolException("分片超过单帧上限")
        }
        sendFrame(type, payload, encrypted = true)
    }

    private fun parseJson(payload: ByteArray): JSONObject {
        if (payload.isEmpty()) throw P2pProtocolException("电脑返回空消息")
        return try {
            JSONObject(String(payload, Charsets.UTF_8))
        } catch (e: Exception) {
            throw P2pProtocolException("电脑返回的消息不是有效 JSON", e)
        }
    }

    private fun remoteError(frame: Frame): P2pRemoteException {
        val json = try {
            JSONObject(String(frame.payload, Charsets.UTF_8))
        } catch (e: Exception) {
            null
        }
        val code = json?.optString("code")?.trim()?.ifBlank { null }
        val message = json?.optString("message")?.trim()?.ifBlank { null }
            ?: json?.optString("error")?.trim()?.ifBlank { null }
            ?: "电脑处理失败"
        return P2pRemoteException(code, message)
    }

    private fun resolveSize(uri: Uri): Long {
        try {
            resolver.query(uri, arrayOf(OpenableColumns.SIZE), null, null, null)
                ?.use { cursor ->
                    if (cursor.moveToFirst()) {
                        val index = cursor.getColumnIndex(OpenableColumns.SIZE)
                        if (index >= 0 && !cursor.isNull(index)) {
                            val value = cursor.getLong(index)
                            if (value > 0L) return value
                        }
                    }
                }
        } catch (e: Exception) {
            Log.w(TAG, "查询照片大小失败", e)
        }
        try {
            resolver.openAssetFileDescriptor(uri, "r")?.use { descriptor ->
                if (descriptor.length > 0L) return descriptor.length
            }
        } catch (e: Exception) {
            Log.w(TAG, "读取照片长度失败", e)
        }
        throw SyncFileException("无法确定照片大小")
    }

    private fun resolveLastModified(uri: Uri): Long {
        try {
            // OpenableColumns 没有 LAST_MODIFIED 常量；DocumentsContract 的列名同为 "last_modified"。
            resolver.query(uri, arrayOf(COLUMN_LAST_MODIFIED), null, null, null)
                ?.use { cursor ->
                    if (cursor.moveToFirst()) {
                        val index = cursor.getColumnIndex(COLUMN_LAST_MODIFIED)
                        if (index >= 0 && !cursor.isNull(index)) {
                            val value = cursor.getLong(index)
                            if (value > 0L) return if (value < 10_000_000_000L) value * 1000L else value
                        }
                    }
                }
        } catch (e: Exception) {
            // 部分 MediaStore 实现不提供 LAST_MODIFIED，回退 DATE_MODIFIED。
        }
        try {
            resolver.query(
                uri,
                arrayOf(MediaStore.MediaColumns.DATE_MODIFIED),
                null,
                null,
                null
            )?.use { cursor ->
                if (cursor.moveToFirst()) {
                    val index = cursor.getColumnIndex(MediaStore.MediaColumns.DATE_MODIFIED)
                    if (index >= 0 && !cursor.isNull(index)) {
                        val seconds = cursor.getLong(index)
                        if (seconds > 0L) return seconds * 1000L
                    }
                }
            }
        } catch (e: Exception) {
            // 无修改时间时用 0，transferId 仍稳定。
        }
        return 0L
    }

    private fun hashFile(uri: Uri, expectedSize: Long): String {
        val digest = MessageDigest.getInstance("SHA-256")
        var total = 0L
        openInput(uri).use { source ->
            val buffer = ByteArray(COPY_BUFFER_SIZE)
            while (true) {
                val read = source.read(buffer)
                if (read < 0) break
                digest.update(buffer, 0, read)
                total += read
            }
        }
        if (total != expectedSize) {
            throw SyncFileException("照片在读取过程中发生变化，请重试")
        }
        return SyncProtocol.bytesToHex(digest.digest())
    }

    private fun openInput(uri: Uri): InputStream {
        return try {
            resolver.openInputStream(uri)
                ?: throw SyncFileException("无法读取照片")
        } catch (e: SecurityException) {
            throw SyncFileException("没有读取该照片的权限", e)
        } catch (e: SyncFileException) {
            throw e
        } catch (e: Exception) {
            throw SyncFileException("无法读取照片：${e.message ?: "未知错误"}", e)
        }
    }

    private fun skipFully(stream: InputStream, bytes: Long) {
        var remaining = bytes
        if (remaining <= 0L) return
        val scratch = ByteArray(COPY_BUFFER_SIZE)
        while (remaining > 0L) {
            val skipped = stream.skip(remaining)
            if (skipped > 0L) {
                remaining -= skipped
                continue
            }
            val read = stream.read(scratch, 0, minOf(scratch.size.toLong(), remaining).toInt())
            if (read < 0) throw SyncFileException("无法从服务端确认的位置继续上传")
            remaining -= read
        }
    }

    private fun readFully(stream: InputStream, buffer: ByteArray, length: Int): Int {
        var total = 0
        while (total < length) {
            val read = stream.read(buffer, total, length - total)
            if (read < 0) break
            total += read
        }
        return total
    }

    /**
     * 执行一次连接会话：取消或失败时立即关闭 socket，唤醒阻塞中的 read/write。
     *
     * [invokeOnCompletion] 要等协程真正结束才触发，而阻塞 IO 下这正是最慢的路径；
     * 这里用一个挂在调用方 Job 下的 watcher 子协程，在取消发生时（而不是完成后）
     * 关闭 socket。正常成功返回时不关闭，以便同一连接继续处理下一张照片。
     */
    private suspend fun <T> withCloseOnCancellation(block: suspend () -> T): T {
        val completed = AtomicBoolean(false)
        val watcher = CoroutineScope(currentCoroutineContext()).launch(
            start = CoroutineStart.UNDISPATCHED
        ) {
            try {
                awaitCancellation()
            } finally {
                if (!completed.get()) closeSocketOnly()
            }
        }
        try {
            val result = block()
            completed.set(true)
            return result
        } catch (e: Throwable) {
            // 本地文件错误 / 工作流业务失败不影响会话；网络、认证、帧错误必须断开。
            val keepConnection = e is SyncFileException ||
                (e is P2pRemoteException && e.code == null)
            if (!keepConnection) closeSocketOnly()
            throw e
        } finally {
            watcher.cancel()
        }
    }

    private fun safeProgress(
        callback: ((P2pStage, Float) -> Unit)?,
        stage: P2pStage,
        fraction: Float
    ) {
        try {
            callback?.invoke(stage, fraction.coerceIn(0f, 1f))
        } catch (e: Exception) {
            Log.w(TAG, "P2P 进度回调异常", e)
        }
    }

    private companion object {
        const val TAG = "SecureP2pClient"
        const val MAX_RELAY_LINE = 128
        const val MAX_WORKFLOWS = 500
        const val PROGRESS_CHUNK_INTERVAL = 8
        const val COPY_BUFFER_SIZE = 64 * 1024
        const val RESULT_RELATIVE_PATH = "Pictures/LumaCraft"
        const val COLUMN_LAST_MODIFIED = "last_modified"
    }
}
